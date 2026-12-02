using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SeerrSync;

public class SeerrSyncStatus
{
    public string Version { get; set; } = string.Empty;
    public bool Ready { get; set; }
    public bool SeerrReady { get; set; }
    public bool DryRun { get; set; }
    public int ArrInstances { get; set; }
    public bool ArrDryRun { get; set; }
    public long ArrRemoved { get; set; }
    public long ArrWouldRemove { get; set; }
    public bool Blocked { get; set; }
    public bool StormTripped { get; set; }
    public string? LastError { get; set; }
    public int PendingJobs { get; set; }
    public int IndexSize { get; set; }
    public long TotalCleared { get; set; }
    public long TotalWouldClear { get; set; }
    public DateTime? LastScanUtc { get; set; }
    public long LastScanMs { get; set; }
    public int LastScanCandidates { get; set; }
}

public class SeerrSyncTestRequest
{
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
}

public class SeerrSyncArrTestRequest
{
    public string? Kind { get; set; }
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
}

public class SeerrSyncTestResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Version { get; set; }
}

/// <summary>API usada pela pagina de configuracao (somente administradores).</summary>
[ApiController]
[Route("SeerrSync")]
[Authorize(Policy = "RequiresElevation")]
public class SeerrSyncController : ControllerBase
{
    private readonly SyncEngine _engine;

    public SeerrSyncController(SyncEngine engine) => _engine = engine;

    [HttpGet("Status")]
    public ActionResult<SeerrSyncStatus> GetStatus() => _engine.GetStatus();

    [HttpPost("Test")]
    public async Task<ActionResult<SeerrSyncTestResult>> Test([FromBody] SeerrSyncTestRequest? request, CancellationToken cancellationToken)
    {
        return await SeerrClient.TestAsync(request?.Url, request?.ApiKey, cancellationToken).ConfigureAwait(false);
    }

    [HttpPost("TestArr")]
    public async Task<ActionResult<SeerrSyncTestResult>> TestArr([FromBody] SeerrSyncArrTestRequest? request, CancellationToken cancellationToken)
    {
        return await ArrClient.TestAsync(request?.Kind, request?.Url, request?.ApiKey, cancellationToken).ConfigureAwait(false);
    }
}
