using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LibertyX.Player.Core;
using LibertyX.Player.Mpv;
using LibertyX.Player.Rede;
using static LibertyX.Player.Core.Textos;

namespace LibertyX.Player.Views;

/// <summary>
/// O player. A interface conversa com o <see cref="MpvCore"/> e nunca com o vídeo direto — como
/// no Android (VlcEngine) e no iPhone (PlaybackEngine): os gestos são a cara do app.
///
/// No desktop os gestos do MX Player viram mouse: arrastar o vídeo para os lados rola com o quadro
/// exato debaixo do ponteiro, arrastar para cima/baixo mexe no volume (direita) ou no brilho
/// (esquerda), segurar acelera, a roda mexe no volume. Clique pausa, clique duplo é tela cheia.
/// </summary>
public sealed class PlayerView : Grid
{
    private readonly MpvCore _mpv;
    private Control _video;
    private readonly Action<MpvEvento> _aoEvento;
    private readonly Action _aoQuebrar;
    private readonly Border _cortina, _escuro, _hud, _topo, _baixo, _painel, _retomar, _carregando;
    private readonly TextBlock _hudTexto, _titulo, _tempo, _total, _carregandoTexto;
    private readonly BarraDeTempo _barra;
    private readonly Button _play, _telaCheia, _mudo, _voltar, _botaoVelocidade;
    private readonly Slider _volume;
    private readonly DispatcherTimer _esconder, _hudTimer, _salvarTimer;
    private IDisposable? _dormir;
    private DateTime? _dormirAte;
    private bool _dormirNoFim;

    private List<Midia> _fila = [];
    private int _indice;
    private Midia? _atual;
    private double _pos, _dur;
    private bool _pausado, _fim, _abrindo, _soltandoBusca, _volumeDoMpv;
    private long _volumeMexido;
    private double _escurecer;
    private string _trilhasJson = "[]";
    private readonly Random _sorte = new();
    /// <summary>Quem escolheu a legenda no menu manda nela até o vídeo trocar.</summary>
    private bool _legendaDoUsuario;
    /// <summary>O áudio e a legenda escolhidos na página do Jellyfin, à espera de as faixas aparecerem.</summary>
    private EscolhaDeFaixas.Pedido? _pedido;
    /// <summary>Abertura, créditos e recapitulação marcados no Jellyfin (ver <see cref="ServidorDeMidia.Segmentos"/>).</summary>
    private List<ServidorDeMidia.Segmento> _segmentos = [];
    /// <summary>As marcações que o servidor mandou (plugin): quando existem, mandam no "Pular".</summary>
    private List<ServidorDeMidia.Segmento> _segmentosDoServidor = [];
    /// <summary>Os capítulos do vídeo: do mpv (o arquivo) ou, na versão convertida, do servidor.</summary>
    private List<ServidorDeMidia.Capitulo> _capitulos = [];
    /// <summary>Reaberturas por queda da leitura: no máximo duas seguidas por vídeo, em 2 minutos.</summary>
    private (string endereco, long quando, int vezes)? _reaberturas;
    /// <summary>Tentativas de abrir o canal de IPTV atual: (endereço, desde quando, quantas).</summary>
    private (string endereco, long desde, int vezes)? _tentativasDoCanal;
    /// <summary>O canal tem este prazo para começar antes de uma nova tentativa.</summary>
    private IDisposable? _vigiaDoCanal;
    private const int PrazoDoCanalMs = 12_000;
    private ServidorDeMidia.Segmento? _segmentoNaTela;
    private readonly Button _pular;
    private readonly Border _ajuste;
    /// <summary>O vídeo atual já passou por <see cref="Encerrar"/>; volta a false a cada vídeo.</summary>
    private bool _encerrado;
    /// <summary>Quando o vídeo atual começou a tocar: o tempo no player conta para o pedido de nota (<see cref="Avaliacao"/>).</summary>
    private DateTime _inicioDaSessao;

    /// <summary>"Forced", "Forçada", "Forzados", "Forcée": é como os arquivos marcam a legenda forçada.</summary>
    private static readonly Regex Forcada = new(@"(?i)(^|[^\p{L}])(forced|for[çcz]ad[oa]s?|forcée?s?)([^\p{L}]|$)");
    /// <summary>S01E02, 1x02: nome de episódio.</summary>
    private static readonly Regex Episodio = new(@"(?i)(\bS\d{1,2}\s?E\d{1,3}\b|\b\d{1,2}x\d{2,3}\b)");

    /// <summary>Volta à biblioteca.</summary>
    public event Action? Fechou;
    public event Action? AlternarTelaCheia;
    public event Action? AlternarMiniJanela;
    public event Action<string>? TituloMudou;
    /// <summary>A porta dos recursos Pro: devolve falso (e mostra a tela do Pro) se estiver travado.</summary>
    public Func<Pro.Recurso, bool> Exigir { get; set; } = _ => true;
    public Func<TopLevel?> Janela { get; set; } = () => null;
    public bool TelaCheia { get; set; }
    public bool Mini { get; set; }
    public bool Tocando => _atual != null;

