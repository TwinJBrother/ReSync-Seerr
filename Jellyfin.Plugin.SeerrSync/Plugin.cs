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

/// <summary>Uma instancia do Radarr (filmes) ou Sonarr (series). Pode haver quantas quiser.</summary>
public class ArrInstance
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "radarr";
    public string Url { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Instancia valida e do tipo certo (radarr para filmes, sonarr para series).</summary>
    public bool For(bool movie) =>
        Enabled && Web.Ok(Url, ApiKey) && string.Equals(Kind?.Trim(), movie ? "radarr" : "sonarr", StringComparison.OrdinalIgnoreCase);
}

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public string SeerrUrl { get; set; } = "http://localhost:5055";
    public string SeerrApiKey { get; set; } = "";

    /// <summary>Espera apos uma remocao (o titulo e conferido de novo na biblioteca antes de agir).</summary>
    public int GraceSeconds { get; set; } = 3;

    /// <summary>Teto de limpezas por varredura do Seerr; acima disso a varredura aborta.</summary>
    public int MaxDeletesPerRun { get; set; } = 10;

    /// <summary>Disjuntor: mais remocoes que isso em 10 min = suspeita de disco/NAS fora do ar.</summary>
    public int StormThreshold { get; set; } = 25;

    public List<ArrInstance> Arrs { get; set; } = [];
    public bool ArrDeleteFiles { get; set; }
    public bool ArrAddExclusion { get; set; }

    /// <summary>Nao remove do Radarr/Sonarr se os videos ainda existem no disco (o Jellyfin so "perdeu" o item).</summary>
    public bool ArrKeepIfFilesRemain { get; set; } = true;

    // metodos (nao propriedades) para nao entrarem na serializacao
    public bool SeerrOk() => Enabled && Web.Ok(SeerrUrl, SeerrApiKey);
    public bool ArrOk() => Enabled && Arrs.Any(a => a.For(true) || a.For(false));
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

/// <summary>Botao "Testar" da pagina de configuracao (somente administradores).</summary>
[ApiController]
[Route("SeerrSync")]
[Authorize(Policy = "RequiresElevation")]
public class SeerrSyncController : ControllerBase
{
    [HttpPost("Test")]
    public async Task<TestResult> Test([FromBody] TestRequest r, CancellationToken ct)
    {
        var seerr = r.Kind == "seerr";
        var name = seerr ? "Seerr" : r.Kind == "radarr" ? "Radarr" : r.Kind == "sonarr" ? "Sonarr" : null;
        if (name is null) return new TestResult { Message = "Tipo invalido." };

        try
        {
            using var d = await Web.Get(r.Url ?? "", r.ApiKey ?? "", seerr ? "/api/v1/auth/me" : "/api/v3/system/status", name, ct).ConfigureAwait(false);
            var root = d!.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new TestResult { Message = "Resposta inesperada. Confira a URL." };

            if (!seerr && Web.Str(root, "appName") is { Length: > 0 } app && !app.Contains(name, StringComparison.OrdinalIgnoreCase))
                return new TestResult { Message = $"Esse endereco e um {app}, nao um {name}." };

            // Permission: ADMIN = 2, MANAGE_REQUESTS = 16 (apagar midia exige um deles).
            if (seerr && Web.Int(root, "permissions") is { } p && (p & 18) == 0)
                return new TestResult { Message = "API key valida, mas sem permissao de administrador/gerenciar requests." };

            var version = Web.Str(root, "version");
            return new TestResult { Ok = true, Message = "Conectado" + (version is null ? "." : $" (v{version}).") };
        }
        catch (Exception e)
        {
            return new TestResult { Message = e.Message };
        }
    }
}
