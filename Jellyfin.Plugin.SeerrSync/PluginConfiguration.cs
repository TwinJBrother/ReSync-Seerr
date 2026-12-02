using System.Text.Json.Serialization;
using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SeerrSync;

/// <summary>Uma instancia do Radarr (filmes) ou do Sonarr (series). Pode haver quantas quiser (ex.: 1080p, 4K, anime).</summary>
public class ArrInstance
{
    public string Name { get; set; } = string.Empty;

    /// <summary>"radarr" ou "sonarr".</summary>
    public string Kind { get; set; } = "radarr";

    public string Url { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    // metodos (e nao propriedades) para nao entrarem na serializacao
    public bool IsKind(string kind) => string.Equals(Kind?.Trim(), kind, StringComparison.OrdinalIgnoreCase);

    public bool TryGetBase(out Uri uri) => PluginConfiguration.TryNormalizeUrl(Url, out uri);

    public bool IsValid() =>
        Enabled && (IsKind("radarr") || IsKind("sonarr")) && TryGetBase(out _) && !string.IsNullOrWhiteSpace(ApiKey);

    public string GetSignature() => string.Concat(Kind?.Trim().ToLowerInvariant(), "|", Url?.Trim(), "|", ApiKey?.Trim());
}

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;

    // ---- Seerr (opcional se houver Radarr/Sonarr configurados) ----
    public string SeerrUrl { get; set; } = "http://localhost:5055";
    public string SeerrApiKey { get; set; } = string.Empty;

    /// <summary>Seguro por padrao: so registra no log o que faria no Seerr.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// Espera apos uma remocao. O Jellyfin emite remove+add quase juntos (mesma passada) em renomeacoes/upgrades;
    /// alem disso, antes de agir, o titulo e conferido de novo na biblioteca (por TMDB/TVDB), entao uma
    /// espera curta e segura. 0 = imediato.
    /// </summary>
    public int GraceSeconds { get; set; } = 3;

    /// <summary>Quando um app recebe 404 de um item que nao existe mais, dispara a correcao na hora (Seerr).</summary>
    public bool HealOn404 { get; set; } = true;

    /// <summary>Teto de limpezas por varredura do Seerr. Acima disso a varredura aborta.</summary>
    public int MaxDeletesPerRun { get; set; } = 10;

    /// <summary>Disjuntor: mais remocoes que isso em 10 min = suspeita de disco/NAS fora do ar.</summary>
    public int StormThreshold { get; set; } = 25;

    // ---- Radarr / Sonarr ----
    public List<ArrInstance> Arrs { get; set; } = new();

    /// <summary>Modo teste proprio do Radarr/Sonarr (remover de la e mais destrutivo que limpar o Seerr).</summary>
    public bool ArrDryRun { get; set; } = true;

    /// <summary>Apaga tambem os arquivos no disco. Padrao false: o Jellyfin acabou de apagar.</summary>
    public bool ArrDeleteFiles { get; set; }

    /// <summary>Adiciona a lista de exclusao (impede listas de importacao de readicionar).</summary>
    public bool ArrAddExclusion { get; set; }

    /// <summary>Nao remove do Radarr/Sonarr se os arquivos de video ainda existem no disco (Jellyfin so "perdeu" o item).</summary>
    public bool ArrKeepIfFilesRemain { get; set; } = true;

    /// <summary>Versao do esquema da configuracao (uso interno, para migracoes).</summary>
    public int SchemaVersion { get; set; }

    // ---- validacao em cache: custo zero nos caminhos quentes (eventos e 404) ----

    private sealed class ReadyCheck
    {
        public ReadyCheck(string? url, string? key, List<ArrInstance>? arrs, bool seerr, bool arr)
        {
            Url = url; Key = key; Arrs = arrs; SeerrReady = seerr; ArrReady = arr;
        }

        public string? Url { get; }
        public string? Key { get; }
        public List<ArrInstance>? Arrs { get; }
        public bool SeerrReady { get; }
        public bool ArrReady { get; }
    }

    private ReadyCheck? _check;

    private ReadyCheck GetCheck()
    {
        var url = SeerrUrl;
        var key = SeerrApiKey;
        var arrs = Arrs;
        var c = _check;
        if (c is null || !ReferenceEquals(c.Url, url) || !ReferenceEquals(c.Key, key) || !ReferenceEquals(c.Arrs, arrs))
        {
            var seerr = TryNormalizeUrl(url, out _) && !string.IsNullOrWhiteSpace(key);
            var arr = false;
            if (arrs is not null)
                foreach (var a in arrs)
                    if (a is not null && a.IsValid()) { arr = true; break; }

            c = new ReadyCheck(url, key, arrs, seerr, arr);
            _check = c;
        }

        return c;
    }

    [XmlIgnore, JsonIgnore]
    public bool SeerrReady => Enabled && GetCheck().SeerrReady;

    [XmlIgnore, JsonIgnore]
    public bool ArrReady => Enabled && GetCheck().ArrReady;

    /// <summary>Ha algo para fazer: Seerr e/ou ao menos uma instancia de Radarr/Sonarr valida.</summary>
    [XmlIgnore, JsonIgnore]
    public bool Ready => SeerrReady || ArrReady;

    /// <summary>Normaliza a URL base (http/https, termina em "/"). Aceita caminho base (ex.: http://host/seerr).</summary>
    public static bool TryNormalizeUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        uri = parsed;
        return true;
    }
}
