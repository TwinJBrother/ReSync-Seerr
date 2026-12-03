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
public sealed class SyncEngine(ILibraryManager lib, ILogger<SyncEngine> log) : IHostedService
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];

    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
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
            Enqueue(key, TimeSpan.FromSeconds(Math.Clamp(c.GraceSeconds, 0, 300)),
                async ct =>
                {
                    var r = await Guarded(t.Name, cfg => Process(cfg, t, ct), ct);
                    if (r == Outcome.Scan) ScanLater(TimeSpan.Zero);
                    return r;
                },
                () =>
                {
                    log.LogWarning("Desisti de '{Name}' apos varias tentativas; agendando varredura.", t.Name);
                    ScanLater(TimeSpan.FromMinutes(5));
                });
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
            ScanLater(TimeSpan.Zero); // vai para depois da pausa
            return true;
        }
    }

    // ------------------------------------------------------------------ trabalho de uma remocao

    /// <summary>
    /// Roda `work` em segundo plano apos `delay`; se devolver Retry, repete com intervalos crescentes e, esgotados, chama `giveUp`.
    /// Mesma chave = a chamada mais recente vence (debounce de remocoes repetidas, coalescencia de varreduras).
    /// </summary>
    private void Enqueue(string key, TimeSpan delay, Func<CancellationToken, Task<Outcome>> work, Action? giveUp = null)
    {
        var ticket = Interlocked.Increment(ref _seq);
        _pending[key] = ticket;
        _ = Task.Run(async () =>
        {
            var ct = _stop.Token;
            try
            {
                for (var i = 0; i <= Backoff.Length; i++)
                {
                    await Task.Delay(i == 0 ? delay : Backoff[i - 1], ct);
                    if (!_pending.TryGetValue(key, out var cur) || cur != ticket) return; // substituida ou cancelada pelo disjuntor
                    if (await work(ct) != Outcome.Retry) return;
                }

                giveUp?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.LogError(ex, "Erro na tarefa '{Key}'", key); }
            finally { _pending.TryRemove(new KeyValuePair<string, long>(key, ticket)); }
        });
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

        var seerrTvdb = 0;
        if (seerr)
        {
            var (verdict, tvdb) = await Review(c, t.Movie, t.Tmdb, t.Name, ct);
            if (verdict == 0) return Outcome.Ok; // nada em nenhum servico
            seerrTvdb = tvdb;
        }

        return c.ArrOk() ? await RemoveFromArrs(c, t, seerrTvdb, ct) : Outcome.Ok;
    }

    // ------------------------------------------------------------------ regras de seguranca

    private static bool Harmless(int s) => s is 1 or 4 or 5 or 7; // desconhecido, parcial, disponivel, deletado
    private static bool WasInLibrary(int s) => s is 4 or 5 or 7;
    private static bool CanClear(Media m) => Harmless(m.S) && Harmless(m.S4) && (WasInLibrary(m.S) || WasInLibrary(m.S4));

    /// <summary>
    /// Decide o que fazer com um titulo ausente do Jellyfin, olhando o registro do Seerr. 0 = manter tudo (request vivo, duvida,
    /// ou o titulo ainda existe), 1 = nada a limpar no Seerr (segue so Radarr/Sonarr), 2 = limpar Seerr e seguir.
    /// </summary>
    private int Judge(Media m, bool movie, string name)
    {
        var keep = m.Active is null ? "o Seerr nao informou os requests"
            : m.Active > 0 || (m.S is 2 or 3) || (m.S4 is 2 or 3) ? "ha request pendente/aprovado ou download em andamento"
            : m.Links.Any(g => lib.GetItemById(g) is not null) || InLibrary(movie, m.Tmdb, m.Tvdb) ? "o titulo ainda existe na biblioteca (outro id ou copia)"
            : null;
        if (keep is not null) { log.LogInformation("'{Name}': {Why}; mantido em todos os servicos.", name, keep); return 0; }
        if (CanClear(m) && m.Links.Length > 0) return 2;
        log.LogInformation("'{Name}': status {S}/{S4} ou sem link do Jellyfin no Seerr; nada a limpar no Seerr.", name, m.S, m.S4);
        return 1;
    }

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

    /// <summary>Consulta o Seerr, decide (Judge) e limpa se couber. Devolve o veredito (0 = manter tudo) e o TVDB que o Seerr conhece.</summary>
    private async Task<(int Verdict, int Tvdb)> Review(PluginConfiguration c, bool movie, int tmdb, string label, CancellationToken ct)
    {
        var m = await Seerr.Info(c, movie ? "movie" : "tv", tmdb, ct);
        if (m is null) return (1, 0); // o Seerr nao conhece o titulo: nada a limpar nele

        var verdict = Judge(m, movie, label);
        if (verdict == 2)
        {
            await Seerr.Clear(c, m.Id, ct);
            log.LogInformation("Seerr limpo: '{Label}' (media {Id}). O botao Request deve voltar.", label, m.Id);
        }

        return (verdict, m.Tvdb);
    }

    // ------------------------------------------------------------------ Radarr / Sonarr

    /// <summary>Ainda ha video no caminho? Na duvida (erro de E/S, NAS lento) diz que sim: o conservador e nao remover.</summary>
    private static bool FilesRemain(string path)
    {
        try
        {
            if (File.Exists(path)) return true;
            var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path); // arquivo sumiu: olha a pasta (upgrade do Radarr troca o arquivo)
            return dir is not null && Directory.Exists(dir) && Directory
                .EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Any(f => Exts.Contains(Path.GetExtension(f)));
        }
        catch { return true; }
    }

    /// <summary>Remove o titulo de TODAS as instancias do tipo certo que o tiverem. Erro numa nao impede as outras.</summary>
    private async Task<Outcome> RemoveFromArrs(PluginConfiguration c, Title t, int seerrTvdb, CancellationToken ct)
    {
        var tvdb = t.Tvdb > 0 ? t.Tvdb : seerrTvdb;
        if (t.Movie ? t.Tmdb <= 0 : t.Tmdb <= 0 && tvdb <= 0) return Outcome.Ok;

        if (c.ArrKeepIfFilesRemain)
        {
            var remain = string.IsNullOrEmpty(t.Path); // sem caminho nao da para conferir: mantem
            if (!remain)
                try { remain = await Task.Factory.StartNew(() => FilesRemain(t.Path!), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(8), ct); }
                catch (TimeoutException) { remain = true; }

            if (remain)
            {
                log.LogInformation("'{Name}': os arquivos ainda existem no disco (ou nao deu para conferir); Radarr/Sonarr nao alterados.", t.Name);
                return Outcome.Ok;
            }
        }

        var retry = false;
        foreach (var a in c.Arrs.Where(a => a.For(t.Movie)))
        {
            try
            {
                var id = await Arr.Find(a, t.Movie, t.Tmdb, tvdb, ct);
                if (id <= 0) continue;
                await Arr.Remove(a, t.Movie, id, c, ct);
                log.LogInformation("Removido de {Svc}: '{Name}' (id {Id}).", Arr.Ep(a).Name, t.Name, id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { retry |= Fail($"{Arr.Ep(a).Name} / {t.Name}", ex) == Outcome.Retry; }
        }

        return retry ? Outcome.Retry : Outcome.Ok;
    }

    // ------------------------------------------------------------------ execucao protegida e erros

    /// <summary>Registra o erro e diz o que fazer: Retry (passageiro: rede, 5xx, 429...) ou Aborted (API key/URL/bug: repetir nao ajuda).</summary>
    private Outcome Fail(string label, Exception ex)
    {
        var transient = ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException or SvcException { Transient: true };
        log.Log(transient ? LogLevel.Warning : LogLevel.Error, transient || ex is SvcException ? null : ex,
            "'{Label}': {Msg}{Again}", label, ex.Message, transient ? " (tentarei de novo)" : "");
        return transient ? Outcome.Retry : Outcome.Aborted;
    }

    private async Task<Outcome> Guarded(string label, Func<PluginConfiguration, Task<Outcome>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var c = Cfg;
            return c.Ready() ? await work(c) : Outcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail(label, ex); }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ varredura completa do Seerr

    /// <summary>Agenda uma varredura (varias chamadas viram uma). Se o Seerr estiver fora do ar, repete com intervalos crescentes.</summary>
    public void ScanLater(TimeSpan delay)
    {
        var pause = _trippedUntil - DateTime.UtcNow + TimeSpan.FromSeconds(5); // nunca antes do fim da pausa do disjuntor
        Enqueue("scan", pause > delay ? pause : delay, ct => Scan(null, ct));
    }

    /// <summary>Limpa no Seerr o que aponta para itens que nao existem mais no Jellyfin (boot, tarefa diaria, falhas, disjuntor).</summary>
    public async Task<Outcome> Scan(IProgress<double>? progress, CancellationToken ct)
    {
        if (DateTime.UtcNow < _trippedUntil) // disjuntor ativo: nem varredura mexe em nada ate o disco voltar
        {
            log.LogInformation("Varredura adiada: disjuntor ativo.");
            return Outcome.Ok;
        }

        await _gate.WaitAsync(ct);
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
            var medias = await Seerr.All(c, ct);
            var alive = await aliveTask;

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
                    await Review(c, x.Type == "movie", x.Tmdb, label, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (SvcException ex) when (!ex.Transient) { throw; } // API key/URL: parar tudo
                catch (Exception ex) { retry |= Fail(label, ex) == Outcome.Retry; }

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
        var r = await engine.Scan(progress, cancellationToken);
        if (r == Outcome.Retry) engine.ScanLater(TimeSpan.FromMinutes(1)); // Seerr fora do ar (ex.: ainda subindo no boot)
        else if (r == Outcome.Aborted) throw new InvalidOperationException("Varredura abortada; veja o log do Jellyfin.");
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }
    };
}
