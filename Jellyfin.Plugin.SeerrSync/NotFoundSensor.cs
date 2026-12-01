using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>
/// Sensor de erro: quando QUALQUER cliente (Moonfin, Wholphin, web...) recebe 404 para /Items/{id},
/// avisa o motor, que confere em segundo plano se o item morreu de verdade e, se sim, dispara a correcao em ~2s.
/// Custo por requisicao: uma comparacao de status. Nunca faz I/O nem lanca excecao para a resposta.
/// Roda como IStartupFilter, o mesmo mecanismo que o plugin File Transformation 3.0 usa no Jellyfin 12.
/// Se o Jellyfin nao aceitar o filtro, so este recurso deixa de funcionar.
/// </summary>
public sealed class NotFoundSensor : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (ctx, nxt) =>
        {
            await nxt().ConfigureAwait(false);
            if (ctx.Response.StatusCode != StatusCodes.Status404NotFound) return;

            try
            {
                var path = ctx.Request.Path.Value;
                if (path is not null && TryItemId(path, out var id))
                    SyncEngine.Current?.OnNotFound(id);
            }
            catch
            {
                // o sensor jamais pode afetar a resposta ao cliente
            }
        });
        next(app);
    };

    /// <summary>Extrai o GUID de ".../Items/{guid}[/...]" (com ou sem prefixo de base URL e com ou sem /Users/{id}).</summary>
    private static bool TryItemId(string path, out Guid id)
    {
        id = default;
        var i = path.LastIndexOf("/Items/", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return false;
        var s = path.AsSpan(i + 7);
        var j = s.IndexOf('/');
        if (j >= 0) s = s[..j];
        return Guid.TryParse(s, out id);
    }
}
