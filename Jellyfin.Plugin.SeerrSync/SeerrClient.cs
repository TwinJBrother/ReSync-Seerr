using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>
/// MediaStatus do Seerr. Numeros conferidos em servidor real (Seerr 3.4.1): 2 = PENDING, 3 = PROCESSING,
/// 6 = BLOCKLISTED e 7 = DELETED, embora a spec publicada ainda diga 6 = DELETED.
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

    /// <summary>Ha pedido em andamento (pendente de aprovacao ou sendo baixado) em HD ou 4K.</summary>
    public static bool InProgress(int status, int status4k) => status is 2 or 3 || status4k is 2 or 3;
}

/// <param name="ActiveRequests">Requests PENDING(1)/APPROVED(2) ligados a midia; null = o Seerr nao informou (so vem no detalhe).</param>
/// <param name="Title">Nome do titulo (so vem no detalhe); usado apenas nos logs.</param>
public record SeerrMedia(
    int Id, string? JellyfinMediaId, string? JellyfinMediaId4k, int? TmdbId, int? TvdbId,
    string? MediaType, int Status, int Status4k, int? ActiveRequests, string? Title = null);

public sealed class SeerrClient
{
    private const string Svc = "Seerr";

    private sealed record Conn(string Url, string Key, HttpClient Http);

    private readonly object _lock = new();
    private Conn? _conn;

    /// <summary>Um unico HttpClient reutilizado; so e recriado se a URL ou a API key mudarem.</summary>
    private HttpClient Http(PluginConfiguration cfg)
    {
        var url = cfg.SeerrUrl;
        var key = cfg.SeerrApiKey;

        var c = _conn;
        if (c is not null && string.Equals(c.Url, url, StringComparison.Ordinal) && string.Equals(c.Key, key, StringComparison.Ordinal))
            return c.Http;

        lock (_lock)
        {
            c = _conn;
            if (c is not null && string.Equals(c.Url, url, StringComparison.Ordinal) && string.Equals(c.Key, key, StringComparison.Ordinal))
                return c.Http;

            if (!PluginConfiguration.TryNormalizeUrl(url, out var baseUri))
                throw new ServicePermanentException("URL do Seerr invalida. Use algo como http://localhost:5055");

            // O cliente antigo nao e descartado a forca (pode haver um request em voo); o GC cuida dele.
            var http = ServiceHttp.Build(new Uri(baseUri, "api/v1/"), key, TimeSpan.FromSeconds(20));
            _conn = new Conn(url, key, http);
            return http;
        }
    }

    private static SeerrMedia? Parse(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object || ServiceHttp.Int(m, "id") is not { } id) return null;

        // null = "nao sei" (a lista /media nao traz requests). O motor trata null como NAO seguro para agir.
        int? active = null;
        if (m.TryGetProperty("requests", out var rq) && rq.ValueKind == JsonValueKind.Array)
        {
            active = 0;
            foreach (var r in rq.EnumerateArray())
                if (r.ValueKind == JsonValueKind.Object && ServiceHttp.Int(r, "status") is 1 or 2) active++;
        }

