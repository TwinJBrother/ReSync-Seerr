using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SeerrSync;

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public string SeerrUrl { get; set; } = "http://localhost:5055";
    public string SeerrApiKey { get; set; } = string.Empty;

    /// <summary>Seguro por padrao: so registra no log o que faria.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>Espera apos uma remocao. O Jellyfin emite remove+add quase juntos em renomeacoes/upgrades.</summary>
    public int GraceSeconds { get; set; } = 15;

    /// <summary>Quando um app recebe 404 de um item que nao existe mais, dispara a correcao na hora.</summary>
    public bool HealOn404 { get; set; } = true;

    /// <summary>Teto de limpezas por varredura. Acima disso a varredura aborta.</summary>
    public int MaxDeletesPerRun { get; set; } = 10;

    /// <summary>Disjuntor: mais remocoes que isso em 10 min = suspeita de disco/NAS fora do ar.</summary>
    public int StormThreshold { get; set; } = 25;

    [XmlIgnore]
    public bool Ready =>
        Enabled && !string.IsNullOrWhiteSpace(SeerrApiKey) && Uri.TryCreate(SeerrUrl, UriKind.Absolute, out _);
}
