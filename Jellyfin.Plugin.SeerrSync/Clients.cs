using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>Transient = repetir pode resolver (5xx, 408, 429, rede). Senao (API key, URL, nao-JSON) repetir nao ajuda.</summary>
public sealed class SvcException(string message, bool transient) : Exception(message)
{
    public bool Transient { get; } = transient;
}

/// <summary>HTTP/JSON comum a Seerr, Radarr e Sonarr: um unico HttpClient (keep-alive) e uma politica de erros.</summary>
internal static class Web
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(20) };

    public static bool Ok(string? url, string? key) =>
        !string.IsNullOrWhiteSpace(key) && Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    private static async Task<HttpResponseMessage> Send(HttpMethod method, string url, string key, string path, CancellationToken ct)
    {
        if (!Ok(url, key)) throw new SvcException("URL ou API key invalida.", false);
        using var req = new HttpRequestMessage(method, url.Trim().TrimEnd('/') + path);
        req.Headers.TryAddWithoutValidation("X-Api-Key", key.Trim());
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        return await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static void Check(HttpResponseMessage r, string svc)
    {
        if (r.IsSuccessStatusCode) return;
        var c = (int)r.StatusCode;
        var transient = c is 408 or 429 or >= 500;
        var hint = transient ? "" : c is 401 or 403 ? ": API key recusada ou sem permissao." : ". Confira a URL (com caminho base, se houver) e a API key.";
        throw new SvcException($"{svc} respondeu {c}{hint}", transient);
    }

    /// <summary>GET que devolve JSON. nullOn404: um 404 que seja JSON (resposta real do servico) vira null; 404 em HTML e erro de URL.</summary>
    public static async Task<JsonDocument?> Get(string url, string key, string path, string svc, CancellationToken ct, bool nullOn404 = false)
    {
        using var r = await Send(HttpMethod.Get, url, key, path, ct).ConfigureAwait(false);
        if (nullOn404 && r.StatusCode == HttpStatusCode.NotFound
            && r.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            return null;

        Check(r, svc);
        try
        {
            await using var s = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new SvcException($"{svc}: a resposta nao e JSON (URL errada ou proxy no meio).", false);
        }
    }

    /// <summary>DELETE idempotente: 404 = ja removido.</summary>
    public static async Task Delete(string url, string key, string path, string svc, CancellationToken ct)
    {
        using var r = await Send(HttpMethod.Delete, url, key, path, ct).ConfigureAwait(false);
        if (r.StatusCode != HttpStatusCode.NotFound) Check(r, svc);
    }

    public static string? Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? Int(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}

/// <param name="Links">Ids do Jellyfin (HD e 4K) ligados a midia.</param>
/// <param name="S">MediaStatus HD; S4 = 4K (1 desconhecido, 2 pendente, 3 processando, 4 parcial, 5 disponivel, 6 bloqueado, 7 deletado).</param>
/// <param name="Active">Requests pendentes/aprovados; null = o Seerr nao informou (a lista /media nao traz, so o detalhe).</param>
internal sealed record Media(int Id, Guid[] Links, int Tmdb, int Tvdb, string? Type, int S, int S4, int? Active);

internal static class Seerr
{
    private const string Svc = "Seerr";

    private static Media? Parse(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object || Web.Int(m, "id") is not { } id) return null;

        int? active = null;
        if (m.TryGetProperty("requests", out var rq) && rq.ValueKind == JsonValueKind.Array)
        {
            active = 0;
            foreach (var r in rq.EnumerateArray())
                if (r.ValueKind == JsonValueKind.Object && Web.Int(r, "status") is 1 or 2) active++;
        }

        var links = new[] { "jellyfinMediaId", "jellyfinMediaId4k" }
            .Select(n => Guid.TryParse(Web.Str(m, n), out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToArray();

        return new Media(id, links, Web.Int(m, "tmdbId") ?? 0, Web.Int(m, "tvdbId") ?? 0, Web.Str(m, "mediaType"),
            Web.Int(m, "status") ?? 0, Web.Int(m, "status4k") ?? 0, active);
    }

    /// <summary>Detalhe do titulo (kind: "tv" | "movie"); so ele traz os requests. null = o Seerr nao tem registro.</summary>
    public static async Task<Media?> Info(PluginConfiguration c, string kind, int tmdb, CancellationToken ct)
    {
        using var d = await Web.Get(c.SeerrUrl, c.SeerrApiKey, $"/api/v1/{kind}/{tmdb}", Svc, ct, true).ConfigureAwait(false);
        return d is not null && d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("mediaInfo", out var mi)
            ? Parse(mi)
            : null;
    }

    /// <summary>Todas as midias. Pagina pelo que realmente chegou, entao funciona mesmo se uma versao limitar o tamanho da pagina.</summary>
    public static async Task<List<Media>> All(PluginConfiguration c, CancellationToken ct)
    {
        var all = new List<Media>();
        var seen = new HashSet<int>();
        for (var skip = 0; ;)
        {
            using var d = await Web.Get(c.SeerrUrl, c.SeerrApiKey, $"/api/v1/media?take=250&skip={skip}", Svc, ct).ConfigureAwait(false);
            var root = d!.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new SvcException("Seerr: resposta inesperada. Confira a URL.", false);

            int got = 0, added = 0;
            if (root.TryGetProperty("results", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var r in rs.EnumerateArray())
                {
                    got++;
                    if (Parse(r) is { } m && seen.Add(m.Id)) { all.Add(m); added++; }
                }

            skip += got;
            var done = root.TryGetProperty("pageInfo", out var pi) && pi.ValueKind == JsonValueKind.Object && Web.Int(pi, "results") is { } total && skip >= total;
            if (added == 0 || done) return all; // added == 0: fim, ou servidor ignorando "skip" (evita laco infinito)
        }
    }

    /// <summary>Equivale ao "Clear Data": apaga o registro E os requests ligados a ele.</summary>
    public static Task Clear(PluginConfiguration c, int mediaId, CancellationToken ct) =>
        Web.Delete(c.SeerrUrl, c.SeerrApiKey, $"/api/v1/media/{mediaId}", Svc, ct);
}

internal static class Arr
{
    public static string Svc(ArrInstance a) => $"{(a.For(true) ? "Radarr" : "Sonarr")} '{(string.IsNullOrWhiteSpace(a.Name) ? a.Url : a.Name)}'";

    /// <summary>Id do titulo na instancia (0 = nao tem). Radarr: por TMDB. Sonarr: por TVDB; sem TVDB, lista as series e casa pelo TMDB.</summary>
    public static async Task<int> Find(ArrInstance a, bool movie, int tmdb, int tvdb, CancellationToken ct)
    {
        string path;
        var matchTmdb = 0;
        if (movie) { if (tmdb <= 0) return 0; path = $"/api/v3/movie?tmdbId={tmdb}"; }
        else if (tvdb > 0) path = $"/api/v3/series?tvdbId={tvdb}";
        else if (tmdb > 0) { path = "/api/v3/series"; matchTmdb = tmdb; }
        else return 0;

        using var d = await Web.Get(a.Url, a.ApiKey, path, Svc(a), ct).ConfigureAwait(false);
        if (d!.RootElement.ValueKind != JsonValueKind.Array)
            throw new SvcException($"{Svc(a)}: resposta inesperada (nao e uma lista). Confira a URL e o tipo.", false);

        foreach (var e in d.RootElement.EnumerateArray())
            if (e.ValueKind == JsonValueKind.Object && (matchTmdb == 0 || Web.Int(e, "tmdbId") == matchTmdb)
                && Web.Int(e, "id") is { } id && id > 0)
                return id;

        return 0;
    }

    public static Task Remove(ArrInstance a, bool movie, int id, PluginConfiguration c, CancellationToken ct)
    {
        static string B(bool b) => b ? "true" : "false";
        var path = movie
            ? $"/api/v3/movie/{id}?deleteFiles={B(c.ArrDeleteFiles)}&addImportExclusion={B(c.ArrAddExclusion)}"
            : $"/api/v3/series/{id}?deleteFiles={B(c.ArrDeleteFiles)}&addImportListExclusion={B(c.ArrAddExclusion)}";
        return Web.Delete(a.Url, a.ApiKey, path, Svc(a), ct);
    }
}
