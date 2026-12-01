using System.Collections.Concurrent;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrSync;

public enum SyncOutcome { Ok, Retry, Aborted }

/// <summary>
/// Tres gatilhos, um unico worker:
///  1) Remocao no Jellyfin (evento)        -> limpa so aquele titulo, apos GraceSeconds.
///  2) Cliente recebeu 404 de item morto   -> varredura em ~2s (HealOn404), com cooldown adaptativo.
///  3) Inicio do servidor / manual / diario / falha -> varredura completa.
/// Custo ocioso zero: sem timers nem polling; o worker dorme ate o proximo prazo.
/// Nada que roda dentro de um evento do Jellyfin ou de uma requisicao faz I/O: so enfileira.
/// </summary>
public sealed class SyncEngine : IHostedService, IDisposable
{
    private static readonly TimeSpan[] Backoff =
    {
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)
    };

    private const long HealMinMs = 60_000, HealMaxMs = 600_000;
    private const int MaxProbeIds = 32;

    private enum Act { Removed, Added, Reconcile, Probe }

    private sealed record Msg(Act Act, string Key = "", string Api = "", BaseItemKind Type = default,
                              string Tmdb = "", string Name = "", DateTime At = default);

    private sealed class Job
    {
        public required Msg M;
        public DateTime At;
        public int Attempt;
    }

    private readonly ILibraryManager _library;
    private readonly ILogger<SyncEngine> _log;
    private readonly SeerrClient _seerr;
    private readonly Channel<Msg> _queue = Channel.CreateUnbounded<Msg>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _gate = new(1, 1); // um acesso mutante ao Seerr por vez
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    // disjuntor
    private readonly object _stormLock = new();
    private readonly Queue<DateTime> _recent = new();
    private DateTime _trippedUntil = DateTime.MinValue;

    // sensor de 404: ids candidatos (limitado) + um unico aviso pendente na fila
    private readonly ConcurrentDictionary<Guid, byte> _probeIds = new();
    private int _probePending;
    private long _healAllowedMs;               // so o worker mexe
    private long _healCooldownMs = HealMinMs;  // so o worker mexe
    private int _lastCleared;

    public SyncEngine(ILibraryManager library, IHttpClientFactory http, ILogger<SyncEngine> log)
    {
        _library = library;
        _log = log;
        _seerr = new SeerrClient(http);
        Current = this;
    }

    /// <summary>Instancia unica, usada pelo sensor de 404 (evita criar escopo de DI por requisicao).</summary>
    public static SyncEngine? Current { get; private set; }

    private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    // ------------------------------------------------------------------ ciclo de vida

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemRemoved += OnRemoved;
        _library.ItemAdded += OnAdded;
        _worker = Task.Run(() => RunAsync(_stop.Token));

        var cfg = Cfg;
        if (!cfg.Ready) _log.LogWarning("Seerr Sync inativo: configure URL e API key em Painel > Plugins > Seerr Sync.");
        else if (cfg.DryRun) _log.LogInformation("Seerr Sync ativo em MODO TESTE: nada sera apagado, so registrado no log.");
        else _log.LogInformation("Seerr Sync ativo.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemRemoved -= OnRemoved;
        _library.ItemAdded -= OnAdded;
        _stop.Cancel();
        if (_worker is not null)
        {
            try { await _worker.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
            catch { /* desligando */ }
        }
    }

    public void Dispose()
    {
        if (ReferenceEquals(Current, this)) Current = null;
        _stop.Dispose();
        _gate.Dispose();
    }

    public void ScheduleReconcile(TimeSpan delay) =>
        _queue.Writer.TryWrite(new Msg(Act.Reconcile, At: DateTime.UtcNow + delay));

    // ------------------------------------------------------------------ gatilhos (baratos, sem I/O)

    private static (string Api, BaseItemKind Type)? Classify(BaseItem item) => item switch
    {
        Series => ("tv", BaseItemKind.Series),
        Movie => ("movie", BaseItemKind.Movie),
        _ => null // episodios e o resto sao ignorados de proposito
    };

    private void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (!Cfg.Ready || Classify(e.Item) is not { } c || StormTripped()) return;

            var tmdb = e.Item.GetProviderId(MetadataProvider.Tmdb);
            _queue.Writer.TryWrite(string.IsNullOrWhiteSpace(tmdb)
                // sem TMDB (ex.: so TVDB): a varredura compara pelos IDs do proprio Seerr, que nao dependem de TMDB
                ? new Msg(Act.Reconcile, At: DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(0, Cfg.GraceSeconds)))
                : new Msg(Act.Removed, $"{c.Api}:{tmdb}", c.Api, c.Type, tmdb, e.Item.Name));
        }
        catch (Exception ex) { _log.LogError(ex, "Falha em ItemRemoved"); }
    }

    private void OnAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (Classify(e.Item) is not { } c) return;
            var tmdb = e.Item.GetProviderId(MetadataProvider.Tmdb);
            if (!string.IsNullOrWhiteSpace(tmdb))
                _queue.Writer.TryWrite(new Msg(Act.Added, $"{c.Api}:{tmdb}", Name: e.Item.Name));
        }
        catch (Exception ex) { _log.LogError(ex, "Falha em ItemAdded"); }
    }

    /// <summary>
    /// Chamado pelo NotFoundSensor em todo 404 de /Items/{id}. Sem I/O e sem alocar na maioria dos casos:
    /// guarda o id (no maximo 32) e acorda o worker uma unica vez; quem confere se o item existe e o worker.
    /// </summary>
    public void OnNotFound(Guid id)
    {
        if (id == Guid.Empty) return; // GetItemById lanca excecao com Guid vazio
        var cfg = Cfg;
        if (!cfg.Ready || !cfg.HealOn404) return;

        if (_probeIds.Count < MaxProbeIds) _probeIds.TryAdd(id, 0);
        if (Interlocked.Exchange(ref _probePending, 1) == 0)
            _queue.Writer.TryWrite(new Msg(Act.Probe));
    }

    /// <summary>True se algum dos ids candidatos realmente nao existe na biblioteca (ex.: so falta imagem NAO conta).</summary>
    private bool DrainProbes()
    {
        var dead = false;
        foreach (var id in _probeIds.Keys)
        {
            _probeIds.TryRemove(id, out _);
            if (dead) continue;
            try { dead = _library.GetItemById(id) is null; }
            catch (Exception ex) { _log.LogDebug(ex, "Sensor: nao consegui conferir {Id}", id); } // na duvida, nao e "morto"
        }
        return dead;
    }

    private bool StormTripped()
    {
        lock (_stormLock)
        {
            var now = DateTime.UtcNow;
            if (now < _trippedUntil) return true;

            _recent.Enqueue(now);
            while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(10)) _recent.Dequeue();

            if (_recent.Count <= Cfg.StormThreshold) return false;

            _trippedUntil = now.AddHours(1);
            _recent.Clear();
            _log.LogError(
                "DISJUNTOR: mais de {N} remocoes em 10 min (disco/NAS fora do ar?). Limpeza por evento pausada por 1h; " +
                "uma varredura segura (com teto) rodara ao fim da pausa.", Cfg.StormThreshold);
            _queue.Writer.TryWrite(new Msg(Act.Reconcile, At: _trippedUntil));
            return true;
        }
    }

    // ------------------------------------------------------------------ worker unico

    private async Task RunAsync(CancellationToken ct)
    {
        var jobs = new Dictionary<string, Job>();
        DateTime? reconcileAt = null;
        var reconcileAttempt = 0;
        var healPending = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 1) dorme ate o prazo mais proximo, ou ate chegar algo na fila
                DateTime? next = jobs.Count > 0 ? jobs.Values.Min(j => j.At) : null;
                if (reconcileAt is { } r && (next is null || r < next)) next = r;

                var wait = Timeout.InfiniteTimeSpan;
                if (next is { } n) wait = n - DateTime.UtcNow < TimeSpan.Zero ? TimeSpan.Zero : n - DateTime.UtcNow;

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(wait);
                    try { await _queue.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* prazo chegou */ }
                }

                // 2) coalesce tudo que chegou
                var now = DateTime.UtcNow;
                var grace = TimeSpan.FromSeconds(Math.Max(0, Cfg.GraceSeconds));
                while (_queue.Reader.TryRead(out var m))
                {
                    switch (m.Act)
                    {
                        case Act.Removed: // remocao repetida reinicia o prazo (debounce)
                            jobs[m.Key] = new Job { M = m, At = now + grace };
                            break;
                        case Act.Added: // voltou (upgrade/renomeacao): cancela
                            if (jobs.Remove(m.Key)) _log.LogInformation("'{Name}' voltou a biblioteca; limpeza cancelada.", m.Name);
                            break;
                        case Act.Probe: // um cliente levou 404: confere se o item morreu de verdade
                            Volatile.Write(ref _probePending, 0);
                            if (DrainProbes() && Environment.TickCount64 >= _healAllowedMs)
                            {
                                _healAllowedMs = Environment.TickCount64 + _healCooldownMs;
                                healPending = true;
                                var h = now + TimeSpan.FromSeconds(2);
                                if (reconcileAt is null || h < reconcileAt) reconcileAt = h;
                            }
                            break;
                        case Act.Reconcile:
                            var t = m.At == default ? now : m.At;
                            if (reconcileAt is null || t < reconcileAt) reconcileAt = t;
                            break;
                    }
                }

                // 3) executa o que venceu, em serie
                now = DateTime.UtcNow;
                foreach (var job in jobs.Values.Where(j => j.At <= now).ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await HandleAsync(job.M, ct).ConfigureAwait(false);
                    if (outcome == SyncOutcome.Retry && job.Attempt < Backoff.Length)
                    {
                        job.At = DateTime.UtcNow + Backoff[job.Attempt++];
                        continue;
                    }
                    jobs.Remove(job.M.Key);
                    if (outcome == SyncOutcome.Retry)
                    {
                        _log.LogWarning("Desisti de '{Name}' apos varias tentativas; agendando varredura.", job.M.Name);
                        reconcileAt ??= DateTime.UtcNow + TimeSpan.FromMinutes(5);
                    }
                }

                // 4) varredura (autocura, 404, disjuntor, boot)
                if (reconcileAt is { } at && at <= DateTime.UtcNow)
                {
                    reconcileAt = null;
                    var wasHeal = healPending;
                    healPending = false;

                    var o = await ReconcileAsync(null, ct).ConfigureAwait(false);
                    if (o == SyncOutcome.Retry)
                    {
                        reconcileAttempt++;
                        reconcileAt = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, reconcileAttempt)));
                    }
                    else
                    {
                        reconcileAttempt = 0;
                        // cooldown adaptativo: acerto volta ao minimo; alarme falso (nada limpo) fica mais quieto
                        if (wasHeal)
                            _healCooldownMs = o == SyncOutcome.Ok && Volatile.Read(ref _lastCleared) > 0
                                ? HealMinMs
                                : Math.Min(_healCooldownMs * 2, HealMaxMs);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Erro no worker do Seerr Sync; continuando.");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch { return; }
            }
        }
    }

    // ------------------------------------------------------------------ logica

    /// <summary>Falha de rede/servidor que costuma passar sozinha. Timeout do HttpClient chega como TaskCanceledException.</summary>
    private static bool IsTransient(Exception ex) => ex is HttpRequestException or TaskCanceledException or TimeoutException;

    private bool InLibrary(BaseItemKind type, string? tmdb, string? tvdb)
    {
        var ids = new Dictionary<string, string>(2);
        if (!string.IsNullOrEmpty(tmdb)) ids[MetadataProvider.Tmdb.ToString()] = tmdb;
        if (!string.IsNullOrEmpty(tvdb)) ids[MetadataProvider.Tvdb.ToString()] = tvdb;
        if (ids.Count == 0) return true; // sem como conferir: trata como "existe" (nunca apaga na duvida)

        return _library.GetItemIds(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { type },
            HasAnyProviderId = ids,
            Recursive = true,
            Limit = 1
        }).Count > 0;
    }

    private bool GoneFromLibrary(string id) => Guid.TryParse(id, out var g) && g != Guid.Empty && _library.GetItemById(g) is null;

    private static List<string> JellyfinIds(SeerrMedia m) =>
        new[] { m.JellyfinMediaId, m.JellyfinMediaId4k }.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();

    /// <summary>
    /// Decide se o registro do Seerr pode ser limpo, com dados frescos do detalhe. Todas as condicoes precisam valer:
    /// status ja "disponivel/deletado" sem nada em andamento, todo link do Jellyfin aponta para item inexistente,
    /// o titulo nao existe na biblioteca sob outro id e nao ha request pendente/aprovado (o DELETE apaga requests em cascata).
    /// </summary>
    private bool Eligible(SeerrMedia m, BaseItemKind type, string label)
    {
        if (!SeerrStatus.CanClear(m.Status, m.Status4k))
        {
            _log.LogInformation("'{Label}': status {S}/{S4} no Seerr indica request em andamento ou bloqueio; mantido.", label, m.Status, m.Status4k);
            return false;
        }

        var ids = JellyfinIds(m);
        if (ids.Count == 0 || !ids.All(GoneFromLibrary))
        {
            _log.LogInformation("'{Label}': Seerr nao aponta para item ausente (ou ha versao viva); nada a fazer.", label);
            return false;
        }

        if (InLibrary(type, m.TmdbId?.ToString(), m.TvdbId?.ToString()))
        {
            _log.LogInformation("'{Label}': link antigo, mas o titulo existe na biblioteca sob outro id; o scan do Seerr religa. Mantido.", label);
            return false;
        }

        if (m.ActiveRequests is > 0)
        {
            _log.LogInformation("'{Label}': {N} request(s) pendente(s)/aprovado(s) em andamento; nao limpo para nao perde-los.", label, m.ActiveRequests);
            return false;
        }

        return true;
    }

    private async Task<SyncOutcome> HandleAsync(Msg m, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = Cfg;
            if (!cfg.Ready) return SyncOutcome.Ok;

            if (InLibrary(m.Type, m.Tmdb, null))
            {
                _log.LogInformation("'{Name}' ainda esta na biblioteca; nada a fazer.", m.Name);
                return SyncOutcome.Ok;
            }

            var media = await _seerr.GetMediaInfoAsync(cfg, m.Api, m.Tmdb, ct).ConfigureAwait(false);
            if (media is null)
            {
                _log.LogInformation("'{Name}': Seerr ja esta limpo.", m.Name);
                return SyncOutcome.Ok;
            }

            if (Eligible(media, m.Type, m.Name))
                await ClearAsync(cfg, media, m.Name, ct).ConfigureAwait(false);
            return SyncOutcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsTransient(ex))
        {
            _log.LogWarning("Seerr indisponivel ao tratar '{Name}': {Msg}", m.Name, ex.Message);
            return SyncOutcome.Retry;
        }
        catch (SeerrPermanentException ex)
        {
            _log.LogError("Seerr Sync nao consegue falar com o Seerr ao tratar '{Name}': {Msg}", m.Name, ex.Message);
            return SyncOutcome.Aborted; // repetir nao ajuda
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Erro tratando '{Name}'", m.Name);
            return SyncOutcome.Ok; // erro logico: repetir nao ajuda
        }
        finally { _gate.Release(); }
    }

    private async Task ClearAsync(PluginConfiguration cfg, SeerrMedia media, string label, CancellationToken ct)
    {
        var requests = media.ActiveRequests?.ToString() ?? "?";
        if (cfg.DryRun)
        {
            _log.LogInformation(
                "[DRY-RUN] limparia no Seerr: '{Label}' (media {Id}, status {S}/{S4}, jellyfinMediaId={J}, requests ativos={R})",
                label, media.Id, media.Status, media.Status4k, media.JellyfinMediaId, requests);
            return;
        }
        await _seerr.DeleteMediaAsync(cfg, media.Id, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _lastCleared);
        _log.LogInformation("Seerr limpo: '{Label}' (media {Id}). O botao Request deve voltar.", label, media.Id);
    }

    /// <summary>Varredura completa. Usada pela tarefa agendada e pela autocura do worker.</summary>
    public async Task<SyncOutcome> ReconcileAsync(IProgress<double>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _lastCleared, 0);
            var cfg = Cfg;
            if (!cfg.Ready) return SyncOutcome.Ok;

            // Um unico passe em memoria: IDs vivos no Jellyfin.
            var alive = _library.GetItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
                Recursive = true
            }).ToHashSet();

            if (alive.Count == 0)
            {
                _log.LogWarning("Varredura abortada: biblioteca sem series/filmes (carregando ou disco fora do ar).");
                return SyncOutcome.Aborted;
            }
            progress?.Report(10);

            var medias = await _seerr.ListAllMediaAsync(cfg, ct).ConfigureAwait(false);
            progress?.Report(50);

            // Pre-filtro barato, sem I/O: status limpavel e todos os links do Jellyfin ausentes do conjunto vivo.
            var candidates = new List<SeerrMedia>();
            foreach (var m in medias)
            {
                if (m.MediaType is not ("tv" or "movie") || !SeerrStatus.CanClear(m.Status, m.Status4k)) continue;
                var ids = JellyfinIds(m);
                if (ids.Count == 0 || !ids.All(x => Guid.TryParse(x, out var g) && !alive.Contains(g))) continue;
                candidates.Add(m);
            }

            _log.Log(candidates.Count > 0 ? LogLevel.Information : LogLevel.Debug,
                "Varredura: {N} midias no Seerr, {C} candidata(s) a limpeza.", medias.Count, candidates.Count);

            if (candidates.Count > cfg.MaxDeletesPerRun)
            {
                _log.LogError("Varredura abortada por seguranca: {C} candidatas > MaxDeletesPerRun={M}. Aumente o limite se for esperado.",
                    candidates.Count, cfg.MaxDeletesPerRun);
                return SyncOutcome.Aborted;
            }

            // Cada candidata e reavaliada com o detalhe fresco (traz os requests) e limpa na sequencia, sem intervalo.
            var retry = false;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var label = $"{c.MediaType}:{c.TmdbId}";
                try
                {
                    var type = c.MediaType == "tv" ? BaseItemKind.Series : BaseItemKind.Movie;
                    var fresh = c.TmdbId is { } tmdb
                        ? await _seerr.GetMediaInfoAsync(cfg, c.MediaType!, tmdb.ToString(), ct).ConfigureAwait(false)
                        : c;
                    if (fresh is not null && Eligible(fresh, type, label))
                        await ClearAsync(cfg, fresh, label, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    if (IsTransient(ex)) retry = true;
                    _log.LogWarning("Falha ao tratar '{Label}': {Msg}", label, ex.Message);
                }
                progress?.Report(50 + 50.0 * (i + 1) / candidates.Count);
            }

            progress?.Report(100);
            return retry ? SyncOutcome.Retry : SyncOutcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsTransient(ex))
        {
            _log.LogWarning("Seerr indisponivel na varredura: {Msg}", ex.Message);
            return SyncOutcome.Retry;
        }
        catch (SeerrPermanentException ex)
        {
            _log.LogError("Seerr Sync nao consegue falar com o Seerr na varredura: {Msg}", ex.Message);
            return SyncOutcome.Aborted;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Falha na varredura do Seerr");
            return SyncOutcome.Aborted;
        }
        finally { _gate.Release(); }
    }
}
