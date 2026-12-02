using System.Collections.Concurrent;
using System.Globalization;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrSync;

public enum Outcome { Ok, Retry, Scan, Aborted }

/// <summary>
/// Remocao de serie/filme no Jellyfin -> (apos GraceSeconds) limpa o registro no Seerr e remove do Radarr/Sonarr.
/// Ocioso = zero: sem timers, sem polling, sem handler por item adicionado; o evento so agenda uma tarefa.
/// Tudo e idempotente, entao repetir um trabalho que falhou no meio nao causa dano.
/// </summary>
public sealed class SyncEngine(ILibraryManager lib, ILogger<SyncEngine> log) : IHostedService, IDisposable
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];

    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg", ".webm", ".flv", ".iso", ".vob" };

    private static readonly PluginConfiguration Fallback = new();
    private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? Fallback;

    private sealed record Title(bool Movie, int Tmdb, int Tvdb, string Name, string? Path);

    private readonly ConcurrentDictionary<string, long> _pending = new(); // titulo -> senha da remocao mais recente
    private readonly SemaphoreSlim _gate = new(1, 1);                      // um trabalho por vez (Seerr/Radarr/Sonarr)
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<DateTime> _recent = new();
    private DateTime _trippedUntil;
    private long _seq;
    private int _scanQueued, _scanTry;

    // ------------------------------------------------------------------ ciclo de vida

    public Task StartAsync(CancellationToken ct)
    {
        lib.ItemRemoved += OnRemoved;
        if (!Cfg.Ready()) log.LogWarning("Seerr Sync inativo: configure o Seerr e/ou Radarr/Sonarr em Painel > Plugins > Seerr Sync.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        lib.ItemRemoved -= OnRemoved;
        _stop.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stop.Dispose();
        _gate.Dispose();
    }

    // ------------------------------------------------------------------ gatilho

    private static int Id(BaseItem item, MetadataProvider p) =>
        int.TryParse(item.GetProviderId(p), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var c = Cfg;
            if (e.Item is not (Series or Movie) || !c.Ready() || Storm(c.StormThreshold)) return; // episodios etc. sao ignorados

            var movie = e.Item is Movie;
            var t = new Title(movie, Id(e.Item, MetadataProvider.Tmdb), Id(e.Item, MetadataProvider.Tvdb), e.Item.Name, e.Item.Path);
            var key = $"{(movie ? 'm' : 't')}:{(t.Tmdb > 0 ? "tmdb" + t.Tmdb : t.Tvdb > 0 ? "tvdb" + t.Tvdb : e.Item.Id.ToString("N"))}";
            var ticket = Interlocked.Increment(ref _seq);
            _pending[key] = ticket; // remocao repetida do mesmo titulo substitui a anterior (debounce)
            _ = Task.Run(() => Handle(key, ticket, t, c.GraceSeconds));
        }
        catch (Exception ex) { log.LogError(ex, "Falha em ItemRemoved"); }
    }

    /// <summary>Disjuntor: muitas remocoes em 10 min = disco/NAS fora do ar. Cancela o que esta na espera e pausa por 1h.</summary>
    private bool Storm(int limit)
    {
        lock (_recent)
        {
            var now = DateTime.UtcNow;
            if (now < _trippedUntil) return true;

            _recent.Enqueue(now);
            while (now - _recent.Peek() > TimeSpan.FromMinutes(10)) _recent.Dequeue();
            if (_recent.Count <= Math.Max(1, limit)) return false;

            _trippedUntil = now.AddHours(1);
            _recent.Clear();
            _pending.Clear();
            log.LogError("DISJUNTOR: mais de {N} remocoes em 10 min (disco/NAS fora do ar?). Pausado por 1h; uma varredura segura roda ao fim da pausa.", limit);
            ScanLater(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(5));
            return true;
        }
    }

    // ------------------------------------------------------------------ trabalho de uma remocao

    private async Task Handle(string key, long ticket, Title t, int graceSeconds)
    {
        var ct = _stop.Token;
        try
        {
            for (var i = 0; i <= Backoff.Length; i++)
            {
                await Task.Delay(i == 0 ? TimeSpan.FromSeconds(Math.Clamp(graceSeconds, 0, 300)) : Backoff[i - 1], ct).ConfigureAwait(false);
                if (!_pending.TryGetValue(key, out var cur) || cur != ticket) return; // substituida ou cancelada pelo disjuntor

                var r = await Guarded(t.Name, c => Process(c, t, ct), ct).ConfigureAwait(false);
                if (r == Outcome.Scan) ScanLater(TimeSpan.Zero);
                if (r != Outcome.Retry) return;
            }

            log.LogWarning("Desisti de '{Name}' apos varias tentativas; agendando varredura.", t.Name);
            ScanLater(TimeSpan.FromMinutes(5));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.LogError(ex, "Erro tratando '{Name}'", t.Name); }
        finally { _pending.TryRemove(new KeyValuePair<string, long>(key, ticket)); }
    }

    private async Task<Outcome> Process(PluginConfiguration c, Title t, CancellationToken ct)
    {
        // Sem TMDB o Seerr nao e consultavel (so por TMDB): a varredura resolve. Sem Seerr, o Sonarr ainda acha por TVDB.
        var seerr = c.SeerrOk();
        if (t.Tmdb <= 0 && (t.Tvdb <= 0 || seerr)) return seerr ? Outcome.Scan : Outcome.Ok;

        if (InLibrary(t.Movie, t.Tmdb, t.Tvdb))
        {
            log.LogInformation("'{Name}' ainda esta na biblioteca; nada a fazer.", t.Name);
            return Outcome.Ok;
        }

        Media? m = null;
        if (seerr)
        {
            m = await Seerr.Info(c, t.Movie ? "movie" : "tv", t.Tmdb, ct).ConfigureAwait(false);
            if (m is not null)
            {
                if (!Safe(m, t.Name)) return Outcome.Ok; // request vivo (ou duvida): nada e feito em nenhum servico
                if (Eligible(m, t.Movie, t.Name)) await Clear(c, m, t.Name, ct).ConfigureAwait(false);
            }
        }

        return c.ArrOk() ? await RemoveFromArrs(c, t, m?.Tvdb ?? 0, ct).ConfigureAwait(false) : Outcome.Ok;
    }

    // ------------------------------------------------------------------ regras de seguranca

    private bool Skip(string name, string why)
    {
        log.LogInformation("'{Name}': {Why}", name, why);
        return false;
    }

    private static bool Harmless(int s) => s is 1 or 4 or 5 or 7; // desconhecido, parcial, disponivel, deletado
    private static bool WasInLibrary(int s) => s is 4 or 5 or 7;
    private static bool CanClear(Media m) => Harmless(m.S) && Harmless(m.S4) && (WasInLibrary(m.S) || WasInLibrary(m.S4));

    /// <summary>Ha request vivo? Na duvida (Seerr nao informou) diz que ha: o DELETE apaga requests em cascata.</summary>
    private bool Safe(Media m, string name) =>
        m.Active is null ? Skip(name, "o Seerr nao informou os requests; mantido por seguranca.")
        : m.Active > 0 || m.S is 2 or 3 || m.S4 is 2 or 3 ? Skip(name, "ha request pendente/aprovado ou download em andamento; mantido em todos os servicos.")
        : true;

    /// <summary>So limpa o que ja foi disponivel, sem nada em andamento/bloqueado, com todos os links apontando para item inexistente.</summary>
    private bool Eligible(Media m, bool movie, string name) =>
        !CanClear(m)
            ? Skip(name, $"status {m.S}/{m.S4} no Seerr indica request em andamento ou bloqueio; mantido.")
        : m.Links.Length == 0 || !m.Links.All(g => lib.GetItemById(g) is null)
            ? Skip(name, "o Seerr nao aponta para item ausente; nada a fazer.")
        : InLibrary(movie, m.Tmdb, m.Tvdb)
            ? Skip(name, "o titulo existe na biblioteca sob outro id; mantido.")
        : true;

    /// <summary>Titulo existe na biblioteca (por TMDB ou TVDB)? Sem id nenhum, diz que sim: nunca age na duvida.</summary>
    private bool InLibrary(bool movie, int tmdb, int tvdb)
    {
        var ids = new Dictionary<string, string>(2);
        if (tmdb > 0) ids[MetadataProvider.Tmdb.ToString()] = tmdb.ToString(CultureInfo.InvariantCulture);
        if (tvdb > 0) ids[MetadataProvider.Tvdb.ToString()] = tvdb.ToString(CultureInfo.InvariantCulture);
        if (ids.Count == 0) return true;

        return lib.GetItemIds(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { movie ? BaseItemKind.Movie : BaseItemKind.Series },
            HasAnyProviderId = ids,
            Recursive = true,
            Limit = 1
        }).Count > 0;
    }

    private async Task Clear(PluginConfiguration c, Media m, string label, CancellationToken ct)
    {
        await Seerr.Clear(c, m.Id, ct).ConfigureAwait(false);
        log.LogInformation("Seerr limpo: '{Label}' (media {Id}). O botao Request deve voltar.", label, m.Id);
    }

    // ------------------------------------------------------------------ Radarr / Sonarr

    /// <summary>Ainda ha video no caminho? Na duvida (erro de E/S, NAS lento) diz que sim: o conservador e nao remover.</summary>
    private static bool FilesRemain(string path)
    {
        try
        {
            return File.Exists(path) || (Directory.Exists(path) && Directory
                .EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Any(f => Video.Contains(Path.GetExtension(f))));
        }
        catch { return true; }
    }

    /// <summary>Remove o titulo de TODAS as instancias do tipo certo que o tiverem. Erro numa nao impede as outras.</summary>
    private async Task<Outcome> RemoveFromArrs(PluginConfiguration c, Title t, int seerrTvdb, CancellationToken ct)
    {
        var tvdb = t.Tvdb > 0 ? t.Tvdb : seerrTvdb;
        if (t.Movie ? t.Tmdb <= 0 : t.Tmdb <= 0 && tvdb <= 0) return Outcome.Ok;

        if (c.ArrKeepIfFilesRemain && !string.IsNullOrEmpty(t.Path))
        {
            bool remain;
            try { remain = await Task.Run(() => FilesRemain(t.Path!), ct).WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false); }
            catch (TimeoutException) { remain = true; }

            if (remain)
            {
                log.LogInformation("'{Name}': os arquivos ainda existem no disco (o Jellyfin so perdeu o item); Radarr/Sonarr nao alterados.", t.Name);
                return Outcome.Ok;
            }
        }

        var retry = false;
        foreach (var a in c.Arrs.Where(a => a.For(t.Movie)))
        {
            try
            {
                var id = await Arr.Find(a, t.Movie, t.Tmdb, tvdb, ct).ConfigureAwait(false);
                if (id <= 0) continue;
                await Arr.Remove(a, t.Movie, id, c, ct).ConfigureAwait(false);
                log.LogInformation("Removido de {Svc}: '{Name}' (id {Id}).", Arr.Svc(a), t.Name, id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                retry |= Transient(ex);
                log.Log(Transient(ex) ? LogLevel.Warning : LogLevel.Error, "{Svc} falhou ao tratar '{Name}': {Msg}", Arr.Svc(a), t.Name, ex.Message);
            }
        }

        return retry ? Outcome.Retry : Outcome.Ok;
    }

    // ------------------------------------------------------------------ execucao protegida e erros

    private static bool Transient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or TimeoutException or SvcException { Transient: true };

    private Outcome Fail(string label, Exception ex)
    {
        var transient = Transient(ex);
        if (transient) log.LogWarning("Servico indisponivel ao tratar '{Label}': {Msg}", label, ex.Message);
        else log.LogError(ex is SvcException ? null : ex, "Erro tratando '{Label}': {Msg}", label, ex.Message);
        return transient ? Outcome.Retry : Outcome.Aborted;
    }

    private async Task<Outcome> Guarded(string label, Func<PluginConfiguration, Task<Outcome>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var c = Cfg;
            return c.Ready() ? await work(c).ConfigureAwait(false) : Outcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail(label, ex); }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ varredura completa do Seerr

    /// <summary>Agenda uma varredura (junta pedidos repetidos). Se o Seerr estiver fora do ar, repete com intervalos crescentes.</summary>
    public void ScanLater(TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _scanQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
                Volatile.Write(ref _scanQueued, 0);
                if (await Scan(null, _stop.Token).ConfigureAwait(false) == Outcome.Retry)
                    ScanLater(TimeSpan.FromMinutes(Math.Min(30, 1 << Math.Min(_scanTry++, 5)))); // 1, 2, 4, 8, 16, 30 min
                else _scanTry = 0;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.LogError(ex, "Falha na varredura"); }
        });
    }

    /// <summary>Limpa no Seerr o que aponta para itens que nao existem mais no Jellyfin (boot, tarefa diaria, falhas, disjuntor).</summary>
    public async Task<Outcome> Scan(IProgress<double>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var c = Cfg;
            if (!c.SeerrOk()) return Outcome.Ok;

            // biblioteca e lista do Seerr em paralelo: o tempo total e o do mais lento
            var aliveTask = Task.Run(() => lib.GetItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
                Recursive = true
            }).ToHashSet(), ct);
            var medias = await Seerr.All(c, ct).ConfigureAwait(false);
            var alive = await aliveTask.ConfigureAwait(false);

            if (alive.Count == 0)
            {
                log.LogWarning("Varredura abortada: biblioteca sem series/filmes (carregando ou disco fora do ar).");
                return Outcome.Aborted;
            }

            // pre-filtro sem I/O: status limpavel e todos os links do Jellyfin ausentes do conjunto vivo
            var cands = medias.Where(m => (m.Type is "tv" or "movie") && m.Tmdb > 0
                && CanClear(m) && m.Links.Length > 0 && m.Links.All(g => !alive.Contains(g))).ToList();

            log.Log(cands.Count > 0 ? LogLevel.Information : LogLevel.Debug, "Varredura: {N} midias no Seerr, {C} candidata(s).", medias.Count, cands.Count);

            if (cands.Count > Math.Max(1, c.MaxDeletesPerRun))
            {
                log.LogError("Varredura abortada por seguranca: {C} candidatas > MaxDeletesPerRun={M}. Candidatas (ate 20): {Sample}. Aumente o limite se for esperado.",
                    cands.Count, c.MaxDeletesPerRun, string.Join(", ", cands.Take(20).Select(x => $"{x.Type}:{x.Tmdb}")));
                return Outcome.Aborted;
            }

            // cada candidata e reavaliada com o detalhe fresco (traz os requests) antes de limpar
            var retry = false;
            for (var i = 0; i < cands.Count; i++)
            {
                var x = cands[i];
                var label = $"{x.Type}:{x.Tmdb}";
                try
                {
                    var fresh = await Seerr.Info(c, x.Type!, x.Tmdb, ct).ConfigureAwait(false);
                    if (fresh is not null && Safe(fresh, label) && Eligible(fresh, x.Type == "movie", label))
                        await Clear(c, fresh, label, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (SvcException ex) when (!ex.Transient) { throw; } // API key/URL: parar tudo
                catch (Exception ex)
                {
                    retry |= Transient(ex);
                    log.LogWarning("Falha ao tratar '{Label}': {Msg}", label, ex.Message);
                }

                progress?.Report(100.0 * (i + 1) / cands.Count);
            }

            progress?.Report(100);
            return retry ? Outcome.Retry : Outcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail("varredura", ex); }
        finally { _gate.Release(); }
    }
}

/// <summary>Painel > Tarefas Agendadas: "Executar agora". Roda na inicializacao (cobre o que aconteceu com o servidor desligado) e as 04:00.</summary>
public class ReconcileTask(SyncEngine engine) : IScheduledTask
{
    public string Name => "Sincronizar Seerr com a biblioteca";
    public string Key => "SeerrSyncReconcile";
    public string Description => "Limpa no Seerr as midias cujo item nao existe mais no Jellyfin.";
    public string Category => "Seerr Sync";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var r = await engine.Scan(progress, cancellationToken).ConfigureAwait(false);
        if (r == Outcome.Retry) engine.ScanLater(TimeSpan.FromMinutes(1)); // Seerr fora do ar (ex.: ainda subindo no boot)
        else if (r == Outcome.Aborted) throw new InvalidOperationException("Varredura abortada; veja o log do Jellyfin.");
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }
    };
}
