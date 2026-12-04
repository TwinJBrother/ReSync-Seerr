using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>A Radarr (movies) or Sonarr (TV shows) instance. Any number of instances can be configured.</summary>
public class ArrInstance
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "radarr";
    public string Url { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Valid instance of the correct type (Radarr for movies, Sonarr for TV shows).</summary>
    public bool For(bool movie) =>
        Enabled && Web.Ok(Url, ApiKey) && string.Equals(Kind?.Trim(), movie ? "radarr" : "sonarr", StringComparison.OrdinalIgnoreCase);
}

public class PluginConfiguration : BasePluginConfiguration
{
    public string SeerrUrl { get; set; } = "http://localhost:5055";
    public string SeerrApiKey { get; set; } = "";
    public List<ArrInstance> Arrs { get; set; } = [];
    public bool ArrAddExclusion { get; set; }

    // Methods (not properties) so they are not included in serialization
    public bool SeerrOk() => Web.Ok(SeerrUrl, SeerrApiKey);
    public bool ArrOk() => Arrs.Any(a => a.For(true) || a.For(false));
    public bool Ready() => SeerrOk() || ArrOk();
}

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths, xml) => Instance = this;

    public static Plugin? Instance { get; private set; }

    public override string Name => "Seerr Sync";

    public override Guid Id => Guid.Parse("b7d3e1a2-5c4f-4e8a-9a61-3f2d7c9e0a11");

    public IEnumerable<PluginPageInfo> GetPages() =>
        [new PluginPageInfo { Name = Name, EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html" }];
}

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<SyncEngine>());
    }
}

public class TestRequest
{
    public string? Kind { get; set; } // "seerr" | "radarr" | "sonarr"
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
}

public class TestResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>"Test" button on the configuration page (administrators only).</summary>
[ApiController]
[Route("SeerrSync")]
[Authorize(Policy = "RequiresElevation")]
public class SeerrSyncController : ControllerBase
{
    [HttpPost("Test")]
    public async Task<TestResult> Test([FromBody] TestRequest r, CancellationToken ct)
    {
        var seerr = r.Kind == "seerr";
        var name = r.Kind switch { "seerr" => "Seerr", "radarr" => "Radarr", "sonarr" => "Sonarr", _ => null };
        if (name is null) return new TestResult { Message = "Invalid type." };

        try
        {
            using var d = await Web.Get(new Endpoint(name, r.Url ?? "", r.ApiKey ?? ""), seerr ? "/api/v1/auth/me" : "/api/v3/system/status", ct);
            var root = d!.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new TestResult { Message = "Unexpected response. Check the URL." };

            if (!seerr && Web.Str(root, "appName") is { Length: > 0 } app && !app.Contains(name, StringComparison.OrdinalIgnoreCase))
                return new TestResult { Message = $"This endpoint is a {app}, not a {name}." };

            // Permission: ADMIN = 2, MANAGE_REQUESTS = 16 (deleting media requires one of them).
            if (seerr && Web.Int(root, "permissions") is { } p && (p & 18) == 0)
                return new TestResult { Message = "API key is valid, but lacks administrator/manage requests permission." };

            var version = Web.Str(root, "version");
            return new TestResult { Ok = true, Message = "Connected" + (version is null ? "." : $" (v{version}).") };
        }
        catch (Exception e)
        {
            return new TestResult { Message = e.Message };
        }
    }
}
