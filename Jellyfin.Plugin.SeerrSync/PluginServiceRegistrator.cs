using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.SeerrSync;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Uma instancia serve ao servico em segundo plano, a tarefa agendada e o sensor de 404.
        serviceCollection.AddSingleton<SyncEngine>();
        serviceCollection.AddSingleton<IHostedService>(sp => sp.GetRequiredService<SyncEngine>());
        serviceCollection.AddSingleton<IStartupFilter, NotFoundSensor>();
    }
}
