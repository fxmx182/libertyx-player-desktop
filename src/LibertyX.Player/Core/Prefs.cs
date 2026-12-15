using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibertyX.Player.Core;

/// <summary>Onde o app guarda as coisas: no Linux pelo padrão XDG (~/.config, ~/.cache); no Windows em
/// %APPDATA%\LibertyX Player e %LOCALAPPDATA%\LibertyX Player\Cache.</summary>
public static class Caminhos
{
    /// <summary>A pasta pessoal de verdade, onde ficam os vídeos. No Snap o $HOME é o da caixinha
    /// (~/snap/libertyx-player/N) e a de verdade vem em $SNAP_REAL_HOME.</summary>
    public static string Home => Environment.GetEnvironmentVariable("SNAP_REAL_HOME") is { Length: > 0 } r ? r : HomeDoApp;

    /// <summary>Onde o app guarda o que é dele (config e cache): no Snap, a pasta da caixinha.</summary>
    private static string HomeDoApp => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Xdg(string var, string padrao) =>
        Environment.GetEnvironmentVariable(var) is { Length: > 0 } v && Path.IsPathRooted(v) ? v : Path.Combine(HomeDoApp, padrao);

    public static string Config => OperatingSystem.IsWindows()
        ? Dir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LibertyX Player"))
        : Dir(Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "libertyx-player"));
    public static string Cache => OperatingSystem.IsWindows()
        ? Dir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LibertyX Player", "Cache"))
        : Dir(Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "libertyx-player"));
    public static string Miniaturas => Dir(Path.Combine(Cache, "miniaturas"));

    /// <summary>A pasta "Vídeos" do usuário, do jeito que o desktop a chama (user-dirs.dirs).</summary>
    public static string? PastaXdg(string chave)
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            var f = Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "user-dirs.dirs");
            // no Flatpak o XDG_CONFIG_HOME é o da caixinha; o do sistema (com "Vídeos", "Downloads"
            // no idioma da pessoa) continua no ~/.config
            if (!File.Exists(f)) f = Path.Combine(Home, ".config", "user-dirs.dirs");
            if (!File.Exists(f)) return null;
            foreach (var l in File.ReadAllLines(f))
                if (l.StartsWith(chave + "="))
                {
                    var v = l[(chave.Length + 1)..].Trim().Trim('"').Replace("$HOME", Home);
                    return v.TrimEnd('/') == Home ? null : v;
                }
        }
        catch { }
        return null;
    }

    public static string Videos => OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        : PastaXdg("XDG_VIDEOS_DIR") ?? Path.Combine(Home, "Videos");
    public static string Imagens => OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        : PastaXdg("XDG_PICTURES_DIR") ?? Path.Combine(Home, "Pictures");
    /// <summary>Downloads do Windows: é uma "pasta conhecida" que a pessoa pode ter mudado de lugar.</summary>
    public static string DownloadsWindows => Win.PastaConhecida(Win.Downloads) ?? Path.Combine(Home, "Downloads");

    private static string Dir(string d) { Directory.CreateDirectory(d); return d; }
}

