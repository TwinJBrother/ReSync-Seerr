using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>Erro que repetir nao resolve (API key recusada, URL errada, resposta que nao e do servico).</summary>
public sealed class ServicePermanentException : Exception
{
    public ServicePermanentException(string message) : base(message) { }
}

/// <summary>Erro passageiro (5xx, 408, 429). Carrega o Retry-After do servico, quando houver.</summary>
public sealed class ServiceTransientException : Exception
{
    public ServiceTransientException(string message, TimeSpan? retryAfter = null) : base(message) => RetryAfter = retryAfter;

    public TimeSpan? RetryAfter { get; }
}

/// <summary>Pecas HTTP/JSON comuns ao Seerr, Radarr e Sonarr (uma unica politica de erros e de conexao).</summary>
internal static class ServiceHttp
{
    public static HttpClient Build(Uri apiBase, string key, TimeSpan timeout)
    {
        // Conexao persistente (keep-alive): o 2o request em diante nao paga TCP/TLS de novo.
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 4
        };

        var client = new HttpClient(handler, disposeHandler: true) { BaseAddress = apiBase, Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", key.Trim());
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>5xx, 408 e 429 sao transitorios; 401/403 e os demais 4xx nao melhoram sozinhos.</summary>
    public static void Check(HttpResponseMessage r, string service)
    {
        if (r.IsSuccessStatusCode) return;
        var code = (int)r.StatusCode;

        if (code is 408 or 429 or >= 500)
        {
            TimeSpan? retryAfter = null;
            var h = r.Headers.RetryAfter;
            if (h is not null)
            {
                var d = h.Delta ?? (h.Date is { } dt ? dt - DateTimeOffset.UtcNow : (TimeSpan?)null);
                if (d is { } v && v > TimeSpan.Zero) retryAfter = v > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : v;
            }

            throw new ServiceTransientException($"{service} respondeu {code}", retryAfter);
        }

        if (code is 401 or 403)
            throw new ServicePermanentException($"{service} respondeu {code}: API key recusada ou sem permissao.");

        throw new ServicePermanentException(
            $"{service} respondeu {code} ({r.ReasonPhrase}). Confira a URL (inclua o caminho base, se houver) e a API key.");
    }

    public static bool IsJson(HttpResponseMessage r) =>
        r.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;

    public static string? Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? Int(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    public static async Task<JsonDocument> ReadAsync(HttpResponseMessage resp, string service, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try
        {
            return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new ServicePermanentException($"A resposta de {service} nao e JSON valido (proxy/login no meio?). Confira a URL.");
        }
    }

    public static JsonElement RootObject(JsonDocument doc, string service)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new ServicePermanentException($"Resposta inesperada de {service} (nao e JSON de objeto). Confira a URL.");
        return doc.RootElement;
    }

    public static string Bool(bool b) => b ? "true" : "false";
}
