using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrSync;

public sealed record ArrItem(int Id, string? Title);

/// <summary>Cliente de UMA instancia do Radarr ("radarr") ou do Sonarr ("sonarr"). API v3, conexao persistente.</summary>
public sealed class ArrClient
{
    private readonly HttpClient _http;
    private long _blockedUntilMs;

    public ArrClient(string kind, string name, Uri baseUri, string key)
    {
        Kind = kind;
        Name = name;
        _http = ServiceHttp.Build(new Uri(baseUri, "api/v3/"), key, TimeSpan.FromSeconds(20));
    }

    public string Kind { get; }
    public string Name { get; set; }

    private string Svc => $"{(Kind == "radarr" ? "Radarr" : "Sonarr")} '{Name}'";

    /// <summary>Descricao para logs.</summary>
    public string Label => Svc;

    public bool IsBlocked => Environment.TickCount64 < Interlocked.Read(ref _blockedUntilMs);

    /// <summary>Apos erro permanente (API key/URL), para de insistir por um tempo.</summary>
    public void Block(TimeSpan duration) =>
        Interlocked.Exchange(ref _blockedUntilMs, Environment.TickCount64 + (long)duration.TotalMilliseconds);

    /// <summary>
    /// Procura o titulo nesta instancia. Radarr: por TMDB. Sonarr: por TVDB; sem TVDB, lista as series e casa pelo TMDB.
    /// null = esta instancia nao tem o titulo (ou faltam ids para procurar).
    /// </summary>
    public Task<ArrItem?> FindAsync(int tmdb, int tvdb, CancellationToken ct)
    {
        if (Kind == "radarr") return tmdb > 0 ? QueryAsync($"movie?tmdbId={tmdb}", 0, ct) : Task.FromResult<ArrItem?>(null);
        if (tvdb > 0) return QueryAsync($"series?tvdbId={tvdb}", 0, ct);
        return tmdb > 0 ? QueryAsync("series", tmdb, ct) : Task.FromResult<ArrItem?>(null);
    }

    private async Task<ArrItem?> QueryAsync(string url, int matchTmdb, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ServiceHttp.Check(resp, Svc);
        using var doc = await ServiceHttp.ReadAsync(resp, Svc, ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new ServicePermanentException($"Resposta inesperada de {Svc} (nao e uma lista). Confira a URL e o tipo (Radarr/Sonarr).");

        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            if (matchTmdb > 0 && ServiceHttp.Int(e, "tmdbId") != matchTmdb) continue;
            if (ServiceHttp.Int(e, "id") is { } id && id > 0) return new ArrItem(id, ServiceHttp.Str(e, "title"));
        }

        return null;
    }