/// <summary>
/// As preferências, num JSON só (~/.config/libertyx-player/prefs.json). Gravadas a cada mudança —
/// são poucas e pequenas, e o app pode ser fechado de qualquer jeito.
/// </summary>
public sealed class Prefs
{
    public string? Idioma { get; set; }                 // null = o do sistema
    public double? Escala { get; set; }                 // null = automática
    public List<string> Pastas { get; set; } = [];      // além de Vídeos e Downloads
    public List<string> PastasOcultas { get; set; } = [];
    public List<string> RaizesDesligadas { get; set; } = [];   // Vídeos, Downloads ou um disco que não é para procurar
    public List<string> PastasExcluidas { get; set; } = [];    // fora da busca, com as subpastas
    public bool Decodificacao { get; set; } = true;     // hwdec
    public bool RolagemExata { get; set; } = true;      // quadro exato debaixo do mouse ao arrastar
    public int Salto { get; set; } = 10;                // segundos das setas e do clique duplo nas laterais
    public double VelocidadeSegurar { get; set; } = 2;
    public double Volume { get; set; } = 100;
    public bool Aleatorio { get; set; }
    public bool Repetir { get; set; }
    public string Ordem { get; set; } = "nome";         // nome | data | tamanho
    public bool Lista { get; set; }                     // vídeos em lista em vez de grade
    public string? PastaCapturas { get; set; }
    public string? IdiomaAudio { get; set; }            // "por" "eng"… (alang do mpv)
    public string? IdiomaLegenda { get; set; }
    public bool GuiaVisto { get; set; }
    public bool PerguntouPadrao { get; set; }           // "usar como player padrão?" (Linux, só uma vez)
    public double MiniLargura { get; set; } = 480;      // a mini janela abre do tamanho que ficou
    public double MiniAltura { get; set; } = 270;
    public string? IdDoAparelho { get; set; }           // como o Jellyfin/Emby lista este computador
    public int TamanhoDaLegenda { get; set; } = 100;    // % (sub-scale do mpv)
    public Dictionary<string, List<string>> FavoritosIptv { get; set; } = [];  // canais favoritos por conta IPTV
    public Dictionary<string, string> ServidorIptv { get; set; } = [];         // o endereço do Xtream que respondeu por último
    public Dictionary<string, string> GrupoIptv { get; set; } = [];            // o grupo de canais aberto por último
    public bool GuiaEmGrade { get; set; }
    public int AvaliacaoSessoes { get; set; }       // vídeos vistos por 10 min ou até o fim (ver Avaliacao)
    public long? AvaliacaoPrimeira { get; set; }    // a primeira dessas sessões (unix)
    public string? AvaliacaoVersao { get; set; }    // a versão em que a nota já foi pedida                                       // TV ao vivo como guia em grade
    /// <summary>As abas escolhidas entre Início e Ajustes (Ajustes › Barra de abas). Null: Arquivos e Procurar.</summary>
    public List<string>? Abas { get; set; }
    /// <summary>A qualidade de cada conta Jellyfin/Emby, em kbit/s (ver <see cref="Rede.Qualidade"/>); sem a conta, o original.</summary>
    public Dictionary<string, int> Qualidades { get; set; } = [];

    /// <summary>Os vídeos abertos por último, de qualquer origem (ver <see cref="Core.Historico"/>). Null até a 1ª vez.</summary>
    public List<ItemDoHistorico>? Historico { get; set; }

    // Pro (o mesmo modelo do Android: 7 dias de teste contados pelo app, ou a chave LibertyX)
    public long? InicioDoTeste { get; set; }
    public string? Chave { get; set; }

    /// <summary>Onde cada vídeo parou (chave = caminho ou endereço), e quando foi visto.</summary>
    public Dictionary<string, Retomada> Posicoes { get; set; } = [];

    [JsonIgnore] public static Prefs Atual { get; private set; } = Carregar();

    private static string Arquivo => Path.Combine(Caminhos.Config, "prefs.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly Lock Trava = new();

    private static Prefs Carregar()
    {
        try { if (File.Exists(Arquivo)) return JsonSerializer.Deserialize<Prefs>(File.ReadAllText(Arquivo)) ?? new(); }
        catch { }
        return new();
    }

    public void Salvar()
    {
        lock (Trava)
        {
            try
            {
                // poda: os 400 vistos mais recentemente bastam para "continuar assistindo"
                if (Posicoes.Count > 400)
                    foreach (var k in Posicoes.OrderBy(p => p.Value.Quando).Take(Posicoes.Count - 400).Select(p => p.Key).ToList())
                        Posicoes.Remove(k);
                var tmp = Arquivo + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
                File.Move(tmp, Arquivo, true);
            }
            catch { }
        }
    }
}

public sealed class Retomada
{
    public double Posicao { get; set; }
    public double Duracao { get; set; }
    public long Quando { get; set; }
    public string? Titulo { get; set; }
    [JsonIgnore] public double Fracao => Duracao > 0 ? Math.Clamp(Posicao / Duracao, 0, 1) : 0;
}
