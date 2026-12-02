using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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

public enum SyncOutcome { Ok, Retry, Aborted, NeedScan }

/// <summary>
/// Um unico worker, tres gatilhos, nenhum polling:
///  1) Remocao no Jellyfin (evento)      -> apos GraceSeconds: limpa o titulo no Seerr (1 GET + 1 DELETE) e remove do
///                                          Radarr/Sonarr configurados (1 GET + 1 DELETE por instancia que o tiver).
///  2) Cliente recebeu 404 de item morto -> limpa so aquele titulo no Seerr, na hora, usando o indice Jellyfin->Seerr.
///  3) Boot / manual / diario / falha    -> varredura completa do Seerr (tambem reconstroi o indice).
/// Custo ocioso zero: o worker dorme ate o proximo prazo ou ate chegar algo na fila.
/// Nada que roda dentro de um evento do Jellyfin ou de uma requisicao faz I/O: so enfileira.
/// </summary>
public sealed class SyncEngine : IHostedService, IDisposable
{
    private static readonly TimeSpan[] Backoff =
    {
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)
    };

    private const long HealMinMs = 60_000, HealMaxMs = 600_000;
    private const long SeenTtlMs = 600_000, DeadTtlMs = 3_600_000;
    private const int MaxProbeIds = 32, MaxSeen = 4096;
    private static readonly TimeSpan IndexMinAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StormWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BlockFor = TimeSpan.FromMinutes(10);
    private static readonly PluginConfiguration Fallback = new();

    private enum MsgKind { Removed, Dead, Added, Reconcile, Probe }

    private sealed record Msg(MsgKind Kind, string Key = "", string Api = "", BaseItemKind Type = default,
                              int Tmdb = 0, int Tvdb = 0, string Name = "", Guid Id = default,
                              string? ItemPath = null, DateTime At = default);

    /// <summary>O que se sabe sobre um titulo removido. IsEvent = veio de uma remocao real (so ela mexe no Radarr/Sonarr).</summary>
    private readonly record struct Target(
        string Api, BaseItemKind Type, int Tmdb, int Tvdb, Guid Id, string Label, string? ItemPath, bool IsEvent);

    private sealed class Job
    {
        public Job(Msg m, DateTime at) { M = m; At = at; }

        public Msg M;
        public DateTime At;
        public int Attempt;
    }

    /// <summary>Indice Jellyfin id -> registro do Seerr. Permite limpar so o titulo afetado sem varrer tudo.</summary>
    private readonly record struct IdxEntry(string Api, BaseItemKind Type, int Tmdb, int SeerrId);

    private sealed record Block(string Url, string Key, long UntilMs);

    private readonly ILibraryManager _library;
    private readonly ILogger<SyncEngine> _log;
    private readonly SeerrClient _seerr;
    private readonly ArrHub _arrs;
    private readonly Channel<Msg> _queue = Channel.CreateUnbounded<Msg>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _gate = new(1, 1); // um acesso ao Seerr/indice por vez
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    // indice (so mexe dentro do _gate)
    private Dictionary<Guid, IdxEntry> _index = new();
    private DateTime _indexBuiltAt = DateTime.MinValue;
    private int _indexSize;

    // disjuntor
    private readonly object _stormLock = new();
    private readonly Queue<DateTime> _recent = new();
    private DateTime _trippedUntil = DateTime.MinValue;

    // sensor de 404: ids candidatos (limitado), cache de "ja olhei" e um unico aviso pendente na fila
    private readonly ConcurrentDictionary<Guid, byte> _probeIds = new();
    private readonly ConcurrentDictionary<Guid, long> _seen = new();
    private int _probePending;
    private long _healAllowedMs;               // so o worker mexe
    private long _healCooldownMs = HealMinMs;  // so o worker mexe
    private int _lastCleared;
    private long _retryAfterMs;

    // erro permanente (API key/URL): para de insistir ate a configuracao mudar ou passar 10 min
    private volatile Block? _block;

    // estatisticas (painel de status)
    private long _totalCleared, _wouldClear, _arrRemoved, _arrWouldRemove, _lastScanMs, _lastScanTicks;
    private int _lastScanCandidates, _pendingJobs;
    private volatile string? _lastError;

    public SyncEngine(ILibraryManager library, SeerrClient seerr, ArrHub arrs, ILogger<SyncEngine> log)
    {
        _library = library;
        _seerr = seerr;
        _arrs = arrs;
        _log = log;
        Current = this;
    }

    /// <summary>Instancia unica, usada pelo sensor de 404 (evita criar escopo de DI por requisicao).</summary>
    public static SyncEngine? Current { get; private set; }

    private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? Fallback;

    // ------------------------------------------------------------------ ciclo de vida

    public Task StartAsync(CancellationToken cancellationToken)
    {
        MigrateConfig();
        _library.ItemRemoved += OnRemoved;
        _library.ItemAdded += OnAdded;
        _worker = Task.Run(() => RunAsync(_stop.Token));

        var cfg = Cfg;
        if (!cfg.Ready) _log.LogWarning("Seerr Sync inativo: configure o Seerr e/ou Radarr/Sonarr em Painel > Plugins > Seerr Sync.");
        else
        {
            if (cfg.SeerrReady)
                _log.LogInformation(cfg.DryRun ? "Seerr Sync: Seerr em MODO TESTE (nada sera apagado, so registrado no log)." : "Seerr Sync: Seerr ativo.");
            if (cfg.ArrReady)
                _log.LogInformation(cfg.ArrDryRun
                    ? "Seerr Sync: Radarr/Sonarr em MODO TESTE (nada sera removido, so registrado no log)."
                    : "Seerr Sync: Radarr/Sonarr ativos ({N} instancia(s)).", _arrs.Count(cfg));
        }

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
        _queue.Writer.TryWrite(new Msg(MsgKind.Reconcile, At: DateTime.UtcNow + delay));

    /// <summary>Configuracoes salvas por versoes antigas: a espera padrao caiu de 15 s para 3 s.</summary>
    private void MigrateConfig()
    {
        try
        {
            var cfg = Cfg;
            if (cfg.SchemaVersion >= 2) return;
            if (cfg.GraceSeconds == 15) cfg.GraceSeconds = 3;
            cfg.SchemaVersion = 2;
            Plugin.Instance?.UpdateConfiguration(cfg);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Seerr Sync: nao consegui migrar a configuracao antiga.");
        }
    }

    public SeerrSyncStatus GetStatus()
    {
        var cfg = Cfg;
        var blk = _block;
        var scanTicks = Interlocked.Read(ref _lastScanTicks);
        return new SeerrSyncStatus
        {
            Version = typeof(SyncEngine).Assembly.GetName().Version?.ToString() ?? string.Empty,
            Ready = cfg.Ready,
            SeerrReady = cfg.SeerrReady,
            DryRun = cfg.DryRun,
            ArrInstances = _arrs.Count(cfg),
            ArrDryRun = cfg.ArrDryRun,
            ArrRemoved = Interlocked.Read(ref _arrRemoved),
            ArrWouldRemove = Interlocked.Read(ref _arrWouldRemove),
            Blocked = blk is not null && Environment.TickCount64 < blk.UntilMs,
            StormTripped = DateTime.UtcNow < _trippedUntil,
            LastError = _lastError,
            PendingJobs = Volatile.Read(ref _pendingJobs),
            IndexSize = Volatile.Read(ref _indexSize),
            TotalCleared = Interlocked.Read(ref _totalCleared),
            TotalWouldClear = Interlocked.Read(ref _wouldClear),
            LastScanUtc = scanTicks == 0 ? null : new DateTime(scanTicks, DateTimeKind.Utc),
            LastScanMs = Interlocked.Read(ref _lastScanMs),
            LastScanCandidates = Volatile.Read(ref _lastScanCandidates)
        };
    }

    // ------------------------------------------------------------------ gatilhos (baratos, sem I/O)

    private static (string Api, BaseItemKind Type)? Classify(BaseItem item) => item switch
    {
        Series => ("tv", BaseItemKind.Series),
        Movie => ("movie", BaseItemKind.Movie),
        _ => null // episodios e o resto sao ignorados de proposito
    };

    private static int ParseId(BaseItem item, MetadataProvider provider) =>
        int.TryParse(item.GetProviderId(provider), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;

    /// <summary>Chave do titulo para debounce e cancelamento (remocao e re-adicao calculam a mesma).</summary>
    private static string KeyOf(string api, int tmdb, int tvdb, Guid id) =>
        tmdb > 0 ? $"{api}:{tmdb}" : tvdb > 0 ? $"{api}:tvdb{tvdb}" : "id:" + id.ToString("N");

    private void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var cfg = Cfg;
            if (!cfg.Ready || Classify(e.Item) is not { } c || StormTripped()) return;

            var tmdb = ParseId(e.Item, MetadataProvider.Tmdb);
            var tvdb = ParseId(e.Item, MetadataProvider.Tvdb);
            _queue.Writer.TryWrite(new Msg(
                MsgKind.Removed, KeyOf(c.Api, tmdb, tvdb, e.Item.Id), c.Api, c.Type, tmdb, tvdb, e.Item.Name, e.Item.Id, e.Item.Path));
        }
        catch (Exception ex) { _log.LogError(ex, "Falha em ItemRemoved"); }
    }

    private void OnAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (Classify(e.Item) is not { } c) return;
            var tmdb = ParseId(e.Item, MetadataProvider.Tmdb);
            var tvdb = ParseId(e.Item, MetadataProvider.Tvdb);
            if (tmdb > 0 || tvdb > 0)
                _queue.Writer.TryWrite(new Msg(MsgKind.Added, KeyOf(c.Api, tmdb, tvdb, e.Item.Id), Name: e.Item.Name));
        }
        catch (Exception ex) { _log.LogError(ex, "Falha em ItemAdded"); }
    }

    /// <summary>
    /// Chamado pelo NotFoundSensor em todo 404 de /Items/{id}. Sem I/O: o mesmo id e ignorado por 10 min (item vivo
    /// sem imagem, por exemplo), guarda no maximo 32 candidatos e acorda o worker uma unica vez.
    /// </summary>
    public void OnNotFound(Guid id)
    {
        if (id == Guid.Empty) return; // GetItemById lanca excecao com Guid vazio
        var cfg = Cfg;
        if (!cfg.HealOn404 || !cfg.SeerrReady) return; // o sensor so serve ao Seerr

        var nowMs = Environment.TickCount64;
        if (_seen.TryGetValue(id, out var until) && nowMs < until) return;
        if (_probeIds.Count >= MaxProbeIds) return;

        if (_seen.Count > MaxSeen) _seen.Clear();
        _seen[id] = nowMs + SeenTtlMs;
        _probeIds.TryAdd(id, 0);
        if (Interlocked.Exchange(ref _probePending, 1) == 0)
            _queue.Writer.TryWrite(new Msg(MsgKind.Probe));
    }

    /// <summary>Ids candidatos que realmente nao existem na biblioteca (so faltar imagem NAO conta). null = nenhum.</summary>
    private List<Guid>? DrainProbes()
    {
        List<Guid>? dead = null;
        foreach (var id in _probeIds.Keys)
        {
            if (!_probeIds.TryRemove(id, out _)) continue;
            try
            {
                if (_library.GetItemById(id) is null)
                {
                    (dead ??= new List<Guid>()).Add(id);
                    _seen[id] = Environment.TickCount64 + DeadTtlMs; // nao reprocessa o mesmo id morto por 1h
                }
            }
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
            while (_recent.Count > 0 && now - _recent.Peek() > StormWindow) _recent.Dequeue();

            var limit = Math.Max(1, Cfg.StormThreshold);
            if (_recent.Count <= limit) return false;

            _trippedUntil = now.AddHours(1);
            _recent.Clear();
            _log.LogError(
                "DISJUNTOR: mais de {N} remocoes em 10 min (disco/NAS fora do ar?). Limpeza por evento pausada por 1h; " +
                "uma varredura segura (com teto) rodara ao fim da pausa.", limit);
            _queue.Writer.TryWrite(new Msg(MsgKind.Reconcile, At: _trippedUntil));
            return true;
        }
    }

    // ------------------------------------------------------------------ worker unico

    private async Task RunAsync(CancellationToken ct)
    {
        var jobs = new Dictionary<string, Job>();
        var dueJobs = new List<Job>();
        DateTime? reconcileAt = null;
        var reconcileAttempt = 0;
        var healPending = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 1) dorme ate o prazo mais proximo, ou ate chegar algo na fila
                DateTime? nextAt = null;
                foreach (var pending in jobs.Values)
                    if (nextAt is null || pending.At < nextAt) nextAt = pending.At;
                if (reconcileAt is { } scanAt && (nextAt is null || scanAt < nextAt)) nextAt = scanAt;

                var wait = Timeout.InfiniteTimeSpan;
                if (nextAt is { } target)
                {
                    var remaining = target - DateTime.UtcNow;
                    wait = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
                }

                if (wait != TimeSpan.Zero)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(wait);
                    try { await _queue.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* prazo chegou */ }
                }

                // 2) coalesce tudo que chegou
                var now = DateTime.UtcNow;
                var grace = TimeSpan.FromSeconds(Math.Clamp(Cfg.GraceSeconds, 0, 300));
                while (_queue.Reader.TryRead(out var msg))
                {
                    switch (msg.Kind)
                    {
                        case MsgKind.Removed:
                            // remocao repetida reinicia o prazo (debounce)
                            jobs[msg.Key] = new Job(msg, now + grace);
                            break;

                        case MsgKind.Added:
                            // voltou (upgrade/renomeacao): cancela
                            if (jobs.Remove(msg.Key)) _log.LogInformation("'{Name}' voltou a biblioteca; limpeza cancelada.", msg.Name);
                            break;

                        case MsgKind.Probe:
                            Volatile.Write(ref _probePending, 0);
                            if (DrainProbes() is { } deadIds)
                                foreach (var deadId in deadIds)
                                {
                                    var deadKey = "dead:" + deadId.ToString("N");
                                    jobs.TryAdd(deadKey, new Job(new Msg(MsgKind.Dead, deadKey, Id: deadId), now));
                                }
                            break;

                        case MsgKind.Reconcile:
                            var scheduled = msg.At == default ? now : msg.At;
                            if (reconcileAt is null || scheduled < reconcileAt) reconcileAt = scheduled;
                            break;
                    }
                }

                Volatile.Write(ref _pendingJobs, jobs.Count);

                // 3) executa o que venceu, em serie, do mais antigo para o mais novo
                now = DateTime.UtcNow;
                dueJobs.Clear();
                foreach (var candidate in jobs.Values)
                    if (candidate.At <= now) dueJobs.Add(candidate);
                if (dueJobs.Count > 1) dueJobs.Sort((x, y) => x.At.CompareTo(y.At));

                foreach (var job in dueJobs)
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await RunJobAsync(job.M, ct).ConfigureAwait(false);

                    if (outcome == SyncOutcome.Retry && job.Attempt < Backoff.Length)
                    {
                        var delay = Backoff[job.Attempt++];
                        var hinted = TimeSpan.FromMilliseconds(Interlocked.Exchange(ref _retryAfterMs, 0L));
                        job.At = DateTime.UtcNow + (hinted > delay ? hinted : delay);
                        continue;
                    }

                    jobs.Remove(job.M.Key);

                    if (outcome == SyncOutcome.Retry)
                    {
                        _log.LogWarning("Desisti de '{Name}' apos varias tentativas; agendando varredura.", job.M.Name);
                        reconcileAt ??= DateTime.UtcNow + TimeSpan.FromMinutes(5);
                    }
                    else if (outcome == SyncOutcome.NeedScan)
                    {
                        // Remocao real sem como resolver pelo indice: varre ja. Alarme vindo de 404: respeita o cooldown.
                        var scanNow = DateTime.UtcNow;
                        var allowed = job.M.Kind != MsgKind.Dead || Environment.TickCount64 >= _healAllowedMs;
                        if (allowed)
                        {
                            if (job.M.Kind == MsgKind.Dead)
                            {
                                _healAllowedMs = Environment.TickCount64 + _healCooldownMs;
                                healPending = true;
                            }

                            if (reconcileAt is null || scanNow < reconcileAt) reconcileAt = scanNow;
                        }
                    }
                }

                Volatile.Write(ref _pendingJobs, jobs.Count);

                // 4) varredura (indice vencido, remocao sem TMDB, disjuntor, boot, falhas)
                if (reconcileAt is { } scanDue && scanDue <= DateTime.UtcNow)
                {
                    reconcileAt = null;
                    var wasHeal = healPending;
                    healPending = false;

                    var result = await ReconcileAsync(null, ct).ConfigureAwait(false);
                    if (result == SyncOutcome.Retry)
                    {
                        reconcileAttempt++;
                        var back = TimeSpan.FromMinutes(Math.Min(30, Math.Pow(2, reconcileAttempt - 1))); // 1, 2, 4, 8, 16, 30 min
                        var hintedBack = TimeSpan.FromMilliseconds(Interlocked.Exchange(ref _retryAfterMs, 0L));
                        reconcileAt = DateTime.UtcNow + (hintedBack > back ? hintedBack : back);
                    }
                    else
                    {
                        reconcileAttempt = 0;
                        // cooldown adaptativo: acerto volta ao minimo; alarme falso (nada limpo) fica mais quieto
                        if (wasHeal)
                            _healCooldownMs = result == SyncOutcome.Ok && Volatile.Read(ref _lastCleared) > 0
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

    private Task<SyncOutcome> RunJobAsync(Msg m, CancellationToken ct)
    {
        var label = string.IsNullOrEmpty(m.Name) ? m.Key : m.Name;
        switch (m.Kind)
        {
            case MsgKind.Removed:
                return RunGuardedAsync(label, cfg => ProcessTitleAsync(cfg, TargetOf(m), ct), ct);
            case MsgKind.Dead:
                return RunGuardedAsync(label, cfg => ProcessDeadAsync(cfg, m, ct), ct);
            default:
                return Task.FromResult(SyncOutcome.Ok);
        }
    }

    // ------------------------------------------------------------------ logica

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or TimeoutException or ServiceTransientException;

    private void NoteTransient(Exception ex)
    {
        if (ex is ServiceTransientException { RetryAfter: { } ra })
            Volatile.Write(ref _retryAfterMs, (long)ra.TotalMilliseconds);
    }

    private void NotePermanent(PluginConfiguration? cfg, ServicePermanentException ex)
    {
        _lastError = ex.Message;
        if (cfg is not null)
            _block = new Block(cfg.SeerrUrl, cfg.SeerrApiKey, Environment.TickCount64 + (long)BlockFor.TotalMilliseconds);
    }

    private bool IsBlocked(PluginConfiguration cfg)
    {
        var blk = _block;
        if (blk is null) return false;
        if (Environment.TickCount64 >= blk.UntilMs || blk.Url != cfg.SeerrUrl || blk.Key != cfg.SeerrApiKey)
        {
            _block = null; // passou o tempo ou a configuracao mudou
            return false;
        }

        return true;
    }

    private bool InLibrary(BaseItemKind type, int tmdb, int tvdb)
    {
        var ids = new Dictionary<string, string>(2);
        if (tmdb > 0) ids[MetadataProvider.Tmdb.ToString()] = tmdb.ToString(CultureInfo.InvariantCulture);
        if (tvdb > 0) ids[MetadataProvider.Tvdb.ToString()] = tvdb.ToString(CultureInfo.InvariantCulture);
        if (ids.Count == 0) return true; // sem como conferir: trata como "existe" (nunca age na duvida)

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
    /// o titulo nao existe na biblioteca sob outro id e SABEMOS que nao ha request pendente/aprovado
    /// (o DELETE apaga requests em cascata; na duvida, nao limpa).
    /// </summary>
    private bool Eligible(SeerrMedia m, BaseItemKind type, string label)
    {
        label = m.Title ?? label;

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

        if (InLibrary(type, m.TmdbId ?? 0, m.TvdbId ?? 0))
        {
            _log.LogInformation("'{Label}': link antigo, mas o titulo existe na biblioteca sob outro id; o scan do Seerr religa. Mantido.", label);
            return false;
        }

        if (m.ActiveRequests is null)
        {
            _log.LogWarning("'{Label}': o Seerr nao informou os requests deste titulo; mantido por seguranca (apagar levaria os requests junto).", label);
            return false;
        }

        if (m.ActiveRequests > 0)
        {
            _log.LogInformation("'{Label}': {N} request(s) pendente(s)/aprovado(s) em andamento; nao limpo para nao perde-los.", label, m.ActiveRequests);
            return false;
        }

        return true;
    }

    /// <summary>Roda um trabalho sob o _gate, com a politica unica de erros (transitorio / permanente / logico).</summary>
    private async Task<SyncOutcome> RunGuardedAsync(string label, Func<PluginConfiguration, Task<SyncOutcome>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        PluginConfiguration? used = null;
        try
        {
            var cfg = Cfg;
            used = cfg;
            if (!cfg.Ready) return SyncOutcome.Ok;
            if (cfg.SeerrReady && IsBlocked(cfg)) return SyncOutcome.Aborted;

            var outcome = await work(cfg).ConfigureAwait(false);
            if (outcome == SyncOutcome.Ok) _lastError = null;
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsTransient(ex))
        {
            NoteTransient(ex);
            _lastError = ex.Message;
            _log.LogWarning("Seerr indisponivel ao tratar '{Name}': {Msg}", label, ex.Message);
            return SyncOutcome.Retry;
        }
        catch (ServicePermanentException ex)
        {
            NotePermanent(used, ex);
            _log.LogError("Seerr Sync nao consegue falar com o Seerr ao tratar '{Name}': {Msg}", label, ex.Message);
            return SyncOutcome.Aborted; // repetir nao ajuda
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Erro tratando '{Name}'", label);
            return SyncOutcome.Ok; // erro logico: repetir nao ajuda
        }
        finally { _gate.Release(); }
    }

    private static Target TargetOf(Msg m) =>
        new(m.Api, m.Type, m.Tmdb, m.Tvdb, m.Id, string.IsNullOrEmpty(m.Name) ? m.Key : m.Name, m.ItemPath, true);

    /// <summary>Ha pedido vivo para este titulo? Na duvida (Seerr nao informou), diz que ha: nunca age as cegas.</summary>
    private bool NoActiveWork(SeerrMedia? m, string label)
    {
        if (m is null) return true; // sem registro no Seerr = sem requests
        label = m.Title ?? label;

        if (m.ActiveRequests is null)
        {
            _log.LogWarning("'{Label}': o Seerr nao informou os requests deste titulo; nada sera apagado por seguranca.", label);
            return false;
        }

        if (m.ActiveRequests > 0 || SeerrStatus.InProgress(m.Status, m.Status4k))
        {
            _log.LogInformation("'{Label}': ha request pendente/aprovado ou download em andamento; mantido em todos os servicos.", label);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Caminho rapido, dentro do _gate: confere a biblioteca, limpa o Seerr e (so em remocao real) remove do Radarr/Sonarr.
    /// Tudo idempotente: se algo falhar de forma passageira, o trabalho inteiro e repetido sem efeito colateral.
    /// </summary>
    private async Task<SyncOutcome> ProcessTitleAsync(PluginConfiguration cfg, Target t, CancellationToken ct)
    {
        // Sem TMDB no evento (ex.: so TVDB), o indice Jellyfin id -> Seerr ainda pode resolver.
        var tmdb = t.Tmdb;
        if (tmdb <= 0 && _index.TryGetValue(t.Id, out var hit)) tmdb = hit.Tmdb;

        if (tmdb <= 0 && t.Tvdb <= 0)
            return cfg.SeerrReady ? SyncOutcome.NeedScan : SyncOutcome.Ok; // sem id nenhum: so a varredura resolve

        if (InLibrary(t.Type, tmdb, t.Tvdb))
        {
            _log.LogInformation("'{Name}' ainda esta na biblioteca; nada a fazer.", t.Label);
            return SyncOutcome.Ok;
        }

        SeerrMedia? media = null;
        var noActiveWork = true;
        if (cfg.SeerrReady)
        {
            if (tmdb <= 0) return SyncOutcome.NeedScan; // o Seerr so e consultado por TMDB

            media = await _seerr.GetMediaInfoAsync(cfg, t.Api, tmdb, ct).ConfigureAwait(false);
            if (media is null)
            {
                _log.LogInformation("'{Name}': Seerr ja esta limpo.", t.Label);
            }
            else
            {
                noActiveWork = NoActiveWork(media, t.Label);
                if (noActiveWork && Eligible(media, t.Type, t.Label))
                    await ClearAsync(cfg, media, t.Label, ct).ConfigureAwait(false);
            }
        }

        if (t.IsEvent && noActiveWork && cfg.ArrReady)
            return await RemoveFromArrsAsync(cfg, t, tmdb, media?.TvdbId ?? 0, ct).ConfigureAwait(false);

        return SyncOutcome.Ok;
    }

    /// <summary>Resolve um id morto (404) pelo indice. So mexe no Seerr: nao ha evento de remocao nem caminho do arquivo.</summary>
    private async Task<SyncOutcome> ProcessDeadAsync(PluginConfiguration cfg, Msg m, CancellationToken ct)
    {
        if (!_index.TryGetValue(m.Id, out var entry))
        {
            // Id desconhecido do Seerr. Indice recente: e um item que o Seerr nunca ligou (episodio, imagem...), nada a fazer.
            if (DateTime.UtcNow - _indexBuiltAt < IndexMinAge) return SyncOutcome.Ok;
            return SyncOutcome.NeedScan; // indice velho ou vazio: uma varredura reconstroi e ja limpa o que for o caso
        }

        var target = new Target(entry.Api, entry.Type, entry.Tmdb, 0, m.Id, $"{entry.Api}:{entry.Tmdb}", null, false);
        return await ProcessTitleAsync(cfg, target, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Radarr / Sonarr

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg", ".webm", ".flv", ".iso", ".vob"
    };

    /// <summary>Ainda ha video no caminho? Na duvida (erro de E/S) diz que sim: o conservador e nao remover.</summary>
    private static bool FilesPresent(string path)
    {
        try
        {
            if (File.Exists(path)) return true;
            if (!Directory.Exists(path)) return false;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
                if (VideoExtensions.Contains(Path.GetExtension(file))) return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>E/S fora do worker e com prazo: um NAS travado nao pode congelar o plugin.</summary>
    private async Task<bool> FilesStillPresentAsync(string path, string label, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => FilesPresent(path), ct).WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.LogWarning("'{Label}': o disco demorou a responder; Radarr/Sonarr mantidos por seguranca.", label);
            return true;
        }
    }

    /// <summary>
    /// Remove o titulo de TODAS as instancias de Radarr (filmes) ou Sonarr (series) que o tiverem.
    /// Erro numa instancia nao impede as outras; erro passageiro faz o trabalho ser repetido depois.
    /// </summary>
    private async Task<SyncOutcome> RemoveFromArrsAsync(PluginConfiguration cfg, Target t, int tmdb, int seerrTvdb, CancellationToken ct)
    {
        var clients = _arrs.For(cfg, t.Api == "tv" ? "sonarr" : "radarr");
        if (clients.Count == 0) return SyncOutcome.Ok;

        var tvdb = t.Tvdb > 0 ? t.Tvdb : seerrTvdb;
        if (t.Api == "movie" ? tmdb <= 0 : tmdb <= 0 && tvdb <= 0)
        {
            _log.LogInformation("'{Label}': sem TMDB/TVDB para procurar no Radarr/Sonarr; pulado.", t.Label);
            return SyncOutcome.Ok;
        }

        if (cfg.ArrKeepIfFilesRemain && !string.IsNullOrEmpty(t.ItemPath)
            && await FilesStillPresentAsync(t.ItemPath, t.Label, ct).ConfigureAwait(false))
        {
            _log.LogInformation("'{Label}': os arquivos ainda existem no disco (o Jellyfin so perdeu o item); Radarr/Sonarr nao alterados.", t.Label);
            return SyncOutcome.Ok;
        }

        var retry = false;
        foreach (var client in clients)
        {
            if (client.IsBlocked) continue;
            try
            {
                var found = await client.FindAsync(tmdb, tvdb, ct).ConfigureAwait(false);
                if (found is null) continue;

                var name = found.Title ?? t.Label;
                if (cfg.ArrDryRun)
                {
                    Interlocked.Increment(ref _arrWouldRemove);
                    _log.LogInformation("[DRY-RUN] removeria de {Svc}: '{Name}' (id {Id}, apagar arquivos={Files}, exclusao={Excl})",
                        client.Label, name, found.Id, cfg.ArrDeleteFiles, cfg.ArrAddExclusion);
                    continue;
                }

                await client.DeleteAsync(found.Id, cfg.ArrDeleteFiles, cfg.ArrAddExclusion, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _arrRemoved);
                _log.LogInformation("Removido de {Svc}: '{Name}' (id {Id}).", client.Label, name, found.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsTransient(ex))
            {
                retry = true;
                NoteTransient(ex);
                _lastError = ex.Message;
                _log.LogWarning("{Svc} indisponivel ao tratar '{Label}': {Msg}", client.Label, t.Label, ex.Message);
            }
            catch (ServicePermanentException ex)
            {
                client.Block(BlockFor);
                _lastError = ex.Message;
                _log.LogError("{Svc} recusou o pedido ao tratar '{Label}': {Msg}. Instancia pausada por 10 min.", client.Label, t.Label, ex.Message);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Erro inesperado em {Svc} ao tratar '{Label}'", client.Label, t.Label);
            }
        }

        return retry ? SyncOutcome.Retry : SyncOutcome.Ok;
    }

    private async Task ClearAsync(PluginConfiguration cfg, SeerrMedia media, string label, CancellationToken ct)
    {
        label = media.Title ?? label;
        if (cfg.DryRun)
        {
            Interlocked.Increment(ref _wouldClear);
            _log.LogInformation(
                "[DRY-RUN] limparia no Seerr: '{Label}' (media {Id}, status {S}/{S4}, jellyfinMediaId={J}, requests ativos={R})",
                label, media.Id, media.Status, media.Status4k, media.JellyfinMediaId, media.ActiveRequests);
            return;
        }

        await _seerr.DeleteMediaAsync(cfg, media.Id, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _lastCleared);
        Interlocked.Increment(ref _totalCleared);
        RemoveFromIndex(media);
        _log.LogInformation("Seerr limpo: '{Label}' (media {Id}). O botao Request deve voltar.", label, media.Id);
    }

    // ------------------------------------------------------------------ indice Jellyfin -> Seerr

    private static void AddToIndex(Dictionary<Guid, IdxEntry> map, string? id, IdxEntry entry)
    {
        if (!string.IsNullOrEmpty(id) && Guid.TryParse(id, out var g) && g != Guid.Empty) map[g] = entry;
    }

    private void RebuildIndex(List<SeerrMedia> medias)
    {
        var map = new Dictionary<Guid, IdxEntry>(medias.Count * 2);
        foreach (var media in medias)
        {
            if (media.TmdbId is not { } tmdb || media.MediaType is not ("tv" or "movie")) continue;
            var api = media.MediaType!;
            var entry = new IdxEntry(api, api == "tv" ? BaseItemKind.Series : BaseItemKind.Movie, tmdb, media.Id);
            AddToIndex(map, media.JellyfinMediaId, entry);
            AddToIndex(map, media.JellyfinMediaId4k, entry);
        }

        _index = map;
        _indexBuiltAt = DateTime.UtcNow;
        Volatile.Write(ref _indexSize, map.Count);
    }

    private void RemoveFromIndex(SeerrMedia media)
    {
        foreach (var id in JellyfinIds(media))
            if (Guid.TryParse(id, out var g)) _index.Remove(g);
        Volatile.Write(ref _indexSize, _index.Count);
    }

    // ------------------------------------------------------------------ varredura completa

    private HashSet<Guid> LoadAlive() => _library.GetItemIds(new InternalItemsQuery
    {
        IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
        Recursive = true
    }).ToHashSet();

    /// <summary>Varredura completa. Usada pela tarefa agendada e pelo worker (boot, indice velho, disjuntor, falhas).</summary>
    public async Task<SyncOutcome> ReconcileAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var manual = progress is not null; // execucao pela tarefa agendada ignora a trava de erro permanente
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        PluginConfiguration? used = null;
        try
        {
            Volatile.Write(ref _lastCleared, 0);
            var cfg = Cfg;
            used = cfg;
            if (!cfg.SeerrReady) return SyncOutcome.Ok; // a varredura so trata o Seerr
            if (!manual && IsBlocked(cfg)) return SyncOutcome.Aborted;

            var clock = Stopwatch.StartNew();

            // IDs vivos no Jellyfin e lista do Seerr ao mesmo tempo: o tempo total e o do mais lento dos dois.
            var aliveTask = Task.Run(() => LoadAlive(), ct);
            var listTask = _seerr.ListAllMediaAsync(cfg, ct);
            await Task.WhenAll(listTask, aliveTask).ConfigureAwait(false);
            var alive = await aliveTask.ConfigureAwait(false);
            var medias = await listTask.ConfigureAwait(false);
            progress?.Report(50);

            if (alive.Count == 0)
            {
                _log.LogWarning("Varredura abortada: biblioteca sem series/filmes (carregando ou disco fora do ar).");
                return SyncOutcome.Aborted;
            }

            RebuildIndex(medias);

            // Pre-filtro barato, sem I/O: status limpavel e todos os links do Jellyfin ausentes do conjunto vivo.
            var candidates = new List<SeerrMedia>();
            foreach (var media in medias)
            {
                if (media.MediaType is not ("tv" or "movie") || media.TmdbId is null) continue;
                if (!SeerrStatus.CanClear(media.Status, media.Status4k)) continue;
                var links = JellyfinIds(media);
                if (links.Count == 0 || !links.All(x => Guid.TryParse(x, out var g) && !alive.Contains(g))) continue;
                candidates.Add(media);
            }

            _log.Log(candidates.Count > 0 ? LogLevel.Information : LogLevel.Debug,
                "Varredura: {N} midias no Seerr, {C} candidata(s) a limpeza.", medias.Count, candidates.Count);

            if (candidates.Count > Math.Max(1, cfg.MaxDeletesPerRun))
            {
                var sample = string.Join(", ", candidates.Take(20).Select(x => $"{x.MediaType}:{x.TmdbId}"));
                _log.LogError(
                    "Varredura abortada por seguranca: {C} candidatas > MaxDeletesPerRun={M}. Candidatas (ate 20): {Sample}. Aumente o limite se for esperado.",
                    candidates.Count, cfg.MaxDeletesPerRun, sample);
                return SyncOutcome.Aborted;
            }

            // Cada candidata e reavaliada com o detalhe fresco (traz os requests) e limpa na sequencia, sem intervalo.
            var retry = false;
            for (var i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i];
                var label = $"{item.MediaType}:{item.TmdbId}";
                try
                {
                    var type = item.MediaType == "tv" ? BaseItemKind.Series : BaseItemKind.Movie;
                    var fresh = await _seerr.GetMediaInfoAsync(cfg, item.MediaType!, item.TmdbId ?? 0, ct).ConfigureAwait(false);
                    if (fresh is not null && Eligible(fresh, type, label))
                        await ClearAsync(cfg, fresh, label, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (ServicePermanentException) { throw; }
                catch (Exception ex)
                {
                    if (IsTransient(ex))
                    {
                        retry = true;
                        NoteTransient(ex);
                    }

                    _log.LogWarning("Falha ao tratar '{Label}': {Msg}", label, ex.Message);
                }

                progress?.Report(50 + 50.0 * (i + 1) / candidates.Count);
            }

            clock.Stop();
            Interlocked.Exchange(ref _lastScanMs, clock.ElapsedMilliseconds);
            Interlocked.Exchange(ref _lastScanTicks, DateTime.UtcNow.Ticks);
            Volatile.Write(ref _lastScanCandidates, candidates.Count);
            if (!retry) _lastError = null;

            progress?.Report(100);
            return retry ? SyncOutcome.Retry : SyncOutcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsTransient(ex))
        {
            NoteTransient(ex);
            _lastError = ex.Message;
            _log.LogWarning("Seerr indisponivel na varredura: {Msg}", ex.Message);
            return SyncOutcome.Retry;
        }
        catch (ServicePermanentException ex)
        {
            NotePermanent(used, ex);
            _log.LogError("Seerr Sync nao consegue falar com o Seerr na varredura: {Msg}", ex.Message);
            return SyncOutcome.Aborted;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _log.LogError(ex, "Falha na varredura do Seerr");
            return SyncOutcome.Aborted;
        }
        finally { _gate.Release(); }
    }
}