    public PlayerView(MpvCore mpv)
    {
        _mpv = mpv;
        Background = Brushes.Black;
        ClipToBounds = true;
        Focusable = true;

        // ── o vídeo ──
        // Windows com ANGLE (o padrão) sem textura compartilhada: o OpenGL quebraria no meio e congelaria a janela
        bool semGl = Environment.GetEnvironmentVariable("LIBERTYX_SW") == "1" || MpvGlView.Quebrado != null
            || (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LIBERTYX_GL") != "wgl" && !Win.TexturaCompartilhada());
        if (semGl) { _video = new MpvSwView { Core = mpv }; _videoPronto = true; }
        else
        {
            var gl = new MpvGlView { Core = mpv };
            gl.Pronto += VideoPronto;
            _video = gl;
        }
        Children.Add(_video);
        // o OpenGL guarda o último quadro desenhado: sem isto, o vídeo anterior pisca na tela até o
        // novo ter imagem
        _cortina = new Border { Background = Brushes.Black, IsHitTestVisible = false };
        Children.Add(_cortina);
        _escuro = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
        Children.Add(_escuro);

        // ── o que fica por cima: a área dos gestos ──
        var gestos = new Border { Background = Brushes.Transparent };
        gestos.PointerPressed += GestoInicio;
        gestos.PointerMoved += GestoMove;
        gestos.PointerReleased += GestoFim;
        gestos.PointerWheelChanged += Roda;
        Children.Add(gestos);

        // ── carregando ──
        _carregandoTexto = Ui.Texto("", 14, FontWeight.SemiBold);
        _carregandoTexto.TextAlignment = TextAlignment.Center;
        _carregando = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, IsVisible = false,
            Child = Ui.Pilha(14, Orientation.Vertical, new ProgressBar { IsIndeterminate = true, Width = 160 }, _carregandoTexto),
        };
        Children.Add(_carregando);

        // ── o balão (volume, +10 s, 2×…) ──
        _hudTexto = Ui.Texto("", 22, FontWeight.Bold);
        _hudTexto.TextAlignment = TextAlignment.Center;
        _hud = new Border
        {
            Classes = { "vidroplayer" }, Padding = new Thickness(22, 12), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 90, 0, 0), IsHitTestVisible = false, Opacity = 0,
            Child = _hudTexto,
            Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) }],
        };
        Children.Add(_hud);

        // ── barra de cima ──
        _titulo = Ui.Linha("", 16, FontWeight.Bold);
        _titulo.VerticalAlignment = VerticalAlignment.Center;
        var topoGrade = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(12, 10) };
        // na mini janela, o mesmo canto volta à janela grande com o vídeo tocando — não fecha o vídeo
        _voltar = Ui.BotaoIcone(Icones.Voltar, S("Voltar à biblioteca (Esc)"), () => { if (Mini) AlternarMiniJanela?.Invoke(); else Fechar(); });
        topoGrade.Children.Add(_voltar);
        Grid.SetColumn(_titulo, 1);
        _titulo.Margin = new Thickness(10, 0);
        topoGrade.Children.Add(_titulo);
        var direita = Ui.Pilha(2, Orientation.Horizontal,
            Ui.BotaoIcone(Icones.Audio, S("Faixa de áudio (A)"), () => MostrarTrilhas("audio")),
            Ui.BotaoIcone(Icones.Legenda, S("Legendas (V)"), () => MostrarTrilhas("sub")),
            Ui.BotaoIcone(Icones.Mais, S("Mais opções"), MostrarMenu));
        Grid.SetColumn(direita, 2);
        topoGrade.Children.Add(direita);
        _topo = new Border
        {
            VerticalAlignment = VerticalAlignment.Top, Child = topoGrade,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#CC000000"), 0), new GradientStop(Colors.Transparent, 1) },
            },
        };
        Children.Add(_topo);

        // ── barra de baixo ──
        _barra = new BarraDeTempo();
        _barra.Arrastou += f => Rolar(f * _dur, true);
        _barra.Soltou += f => { Rolar(f * _dur, false); };
        _barra.Sobrevoou += f => { if (f is { } x && !_barra.Arrastando && _dur > 0) Hud(Tempo(x * _dur), 900); };
        _tempo = Ui.Linha("0:00", 13, FontWeight.SemiBold);
        _total = Ui.Linha("0:00", 13, FontWeight.SemiBold, "apagado");
        _play = Ui.Botao(null, Icones.Play, "playgrande", AlternarPausa, 26);
        ToolTip.SetTip(_play, S("Tocar / pausar (Espaço)"));
        _telaCheia = Ui.BotaoIcone(Icones.TelaCheia, S("Tela cheia (F)"), () => AlternarTelaCheia?.Invoke());
        _mudo = Ui.BotaoIcone(Icones.Volume, S("Sem som (M)"), () => _mpv.Command("cycle", "mute"));
        _volume = new Slider { Minimum = 0, Maximum = 150, Width = 110, VerticalAlignment = VerticalAlignment.Center, Value = Prefs.Atual.Volume };
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty || _volumeDoMpv) return;
            _volumeMexido = Environment.TickCount64;
            _mpv.SetDoubleAsync("volume", _volume.Value);
        };

        var linhaTempo = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(14, 0) };
        _tempo.VerticalAlignment = _total.VerticalAlignment = VerticalAlignment.Center;
        linhaTempo.Children.Add(_tempo);
        Grid.SetColumn(_barra, 1); _barra.Margin = new Thickness(10, 0);
        linhaTempo.Children.Add(_barra);
        Grid.SetColumn(_total, 2);
        linhaTempo.Children.Add(_total);

        var esquerda = Ui.Pilha(4, Orientation.Horizontal,
            Ui.BotaoIcone(Icones.Anterior, S("Anterior (P)"), () => Pular(-1)),
            Ui.BotaoIcone(Icones.Retroceder, S("Voltar (←)"), () => Saltar(-Prefs.Atual.Salto)),
            _play,
            Ui.BotaoIcone(Icones.Avancar, S("Avançar (→)"), () => Saltar(Prefs.Atual.Salto)),
            Ui.BotaoIcone(Icones.Proximo, S("Próximo (N)"), () => Pular(1)),
            new Border { Width = 10 }, _mudo, _volume);
        esquerda.VerticalAlignment = VerticalAlignment.Center;
        _botaoVelocidade = Ui.BotaoIcone(Icones.Velocidade, S("Velocidade"), MostrarVelocidade);
        var dir = Ui.Pilha(2, Orientation.Horizontal,
            _botaoVelocidade,
            Ui.BotaoIcone(Icones.Janela, S("Mini janela"), () => { if (Exigir(Pro.Recurso.Janela)) AlternarMiniJanela?.Invoke(); }),
            _telaCheia);
        dir.VerticalAlignment = VerticalAlignment.Center;
        var linhaBotoes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 2, 10, 12) };
        linhaBotoes.Children.Add(esquerda);
        Grid.SetColumn(dir, 1);
        linhaBotoes.Children.Add(dir);
        _baixo = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(0, 30, 0, 0),
            Child = Ui.Pilha(0, Orientation.Vertical, linhaTempo, linhaBotoes),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Colors.Transparent, 0), new GradientStop(Color.Parse("#D9000000"), 1) },
            },
        };
        Children.Add(_baixo);

        // ── continuar de onde parou ──
        _retomar = new Border
        {
            Classes = { "vidroplayer" }, Padding = new Thickness(20, 16), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
        };
        Children.Add(_retomar);

        // ── painel lateral (menu, faixas) ──
        _painel = new Border
        {
            Classes = { "vidroplayer" }, Width = 330, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 64, 12, 110),
            Padding = new Thickness(8), IsVisible = false, VerticalAlignment = VerticalAlignment.Top,
        };
        Children.Add(_painel);

        // ── pular abertura (Jellyfin): o botão claro no canto, como no app dele e nos de streaming ──
        _pular = new Button
        {
            Classes = { "pular" }, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 28, 120), IsVisible = false,
        };
        _pular.Click += (_, _) => PularSegmento();
        Children.Add(_pular);

        // ── barra do atraso e do tamanho da legenda, no alto ──
        _ajuste = new Border
        {
            Classes = { "vidroplayer" }, MaxWidth = 540, Padding = new Thickness(18, 12), HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 70, 16, 0), IsVisible = false,
        };
        Children.Add(_ajuste);

        _esconder = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _esconder.Tick += (_, _) => { _esconder.Stop(); MostrarControles(false); };
        _hudTimer = new DispatcherTimer();
        _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); _hud.Opacity = 0; };
        _salvarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _salvarTimer.Tick += (_, _) => SalvarPosicao();

        PointerMoved += (_, e) =>
        {
            Mexeu();
            if (Mini) Cursor = Beirada(e.GetPosition(this)) is { } b ? Cursores[b] : null;
        };
        // a mini janela não tem borda do sistema: as beiradas redimensionam (antes de qualquer botão ou gesto)
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!Mini || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Beirada(e.GetPosition(this)) is not { } b) return;
            (Janela() as Window)?.BeginResizeDrag(b, e);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) => ConferirVideo();
        // (o OpenGL pode quebrar depois de abrir: a troca vale mesmo com Iniciou)
        _aoQuebrar = () => Dispatcher.UIThread.Post(() => { if (_video is MpvGlView g) TrocarPorSoftware(g); });
        MpvGlView.AoQuebrar += _aoQuebrar;
        _aoEvento = e => Dispatcher.UIThread.Post(() => AoEvento(e));
        _mpv.Evento += _aoEvento;
        // o que o mpv avisou antes desta tela existir
        Propriedade("pause", _mpv.GetFlag("pause") ?? true);
        Propriedade("mute", _mpv.GetFlag("mute") ?? false);
    }

    /// <summary>Solta o mpv (a janela é remontada ao trocar o idioma).</summary>
    public void Desligar()
    {
        _mpv.Evento -= _aoEvento;
        MpvGlView.AoQuebrar -= _aoQuebrar;
        if (_video is MpvGlView gl) gl.Liberar();
        if (_video is MpvSwView sw) sw.Liberar();
    }

    /// <summary>
    /// Sem OpenGL (máquina virtual sem aceleração, driver quebrado) o controle de vídeo nunca abre:
    /// troca pelo que desenha na memória, para o filme aparecer de qualquer jeito.
    /// </summary>
    private void ConferirVideo()
    {
        if (_video is not MpvGlView gl || gl.Iniciou) return;
        DispatcherTimer.RunOnce(() =>
        {
            if (_video is not MpvGlView g || g.Iniciou) return;
            TrocarPorSoftware(g);
        }, TimeSpan.FromMilliseconds(1500));
    }

    private void TrocarPorSoftware(MpvGlView g)
    {
        var motivo = g.Falha ?? MpvGlView.Quebrado;
        Diario.Escrever("OpenGL não abriu" + (motivo != null ? $" ({motivo})" : "") + ": vídeo por software");
        g.Liberar();
        int i = Children.IndexOf(g);
        Children.RemoveAt(i);
        _video = new MpvSwView { Core = _mpv };
        Children.Insert(i, _video);
        if (_esperando != null) { VideoPronto(); return; }
        _videoPronto = true;
        // com um vídeo já aberto sem imagem, reabre no mesmo ponto
        if (_atual != null)
        {
            _mpv.SetString("start", _pos.ToString("0.###", CultureInfo.InvariantCulture));
            Carregar(_atual);
        }
    }

    /// <summary>
    /// Entrega o vídeo ao mpv. WebDAV e Jellyfin/Emby viram a URL de verdade só aqui, com a senha no
    /// cabeçalho — o endereço do app, que fica no histórico e nas marcas, não leva segredo nenhum.
    /// </summary>
    private void Carregar(Midia m)
    {
        var (url, cabecalho) = Contas.ParaMpv(m.Endereco);
        _mpv.SetString("http-header-fields", cabecalho ?? "");
        _mpv.Command("loadfile", url, "replace");
    }

    /// <summary>As opções e propriedades que o player observa (uma vez, ao criar o mpv).</summary>
    public static Dictionary<string, string> Opcoes()
    {
        var p = Prefs.Atual;
        string lang = Textos.Idioma switch { "pt" => "pt,por,pob,pt-BR", "es" => "es,spa,es-419", "ja" => "ja,jpn", _ => "en,eng" };
        return new()
        {
            ["config"] = "no", ["terminal"] = "no", ["osc"] = "no", ["input-default-bindings"] = "no", ["input-vo-keyboard"] = "no",
            ["vo"] = "libmpv", ["gpu-sw"] = "yes", ["hwdec"] = p.Decodificacao ? "auto-safe" : "no", ["keep-open"] = "yes", ["keep-open-pause"] = "no", ["idle"] = "yes",
            ["hr-seek"] = "yes", ["hr-seek-framedrop"] = "no", ["sub-auto"] = "fuzzy", ["volume-max"] = "150",
            ["volume"] = p.Volume.ToString(CultureInfo.InvariantCulture), ["cache"] = "yes", ["demuxer-max-bytes"] = "150MiB",
            ["demuxer-readahead-secs"] = "20", ["alang"] = p.IdiomaAudio ?? lang, ["slang"] = p.IdiomaLegenda ?? lang,
            ["screenshot-format"] = "png", ["screenshot-high-bit-depth"] = "no", ["audio-client-name"] = "LibertyX Player",
            ["title"] = "LibertyX Player", ["user-agent"] = "LibertyX Player", ["ytdl"] = "yes", ["msg-level"] = "all=warn",
            ["sub-font"] = "Manrope", ["sub-font-size"] = "44", ["sub-border-size"] = "2.5",
            ["sub-scale"] = (p.TamanhoDaLegenda / 100.0).ToString(CultureInfo.InvariantCulture),
            // a legenda fica dentro do vídeo, não na faixa preta (ver LegendaNoQuadro)
            ["sub-use-margins"] = "no",
        };
    }

    /// <summary>Uma vez por mpv (a janela pode ser remontada; o mpv não).</summary>
    public static void Observar(MpvCore _mpv)
    {
        _mpv.Observar("time-pos", LibMpv.Format.Double);
        _mpv.Observar("duration", LibMpv.Format.Double);
        _mpv.Observar("pause", LibMpv.Format.Flag);
        _mpv.Observar("eof-reached", LibMpv.Format.Flag);
        _mpv.Observar("volume", LibMpv.Format.Double);
        _mpv.Observar("mute", LibMpv.Format.Flag);
        _mpv.Observar("speed", LibMpv.Format.Double);
        _mpv.Observar("track-list", LibMpv.Format.String);
        _mpv.Observar("demuxer-cache-time", LibMpv.Format.Double);
        _mpv.Observar("paused-for-cache", LibMpv.Format.Flag);
        _mpv.Observar("media-title", LibMpv.Format.String);
        _mpv.Observar("chapter-list", LibMpv.Format.String);
        _mpv.IniciarEventos();
    }

    // ───────── abrir ─────────

    /// <summary>Toca <paramref name="fila"/> a partir de <paramref name="indice"/>; a fila é a pasta (próximo/anterior).</summary>
    public void Tocar(List<Midia> fila, int indice)
    {
        Encerrar();
        _fila = fila;
        _indice = Math.Clamp(indice, 0, Math.Max(0, fila.Count - 1));
        if (_fila.Count == 0) return;
        Abrir(_fila[_indice]);
    }

    private bool _videoPronto;
    /// <summary>O arquivo da vez já abriu: o próximo "pronto" do mpv é dele, não do anterior.</summary>
    private bool _cortinaAbre;
    private Midia? _esperando;

    private void VideoPronto()
    {
        _videoPronto = true;
        if (_esperando is { } m) { _esperando = null; Abrir(m); }
    }

    private void Abrir(Midia m)
    {
        // aberto pela linha de comando, o arquivo chega antes de o OpenGL abrir: espera
        if (!_videoPronto) { _esperando = m; _atual = m; _titulo.Text = m.Titulo; Carregando(S("Abrindo…")); return; }
        _atual = m;
        _pos = 0; _dur = Miniaturas.Duracao(m) ?? 0; _fim = false; _abrindo = true;
        _encerrado = false; _legendaDoUsuario = false;
        _inicioDaSessao = DateTime.UtcNow;
        _ajuste.IsVisible = false;
        // da página do Jellyfin: as faixas escolhidas e o "Continuar"/"Do início" — sem perguntar de novo
        _pedido = EscolhaDeFaixas.Consumir(m.Endereco);
        if (_pedido?.Legenda is EscolhaDeFaixas.Legenda.Desligada) _legendaDoUsuario = true;
        var escolha = EscolhaDeFaixas.ConsumirInicio(m.Endereco);
        if (escolha == EscolhaDeFaixas.Inicio.DoComeco) Prefs.Atual.Posicoes.Remove(m.Endereco);
        _cortina.IsVisible = true; _cortinaAbre = false;
        if (!m.AoVivo) Historico.Registrar(m);
        _titulo.Text = m.Titulo;
        TituloMudou?.Invoke(m.Titulo);
        _barra.Fracao = 0; _barra.Cache = 0;
        _retomar.IsVisible = false;
        _painel.IsVisible = false;
        Carregando(m.Origem == Origem.Arquivo ? null : S("Conectando…"));
        double inicio = 0;
        if (Prefs.Atual.Posicoes.TryGetValue(m.Endereco, out var r) && r.Posicao > 10 && (r.Duracao <= 0 || r.Posicao < r.Duracao - 20))
            inicio = r.Posicao;
        bool perguntar = inicio > 0 && escolha != EscolhaDeFaixas.Inicio.Continuar;
        _mpv.SetString("start", inicio > 0 ? inicio.ToString("0.###", CultureInfo.InvariantCulture) : "none");
        _mpv.SetFlag("pause", perguntar);
        Propriedade("pause", perguntar);
        _mpv.SetString("loop-file", Prefs.Atual.Repetir ? "inf" : "no");
        // a faixa escolhida no vídeo anterior não vale para este; a legenda começa desligada e a regra
        // da legenda forçada decide (ver AplicarRegraDaLegenda)
        _mpv.SetString("aid", "auto");
        _mpv.SetString("sid", "no");
        Carregar(m);
        if (m.DaRede && !m.AoVivo) BuscarLegendasAoLado(m);
        _capitulos = []; _segmentosDoServidor = []; _segmentos = []; _barra.Marcas = [];
        // TV ao vivo não tem velocidade nem para onde pular
        _botaoVelocidade.IsVisible = !m.AoVivo;
        VigiarCanal(m);
        if (!m.AoVivo) CarregarSegmentos(m); else MostrarPulo(null);
        CompletarFila(m);
        Diario.Escrever($"abrir {m.Origem} {(m.DaRede ? m.Titulo : Path.GetFileName(m.Endereco))}" + (inicio > 0 ? $" em {Tempo(inicio)}" : ""));
        if (perguntar) PerguntarRetomada(inicio);
        _salvarTimer.Start();
        Mexeu();
        Focus();
    }

    private void Carregando(string? texto)
    {
        _carregando.IsVisible = texto != null || _abrindo;
        _carregandoTexto.Text = texto ?? "";
    }

    private void PerguntarRetomada(double pos)
    {
        var continuar = Ui.Botao(F("Continuar de {0}", Tempo(pos)), Icones.Play, "ouro", () => { _retomar.IsVisible = false; _mpv.SetFlag("pause", false); });
        var inicio = Ui.Botao(S("Do início"), null, "vidro", () =>
        {
            _retomar.IsVisible = false;
            _mpv.Command("seek", "0", "absolute+exact");
            _mpv.SetFlag("pause", false);
        });
        _retomar.Child = Ui.Pilha(14, Orientation.Vertical,
            Ui.Texto(S("Continuar de onde parou?"), 17, FontWeight.Bold),
            Ui.Pilha(10, Orientation.Horizontal, continuar, inicio));
        _retomar.IsVisible = true;
        Dispatcher.UIThread.Post(() => continuar.Focus(), DispatcherPriority.Input);
    }

    // ───────── eventos do mpv ─────────

    private void AoEvento(MpvEvento e)
    {
        switch (e)
        {
            case MpvEvento.ArquivoAberto:
                _cortinaAbre = true;
                _abrindo = false;
                Carregando(null);
                // o botão segue o mpv de verdade: um "pause" que liga e desliga entre dois avisos não
                // gera evento, e o botão podia mostrar tocando com o vídeo parado
                if (_mpv.GetFlag("pause") is bool pausa) Propriedade("pause", pausa);
                if (_atual != null) AvisoAoServidor.Comecou(_atual, _mpv.GetDouble("time-pos") ?? 0);
                break;
            // o primeiro quadro do vídeo novo está pronto; espera ele chegar à tela antes de mostrar
            case MpvEvento.Pronto when _cortinaAbre && _cortina.IsVisible:
                DispatcherTimer.RunOnce(() => { if (_cortinaAbre) _cortina.IsVisible = false; }, TimeSpan.FromMilliseconds(60));
                break;
            // canal de IPTV que não abriu ou caiu: confere o endereço do provedor e abre de novo
            case MpvEvento.Fim f when f.Motivo == LibMpv.EndFileReason.Error && ReabrirCanal():
                break;
            // a leitura caiu no meio do filme (servidor que fechou a conexão, Wi-Fi que piscou): reabre no ponto
            case MpvEvento.Fim f when f.Motivo == LibMpv.EndFileReason.Error && !_abrindo && ReabrirSeALeituraCaiu():
                break;
            case MpvEvento.Fim f when f.Motivo == LibMpv.EndFileReason.Error:
                _abrindo = false;
                Carregando(null);
                Hud(S("Não consegui abrir este vídeo.") + (f.Erro != null ? "\n" + f.Erro : ""), 5000);
                Diario.Escrever($"falha ao abrir {_atual?.Endereco}: {f.Erro}");
                break;
            // os avisos também: é o que veio logo antes de um vídeo não abrir ou travar
            // (menos o teste da aceleração de vídeo, que avisa a cada vídeo quando a placa não serve e o mpv cai para o processador)
            case MpvEvento.Log l when (l.Nivel is "error" or "fatal" or "warn" && !RuidoDaAceleracao(l)) || Environment.GetEnvironmentVariable("LIBERTYX_LOG") == "1":
                Diario.Escrever($"mpv [{l.Prefixo}] {l.Texto}");
                break;
            case MpvEvento.Propriedade p:
                Propriedade(p.Nome, p.Valor);
                break;
        }
    }

    private static bool RuidoDaAceleracao(MpvEvento.Log l) =>
        l.Prefixo is "ffmpeg/video" or "vd" && (l.Texto.Contains("hwaccel", StringComparison.OrdinalIgnoreCase) || l.Texto.Contains("no frame!")
            || l.Texto.Contains("Hardware is lacking") || l.Texto.Contains("Failed setup for format"));

    private void Propriedade(string nome, object? v)
    {
        switch (nome)
        {
            case "time-pos" when v is double t:
                _pos = t;
                if (!_barra.Arrastando && !_soltandoBusca) _barra.Fracao = _dur > 0 ? t / _dur : 0;
                _tempo.Text = Tempo(t);
                AvisoAoServidor.Andou(t, _pausado);
                AtualizarPulo(t);
                break;
            case "duration" when v is double d:
                _dur = d;
                _total.Text = Tempo(d);
                AplicarCapitulos();
                break;
            case "chapter-list" when v is string cj:
                var doArquivo = LerCapitulos(cj);
                // a versão convertida não traz capítulos: os do servidor, se vieram, ficam
                if (doArquivo.Count > 0 || _atual?.Origem != Origem.Servidor) { _capitulos = doArquivo; AplicarCapitulos(); }
                break;
            case "pause" when v is bool b:
                _pausado = b;
                ((PathIcon)_play.Content!).Data = StreamGeometry.Parse(b ? Icones.Play : Icones.Pausa);
                Inibir(!b);
                AvisoAoServidor.Andou(_pos, b);
                if (b) MostrarControles(true); else Mexeu();
                break;
            case "eof-reached" when v is bool b:
                // "fim" longe do fim, num vídeo pela rede, é a leitura que caiu: reabre no mesmo ponto
                // canal de TV não acaba: "fim" é o provedor que fechou a conexão
                if (b && !_fim && !ReabrirCanal() && !ReabrirSeALeituraCaiu()) { _fim = true; ChegouAoFim(); }
                else if (!b) _fim = false;
                break;
            case "volume" when v is double vol:
                Prefs.Atual.Volume = vol;
                // arrastando a barra, o mpv ainda devolve os valores de antes: eles não podem puxar a barra de
                // volta (nem voltar ao mpv) — era o vai e volta que prendia a interface
                if (Environment.TickCount64 - _volumeMexido < 500 || Math.Abs(_volume.Value - vol) <= 0.5) break;
                _volumeDoMpv = true;
                _volume.Value = vol;
                _volumeDoMpv = false;
                break;
            case "mute" when v is bool m:
                ((PathIcon)_mudo.Content!).Data = StreamGeometry.Parse(m ? Icones.Mudo : Icones.Volume);
                break;
            case "track-list" when v is string j:
                _trilhasJson = j;
                AplicarPedidoDeFaixas();
                AplicarRegraDaLegenda();
                break;
            case "demuxer-cache-time" when v is double c:
                _barra.Cache = _dur > 0 ? c / _dur : 0;
                break;
            case "paused-for-cache" when v is bool pc:
                Carregando(pc ? S("Carregando…") : null);
                break;
        }
    }

    /// <summary>
    /// O mpv não pausa sozinho no fim (keep-open-pause=no): a pausa dele chegava atrasada, já no
    /// vídeo seguinte, que abria parado em 0:00 com o botão mostrando tocando. Quem pausa é este
    /// método, e só quando não há o que tocar depois.
    /// </summary>
    private void ChegouAoFim()
    {
        Encerrar(acabou: true);
        if (_dormirNoFim) { _dormirNoFim = false; Parar(); Hud(S("Bom descanso"), 2500); return; }
        if (Prefs.Atual.Repetir) return;   // o loop-file cuida
        if (Prefs.Atual.Aleatorio && _fila.Count > 1) { _indice = (_indice + 1 + _sorte.Next(_fila.Count - 1)) % _fila.Count; Abrir(_fila[_indice]); }
        else if (_indice + 1 < _fila.Count) { _indice++; Abrir(_fila[_indice]); }
        else { Parar(); MostrarControles(true); }

        void Parar() { _mpv.SetFlag("pause", true); Propriedade("pause", true); }
    }

    // ───────── comandos ─────────

    public void AlternarPausa()
    {
        if (_retomar.IsVisible) { _retomar.IsVisible = false; _mpv.SetFlag("pause", false); return; }
        if (_fim) { _mpv.Command("seek", "0", "absolute"); _mpv.SetFlag("pause", false); return; }
        _mpv.Command("cycle", "pause");
    }

    public void Saltar(double s)
    {
        if (_atual?.AoVivo == true) return;
        _mpv.Command("seek", s.ToString(CultureInfo.InvariantCulture), "relative+exact");
        Hud((s > 0 ? "+" : "−") + F("{0} s", Math.Abs(s)), 700);
    }

    /// <summary>Busca para <paramref name="t"/>; arrastando, sem esperar (o mpv junta as buscas acumuladas).</summary>
    private void Rolar(double t, bool arrastando)
    {
        if (_dur <= 0) return;
        t = Math.Clamp(t, 0, _dur);
        string modo = arrastando && !Prefs.Atual.RolagemExata ? "absolute+keyframes" : "absolute+exact";
        _mpv.CommandAsync("seek", t.ToString("0.###", CultureInfo.InvariantCulture), modo);
        _tempo.Text = Tempo(t);
        if (arrastando) Hud(Tempo(t), 900);
        else
        {
            // segura a barra no lugar soltado até o mpv chegar lá (senão ela pisca para trás)
            _soltandoBusca = true;
            _barra.Fracao = t / _dur;
            DispatcherTimer.RunOnce(() => _soltandoBusca = false, TimeSpan.FromMilliseconds(400));
        }
    }

    public void Pular(int direcao)
    {
        if (_fila.Count == 0) return;
        if (direcao < 0 && _pos > 5 && _atual?.AoVivo != true) { _mpv.Command("seek", "0", "absolute"); return; }
        int novo = Prefs.Atual.Aleatorio && _fila.Count > 1 ? _sorte.Next(_fila.Count) : _indice + direcao;
        if (novo < 0 || novo >= _fila.Count) { Hud(direcao > 0 ? S("Este é o último") : S("Este é o primeiro"), 1200); return; }
        Encerrar();
        _indice = novo;
        Abrir(_fila[_indice]);
    }

    public void Volume(double delta)
    {
        double v = Math.Clamp((_mpv.GetDouble("volume") ?? 100) + delta, 0, 150);
        _mpv.SetDouble("volume", v);
        _mpv.SetFlag("mute", false);
        Hud(F("Volume {0}%", Math.Round(v)), 800);
    }

    public void Velocidade(double v)
    {
        v = Math.Clamp(Math.Round(v, 2), 0.25, 4);
        _mpv.SetDouble("speed", v);
        Hud(v.ToString("0.##", Textos.Cultura) + "×", 800);
    }

    public void Capturar()
    {
        if (!Exigir(Pro.Recurso.Captura)) return;
        var dir = Prefs.Atual.PastaCapturas ?? Path.Combine(Caminhos.Imagens, "LibertyX");
        Directory.CreateDirectory(dir);
        var nome = $"{Seguro(_atual?.Titulo ?? "LibertyX")} {Tempo(_pos).Replace(':', '.')}.png";
        var f = Path.Combine(dir, nome);
        int r = _mpv.Command("screenshot-to-file", f, "video");
        Hud(r >= 0 ? F("Quadro salvo em {0}", dir.Replace(Caminhos.Home, "~")) : S("Não consegui salvar o quadro."), 2500);
    }

    private static string Seguro(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public void CicloEscuro()
    {
        _escurecer = _escurecer switch { < 0.01 => 0.3, < 0.31 => 0.5, < 0.51 => 0.7, _ => 0 };
        _escuro.Opacity = _escurecer;
        Hud(_escurecer == 0 ? S("Modo noturno desligado") : F("Modo noturno {0}%", Math.Round(_escurecer * 100)), 1000);
    }

    public void CicloTrilha(string tipo)
    {
        if (tipo != "audio") _legendaDoUsuario = true;
        _mpv.Command("cycle", tipo == "audio" ? "aid" : "sid");
        DispatcherTimer.RunOnce(() =>
        {
            var t = Trilhas(tipo).FirstOrDefault(x => x.Selecionada);
            Hud(t != null ? t.Nome : tipo == "audio" ? S("Sem áudio") : S("Sem legenda"), 1200);
        }, TimeSpan.FromMilliseconds(150));
    }

    public void Fechar()
    {
        _vigiaDoCanal?.Dispose(); _vigiaDoCanal = null;
        Encerrar();
        _salvarTimer.Stop();
        _dormir?.Dispose(); _dormir = null; _dormirAte = null;
        _mpv.Command("stop");
        Inibir(false);
        _atual = null;
        _painel.IsVisible = false;
        _retomar.IsVisible = false;
        _ajuste.IsVisible = false;
        MostrarPulo(null);
        Fechou?.Invoke();
    }

    /// <summary>
    /// O vídeo atual sai de cena: acabou, foi trocado ou o player fechou. Visto até o fim (pela regra
    /// do Jellyfin, ver <see cref="Historico.Visto"/>), sai do histórico e o próximo episódio entra no
    /// lugar; senão, fica a marca para retomar. <paramref name="acabou"/>: chegou ao fim sozinho, e
    /// então conta como visto mesmo sem saber a duração.
    /// </summary>
    public void Encerrar(bool acabou = false)
    {
        if (_atual == null || _encerrado) return;
        _encerrado = true;
        bool visto = !_abrindo && !_atual.AoVivo && (acabou || Historico.Visto(_pos, _dur));
        Avaliacao.Registrar((DateTime.UtcNow - _inicioDaSessao).TotalSeconds, visto);
        if (visto)
        {
            Prefs.Atual.Posicoes.Remove(_atual.Endereco);
            // o do servidor vem do "A seguir" dele (AvisoAoServidor), que sabe da temporada seguinte
            Historico.Terminou(_atual.Endereco, _atual.Origem == Origem.Servidor ? null : ProximoEpisodioDaFila());
        }
        else SalvarPosicao();
        AvisoAoServidor.Parou(_pos, visto);
    }

    /// <summary>
    /// O vídeo seguinte da fila, quando os dois têm nome de episódio (S01E02, 1x02). Numa pasta de
    /// filmes, o seguinte é outro filme — e um filme que ninguém começou não tem por que ir ao histórico.
    /// </summary>
    private Midia? ProximoEpisodioDaFila()
    {
        if (_atual == null || Prefs.Atual.Aleatorio || _indice + 1 >= _fila.Count) return null;
        var seguinte = _fila[_indice + 1];
        return Episodio.IsMatch(_atual.Titulo) && Episodio.IsMatch(seguinte.Titulo) ? seguinte : null;
    }

    public void SalvarPosicao()
    {
        if (_atual == null || _dur <= 0 || _abrindo || _atual.AoVivo) return;
        var p = Prefs.Atual;
        if (_pos > 10 && _pos < _dur - 20 && !Historico.Visto(_pos, _dur))
            p.Posicoes[_atual.Endereco] = new Retomada { Posicao = _pos, Duracao = _dur, Quando = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Titulo = _atual.Titulo };
        else if (_pos >= _dur - 20 || Historico.Visto(_pos, _dur)) p.Posicoes.Remove(_atual.Endereco);
        p.Salvar();
    }

    // ───────── teclado ─────────

    public bool Tecla(KeyEventArgs e)
    {
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift), ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Space or Key.K or Key.MediaPlayPause: AlternarPausa(); break;
            case Key.Left: Saltar(shift ? -60 : ctrl ? -3 : -Prefs.Atual.Salto); break;
            case Key.Right: Saltar(shift ? 60 : ctrl ? 3 : Prefs.Atual.Salto); break;
            case Key.J: Saltar(-Prefs.Atual.Salto); break;
            case Key.L: Saltar(Prefs.Atual.Salto); break;
            case Key.Up: Volume(5); break;
            case Key.Down: Volume(-5); break;
            case Key.M: _mpv.Command("cycle", "mute"); break;
            case Key.F or Key.F11: AlternarTelaCheia?.Invoke(); break;
            case Key.OemComma: _mpv.Command("frame-back-step"); Hud(S("Quadro anterior"), 600); break;
            case Key.OemPeriod: _mpv.Command("frame-step"); Hud(S("Próximo quadro"), 600); break;
            case Key.OemOpenBrackets: Velocidade((_mpv.GetDouble("speed") ?? 1) - 0.25); break;
            case Key.OemCloseBrackets: Velocidade((_mpv.GetDouble("speed") ?? 1) + 0.25); break;
            case Key.Back: Velocidade(1); break;
            case Key.S when !ctrl: Capturar(); break;
            case Key.N or Key.MediaNextTrack: Pular(1); break;
            // o canal + e − do controle remoto (e do teclado) na TV ao vivo
            case Key.PageUp when _atual?.AoVivo == true: Pular(1); break;
            case Key.PageDown when _atual?.AoVivo == true: Pular(-1); break;
            case Key.P or Key.MediaPreviousTrack: Pular(-1); break;
            case Key.A: CicloTrilha("audio"); break;
            case Key.V: CicloTrilha("sub"); break;
            case Key.D: CicloEscuro(); break;
            case Key.Home: _mpv.Command("seek", "0", "absolute"); break;
            case >= Key.D0 and <= Key.D9 when _dur > 0:
                Rolar((e.Key - Key.D0) / 10.0 * _dur, false); break;
            case Key.Escape:
                if (_ajuste.IsVisible) _ajuste.IsVisible = false;
                else if (_painel.IsVisible) _painel.IsVisible = false;
                else if (Mini) AlternarMiniJanela?.Invoke();
                else if (TelaCheia) AlternarTelaCheia?.Invoke();
                else Fechar();
                break;
            case Key.Enter when _retomar.IsVisible: AlternarPausa(); break;
            case Key.F1 or Key.OemQuestion: MostrarAtalhos(); break;
            default: return false;
        }
        Mexeu();
        return true;
    }

    // ───────── mouse ─────────

    private Point _ini;
    private double _iniPos, _iniValor;
    private enum Gesto { Nada, Rolar, Volume, Brilho }
    private Gesto _gesto;
    private bool _pressionado, _acelerando;
    private IDisposable? _segurar;
    private double _velocidadeAntes = 1;

    private void GestoInicio(object? s, PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(this);
        if (_painel.IsVisible) { _painel.IsVisible = false; e.Handled = true; return; }
        if (pt.Properties.IsRightButtonPressed) { MostrarMenu(); return; }
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            // o primeiro clique já pausou: desfaz e vai para a tela cheia (como no YouTube)
            _mpv.Command("cycle", "pause");
            if (Mini) AlternarMiniJanela?.Invoke(); else AlternarTelaCheia?.Invoke();
            _pressionado = false;
            return;
        }
        if (Mini) { (Janela() as Window)?.BeginMoveDrag(e); return; }
        _pressionado = true;
        _gesto = Gesto.Nada;
        _ini = pt.Position;
        _iniPos = _pos;
        e.Pointer.Capture((IInputElement?)s);
        _segurar?.Dispose();
        _segurar = DispatcherTimer.RunOnce(() =>
        {
            // TV ao vivo não acelera: não há o que adiantar
            if (!_pressionado || _gesto != Gesto.Nada || _pausado || _atual?.AoVivo == true) return;
            _acelerando = true;
            _velocidadeAntes = _mpv.GetDouble("speed") ?? 1;
            _mpv.SetDouble("speed", Prefs.Atual.VelocidadeSegurar);
            Hud(Prefs.Atual.VelocidadeSegurar.ToString("0.##", Textos.Cultura) + "× ▶▶", 60_000);
        }, TimeSpan.FromMilliseconds(450));
    }

    private void GestoMove(object? s, PointerEventArgs e)
    {
        if (!_pressionado || _acelerando) return;
        var p = e.GetPosition(this);
        double dx = p.X - _ini.X, dy = p.Y - _ini.Y;
        if (_gesto == Gesto.Nada)
        {
            if (Math.Abs(dx) < 10 && Math.Abs(dy) < 10) return;
            _segurar?.Dispose();
            if (Math.Abs(dx) >= Math.Abs(dy)) _gesto = _dur > 0 ? Gesto.Rolar : Gesto.Nada;
            else if (_ini.X > Bounds.Width / 2) { _gesto = Gesto.Volume; _iniValor = _mpv.GetDouble("volume") ?? 100; }
            else { _gesto = Gesto.Brilho; _iniValor = _mpv.GetDouble("brightness") ?? 0; }
            if (_gesto == Gesto.Nada) return;
        }
        switch (_gesto)
        {
            case Gesto.Rolar:
                // a largura toda da tela = 2 min, ou o vídeo inteiro se for mais curto
                double alcance = Math.Min(_dur, 120);
                double alvo = Math.Clamp(_iniPos + dx / Math.Max(1, Bounds.Width) * alcance, 0, _dur);
                _mpv.CommandAsync("seek", alvo.ToString("0.###", CultureInfo.InvariantCulture), Prefs.Atual.RolagemExata ? "absolute+exact" : "absolute+keyframes");
                _barra.Fracao = alvo / _dur;
                double d = alvo - _iniPos;
                Hud($"{Tempo(alvo)}\n{(d >= 0 ? "+" : "−")}{Tempo(Math.Abs(d))}", 900);
                break;
            case Gesto.Volume:
                double v = Math.Clamp(_iniValor - dy / Math.Max(1, Bounds.Height) * 150, 0, 150);
                _mpv.SetDouble("volume", v);
                Hud(F("Volume {0}%", Math.Round(v)), 800);
                break;
            case Gesto.Brilho:
                double b = Math.Clamp(_iniValor - dy / Math.Max(1, Bounds.Height) * 100, -60, 60);
                _mpv.SetDouble("brightness", Math.Round(b));
                Hud(F("Brilho {0}", (b > 0 ? "+" : "") + Math.Round(b)), 800);
                break;
        }
    }

    private void GestoFim(object? s, PointerReleasedEventArgs e)
    {
        if (!_pressionado) return;
        _pressionado = false;
        _segurar?.Dispose();
        e.Pointer.Capture(null);
        if (_acelerando)
        {
            _acelerando = false;
            _mpv.SetDouble("speed", _velocidadeAntes);
            Hud(_velocidadeAntes.ToString("0.##", Textos.Cultura) + "×", 600);
            return;
        }
        if (_gesto == Gesto.Rolar) { _soltandoBusca = true; DispatcherTimer.RunOnce(() => _soltandoBusca = false, TimeSpan.FromMilliseconds(400)); }
        if (_gesto == Gesto.Nada && e.InitialPressMouseButton == MouseButton.Left) AlternarPausa();
        _gesto = Gesto.Nada;
    }

    private void Roda(object? s, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double z = Math.Clamp((_mpv.GetDouble("video-zoom") ?? 0) + (e.Delta.Y > 0 ? 0.1 : -0.1), -1, 2.6);
            _mpv.SetDouble("video-zoom", z);
            LegendaNoQuadro();
            Hud(F("Zoom {0}%", Math.Round(Math.Pow(2, z) * 100)), 800);
        }
        else Volume(e.Delta.Y > 0 ? 5 : -5);
        e.Handled = true;
    }

    // ───────── controles na tela ─────────

    private void Mexeu()
    {
        MostrarControles(true);
        _esconder.Stop();
        if (!_pausado && !_painel.IsVisible && !_retomar.IsVisible) _esconder.Start();
    }

    private void MostrarControles(bool sim)
    {
        if (!sim && (_painel.IsVisible || _barra.Arrastando || _baixo.IsPointerOver || _topo.IsPointerOver)) { _esconder.Start(); return; }
        _topo.IsVisible = _baixo.IsVisible = sim;
        Cursor = sim ? Cursor.Default : new Cursor(StandardCursorType.None);
    }

    private void Hud(string texto, int ms)
    {
        _hudTexto.Text = texto;
        _hud.Opacity = 1;
        _hudTimer.Stop();
        _hudTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _hudTimer.Start();
    }

    // ───────── painéis ─────────

    private void AbrirPainel(string titulo, params Control[] itens)
    {
        var lista = Ui.Pilha(2, Orientation.Vertical);
        var cab = Ui.Texto(titulo, 13, FontWeight.Bold, "apagado");
        cab.Margin = new Thickness(14, 8, 14, 6);
        lista.Children.Add(cab);
        lista.Children.AddRange(itens);
        _painel.Child = new ScrollViewer { Content = lista, MaxHeight = Math.Max(200, Bounds.Height - 190) };
        _painel.IsVisible = true;
        MostrarControles(true);
        _esconder.Stop();
    }

    private Button Item(string texto, string? icone, Action acao, bool marcado = false, string? lateral = null, bool pro = false, bool fechar = true)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        if (icone != null) g.Children.Add(Ui.Icone(icone, 18));
        var t = Ui.Linha(texto, 14, FontWeight.Medium);
        t.Margin = new Thickness(icone != null ? 12 : 0, 0, 8, 0);
        t.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        Control? dir = marcado ? Ui.Icone(Icones.Ok, 18) : lateral != null ? Ui.Linha(lateral, 13, FontWeight.SemiBold, "apagado")
            : pro && !Core.Pro.Ativo ? Ui.Selo("PRO", Ui.Pincel("OuroSuave"), Ui.Pincel("Ouro")) : null;
        if (dir != null) { Grid.SetColumn(dir, 2); dir.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(dir); }
        var b = new Button { Classes = { "item" }, Content = g };
        if (marcado) b.Classes.Add("marcado");
        b.Click += (_, _) => { if (fechar) _painel.IsVisible = false; acao(); Mexeu(); };
        return b;
    }

    public void MostrarMenu()
    {
        double vel = _mpv.GetDouble("speed") ?? 1;
        string dormir = _dormirNoFim ? S("fim do vídeo") : _dormirAte is { } ate ? F("{0} min", Math.Max(1, (int)Math.Ceiling((ate - DateTime.Now).TotalMinutes))) : S("desligado");
        bool aoVivo = _atual?.AoVivo == true;
        AbrirPainel(S("Opções"), [
            // na TV ao vivo, a lista de canais no lugar da velocidade
            aoVivo ? Item(S("Canais"), Icones.AoVivo, MostrarCanais, lateral: _fila.Count > 1 ? (_indice + 1).ToString(Textos.Cultura) + "/" + _fila.Count.ToString(Textos.Cultura) : null)
                : Item(S("Velocidade"), Icones.Velocidade, MostrarVelocidade, lateral: vel.ToString("0.##", Textos.Cultura) + "×"),
            Item(S("Faixa de áudio"), Icones.Audio, () => MostrarTrilhas("audio")),
            Item(S("Legendas"), Icones.Legenda, () => MostrarTrilhas("sub")),
            Item(S("Atraso da legenda"), Icones.Timer, MostrarAtrasoDaLegenda, lateral: (_mpv.GetDouble("sub-delay") ?? 0) is var sd && sd != 0 ? $"{sd:+0.0;-0.0} s" : null),
            Item(S("Tamanho da legenda"), Icones.Legenda, MostrarTamanhoDaLegenda, lateral: $"{Prefs.Atual.TamanhoDaLegenda}%"),
            Item(S("Proporção e zoom"), Icones.Proporcao, MostrarProporcao),
            Item(S("Modo noturno"), Icones.Lua, CicloEscuro, lateral: _escurecer > 0 ? $"{Math.Round(_escurecer * 100)}%" : null),
            Item(S("Tempo para dormir"), Icones.Timer, () => { if (Exigir(Core.Pro.Recurso.Dormir)) MostrarDormir(); }, lateral: Core.Pro.Ativo ? dormir : null, pro: true),
            Item(S("Captura de quadro"), Icones.Camera, Capturar, pro: true),
            Item(S("Mini janela"), Icones.Janela, () => { if (Exigir(Core.Pro.Recurso.Janela)) AlternarMiniJanela?.Invoke(); }, pro: true),
            Item(S("Aleatório"), Icones.Aleatorio, () => { Prefs.Atual.Aleatorio = !Prefs.Atual.Aleatorio; Prefs.Atual.Salvar(); Hud(Prefs.Atual.Aleatorio ? S("Aleatório ligado") : S("Aleatório desligado"), 1000); }, marcado: Prefs.Atual.Aleatorio),
            Item(S("Repetir este vídeo"), Icones.Repetir, () =>
            {
                Prefs.Atual.Repetir = !Prefs.Atual.Repetir; Prefs.Atual.Salvar();
                _mpv.SetString("loop-file", Prefs.Atual.Repetir ? "inf" : "no");
                Hud(Prefs.Atual.Repetir ? S("Repetir ligado") : S("Repetir desligado"), 1000);
            }, marcado: Prefs.Atual.Repetir),
            Item(S("Rolagem quadro a quadro"), Icones.Quadro, () =>
            {
                Prefs.Atual.RolagemExata = !Prefs.Atual.RolagemExata; Prefs.Atual.Salvar();
                Hud(Prefs.Atual.RolagemExata ? S("Rolagem quadro a quadro ligada") : S("Rolagem rápida (por quadro-chave)"), 1400);
            }, marcado: Prefs.Atual.RolagemExata),
            Item(S("Atalhos do teclado"), Icones.Teclado, MostrarAtalhos),
            Item(S("Informações do vídeo"), Icones.Info, MostrarInfo)]);
    }

    /// <summary>
    /// A lista de canais por cima do vídeo: o da vez marcado, o programa de agora ao lado do nome.
    /// Escolher troca de canal sem sair do player. Listas enormes mostram os canais em volta do atual.
    /// </summary>
    private void MostrarCanais()
    {
        if (_fila.Count == 0) return;
        long agora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int de = Math.Max(0, _indice - 100), ate = Math.Min(_fila.Count, de + 200);
        var itens = new List<Control>();
        for (int i = de; i < ate; i++)
        {
            int k = i;
            var m = _fila[i];
            string? programa = Iptv.Partes(m.Endereco) is { } p && Iptv.Lista(p.conta)?.CanalPorId.GetValueOrDefault(p.item) is { } canal
                ? Iptv.Agora(p.conta, canal, agora)?.Titulo : null;
            var b = Item(programa != null ? $"{m.Titulo} — {programa}" : m.Titulo, null, () => { if (k != _indice) { Encerrar(); _indice = k; Abrir(_fila[k]); } }, marcado: k == _indice);
            itens.Add(b);
            if (k == _indice) b.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => b.BringIntoView(), DispatcherPriority.Background);
        }
        AbrirPainel(S("Canais"), [.. itens]);
    }

    /// <summary>O canal de IPTV tem <see cref="PrazoDoCanalMs"/> para começar; provedor que ainda conta a conexão do anterior segura o seguinte.</summary>
    private void VigiarCanal(Midia m)
    {
        _vigiaDoCanal?.Dispose();
        _vigiaDoCanal = null;
        if (m.Origem != Origem.Iptv || !m.AoVivo) return;
        _vigiaDoCanal = DispatcherTimer.RunOnce(() =>
        {
            if (_atual != m || _pos > 0) return;
            Diario.Escrever($"iptv: o canal não começou em {PrazoDoCanalMs / 1000} s");
            ReabrirCanal();
        }, TimeSpan.FromMilliseconds(PrazoDoCanalMs));
    }

    /// <summary>
    /// Canal de TV que não abriu ou parou: confere o endereço do provedor (trocando para um reserva,
    /// se o principal não responde) e abre de novo. Até três vezes em dois minutos; depois, o aviso.
    /// </summary>
    private bool ReabrirCanal()
    {
        if (_atual is not { Origem: Origem.Iptv, AoVivo: true } m) return false;
        long agora = Environment.TickCount64;
        bool mesma = _tentativasDoCanal is { } t && t.endereco == m.Endereco && agora - t.desde < 120_000;
        int vezes = mesma ? _tentativasDoCanal!.Value.vezes + 1 : 1;
        _vigiaDoCanal?.Dispose();
        if (vezes > 3)
        {
            _tentativasDoCanal = null;
            _abrindo = false;
            Carregando(null);
            Hud(S("O canal parou de transmitir. Tente de novo ou escolha outro."), 6000);
            return true;
        }
        _tentativasDoCanal = (m.Endereco, mesma ? _tentativasDoCanal!.Value.desde : agora, vezes);
        Diario.Escrever($"iptv: reabrindo o canal (tentativa {vezes} de 3)");
        Carregando(S("Reconectando…"));
        var contaId = Iptv.Partes(m.Endereco)?.conta.Id;
        _ = Task.Run(async () =>
        {
            // um respiro antes: o provedor ainda conta a conexão que caiu, e tentar no mesmo segundo só bate de novo no limite dele
            await Task.Delay(vezes == 1 ? 500 : 2000);
            if (contaId != null) await Iptv.GarantirServidor(contaId);
            Dispatcher.UIThread.Post(() =>
            {
                if (_atual != m) return;
                _pos = 0; _fim = false; _abrindo = true;
                _mpv.SetString("start", "none");
                _mpv.SetFlag("pause", false);
                Carregar(m);
                VigiarCanal(m);
            });
        });
        return true;
    }

    private void MostrarVelocidade()
    {
        double vel = _mpv.GetDouble("speed") ?? 1;
        AbrirPainel(S("Velocidade"), new[] { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4 }
            .Select(v => (Control)Item(v.ToString("0.##", Textos.Cultura) + "×" + (v == 1 ? "  " + S("(normal)") : ""), null, () => Velocidade(v), marcado: Math.Abs(v - vel) < 0.01))
            .ToArray());
    }

    private void MostrarProporcao()
    {
        string atual = _mpv.GetString("video-aspect-override") ?? "-1";
        bool preencher = (_mpv.GetDouble("panscan") ?? 0) > 0.5;
        Control Op(string nome, string valor, double panscan) => Item(nome, null, () =>
        {
            _mpv.SetString("video-aspect-override", valor);
            _mpv.SetDouble("panscan", panscan);
            LegendaNoQuadro();
            Hud(nome, 900);
        }, marcado: panscan > 0.5 ? preencher : !preencher && (atual == valor || (valor == "-1" && atual.StartsWith("-1"))));
        AbrirPainel(S("Proporção e zoom"),
            Op(S("Original"), "-1", 0), Op(S("Preencher a tela (corta as bordas)"), "-1", 1),
            Op("16:9", "16:9", 0), Op("4:3", "4:3", 0), Op("21:9", "2.33", 0), Op("1:1", "1", 0),
            Item(S("Zoom e posição normais"), null, () => { _mpv.SetDouble("video-zoom", 0); _mpv.SetDouble("video-pan-x", 0); _mpv.SetDouble("video-pan-y", 0); LegendaNoQuadro(); Hud(S("Zoom 100%"), 800); }));
    }

    /// <summary>
    /// A legenda fica dentro do vídeo. Quando ele passa da janela (preencher a tela ou zoom), a borda
    /// de baixo do vídeo está cortada, e a legenda iria junto: aí ela se guia pela janela.
    /// </summary>
    private void LegendaNoQuadro()
    {
        bool cortado = (_mpv.GetDouble("panscan") ?? 0) > 0 || (_mpv.GetDouble("video-zoom") ?? 0) > 0.001;
        _mpv.SetString("sub-use-margins", cortado ? "yes" : "no");
    }

    private void MostrarDormir()
    {
        Control Op(string nome, int minutos) => Item(nome, null, () =>
        {
            _dormir?.Dispose(); _dormir = null; _dormirAte = null; _dormirNoFim = false;
            if (minutos > 0)
            {
                _dormirAte = DateTime.Now.AddMinutes(minutos);
                _dormir = DispatcherTimer.RunOnce(() => { _mpv.SetFlag("pause", true); _dormirAte = null; Hud(S("Bom descanso"), 2500); }, TimeSpan.FromMinutes(minutos));
                Hud(F("Dormir em {0} min", minutos), 1400);
            }
            else if (minutos < 0) { _dormirNoFim = true; Prefs.Atual.Repetir = false; _mpv.SetString("loop-file", "no"); Hud(S("Para no fim deste vídeo"), 1400); }
            else Hud(S("Tempo para dormir desligado"), 1200);
        });
        AbrirPainel(S("Tempo para dormir"), Op(S("Desligado"), 0), Op("15 min", 15), Op("30 min", 30), Op("45 min", 45),
            Op("60 min", 60), Op("90 min", 90), Op(S("No fim deste vídeo"), -1));
    }

    private sealed record Trilha(long Id, string Nome, bool Selecionada);

    private List<Trilha> Trilhas(string tipo)
    {
        var l = new List<Trilha>();
        try
        {
            using var doc = JsonDocument.Parse(_trilhasJson);
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                if (t.GetProperty("type").GetString() != tipo) continue;
                long id = t.GetProperty("id").GetInt64();
                string? titulo = t.TryGetProperty("title", out var ti) ? ti.GetString() : null;
                string? lang = t.TryGetProperty("lang", out var la) ? la.GetString() : null;
                string? codec = t.TryGetProperty("codec", out var co) ? co.GetString() : null;
                bool ext = t.TryGetProperty("external", out var ex) && ex.GetBoolean();
                var partes = new List<string>();
                if (lang != null) partes.Add(NomeIdioma(lang));
                if (titulo != null && titulo != lang) partes.Add(titulo);
                if (tipo == "audio" && t.TryGetProperty("demux-channel-count", out var ch)) partes.Add(ch.GetInt32() switch { 1 => "mono", 2 => S("estéreo"), 6 => "5.1", 8 => "7.1", var n => $"{n} ch" });
                if (codec != null) partes.Add(codec.ToUpperInvariant());
                if (ext) partes.Add(S("arquivo"));
                string nome = partes.Count > 0 ? string.Join(" · ", partes) : F("Faixa {0}", id);
                l.Add(new Trilha(id, nome, t.TryGetProperty("selected", out var se) && se.GetBoolean()));
            }
        }
        catch { }
        return l;
    }

    // ISO 639-2/B (o que os MKV costumam trazer) → o código que a CultureInfo conhece
    private static readonly Dictionary<string, string> CodigoB = new()
    {
        ["ger"] = "de", ["fre"] = "fr", ["dut"] = "nl", ["chi"] = "zh", ["cze"] = "cs", ["gre"] = "el", ["per"] = "fa",
        ["rum"] = "ro", ["slo"] = "sk", ["alb"] = "sq", ["arm"] = "hy", ["baq"] = "eu", ["bur"] = "my", ["geo"] = "ka",
        ["ice"] = "is", ["mac"] = "mk", ["may"] = "ms", ["tib"] = "bo", ["wel"] = "cy", ["scc"] = "sr", ["scr"] = "hr",
    };

    private static string NomeIdioma(string codigo)
    {
        if (CodigoB.TryGetValue(codigo, out var iso)) codigo = iso;
        try
        {
            var c = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
                .FirstOrDefault(x => x.ThreeLetterISOLanguageName == codigo || x.TwoLetterISOLanguageName == codigo || x.Name == codigo);
            if (codigo is "pob") return Textos.Idioma switch { "en" => "Portuguese (Brazil)", "es" => "Portugués (Brasil)", "ja" => "ポルトガル語(ブラジル)", _ => "Português (Brasil)" };
            if (c != null) { var n = c.NativeName; return char.ToUpper(n[0]) + n[1..]; }
        }
        catch { }
        return codigo;
    }

    private void MostrarTrilhas(string tipo)
    {
        var l = Trilhas(tipo);
        var itens = new List<Control>
        {
            Item(tipo == "audio" ? S("Sem áudio") : S("Sem legenda"), null, () => Escolher(tipo, "no"), marcado: !l.Any(t => t.Selecionada)),
        };
        itens.AddRange(l.Select(t => (Control)Item(t.Nome, null, () => Escolher(tipo, t.Id.ToString(CultureInfo.InvariantCulture)), marcado: t.Selecionada)));
        if (tipo == "sub")
        {
            itens.Add(Item(S("Abrir arquivo de legenda…"), Icones.Arquivo, AbrirLegenda));
            double atraso = _mpv.GetDouble("sub-delay") ?? 0;
            itens.Add(Item(S("Atraso da legenda"), Icones.Timer, MostrarAtrasoDaLegenda, lateral: atraso != 0 ? $"{atraso:+0.0;-0.0} s" : null));
            itens.Add(Item(S("Tamanho da legenda"), Icones.Legenda, MostrarTamanhoDaLegenda, lateral: $"{Prefs.Atual.TamanhoDaLegenda}%"));
        }
        else
        {
            double atraso = _mpv.GetDouble("audio-delay") ?? 0;
            itens.Add(Item(S("Adiantar áudio 0,1 s"), null, () => Atraso("audio-delay", -0.1), fechar: false));
            itens.Add(Item(S("Atrasar áudio 0,1 s"), null, () => Atraso("audio-delay", 0.1), fechar: false, lateral: atraso != 0 ? $"{atraso:+0.0;-0.0} s" : null));
        }
        AbrirPainel(tipo == "audio" ? S("Faixa de áudio") : S("Legendas"), [.. itens]);
    }

    private void Escolher(string tipo, string id)
    {
        if (tipo != "audio") _legendaDoUsuario = true;
        _mpv.SetString(tipo == "audio" ? "aid" : "sid", id);
    }

    /// <summary>
    /// Ao abrir, só a legenda <b>forçada</b> fica ligada — a que traduz a placa, a carta ou o idioma
    /// estrangeiro no meio do filme. A completa vem desligada: quase sempre está no mesmo idioma do
    /// áudio, repetindo o que já se ouve. Forçada é a que o arquivo marca assim ou a que tem isso no
    /// nome. Chamada a cada mudança das faixas, porque a legenda ao lado do vídeo chega depois.
    /// </summary>
    private void AplicarRegraDaLegenda()
    {
        if (_legendaDoUsuario || _atual == null || _pedido?.Legenda != null) return;
        long? alvo = null, ligada = null;
        try
        {
            using var doc = JsonDocument.Parse(_trilhasJson);
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                if (t.GetProperty("type").GetString() != "sub") continue;
                long id = t.GetProperty("id").GetInt64();
                if (t.TryGetProperty("selected", out var se) && se.GetBoolean()) ligada = id;
                if (alvo != null) continue;
                bool forcada = t.TryGetProperty("forced", out var fo) && fo.ValueKind == JsonValueKind.True;
                foreach (var campo in new[] { "title", "external-filename" })
                    if (t.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.String && Forcada.IsMatch(Path.GetFileName(v.GetString() ?? ""))) forcada = true;
                if (forcada) alvo = id;
            }
        }
        catch { return; }
        if (alvo != ligada) _mpv.SetString("sid", alvo?.ToString(CultureInfo.InvariantCulture) ?? "no");
    }

    /// <summary>
    /// As legendas ao lado do vídeo no SMB, no WebDAV e no Jellyfin: o mpv acha sozinho as do
    /// computador (sub-auto), mas não enxerga a pasta de um servidor. Chegam depois do vídeo, como
    /// arquivos do cache; a regra da legenda forçada as reconhece pelo nome.
    /// </summary>
    private void BuscarLegendasAoLado(Midia m)
    {
        _ = Task.Run(async () =>
        {
            var arquivos = await LegendasAoLado.Buscar(m);
            if (arquivos.Count == 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_atual != m) return;
                foreach (var f in arquivos) _mpv.Command("sub-add", f, "auto", Path.GetFileName(f));
            });
        });
    }

    /// <summary>
    /// Aplica o que foi escolhido na página do Jellyfin assim que a faixa pedida existe. As de dentro do
    /// arquivo aparecem ao abrir; a legenda de fora, só depois de baixada — por isso roda a cada mudança
    /// das faixas.
    /// </summary>
    private void AplicarPedidoDeFaixas()
    {
        if (_pedido is not { } pedido) return;
        var audios = new List<long>();
        var internas = new List<long>();
        var externas = new List<(long id, string arquivo)>();
        long? aid = null, sid = null;
        try
        {
            using var doc = JsonDocument.Parse(_trilhasJson);
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                long id = t.GetProperty("id").GetInt64();
                bool ext = t.TryGetProperty("external", out var ex) && ex.GetBoolean();
                bool sel = t.TryGetProperty("selected", out var se) && se.GetBoolean();
                switch (t.GetProperty("type").GetString())
                {
                    case "audio" when !ext: audios.Add(id); if (sel) aid = id; break;
                    case "sub" when !ext: internas.Add(id); if (sel) sid = id; break;
                    case "sub": externas.Add((id, t.TryGetProperty("external-filename", out var f) ? f.GetString() ?? "" : "")); if (sel) sid = id; break;
                }
            }
        }
        catch { return; }
        if (pedido.Audio is { } pa && pa < audios.Count)
        {
            if (aid != audios[pa]) _mpv.SetString("aid", audios[pa].ToString(CultureInfo.InvariantCulture));
            pedido = pedido with { Audio = null };
        }
        if (pedido.Legenda is { } l)
        {
            long? alvo = l switch
            {
                EscolhaDeFaixas.Legenda.Desligada => -1,
                EscolhaDeFaixas.Legenda.Interna i => i.Posicao < internas.Count ? internas[i.Posicao] : null,
                // a de fora vem com o número do servidor no nome (ver ServidorDeMidia.LegendasExternas)
                EscolhaDeFaixas.Legenda.Externa e => externas.FirstOrDefault(x => Path.GetFileName(x.arquivo).Contains($"({e.Indice}).")) is { id: > 0 } x ? x.id : null,
                _ => null,
            };
            if (alvo != null)
            {
                _legendaDoUsuario = true;
                if (alvo != (sid ?? -1)) _mpv.SetString("sid", alvo < 0 ? "no" : alvo.Value.ToString(CultureInfo.InvariantCulture));
                pedido = pedido with { Legenda = null };
            }
        }
        _pedido = pedido.Audio != null || pedido.Legenda != null ? pedido : null;
    }

    private void CarregarSegmentos(Midia m)
    {
        MostrarPulo(null);
        if (m.Origem != Origem.Servidor || Contas.Partes(m.Endereco) is not { } p) return;
        _ = Task.Run(async () =>
        {
            var s = new ServidorDeMidia(p.conta);
            var marcacoes = s.Segmentos(p.resto);
            var capitulos = s.Capitulos(p.resto);
            var lidos = await marcacoes;
            var (caps, _) = await capitulos;
            Dispatcher.UIThread.Post(() =>
            {
                if (_atual != m) return;
                _segmentosDoServidor = lidos.Where(x => x.Tipo is "Intro" or "Outro" or "Recap" or "Preview").ToList();
                // o arquivo original já deu os capítulos pelo mpv; na versão convertida, só o servidor os tem
                if (_capitulos.Count == 0) _capitulos = caps;
                AplicarCapitulos();
            });
        });
    }

    /// <summary>O chapter-list do mpv: [{"title": "Opening", "time": 0.0}, …].</summary>
    private static List<ServidorDeMidia.Capitulo> LerCapitulos(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            return doc.RootElement.EnumerateArray()
                .Select(c => new ServidorDeMidia.Capitulo(
                    c.TryGetProperty("time", out var t) && t.TryGetDouble(out var x) ? x : 0,
                    c.TryGetProperty("title", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : ""))
                .OrderBy(c => c.Inicio).ToList();
        }
        catch { return []; }
    }

    /// <summary>
    /// Os risquinhos da barra (onde começa cada capítulo; o primeiro, no zero, não) e o "Pular": as
    /// marcações do servidor mandam; sem elas, os nomes dos capítulos (Opening, Credits, Preview…).
    /// </summary>
    private void AplicarCapitulos()
    {
        if (_atual == null || _atual.AoVivo) return;
        _barra.Marcas = _dur > 0 ? _capitulos.Select(c => c.Inicio / _dur).Where(f => f > 0.005 && f < 0.995).ToList() : [];
        var antes = _segmentos;
        _segmentos = _segmentosDoServidor.Count > 0 ? _segmentosDoServidor : ServidorDeMidia.SegmentosDosCapitulos(_capitulos, _dur);
        if (_segmentos.Count > 0 && !_segmentos.SequenceEqual(antes))
            Diario.Escrever("pulos: " + string.Join(", ", _segmentos.Select(x => $"{x.Tipo} {Tempo(x.Inicio)}–{Tempo(x.Fim)}")));
        if (_segmentoNaTela != null && !_segmentos.Contains(_segmentoNaTela)) MostrarPulo(null);
    }

    /// <summary>
    /// "Fim" longe do fim, ou erro depois de já ter tocado, num vídeo pela rede: foi a leitura que
    /// caiu (o servidor fechou a conexão, o Wi-Fi piscou), e o mpv chama isso de fim de arquivo.
    /// Tratar como fim marcava o episódio como visto e pulava para o próximo; aqui ele reabre no
    /// mesmo ponto, até duas vezes seguidas.
    /// </summary>
    private bool ReabrirSeALeituraCaiu()
    {
        if (_atual is not { DaRede: true, AoVivo: false } m) return false;
        double dur = _dur, instante = _pos;
        if (dur <= 60 || instante <= 1 || instante >= dur - 30) return false;
        long agora = Environment.TickCount64;
        int vezes = _reaberturas is { } r && r.endereco == m.Endereco && agora - r.quando < 120_000 ? r.vezes + 1 : 1;
        if (vezes > 2) return false;
        _reaberturas = (m.Endereco, agora, vezes);
        Diario.Escrever($"o vídeo parou em {Tempo(instante)} de {Tempo(dur)}: a leitura caiu; reabrindo no mesmo ponto");
        SalvarPosicao();
        _abrindo = true;
        Carregando(S("Reconectando…"));
        _mpv.SetString("start", instante.ToString("0.###", CultureInfo.InvariantCulture));
        _mpv.SetFlag("pause", false);
        Carregar(m);
        return true;
    }

    /// <summary>
    /// Episódio do servidor no fim da fila: pergunta ao servidor qual vem depois e o põe na fila. A
    /// fila que chega ao player é só a temporada — ou só o episódio, aberto pelo "Continuar" —, e sem
    /// isto o "próximo" não ia a lugar nenhum e o fim do episódio parava o player. Numa biblioteca de
    /// pastas, o seguinte é o vizinho na mesma pasta.
    /// </summary>
    private void CompletarFila(Midia m)
    {
        if (m.Origem != Origem.Servidor || m.AoVivo || Prefs.Atual.Aleatorio || _indice != _fila.Count - 1 || Contas.Partes(m.Endereco) is not { } p) return;
        _ = Task.Run(async () =>
        {
            var s = new ServidorDeMidia(p.conta);
            ServidorDeMidia.Item? seguinte;
            try { seguinte = await s.EpisodioSeguinte(p.resto); }
            catch (Exception e) { Diario.Escrever($"próximo do servidor: não deu para perguntar ({e.Message})"); return; }
            if (seguinte == null) return;
            var novo = s.ParaTocar(seguinte);
            Dispatcher.UIThread.Post(() =>
            {
                if (_atual != m || _indice != _fila.Count - 1 || _fila.Any(x => x.Endereco == novo.Endereco)) return;
                _fila = [.. _fila, novo];
                Diario.Escrever($"próximo do servidor: {novo.Titulo}");
            });
        });
    }

    private void AtualizarPulo(double t)
    {
        if (_segmentos.Count == 0) return;
        // some no último segundo do trecho: pular dali já não adianta
        var atual = _segmentos.FirstOrDefault(x => t >= x.Inicio && t < x.Fim - 1);
        if (atual != _segmentoNaTela) MostrarPulo(atual);
    }

    private void MostrarPulo(ServidorDeMidia.Segmento? seg)
    {
        _segmentoNaTela = seg;
        _pular.IsVisible = seg != null;
        if (seg == null) return;
        _pular.Content = Ui.Pilha(8, Orientation.Horizontal, Ui.Icone(Icones.Avancar, 18, Brushes.Black),
            Ui.Linha(seg.Tipo switch { "Outro" => S("Pular créditos"), "Recap" => S("Pular recapitulação"), "Preview" => S("Pular prévia"), _ => S("Pular abertura") },
                15, FontWeight.Bold, "escuro"));
    }

    private void PularSegmento()
    {
        if (_segmentoNaTela is not { } seg) return;
        MostrarPulo(null);
        // créditos que vão até o fim levam ao fim — e o fim leva ao próximo episódio
        double destino = Math.Min(seg.Fim, Math.Max(0, _dur - 0.5));
        _mpv.CommandAsync("seek", destino.ToString("0.###", CultureInfo.InvariantCulture), "absolute");
    }

    /// <summary>
    /// A barra no alto, como a do Jellyfin: o valor grande, a barra, o − e o + para o ajuste fino, e o
    /// vídeo à vista embaixo para conferir. Esc ou o X fecham.
    /// </summary>
    private void MostrarAjuste(string titulo, string dica, double min, double max, double passo, double atual, Func<double, string> texto, Action<double> mudou)
    {
        _painel.IsVisible = false;
        var valor = Ui.Linha(texto(atual), 15, FontWeight.Bold);
        valor.Foreground = Ui.Pincel("Ouro");
        var barra = new Slider { Minimum = min, Maximum = max, Value = atual, SmallChange = passo, LargeChange = passo * 10, TickFrequency = passo, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        barra.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            double v = Math.Round(barra.Value / passo) * passo;
            valor.Text = texto(v);
            mudou(v);
        };
        var menos = Ui.Botao("−", null, "vidro", () => barra.Value = Math.Max(min, barra.Value - passo));
        var mais = Ui.Botao("+", null, "vidro", () => barra.Value = Math.Min(max, barra.Value + passo));
        var cab = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        cab.Children.Add(Ui.Linha(titulo, 15, FontWeight.Bold));
        Grid.SetColumn(valor, 1); valor.Margin = new Thickness(12, 0); valor.VerticalAlignment = VerticalAlignment.Center;
        cab.Children.Add(valor);
        var fechar = Ui.BotaoIcone(Icones.Fechar, S("Fechar (Esc)"), () => _ajuste.IsVisible = false, "plano", 16);
        Grid.SetColumn(fechar, 2);
        cab.Children.Add(fechar);
        var linha = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 6, 0, 2) };
        linha.Children.Add(menos);
        Grid.SetColumn(barra, 1); barra.Margin = new Thickness(12, 0);
        linha.Children.Add(barra);
        Grid.SetColumn(mais, 2);
        linha.Children.Add(mais);
        _ajuste.Child = Ui.Pilha(4, Orientation.Vertical, cab, linha, Ui.Texto(dica, 12, FontWeight.Normal, "tenue"));
        _ajuste.IsVisible = true;
    }

    /// <summary>De −30 a +30 s em décimos: legenda de outra edição do mesmo filme chega a vir dezenas de segundos fora.</summary>
    private void MostrarAtrasoDaLegenda() =>
        MostrarAjuste(S("Atraso da legenda"), S("A legenda aparece antes da fala? Atrase (+). Depois? Adiante (−)."), -30, 30, 0.1, _mpv.GetDouble("sub-delay") ?? 0,
            v => (Math.Abs(v) < 0.05 ? 0 : v).ToString("+0.0;-0.0;0.0", Textos.Cultura) + " s", v => _mpv.SetDouble("sub-delay", Math.Round(v, 2)));

    /// <summary>De 50% a 300%; o mpv muda na hora, sem recomeçar o vídeo.</summary>
    private void MostrarTamanhoDaLegenda() =>
        MostrarAjuste(S("Tamanho da legenda"), S("Olhe a legenda embaixo: muda na hora."), 50, 300, 10, Prefs.Atual.TamanhoDaLegenda,
            v => F("Legenda em {0}%", (int)Math.Round(v)), v =>
            {
                Prefs.Atual.TamanhoDaLegenda = (int)Math.Round(v);
                _mpv.SetDouble("sub-scale", v / 100);
                Prefs.Atual.Salvar();
            });

    private void Atraso(string prop, double delta)
    {
        double v = Math.Round((_mpv.GetDouble(prop) ?? 0) + delta, 2);
        _mpv.SetDouble(prop, v);
        Hud((prop == "sub-delay" ? S("Legenda") : S("Áudio")) + $" {v.ToString("+0.0;-0.0;0.0", Textos.Cultura)} s", 900);
    }

    private async void AbrirLegenda()
    {
        if (Janela()?.StorageProvider is not { } sp) return;
        var r = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = S("Abrir arquivo de legenda"),
            FileTypeFilter = [new FilePickerFileType(S("Legendas")) { Patterns = Biblioteca.ExtensoesLegenda.Select(e => "*" + e).ToList() }, FilePickerFileTypes.All],
            SuggestedStartLocation = _atual?.Origem == Origem.Arquivo ? await sp.TryGetFolderFromPathAsync(Path.GetDirectoryName(_atual.Endereco)!) : null,
        });
        if (r.FirstOrDefault()?.TryGetLocalPath() is { } f)
        {
            _legendaDoUsuario = true;
            _mpv.Command("sub-add", f, "select");
            Hud(S("Legenda carregada"), 1000);
        }
    }

    /// <summary>Uma legenda solta em cima do player (arrastar e soltar o .srt).</summary>
    public bool AdicionarLegenda(string arquivo)
    {
        if (_atual == null || !Biblioteca.ExtensoesLegenda.Contains(Path.GetExtension(arquivo))) return false;
        _legendaDoUsuario = true;
        _mpv.Command("sub-add", arquivo, "select");
        Hud(S("Legenda carregada"), 1000);
        return true;
    }

    private void MostrarInfo()
    {
        string Prop(string p) => _mpv.GetString(p) ?? "—";
        var linhas = new List<(string, string)>
        {
            (S("Arquivo"), _atual?.Origem is Origem.Arquivo or Origem.Url ? _atual.Endereco : _atual?.Titulo ?? "—"),
            (S("Formato"), Prop("file-format")),
            (S("Vídeo"), $"{Prop("video-codec")}  {Prop("width")}×{Prop("height")}  {Prop("container-fps")} fps"),
            (S("Decodificação"), Prop("hwdec-current") is "no" or "—" ? S("processador (software)") : Prop("hwdec-current")),
            (S("Áudio"), $"{Prop("audio-codec-name")}  {Prop("audio-params/channel-count")} ch  {Prop("audio-params/samplerate")} Hz"),
        };
        AbrirPainel(S("Informações do vídeo"), linhas.Select(l => (Control)new StackPanel
        {
            Margin = new Thickness(14, 4), Spacing = 2,
            Children = { Ui.Texto(l.Item1, 12, FontWeight.SemiBold, "apagado"), Ui.Texto(l.Item2, 13) },
        }).ToArray());
    }

    /// <summary>Teclado e mouse: o painel do player e o guia dos Ajustes mostram a mesma lista.</summary>
    public static (string tecla, string faz)[] ListaDeAtalhos() =>
        [
            (S("Espaço / clique"), S("Tocar / pausar")),
            ("← →", F("Voltar / avançar {0} s", Prefs.Atual.Salto)),
            ("Shift + ← →", S("Voltar / avançar 1 min")),
            (", .", S("Quadro anterior / próximo")),
            ("↑ ↓ / " + S("roda do mouse"), S("Volume")),
            (S("Arrastar o vídeo ↔"), S("Rolar com o quadro exato")),
            (S("Arrastar ↕ à direita / esquerda"), S("Volume / brilho")),
            (S("Segurar o clique"), S("Acelera enquanto segura")),
            ("Ctrl + " + S("roda do mouse"), S("Zoom")),
            ("F / " + S("clique duplo"), S("Tela cheia")),
            ("[ ]  ⌫", S("Velocidade − / + / normal")),
            ("A / V", S("Próxima faixa de áudio / legenda")),
            ("N / P", S("Próximo / anterior")),
            ("S", S("Captura de quadro")),
            ("D", S("Modo noturno")),
            ("M", S("Sem som")),
            ("0 – 9", S("Ir para 0% … 90%")),
            ("Esc", S("Sair da tela cheia / voltar")),
        ];

    public void MostrarAtalhos()
    {
        AbrirPainel(S("Atalhos do teclado"), ListaDeAtalhos().Select(x =>
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*"), Margin = new Thickness(14, 5) };
            var k = Ui.Texto(x.Item1, 13, FontWeight.Bold); k.Foreground = Ui.Pincel("Ouro");
            var d = Ui.Texto(x.Item2, 13); Grid.SetColumn(d, 1);
            g.Children.Add(k); g.Children.Add(d);
            return (Control)g;
        }).ToArray());
    }

    // ───────── mini janela e tela cheia ─────────

    private static readonly Dictionary<WindowEdge, Cursor> Cursores = new()
    {
        [WindowEdge.NorthWest] = new(StandardCursorType.TopLeftCorner), [WindowEdge.NorthEast] = new(StandardCursorType.TopRightCorner),
        [WindowEdge.SouthWest] = new(StandardCursorType.BottomLeftCorner), [WindowEdge.SouthEast] = new(StandardCursorType.BottomRightCorner),
        [WindowEdge.West] = new(StandardCursorType.LeftSide), [WindowEdge.East] = new(StandardCursorType.RightSide),
        [WindowEdge.North] = new(StandardCursorType.TopSide), [WindowEdge.South] = new(StandardCursorType.BottomSide),
    };

    /// <summary>Que beirada da mini janela está debaixo do ponteiro (10 px; os cantos pegam 18).</summary>
    private WindowEdge? Beirada(Point p)
    {
        double w = Bounds.Width, h = Bounds.Height;
        bool cantoE = p.X < 18, cantoD = p.X > w - 18, cantoC = p.Y < 18, cantoB = p.Y > h - 18;
        if (cantoC && cantoE) return WindowEdge.NorthWest;
        if (cantoC && cantoD) return WindowEdge.NorthEast;
        if (cantoB && cantoE) return WindowEdge.SouthWest;
        if (cantoB && cantoD) return WindowEdge.SouthEast;
        if (p.X < 10) return WindowEdge.West;
        if (p.X > w - 10) return WindowEdge.East;
        if (p.Y < 10) return WindowEdge.North;
        if (p.Y > h - 10) return WindowEdge.South;
        return null;
    }

    public void AjustarModo()
    {
        if (!Mini) Cursor = null;
        ((PathIcon)_telaCheia.Content!).Data = StreamGeometry.Parse(TelaCheia ? Icones.SairTelaCheia : Icones.TelaCheia);
        ToolTip.SetTip(_telaCheia, TelaCheia ? S("Sair da tela cheia (F)") : S("Tela cheia (F)"));
        _volume.IsVisible = !Mini;
        _titulo.IsVisible = !Mini;
        ((PathIcon)_voltar.Content!).Data = StreamGeometry.Parse(Mini ? Icones.Ampliar : Icones.Voltar);
        ToolTip.SetTip(_voltar, Mini ? S("Voltar à janela grande (Esc)") : S("Voltar à biblioteca (Esc)"));
    }

    // ───────── protetor de tela ─────────

    private bool _inibido;

    /// <summary>Filme tocando não deixa a tela apagar (xdg-screensaver, que fala com GNOME, KDE, Xfce…;
    /// no Windows, SetThreadExecutionState na linha da interface).</summary>
    private void Inibir(bool sim)
    {
        if (sim == _inibido) return;
        _inibido = sim;
        if (OperatingSystem.IsWindows()) { Win.TelaAcesa(sim); return; }
        try
        {
            if (Janela()?.TryGetPlatformHandle()?.Handle is not { } h || h == IntPtr.Zero) return;
            var psi = new System.Diagnostics.ProcessStartInfo("xdg-screensaver", $"{(sim ? "suspend" : "resume")} 0x{h.ToInt64():x}")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            System.Diagnostics.Process.Start(psi);
        }
        catch { }
    }
}