        return new SeerrMedia(
            id, ServiceHttp.Str(m, "jellyfinMediaId"), ServiceHttp.Str(m, "jellyfinMediaId4k"),
            ServiceHttp.Int(m, "tmdbId"), ServiceHttp.Int(m, "tvdbId"), ServiceHttp.Str(m, "mediaType"),
            ServiceHttp.Int(m, "status") ?? 0, ServiceHttp.Int(m, "status4k") ?? 0, active);
    }

    /// <summary>
    /// Detalhe de um titulo (kind: "tv" | "movie"). null = o Seerr nao tem registro de midia para ele.
    /// So o detalhe traz os requests; a listagem /media nao traz.
    /// </summary>
    public async Task<SeerrMedia?> GetMediaInfoAsync(PluginConfiguration cfg, string kind, int tmdb, CancellationToken ct)
    {
        var http = Http(cfg);
        using var resp = await http.GetAsync($"{kind}/{tmdb}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            // 404 "de verdade" do Seerr e JSON; 404 em HTML = URL errada, nao "ja esta limpo".
            if (!ServiceHttp.IsJson(resp)) throw new ServicePermanentException("O endereco do Seerr respondeu 404 sem ser JSON. Confira a URL.");
            return null;
        }

        ServiceHttp.Check(resp, Svc);
        using var doc = await ServiceHttp.ReadAsync(resp, Svc, ct).ConfigureAwait(false);
        var root = ServiceHttp.RootObject(doc, Svc);
        if (!root.TryGetProperty("mediaInfo", out var mi)) return null;
        var media = Parse(mi);
        return media is null ? null : media with { Title = ServiceHttp.Str(root, "name") ?? ServiceHttp.Str(root, "title") };
    }

    /// <summary>
    /// Lista todas as midias do Seerr. Termina pelo total que o proprio Seerr informa (pageInfo.results) e avanca
    /// pelo que realmente chegou, entao funciona mesmo que uma versao limite o tamanho da pagina.
    /// </summary>
    public async Task<List<SeerrMedia>> ListAllMediaAsync(PluginConfiguration cfg, CancellationToken ct)
    {
        var all = new List<SeerrMedia>();
        var seen = new HashSet<int>();
        const int take = 250;
        var skip = 0;
        var http = Http(cfg);

        for (var guard = 0; guard < 2000; guard++) // trava contra laco infinito
        {
            using var resp = await http.GetAsync($"media?take={take}&skip={skip}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            ServiceHttp.Check(resp, Svc);
            using var doc = await ServiceHttp.ReadAsync(resp, Svc, ct).ConfigureAwait(false);
            var root = ServiceHttp.RootObject(doc, Svc);

            var got = 0;
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                foreach (var r in results.EnumerateArray())
                {
                    got++;
                    if (Parse(r) is { } m && seen.Add(m.Id)) all.Add(m);
                }

            skip += got;
            int? total = root.TryGetProperty("pageInfo", out var pi) && pi.ValueKind == JsonValueKind.Object ? ServiceHttp.Int(pi, "results") : null;
            if (got == 0 || (total is { } t && skip >= t)) break;
        }

        return all;
    }

    /// <summary>Equivale ao "Clear Data" (apaga o registro E os requests ligados a ele, em cascata).</summary>
    public async Task DeleteMediaAsync(PluginConfiguration cfg, int mediaId, CancellationToken ct)
    {
        var http = Http(cfg);
        using var resp = await http.DeleteAsync($"media/{mediaId}", ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound) ServiceHttp.Check(resp, Svc);
    }

    // ------------------------------------------------------------------ botao "Testar conexao"

    public static async Task<SeerrSyncTestResult> TestAsync(string? url, string? key, CancellationToken ct)
    {
        static SeerrSyncTestResult Fail(string message) => new() { Ok = false, Message = message };

        if (!PluginConfiguration.TryNormalizeUrl(url, out var baseUri))
            return Fail("URL invalida. Use algo como http://localhost:5055");
        if (string.IsNullOrWhiteSpace(key))
            return Fail("Informe a API key do Seerr.");

        using var http = ServiceHttp.Build(new Uri(baseUri, "api/v1/"), key, TimeSpan.FromSeconds(8));
        try
        {
            string? version = null;
            using (var st = await http.GetAsync("status", ct).ConfigureAwait(false))
            {
                if (st.IsSuccessStatusCode && ServiceHttp.IsJson(st))
                {
                    using var sd = await ServiceHttp.ReadAsync(st, Svc, ct).ConfigureAwait(false);
                    if (sd.RootElement.ValueKind == JsonValueKind.Object) version = ServiceHttp.Str(sd.RootElement, "version");
                }
            }

            using var resp = await http.GetAsync("auth/me", ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Fail("API key recusada. Use a API key do administrador (Seerr > Configuracoes > Geral).");
            if (!resp.IsSuccessStatusCode)
                return Fail($"O endereco respondeu {(int)resp.StatusCode}. Confira a URL do Seerr.");
            if (!ServiceHttp.IsJson(resp))
                return Fail("O endereco respondeu, mas nao parece ser o Seerr (resposta nao e JSON).");

            using var doc = await ServiceHttp.ReadAsync(resp, Svc, ct).ConfigureAwait(false);
            var root = ServiceHttp.RootObject(doc, Svc);
            var who = ServiceHttp.Str(root, "displayName") ?? ServiceHttp.Str(root, "username") ?? ServiceHttp.Str(root, "email") ?? "usuario";

            // Permission: ADMIN = 2, MANAGE_REQUESTS = 16 (apagar midia exige um deles).
            if (ServiceHttp.Int(root, "permissions") is { } p && (p & 2) == 0 && (p & 16) == 0)
                return Fail($"API key valida ({who}), mas esse usuario nao e administrador nem gerencia requests.");

            return new SeerrSyncTestResult { Ok = true, Version = version, Message = $"Conectado como {who}." };
        }
        catch (ServicePermanentException ex)
        {
            return Fail(ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("Tempo esgotado ao falar com o Seerr.");
        }
        catch (HttpRequestException ex)
        {
            return Fail($"Nao consegui conectar: {ex.Message}");
        }
    }
}
