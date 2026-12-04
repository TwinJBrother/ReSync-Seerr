using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>Transient = retry may help (5xx, 408, 429, network). Otherwise (API key, URL, non-JSON), retrying will not help.</summary>
public sealed class SvcException(string message, bool transient) : Exception(message)
{
    public bool Transient { get; } = transient;
}

/// <summary>Target service: name (for messages), URL, and API key. Travels together in every request.</summary>
internal readonly record struct Endpoint(string Name, string Url, string Key);

/// <summary>HTTP/JSON shared by Seerr, Radarr, and Sonarr: one HttpClient (keep-alive) and one error policy.</summary>
internal static class Web
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AllowAutoRedirect = false, // handled in Send(): only follows redirects on the same host
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(20) };

    public static bool Ok(string? url, string? key) =>
        !string.IsNullOrWhiteSpace(key) && Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// <summary>
    /// Sends the request. Redirects (up to 3) are followed only within the SAME host (e.g. base path, http->https): another host never
    /// receives the API key. An unfollowed redirect is returned as a response and becomes an error showing the destination.
    /// </summary>
    private static async Task<HttpResponseMessage> Send(HttpMethod method, Endpoint ep, string path, CancellationToken ct)
    {
        if (!Ok(ep.Url, ep.Key)) throw new SvcException("Invalid URL or API key.", false);
        var uri = new Uri(ep.Url.Trim().TrimEnd('/') + path);
        for (var hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(method, uri);
            req.Headers.TryAddWithoutValidation("X-Api-Key", ep.Key.Trim());
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            var r = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            var to = ((int)r.StatusCode is >= 300 and < 400) ? r.Headers.Location : null;
            if (to is null || hop == 3) return r;

            var next = to.IsAbsoluteUri ? to : new Uri(uri, to);
            if (!string.Equals(next.Host, uri.Host, StringComparison.OrdinalIgnoreCase)) return r;

            r.Dispose();
            uri = next;
        }
    }

    private static void Check(HttpResponseMessage r, string svc)
    {
        if (r.IsSuccessStatusCode) return;
        var c = (int)r.StatusCode;
        var transient = c is 408 or 429 or >= 500;
        var hint = transient ? "" : (c is 401 or 403) ? ": API key rejected or insufficient permissions."
            : (c is >= 300 and < 400) ? $": redirected to {r.Headers.Location}; use that URL (including the base path, if any)."
            : ". Check the URL (including the base path, if any) and API key.";
        throw new SvcException($"{svc} returned {c}{hint}", transient);
    }

    private static bool IsJson(HttpResponseMessage r) =>
        r.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>GET that returns JSON. nullOn404: a JSON 404 (a service response) becomes null; an HTML 404 is a URL error.</summary>
    public static async Task<JsonDocument?> Get(Endpoint ep, string path, CancellationToken ct, bool nullOn404 = false)
    {
        using var r = await Send(HttpMethod.Get, ep, path, ct);
        if (nullOn404 && r.StatusCode == HttpStatusCode.NotFound && IsJson(r)) return null;

        Check(r, ep.Name);
        try
        {
            await using var s = await r.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(s, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new SvcException($"{ep.Name}: response is not JSON (incorrect URL or an intermediate proxy).", false);
        }
    }

    /// <summary>Idempotent DELETE: JSON 404 = already removed (an HTML 404 indicates an incorrect URL and becomes an error).</summary>
    public static async Task Delete(Endpoint ep, string path, CancellationToken ct)
    {
        using var r = await Send(HttpMethod.Delete, ep, path, ct);
        if (r.StatusCode != HttpStatusCode.NotFound || !IsJson(r)) Check(r, ep.Name);
    }

    public static string? Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? Int(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}

/// <param name="Links">Jellyfin IDs (HD and 4K) linked to the media.</param>
/// <param name="S">HD MediaStatus; S4 = 4K (1 unknown, 2 pending, 3 processing, 4 partially available, 5 available, 6 blocked, 7 deleted).</param>
/// <param name="Active">Pending/approved requests; null = Seerr did not provide this information (the /media list omits it; only the detail endpoint includes it).</param>
internal sealed record Media(int Id, Guid[] Links, int Tmdb, int Tvdb, string? Type, int S, int S4, int? Active);

internal static class Seerr
{
    private static Endpoint Ep(PluginConfiguration c) => new("Seerr", c.SeerrUrl, c.SeerrApiKey);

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

    /// <summary>Title details (kind: "tv" | "movie"); only this endpoint includes requests. null = Seerr has no record.</summary>
    public static async Task<Media?> Info(PluginConfiguration c, string kind, int tmdb, CancellationToken ct)
    {
        using var d = await Web.Get(Ep(c), $"/api/v1/{kind}/{tmdb}", ct, true);
        return d is not null && d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("mediaInfo", out var mi)
            ? Parse(mi)
            : null;
    }

    /// <summary>All media. Pagination advances by the number of items actually received, so it also works if a version limits page size.</summary>
    public static async Task<List<Media>> All(PluginConfiguration c, CancellationToken ct)
    {
        var all = new List<Media>();
        var seen = new HashSet<int>();
        for (var skip = 0; ;)
        {
            using var d = await Web.Get(Ep(c), $"/api/v1/media?take=250&skip={skip}", ct);
            var root = d!.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new SvcException("Seerr: unexpected response. Check the URL.", false);

            int got = 0, added = 0;
            if (root.TryGetProperty("results", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var r in rs.EnumerateArray())
                {
                    got++;
                    if (Parse(r) is { } m && seen.Add(m.Id)) { all.Add(m); added++; }
                }

            skip += got;
            var done = root.TryGetProperty("pageInfo", out var pi) && pi.ValueKind == JsonValueKind.Object && Web.Int(pi, "results") is { } total && skip >= total;
            if (added == 0 || done) return all; // added == 0: end of results, or server ignoring "skip" (prevents an infinite loop)
        }
    }

    /// <summary>Equivalent to "Clear Data": deletes the record AND its associated requests.</summary>
    public static Task Clear(PluginConfiguration c, int mediaId, CancellationToken ct) =>
        Web.Delete(Ep(c), $"/api/v1/media/{mediaId}", ct);
}

internal static class Arr
{
    public static Endpoint Ep(ArrInstance a) => new($"{(a.For(true) ? "Radarr" : "Sonarr")} ({(string.IsNullOrWhiteSpace(a.Name) ? a.Url : a.Name)})", a.Url, a.ApiKey);

    /// <summary>Title ID in the instance (0 = not found). Radarr: by TMDB. Sonarr: by TVDB; without TVDB, lists the shows and matches by TMDB.</summary>
    public static async Task<int> Find(ArrInstance a, bool movie, int tmdb, int tvdb, CancellationToken ct)
    {
        string path;
        var matchTmdb = 0;
        if (movie) { if (tmdb <= 0) return 0; path = $"/api/v3/movie?tmdbId={tmdb}"; }
        else if (tvdb > 0) path = $"/api/v3/series?tvdbId={tvdb}";
        else if (tmdb > 0) { path = "/api/v3/series"; matchTmdb = tmdb; }
        else return 0;

        using var d = await Web.Get(Ep(a), path, ct);
        if (d!.RootElement.ValueKind != JsonValueKind.Array)
            throw new SvcException($"{Ep(a).Name}: unexpected response (not a list). Check the URL and service type.", false);

        foreach (var e in d.RootElement.EnumerateArray())
            if (e.ValueKind == JsonValueKind.Object && (matchTmdb == 0 || Web.Int(e, "tmdbId") == matchTmdb)
                && Web.Int(e, "id") is { } id && id > 0)
                return id;

        return 0;
    }

    /// <summary>Removes the title from Radarr/Sonarr. Never deletes files (deleteFiles=false): that is handled by Jellyfin.</summary>
    public static Task Remove(ArrInstance a, bool movie, int id, PluginConfiguration c, CancellationToken ct)
    {
        static string B(bool b) => b ? "true" : "false";
        var path = movie
            ? $"/api/v3/movie/{id}?deleteFiles=false&addImportExclusion={B(c.ArrAddExclusion)}"
            : $"/api/v3/series/{id}?deleteFiles=false&addImportListExclusion={B(c.ArrAddExclusion)}";
        return Web.Delete(Ep(a), path, ct);
    }
}
