using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>Erro que repetir nao resolve (API key recusada, URL errada, resposta que nao e do Seerr).</summary>
public sealed class SeerrPermanentException : Exception
{
    public SeerrPermanentException(string message) : base(message) { }
}

/// <summary>
/// MediaStatus do Seerr. Numeros conferidos em servidor real (Seerr 3.4.1): 6 = BLOCKLISTED e 7 = DELETED,
/// embora a spec publicada ainda diga 6 = DELETED.
/// </summary>
public static class SeerrStatus
{
    private static bool Harmless(int s) => s is 1 or 4 or 5 or 7;   // unknown, partial, available, deleted
    private static bool WasInLibrary(int s) => s is 4 or 5 or 7;    // partial, available, deleted

    /// <summary>
    /// So limpa o que ja foi "disponivel" e nao tem nada em andamento. Pending(2), Processing(3) e Blocklisted(6)
    /// em qualquer das duas qualidades (HD/4K) impedem: ali ha request vivo ou bloqueio deliberado.
    /// </summary>
    public static bool CanClear(int status, int status4k) =>
        Harmless(status) && Harmless(status4k) && (WasInLibrary(status) || WasInLibrary(status4k));
}

/// <param name="ActiveRequests">Requests PENDING(1)/APPROVED(2) ligados a midia; null = o Seerr nao informou (so vem no detalhe).</param>
public record SeerrMedia(
    int Id, string? JellyfinMediaId, string? JellyfinMediaId4k, int? TmdbId, int? TvdbId,
    string? MediaType, int Status, int Status4k, int? ActiveRequests);

public sealed class SeerrClient
{
    private readonly IHttpClientFactory _factory;

    public SeerrClient(IHttpClientFactory factory) => _factory = factory;

    private HttpClient Create(PluginConfiguration cfg)
    {
        var c = _factory.CreateClient();
        c.BaseAddress = new Uri(cfg.SeerrUrl.TrimEnd('/') + "/api/v1/");
        c.DefaultRequestHeaders.Add("X-Api-Key", cfg.SeerrApiKey);
        c.Timeout = TimeSpan.FromSeconds(30);
        return c;
    }

    /// <summary>5xx, 408 e 429 sao transitorios (HttpRequestException); os demais 4xx nao melhoram sozinhos.</summary>
    private static void Check(HttpResponseMessage r)
    {
        if (r.IsSuccessStatusCode) return;
        var code = (int)r.StatusCode;
        if (code is 408 or 429 or >= 500)
            throw new HttpRequestException($"Seerr respondeu {code}", null, r.StatusCode);
        throw new SeerrPermanentException(
            $"Seerr respondeu {code} ({r.ReasonPhrase}). Confira a URL e a API key (precisa ser a do administrador).");
    }

    private static string? Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static SeerrMedia? Parse(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object || Int(m, "id") is not { } id) return null;

        int? active = null;
        if (m.TryGetProperty("requests", out var rq) && rq.ValueKind == JsonValueKind.Array)
        {
            active = 0;
            foreach (var r in rq.EnumerateArray())
                if (r.ValueKind == JsonValueKind.Object && Int(r, "status") is 1 or 2) active++;
        }

        return new SeerrMedia(
            id, Str(m, "jellyfinMediaId"), Str(m, "jellyfinMediaId4k"), Int(m, "tmdbId"), Int(m, "tvdbId"),
            Str(m, "mediaType"), Int(m, "status") ?? 0, Int(m, "status4k") ?? 0, active);
    }

    private static JsonElement Root(JsonDocument doc)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new SeerrPermanentException("Resposta inesperada do Seerr (nao e JSON de objeto). Confira a URL.");
        return doc.RootElement;
    }

    /// <summary>
    /// Detalhe de um titulo (kind: "tv" | "movie"). null = o Seerr nao tem registro de midia para ele.
    /// So o detalhe traz os requests; a listagem /media nao traz.
    /// </summary>
    public async Task<SeerrMedia?> GetMediaInfoAsync(PluginConfiguration cfg, string kind, string tmdb, CancellationToken ct)
    {
        using var c = Create(cfg);
        using var resp = await c.GetAsync($"{kind}/{tmdb}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        Check(resp);
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        return Root(doc).TryGetProperty("mediaInfo", out var mi) ? Parse(mi) : null;
    }

    /// <summary>
    /// Lista todas as midias do Seerr. Termina pelo total que o proprio Seerr informa (pageInfo.results) e avanca
    /// pelo que realmente chegou, entao funciona mesmo que uma versao limite o tamanho da pagina.
    /// </summary>
    public async Task<List<SeerrMedia>> ListAllMediaAsync(PluginConfiguration cfg, CancellationToken ct)
    {
        var all = new List<SeerrMedia>();
        const int take = 100;
        var skip = 0;
        using var c = Create(cfg); // um cliente para todas as paginas
        for (var guard = 0; guard < 5000; guard++) // trava contra laco infinito
        {
            using var resp = await c.GetAsync($"media?take={take}&skip={skip}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            Check(resp);
            await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
            var root = Root(doc);

            var got = 0;
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                foreach (var r in results.EnumerateArray())
                {
                    got++;
                    if (Parse(r) is { } m) all.Add(m);
                }

            skip += got;
            int? total = root.TryGetProperty("pageInfo", out var pi) && pi.ValueKind == JsonValueKind.Object ? Int(pi, "results") : null;
            if (got == 0 || (total is { } t && skip >= t)) break;
        }
        return all;
    }

    /// <summary>Equivale ao "Clear Data" (apaga o registro E os requests ligados a ele, em cascata).</summary>
    public async Task DeleteMediaAsync(PluginConfiguration cfg, int mediaId, CancellationToken ct)
    {
        using var c = Create(cfg);
        using var resp = await c.DeleteAsync($"media/{mediaId}", ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound) Check(resp);
    }
}