    /// <summary>Remove o titulo da instancia. 404 = ja removido (ok).</summary>
    public async Task DeleteAsync(int id, bool deleteFiles, bool addExclusion, CancellationToken ct)
    {
        var url = Kind == "radarr"
            ? $"movie/{id}?deleteFiles={ServiceHttp.Bool(deleteFiles)}&addImportExclusion={ServiceHttp.Bool(addExclusion)}"
            : $"series/{id}?deleteFiles={ServiceHttp.Bool(deleteFiles)}&addImportListExclusion={ServiceHttp.Bool(addExclusion)}";

        using var resp = await _http.DeleteAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound) ServiceHttp.Check(resp, Svc);
    }

    // ------------------------------------------------------------------ botao "Testar"

    public static async Task<SeerrSyncTestResult> TestAsync(string? kind, string? url, string? key, CancellationToken ct)
    {
        static SeerrSyncTestResult Fail(string message) => new() { Ok = false, Message = message };

        var k = kind?.Trim().ToLowerInvariant();
        if (k is not ("radarr" or "sonarr")) return Fail("Escolha o tipo: Radarr ou Sonarr.");
        var pretty = k == "radarr" ? "Radarr" : "Sonarr";
        if (!PluginConfiguration.TryNormalizeUrl(url, out var baseUri)) return Fail("URL invalida. Ex.: http://localhost:7878");
        if (string.IsNullOrWhiteSpace(key)) return Fail("Informe a API key.");

        using var http = ServiceHttp.Build(new Uri(baseUri, "api/v3/"), key, TimeSpan.FromSeconds(8));
        try
        {
            using var resp = await http.GetAsync("system/status", ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Fail($"API key recusada (a do {pretty}: Configurações > Geral > Segurança).");
            if (!resp.IsSuccessStatusCode) return Fail($"O endereco respondeu {(int)resp.StatusCode}. Confira a URL.");
            if (!ServiceHttp.IsJson(resp)) return Fail($"O endereco respondeu, mas nao parece ser o {pretty} (resposta nao e JSON).");

            using var doc = await ServiceHttp.ReadAsync(resp, pretty, ct).ConfigureAwait(false);
            var root = ServiceHttp.RootObject(doc, pretty);
            var app = ServiceHttp.Str(root, "appName") ?? string.Empty;
            if (app.Length > 0 && !app.Contains(pretty, StringComparison.OrdinalIgnoreCase))
                return Fail($"Esse endereco e um {app}, mas o tipo escolhido foi {pretty}.");

            var version = ServiceHttp.Str(root, "version");
            return new SeerrSyncTestResult { Ok = true, Version = version, Message = $"Conectado ao {pretty}." };
        }
        catch (ServicePermanentException ex)
        {
            return Fail(ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("Tempo esgotado.");
        }
        catch (HttpRequestException ex)
        {
            return Fail($"Nao consegui conectar: {ex.Message}");
        }
    }
}

/// <summary>Mantem um ArrClient (com conexao persistente) por instancia configurada; so recria o que mudou.</summary>
public sealed class ArrHub
{
    private sealed record Snapshot(
        List<ArrInstance>? Source, ArrClient[] Radarr, ArrClient[] Sonarr, Dictionary<string, ArrClient> BySignature);

    private static readonly ArrClient[] None = Array.Empty<ArrClient>();
    private readonly object _lock = new();
    private Snapshot? _snap;

    public IReadOnlyList<ArrClient> For(PluginConfiguration cfg, string kind)
    {
        var s = Current(cfg);
        return kind == "radarr" ? s.Radarr : s.Sonarr;
    }

    public int Count(PluginConfiguration cfg)
    {
        var s = Current(cfg);
        return s.Radarr.Length + s.Sonarr.Length;
    }

    private Snapshot Current(PluginConfiguration cfg)
    {
        var src = cfg.Arrs;
        var s = _snap;
        if (s is not null && ReferenceEquals(s.Source, src)) return s;

        lock (_lock)
        {
            s = _snap;
            if (s is not null && ReferenceEquals(s.Source, src)) return s;

            var previous = s?.BySignature;
            var bySig = new Dictionary<string, ArrClient>();
            var radarr = new List<ArrClient>();
            var sonarr = new List<ArrClient>();

            if (src is not null)
                foreach (var inst in src)
                {
                    if (inst is null || !inst.IsValid() || !inst.TryGetBase(out var baseUri)) continue;
                    var sig = inst.GetSignature();
                    if (bySig.ContainsKey(sig)) continue; // duplicada: ignora

                    var kind = inst.IsKind("radarr") ? "radarr" : "sonarr";
                    var name = string.IsNullOrWhiteSpace(inst.Name) ? kind : inst.Name.Trim();
                    if (previous is null || !previous.TryGetValue(sig, out var client))
                        client = new ArrClient(kind, name, baseUri, inst.ApiKey);
                    client.Name = name;

                    bySig[sig] = client;
                    (kind == "radarr" ? radarr : sonarr).Add(client);
                }

            s = new Snapshot(src, radarr.Count == 0 ? None : radarr.ToArray(), sonarr.Count == 0 ? None : sonarr.ToArray(), bySig);
            _snap = s;
            return s;
        }
    }
}
