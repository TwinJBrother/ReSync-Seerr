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
/// TV show/movie removal in Jellyfin -> (after GraceSeconds) clears the Seerr record and removes the title from Radarr/Sonarr.
/// Idle = zero: no timers, no polling, no handler for added items; the event only schedules a task.
/// Everything is idempotent, so retrying a job that failed partway through does not cause damage.
/// </summary>
public sealed class SyncEngine(ILibraryManager lib, ILogger<SyncEngine> log) : IHostedService
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];

    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg", ".webm", ".flv", ".iso", ".vob" };

    private const int GraceSeconds = 3;   // wait after removal; the title is checked in the library again before taking action
    private const int MaxSweepDeletes = 10; // above this count, the Seerr sweep is aborted
    private const int StormLimit = 25;      // circuit breaker: more removals than this in 10 min = disk/NAS may be unavailable

    private static readonly PluginConfiguration Fallback = new();
    private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? Fallback;

    private sealed record Title(bool Movie, int Tmdb, int Tvdb, string Name, string? Path);

    private readonly ConcurrentDictionary<string, long> _pending = new(); // title -> token for the most recent removal
    private readonly SemaphoreSlim _gate = new(1, 1);                      // one job at a time (Seerr/Radarr/Sonarr)
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<DateTime> _recent = new();
    private DateTime _trippedUntil;
    private long _seq;

    // ------------------------------------------------------------------ lifecycle

    public Task StartAsync(CancellationToken ct)
    {
        lib.ItemRemoved += OnRemoved;
        if (!Cfg.Ready()) log.LogWarning("Seerr Sync is inactive: configure Seerr and/or Radarr/Sonarr under Dashboard > Plugins > Seerr Sync.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        lib.ItemRemoved -= OnRemoved;
        _stop.Cancel();
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ trigger

    private static int Id(BaseItem item, MetadataProvider p) =>
        int.TryParse(item.GetProviderId(p), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var c = Cfg;
            if (e.Item is not (Series or Movie) || !c.Ready() || Storm()) return; // episodes, etc. are ignored

            var movie = e.Item is Movie;
            var t = new Title(movie, Id(e.Item, MetadataProvider.Tmdb), Id(e.Item, MetadataProvider.Tvdb), e.Item.Name, e.Item.Path);
            var key = $"{(movie ? 'm' : 't')}:{(t.Tmdb > 0 ? "tmdb" + t.Tmdb : t.Tvdb > 0 ? "tvdb" + t.Tvdb : e.Item.Id.ToString("N"))}";
            Enqueue(key, TimeSpan.FromSeconds(GraceSeconds),
                async ct =>
                {
                    var r = await Guarded(t.Name, cfg => Process(cfg, t, ct), ct);
                    if (r == Outcome.Scan) ScanLater(TimeSpan.Zero);
                    return r;
                },
                () =>
                {
                    log.LogWarning("Giving up on {Name} after multiple attempts; scheduling a sweep.", t.Name);
                    ScanLater(TimeSpan.FromMinutes(5));
                });
        }
        catch (Exception ex) { log.LogError(ex, "Error in ItemRemoved"); }
    }

    /// <summary>Circuit breaker: many removals in 10 min may mean the disk/NAS is unavailable. Cancels pending work and pauses for 1 hour.</summary>
    private bool Storm()
    {
        lock (_recent)
        {
            var now = DateTime.UtcNow;
            if (now < _trippedUntil) return true;

            _recent.Enqueue(now);
            while (now - _recent.Peek() > TimeSpan.FromMinutes(10)) _recent.Dequeue();
            if (_recent.Count <= StormLimit) return false;

            _trippedUntil = now.AddHours(1);
            _recent.Clear();
            _pending.Clear();
            log.LogError("CIRCUIT BREAKER: more than {N} removals in 10 min (disk/NAS unavailable?). Paused for 1 hour; a safety sweep will run when the pause ends.", StormLimit);
            ScanLater(TimeSpan.Zero); // schedules it after the pause
            return true;
        }
    }

    // ------------------------------------------------------------------ single removal workflow

    /// <summary>
    /// Runs `work` in the background after `delay`; if it returns Retry, retries with increasing intervals and calls `giveUp` when exhausted.
    /// Same key = the most recent call wins (debouncing repeated removals, coalescing sweeps).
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
                    if (!_pending.TryGetValue(key, out var cur) || cur != ticket) return; // superseded or cancelled by the circuit breaker
                    if (await work(ct) != Outcome.Retry) return;
                }

                giveUp?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.LogError(ex, "Error in task {Key}", key); }
            finally { _pending.TryRemove(new KeyValuePair<string, long>(key, ticket)); }
        });
    }

    private async Task<Outcome> Process(PluginConfiguration c, Title t, CancellationToken ct)
    {
        // Without TMDB, Seerr cannot be queried (TMDB only): the sweep handles it. Without Seerr, Sonarr can still find it by TVDB.
        var seerr = c.SeerrOk();
        if (t.Tmdb <= 0 && (t.Tvdb <= 0 || seerr)) return seerr ? Outcome.Scan : Outcome.Ok;

        if (InLibrary(t.Movie, t.Tmdb, t.Tvdb))
        {
            log.LogInformation("{Name} is still in the library; nothing to do.", t.Name);
            return Outcome.Ok;
        }

        var seerrTvdb = 0;
        if (seerr)
        {
            var (verdict, tvdb) = await Review(c, t.Movie, t.Tmdb, t.Name, ct);
            if (verdict == 0) return Outcome.Ok; // nothing to do in any service
            seerrTvdb = tvdb;
        }

        return c.ArrOk() ? await RemoveFromArrs(c, t, seerrTvdb, ct) : Outcome.Ok;
    }

    // ------------------------------------------------------------------ safety rules

    private static bool Harmless(int s) => s is 1 or 4 or 5 or 7; // unknown, partial, available, deleted
    private static bool WasInLibrary(int s) => s is 4 or 5 or 7;
    private static bool CanClear(Media m) => Harmless(m.S) && Harmless(m.S4) && (WasInLibrary(m.S) || WasInLibrary(m.S4));

    /// <summary>
    /// Decides what to do with a title missing from Jellyfin by checking its Seerr record. 0 = keep everything (active request, uncertainty,
    /// or title still exists), 1 = nothing to clear in Seerr (continue with Radarr/Sonarr only), 2 = clear Seerr and continue.
    /// </summary>
    private int Judge(Media m, bool movie, string name)
    {
        var keep = m.Active is null ? "Seerr did not provide request information"
            : m.Active > 0 || (m.S is 2 or 3) || (m.S4 is 2 or 3) ? "there is a pending/approved request or a download in progress"
            : m.Links.Any(g => lib.GetItemById(g) is not null) || InLibrary(movie, m.Tmdb, m.Tvdb) ? "the title still exists in the library (another ID or copy)"
            : null;
        if (keep is not null) { log.LogInformation("{Name}: {Why}; kept in all services.", name, keep); return 0; }
        if (CanClear(m) && m.Links.Length > 0) return 2;
        log.LogInformation("{Name}: status {S}/{S4} or no Jellyfin link in Seerr; nothing to clear in Seerr.", name, m.S, m.S4);
        return 1;
    }

    /// <summary>Does the title exist in the library (by TMDB or TVDB)? With no IDs, assumes it does: never acts when uncertain.</summary>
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

    /// <summary>Queries Seerr, decides (Judge), and clears if appropriate. Returns the verdict (0 = keep everything) and the TVDB ID known to Seerr.</summary>
    private async Task<(int Verdict, int Tvdb)> Review(PluginConfiguration c, bool movie, int tmdb, string label, CancellationToken ct)
    {
        var m = await Seerr.Info(c, movie ? "movie" : "tv", tmdb, ct);
        if (m is null) return (1, 0); // Seerr does not know this title: nothing to clear there

        var verdict = Judge(m, movie, label);
        if (verdict == 2)
        {
            await Seerr.Clear(c, m.Id, ct);
            log.LogInformation("Seerr cleared: {Label} (media {Id}). The Request button should become available again.", label, m.Id);
        }

        return (verdict, m.Tvdb);
    }

    // ------------------------------------------------------------------ Radarr / Sonarr

    /// <summary>Is there still a video at this path? When uncertain (I/O error, slow NAS), assumes yes: the conservative choice is not to remove it.</summary>
    private static bool FilesRemain(string path)
    {
        try
        {
            if (File.Exists(path)) return true;
            // Video file is gone (movie): check its folder, because a Radarr upgrade replaces the file. Folder is gone (TV show): it is gone.
            var dir = Directory.Exists(path) ? path : Exts.Contains(Path.GetExtension(path)) ? Path.GetDirectoryName(path) : null;
            return dir is not null && Directory.Exists(dir) && Directory
                .EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Any(f => Exts.Contains(Path.GetExtension(f)));
        }
        catch { return true; }
    }

    /// <summary>Removes the title from ALL instances of the correct type that contain it. An error in one does not prevent the others.</summary>
    private async Task<Outcome> RemoveFromArrs(PluginConfiguration c, Title t, int seerrTvdb, CancellationToken ct)
    {
        var tvdb = t.Tvdb > 0 ? t.Tvdb : seerrTvdb;
        if (t.Movie ? t.Tmdb <= 0 : t.Tmdb <= 0 && tvdb <= 0) return Outcome.Ok;

        // Fixed protection: videos still on disk (or impossible to check) mean Jellyfin merely "lost" the item; Radarr/Sonarr remain unchanged.
        var remain = string.IsNullOrEmpty(t.Path);
        if (!remain)
            try { remain = await Task.Factory.StartNew(() => FilesRemain(t.Path!), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(8), ct); }
            catch (TimeoutException) { remain = true; }

        if (remain)
        {
            log.LogInformation("{Name}: files still exist on disk (or could not be checked); Radarr/Sonarr left unchanged.", t.Name);
            return Outcome.Ok;
        }

        var retry = false;
        foreach (var a in c.Arrs.Where(a => a.For(t.Movie)))
        {
            try
            {
                var id = await Arr.Find(a, t.Movie, t.Tmdb, tvdb, ct);
                if (id <= 0) continue;
                await Arr.Remove(a, t.Movie, id, c, ct);
                log.LogInformation("Removed from {Svc}: {Name} (id {Id}).", Arr.Ep(a).Name, t.Name, id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { retry |= Fail($"{Arr.Ep(a).Name} / {t.Name}", ex) == Outcome.Retry; }
        }

        return retry ? Outcome.Retry : Outcome.Ok;
    }

    // ------------------------------------------------------------------ guarded execution and errors

    /// <summary>Logs the error and decides what to do: Retry (transient: network, 5xx, 429...) or Aborted (API key/URL/bug: retrying will not help).</summary>
    private Outcome Fail(string label, Exception ex)
    {
        var transient = ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException or SvcException { Transient: true };
        log.Log(transient ? LogLevel.Warning : LogLevel.Error, transient || ex is SvcException ? null : ex,
            "{Label}: {Msg}{Again}", label, ex.Message, transient ? " (will retry)" : "");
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

    // ------------------------------------------------------------------ full Seerr sweep

    /// <summary>Schedules a sweep (multiple calls are coalesced into one). If Seerr is unavailable, retries with increasing intervals.</summary>
    public void ScanLater(TimeSpan delay)
    {
        var pause = _trippedUntil - DateTime.UtcNow + TimeSpan.FromSeconds(5); // never before the circuit-breaker pause ends
        Enqueue("scan", pause > delay ? pause : delay, ct => Scan(null, ct));
    }

    /// <summary>Clears Seerr records pointing to items that no longer exist in Jellyfin (startup, daily task, failures, circuit breaker).</summary>
    public async Task<Outcome> Scan(IProgress<double>? progress, CancellationToken ct)
    {
        if (DateTime.UtcNow < _trippedUntil) // circuit breaker active: even the sweep does nothing until the disk is back
        {
            log.LogInformation("Sweep postponed: circuit breaker is active.");
            return Outcome.Ok;
        }

        await _gate.WaitAsync(ct);
        try
        {
            var c = Cfg;
            if (!c.SeerrOk()) return Outcome.Ok;

            // library and Seerr list in parallel: total time is whichever takes longer
            var aliveTask = Task.Run(() => lib.GetItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
                Recursive = true
            }).ToHashSet(), ct);
            var medias = await Seerr.All(c, ct);
            var alive = await aliveTask;

            if (alive.Count == 0)
            {
                log.LogWarning("Sweep aborted: library contains no TV shows/movies (still loading or disk unavailable).");
                return Outcome.Aborted;
            }

            // pre-filter without I/O: clearable status and all Jellyfin links absent from the live-item set
            var cands = medias.Where(m => (m.Type is "tv" or "movie") && m.Tmdb > 0
                && CanClear(m) && m.Links.Length > 0 && m.Links.All(g => !alive.Contains(g))).ToList();

            log.Log(cands.Count > 0 ? LogLevel.Information : LogLevel.Debug, "Sweep: {N} media items in Seerr, {C} candidate(s).", medias.Count, cands.Count);

            if (cands.Count > MaxSweepDeletes)
            {
                log.LogError("Sweep aborted for safety: {C} candidates > {M}. Candidates (up to 20): {Sample}. Run it again after checking.",
                    cands.Count, MaxSweepDeletes, string.Join(", ", cands.Take(20).Select(x => $"{x.Type}:{x.Tmdb}")));
                return Outcome.Aborted;
            }

            // each candidate is re-evaluated using fresh details (including requests) before clearing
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
                catch (SvcException ex) when (!ex.Transient) { throw; } // API key/URL: stop everything
                catch (Exception ex) { retry |= Fail(label, ex) == Outcome.Retry; }

                progress?.Report(100.0 * (i + 1) / cands.Count);
            }

            progress?.Report(100);
            return retry ? Outcome.Retry : Outcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail("sweep", ex); }
        finally { _gate.Release(); }
    }
}

/// <summary>Dashboard > Scheduled Tasks: "Execute now". Runs at startup (covers events that occurred while the server was off) and at 04:00.</summary>
public class ReconcileTask(SyncEngine engine) : IScheduledTask
{
    public string Name => "Sync Seerr with library";
    public string Key => "SeerrSyncReconcile";
    public string Description => "Clears Seerr media records whose items no longer exist in Jellyfin.";
    public string Category => "Seerr Sync";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var r = await engine.Scan(progress, cancellationToken);
        if (r == Outcome.Retry) engine.ScanLater(TimeSpan.FromMinutes(1)); // Seerr unavailable (e.g. still starting during boot)
        else if (r == Outcome.Aborted) throw new InvalidOperationException("Sweep aborted; see the Jellyfin log.");
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }
    };
}
