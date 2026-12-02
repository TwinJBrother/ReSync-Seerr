using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>
/// Sensor de erro: quando QUALQUER cliente (Moonfin, Wholphin, web...) recebe 404 para /Items/{id},
/// avisa o motor, que confere em segundo plano se o item morreu de verdade e, se sim, limpa so aquele titulo.
/// Roda como IStartupFilter, o mesmo mecanismo que o plugin File Transformation usa.
/// Se o Jellyfin nao aceitar o filtro, so este recurso deixa de funcionar.
/// </summary>
public sealed class NotFoundSensor : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseMiddleware<NotFoundMiddleware>();
        next(app);
    };
}

/// <summary>
/// Custo por requisicao: uma comparacao de status (sem alocar, sem I/O, sem maquina de estado quando o pipeline
/// termina de forma sincrona). Nunca lanca excecao para a resposta.
/// </summary>
public sealed class NotFoundMiddleware
{
    private readonly RequestDelegate _next;

    public NotFoundMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        var task = _next(context);
        if (task.IsCompletedSuccessfully)
        {
            Observe(context);
            return task;
        }

        return AwaitThenObserve(task, context);
    }

    private static async Task AwaitThenObserve(Task task, HttpContext context)
    {
        await task.ConfigureAwait(false);
        Observe(context);
    }

    private static void Observe(HttpContext context)
    {
        if (context.Response.StatusCode != StatusCodes.Status404NotFound) return;

        try
        {
            var engine = SyncEngine.Current;
            if (engine is null) return;

            var path = context.Request.Path.Value;
            if (path is not null && TryItemId(path, out var id))
                engine.OnNotFound(id);
        }
        catch
        {
            // o sensor jamais pode afetar a resposta ao cliente
        }
    }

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
