using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>Painel > Tarefas Agendadas: "Executar agora" + progresso. Roda sozinha na inicializacao e uma vez por dia.</summary>
public class ReconcileTask : IScheduledTask
{
    private readonly SyncEngine _engine;

    public ReconcileTask(SyncEngine engine) => _engine = engine;

    public string Name => "Sincronizar Seerr com a biblioteca";
    public string Key => "SeerrSyncReconcile";
    public string Description => "Limpa no Seerr as midias cujo item nao existe mais no Jellyfin.";
    public string Category => "Seerr Sync";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var outcome = await _engine.ReconcileAsync(progress, cancellationToken).ConfigureAwait(false);
        if (outcome == SyncOutcome.Retry) _engine.ScheduleReconcile(TimeSpan.FromMinutes(1)); // Seerr fora do ar (ex.: ainda subindo no boot)
        if (outcome == SyncOutcome.Aborted)
            throw new InvalidOperationException("Varredura abortada por seguranca; veja o log do Jellyfin.");
    }

    // Boot cobre o que aconteceu com o servidor desligado; a diaria (04:00) e a rede de seguranca para qualquer
    // evento perdido. Ambas editaveis em Painel > Tarefas Agendadas.
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }
    };
}
