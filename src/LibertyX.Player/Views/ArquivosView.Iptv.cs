using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LibertyX.Player.Core;
using LibertyX.Player.Rede;
using static LibertyX.Player.Core.Textos;

namespace LibertyX.Player.Views;

/// <summary>
/// Uma conta IPTV na aba Arquivos, como no celular: TV ao vivo em lista (o programa de agora ao lado
/// do nome) ou como guia em grade, grupos, favoritos (botão direito), busca, filmes e séries por
/// temporada. A lista fica em disco e abre na hora; o provedor só é lido de novo a cada 12 horas, ou
/// quando a pessoa pede.
/// </summary>
public sealed partial class ArquivosView
{
    private enum ParteIptv { AoVivo, Filmes, Series }

    private sealed record InicioIptv(Conta Conta) : Lugar
    {
        public ParteIptv Parte { get; set; }
        /// <summary>null é "Todos"; <see cref="Favoritos"/> é a estrela.</summary>
        public string? Grupo { get; set; }
        public string Busca { get; set; } = "";
        public int Limite { get; set; } = Pagina;
        public bool Lendo { get; set; }
        public string? Falha { get; set; }
        public bool Pedida { get; set; }
    }

    private sealed record SerieIptv(Conta Conta, ObraIptv Serie) : Lugar { public int? Temporada { get; set; } }

    private const string Favoritos = "★";
    /// <summary>Quantos itens a tela mostra antes do "Mostrar mais": listas de provedor passam de dez mil canais.</summary>
    private const int Pagina = 150;
    private bool _ouvindoIptv;

    private void MostrarIptv(InicioIptv l)
    {
        var c = l.Conta;
        if (!_ouvindoIptv)
        {
            _ouvindoIptv = true;
            // lista ou guia que chegou: refaz a tela se ela continua numa conta IPTV
            Iptv.Mudou += id => Dispatcher.UIThread.Post(() => { if (_pilha.Count > 0 && _pilha[^1] is InicioIptv a && a.Conta.Id == id) Montar(); });
        }
        if (!l.Pedida)
        {
            // a primeira vez na conta: traz o grupo de antes e lê a lista (se a guardada for velha) e o guia
            l.Pedida = true;
            l.Grupo = Prefs.Atual.GrupoIptv.GetValueOrDefault(c.Id);
            AtualizarIptv(l, false);
        }
        var lista = Iptv.Lista(c);
        int ger = _geracao;

        // ── a linha de cima: parte, busca, guia, opções ──
        var topo = new WrapPanel { Orientation = Orientation.Horizontal };
        void NoTopo(Control x) { x.Margin = new Thickness(0, 0, 8, 8); x.VerticalAlignment = VerticalAlignment.Center; topo.Children.Add(x); }
        if (lista != null && (lista.Filmes.Count > 0 || lista.Series.Count > 0))
        {
            NoTopo(Ficha(S("TV ao vivo"), l.Parte == ParteIptv.AoVivo, () => { l.Parte = ParteIptv.AoVivo; l.Grupo = Prefs.Atual.GrupoIptv.GetValueOrDefault(c.Id); l.Limite = Pagina; Montar(); }));
            if (lista.Filmes.Count > 0) NoTopo(Ficha(S("Filmes"), l.Parte == ParteIptv.Filmes, () => { l.Parte = ParteIptv.Filmes; l.Grupo = null; l.Limite = Pagina; Montar(); }));
            if (lista.Series.Count > 0) NoTopo(Ficha(S("Séries"), l.Parte == ParteIptv.Series, () => { l.Parte = ParteIptv.Series; l.Grupo = null; l.Limite = Pagina; Montar(); }));
        }
        var busca = new TextBox { Text = l.Busca, Watermark = S("Procurar"), Width = 240, Classes = { "busca" } };
        busca.InnerLeftContent = Ui.Icone(Icones.Buscar, 16, Ui.Pincel("Tenue"));
        if (lista != null) NoTopo(busca);
        if (lista != null && l.Parte == ParteIptv.AoVivo)
            NoTopo(Ui.Botao(Prefs.Atual.GuiaEmGrade ? S("Ver em lista") : S("Ver o guia"), Prefs.Atual.GuiaEmGrade ? Icones.Lista : Icones.Grade, "vidro",
                () => { Prefs.Atual.GuiaEmGrade = !Prefs.Atual.GuiaEmGrade; Prefs.Atual.Salvar(); Montar(); }));
        var opcoes = Ui.BotaoIcone(Icones.Mais, S("Opções"), () => { }, "plano", 20);
        var menu = new MenuFlyout();
        var atualizar = new MenuItem { Header = S("Atualizar lista"), IsEnabled = !l.Lendo };
        atualizar.Click += (_, _) => AtualizarIptv(l, true);
        var guia = new MenuItem { Header = S("Atualizar guia"), IsEnabled = lista != null && !Iptv.LendoGuia(c.Id) };
        guia.Click += (_, _) => _ = Iptv.AtualizarGuia(c, forcar: true);
        var editar = new MenuItem { Header = S("Editar conta") };
        editar.Click += (_, _) => FormularioIptv(c);
        menu.Items.Add(atualizar); menu.Items.Add(guia); menu.Items.Add(editar);
        if (lista?.Vence is { } vence)
            menu.Items.Add(new MenuItem { Header = F("Assinatura até {0}", DateTimeOffset.FromUnixTimeMilliseconds(vence).LocalDateTime.ToString("d", Cultura)), IsEnabled = false });
        opcoes.Flyout = menu;
        NoTopo(opcoes);
        if (l.Lendo || Iptv.LendoGuia(c.Id))
        {
            var lendo = Ui.Pilha(8, Orientation.Horizontal, new ProgressBar { IsIndeterminate = true, Width = 60, VerticalAlignment = VerticalAlignment.Center },
                Ui.Linha(l.Lendo ? S("Lendo a lista…") : S("Lendo o guia…"), 12.5, FontWeight.Normal, "tenue"));
            NoTopo(lendo);
        }
        _corpo.Children.Add(topo);

        if (lista == null)
        {
            if (l.Falha != null)
            {
                _corpo.Children.Add(Ui.Texto(S("Não conectou"), 17, FontWeight.Bold));
                _corpo.Children.Add(Ui.Texto(l.Falha, 14, FontWeight.Normal, "apagado"));
                _corpo.Children.Add(Ui.Pilha(10, Orientation.Horizontal,
                    Ui.Botao(S("Tentar de novo"), Icones.Atualizar, "ouro", () => AtualizarIptv(l, true)),
                    Ui.Botao(S("Editar conta"), Icones.Editar, "vidro", () => FormularioIptv(c))));
            }
            else
                _corpo.Children.Add(Ui.Pilha(10, Orientation.Vertical, new ProgressBar { IsIndeterminate = true, Width = 200, HorizontalAlignment = HorizontalAlignment.Left },
                    Ui.Texto(S("Lendo a lista…"), 13, FontWeight.Normal, "apagado")));
            return;
        }
        if (l.Falha != null)
            _corpo.Children.Add(Ui.Texto(S("A lista não atualizou: ") + l.Falha, 12.5, FontWeight.Normal, "tenue"));

        // ── os grupos ──
        var grupos = (l.Parte switch { ParteIptv.AoVivo => lista.GruposDeCanais, ParteIptv.Filmes => lista.GruposDeFilmes, _ => lista.GruposDeSeries })
            .Where(g => g.Length > 0).ToList();
        var fichas = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void Grupo(string? g)
        {
            l.Grupo = g; l.Limite = Pagina;
            if (l.Parte == ParteIptv.AoVivo)
            {
                if (g == null) Prefs.Atual.GrupoIptv.Remove(c.Id); else Prefs.Atual.GrupoIptv[c.Id] = g;
                Prefs.Atual.Salvar();
            }
            Montar();
        }
        if (l.Parte == ParteIptv.AoVivo) fichas.Children.Add(Ficha(Favoritos + " " + S("Favoritos"), l.Grupo == Favoritos, () => Grupo(Favoritos)));
        fichas.Children.Add(Ficha(S("Todos"), l.Grupo == null, () => Grupo(null)));
        foreach (var g in grupos) fichas.Children.Add(Ficha(g, l.Grupo == g, () => Grupo(g)));
        var rolaFichas = new ScrollViewer { Content = fichas, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 0, 8) };
        // a roda do mouse anda para os lados aqui (não há o que rolar para baixo)
        rolaFichas.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            rolaFichas.Offset = new Vector(Math.Clamp(rolaFichas.Offset.X - (e.Delta.Y + e.Delta.X) * 80, 0, Math.Max(0, rolaFichas.Extent.Width - rolaFichas.Viewport.Width)), 0);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _corpo.Children.Add(rolaFichas);
        // a ficha escolhida à vista
        if (l.Grupo != null && fichas.Children.FirstOrDefault(f => f is ToggleButton { IsChecked: true }) is { } escolhida)
            escolhida.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => escolhida.BringIntoView(), DispatcherPriority.Background);

        // ── o conteúdo: refeito ao digitar a busca, sem refazer a tela (o foco fica na caixa) ──
        var conteudo = new StackPanel { Spacing = 4 };
        _corpo.Children.Add(conteudo);
        bool Casa(string nome) => l.Busca.Length == 0 || nome.Contains(l.Busca.Trim(), StringComparison.CurrentCultureIgnoreCase);
        void Preencher()
        {
            conteudo.Children.Clear();
            switch (l.Parte)
            {
                case ParteIptv.AoVivo:
                    var favs = Iptv.Favoritos(c);
                    var canais = (l.Grupo switch
                    {
                        Favoritos => favs.Select(id => lista.CanalPorId.GetValueOrDefault(id)).OfType<CanalIptv>(),
                        null => lista.Canais,
                        var g => lista.Canais.Where(x => x.Grupo == g),
                    }).Where(x => Casa(x.Nome)).ToList();
                    if (canais.Count == 0)
                    {
                        bool semFav = l.Grupo == Favoritos && l.Busca.Length == 0;
                        conteudo.Children.Add(Vazio(semFav ? S("Nenhum favorito") : S("Nada encontrado."),
                            semFav ? S("Clique com o botão direito num canal para pôr nos favoritos.") : null));
                        return;
                    }
                    if (Prefs.Atual.GuiaEmGrade && l.Busca.Length == 0)
                        conteudo.Children.Add(new GradeDoGuia(c, canais.Take(l.Limite).ToList(), canal => TocarCanalIptv(c, canal, canais)));
                    else
                        foreach (var canal in canais.Take(l.Limite)) conteudo.Children.Add(LinhaDeCanal(c, canal, favs.Contains(canal.Id), () => TocarCanalIptv(c, canal, canais)));
                    MaisIptv(conteudo, l, canais.Count, Preencher);
                    break;
                case ParteIptv.Filmes:
                case ParteIptv.Series:
                    bool filmes = l.Parte == ParteIptv.Filmes;
                    var obras = (filmes ? lista.Filmes : lista.Series).Where(o => (l.Grupo == null || o.Grupo == l.Grupo) && Casa(o.Nome)).ToList();
                    if (obras.Count == 0) { conteudo.Children.Add(Vazio(S("Nada encontrado."), null)); return; }
                    var grade = new WrapPanel();
                    foreach (var o in obras.Take(l.Limite))
                        grade.Children.Add(CartaoDeObra(o, () =>
                        {
                            if (filmes) _tocar([Iptv.ParaTocar(c, o.Id, o.Nome)], 0);
                            else Ir(new SerieIptv(c, o));
                        }));
                    conteudo.Children.Add(grade);
                    MaisIptv(conteudo, l, obras.Count, Preencher);
                    break;
            }
        }
        IDisposable? espera = null;
        busca.TextChanged += (_, _) =>
        {
            l.Busca = busca.Text ?? "";
            l.Limite = Pagina;
            espera?.Dispose();
            espera = DispatcherTimer.RunOnce(() => { if (ger == _geracao) Preencher(); }, TimeSpan.FromMilliseconds(250));
        };
        Preencher();
        // o programa de agora muda: a tela se refaz a cada minuto enquanto está aberta
        DispatcherTimer.Run(() =>
        {
            if (ger != _geracao) return false;
            if (!busca.IsFocused) Preencher();
            return true;
        }, TimeSpan.FromSeconds(60));
    }

    private static void MaisIptv(Panel onde, InicioIptv l, int total, Action preencher)
    {
        if (total <= l.Limite) return;
        var mais = Ui.Botao(F("Mostrar mais ({0})", total - l.Limite), Icones.Adicionar, "vidro", () => { l.Limite += Pagina * 2; preencher(); });
        mais.Margin = new Thickness(0, 10, 0, 0);
        onde.Children.Add(mais);
    }

    private async void AtualizarIptv(InicioIptv l, bool forcar)
    {
        if (l.Lendo) return;
        l.Lendo = true;
        if (_pilha.Count > 0 && _pilha[^1] == l) Montar();
        try
        {
            await Iptv.Atualizar(l.Conta, forcar);
            l.Falha = null;
        }
        catch (Exception e)
        {
            l.Falha = e.Message;
            Diario.Escrever($"iptv: lista não leu: {e.Message}");
        }
        l.Lendo = false;
        if (_pilha.Count > 0 && _pilha[^1] == l) Montar();
        _ = Iptv.AtualizarGuia(l.Conta);
    }

    /// <summary>A fila do player é a lista que está na tela: o próximo e o anterior trocam de canal.</summary>
    private void TocarCanalIptv(Conta c, CanalIptv canal, List<CanalIptv> lista)
    {
        var fila = lista.Select(x => Iptv.ParaTocar(c, x.Id, x.Rotulo)).ToList();
        _tocar(fila, Math.Max(0, lista.FindIndex(x => x.Id == canal.Id)));
    }

    private static ToggleButton Ficha(string texto, bool escolhida, Action clique)
    {
        var t = new ToggleButton { Content = texto, IsChecked = escolhida, Classes = { "filtro" }, Padding = new Thickness(14, 6) };
        t.Click += (_, _) => { t.IsChecked = escolhida; clique(); };
        return t;
    }

    private static Control Vazio(string titulo, string? explica) => Ui.Pilha(6, Orientation.Vertical,
        [Ui.Texto(titulo, 16, FontWeight.SemiBold), .. explica != null ? [Ui.Texto(explica, 13, FontWeight.Normal, "apagado")] : Array.Empty<Control>()]);

    /// <summary>Uma linha da lista de canais: logotipo, número e nome, o que passa agora e quanto já passou.</summary>
    private Control LinhaDeCanal(Conta c, CanalIptv canal, bool favorito, Action tocar)
    {
        long agora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var programa = Iptv.Agora(c, canal, agora);
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var logo = LogoDoCanal(canal, 80, 46);
        g.Children.Add(logo);
        var nome = Ui.Pilha(4, Orientation.Horizontal);
        if (favorito) nome.Children.Add(Ui.Icone(Icones.Estrela, 13, Ui.Pincel("Ouro")));
        nome.Children.Add(Ui.Linha(canal.Rotulo, 14.5, FontWeight.SemiBold));
        var textos = Ui.Pilha(2, Orientation.Vertical, nome);
        if (programa != null)
        {
            textos.Children.Add(Ui.Linha(programa.Titulo, 13, FontWeight.Normal, "apagado"));
            var barra = new ProgressBar { Minimum = 0, Maximum = 1, Value = programa.Andamento(agora), Width = 110, Height = 3, MinHeight = 3, VerticalAlignment = VerticalAlignment.Center };
            textos.Children.Add(Ui.Pilha(8, Orientation.Horizontal, Ui.Linha(programa.Horario, 11.5, FontWeight.Normal, "tenue"), barra));
        }
        textos.Margin = new Thickness(14, 0); textos.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(textos, 1);
        g.Children.Add(textos);
        var b = new Button { Classes = { "linha" }, Content = g, Padding = new Thickness(8, 6) };
        if (programa?.Descricao is { } d) ToolTip.SetTip(b, d);
        b.Click += (_, _) => tocar();
        var menu = new MenuFlyout();
        var fav = new MenuItem { Header = favorito ? S("Tirar dos favoritos") : S("Favoritar"), Icon = Ui.Icone(Icones.Estrela, 16, Ui.Pincel("Ouro")) };
        fav.Click += (_, _) => Iptv.AlternarFavorito(c, canal.Id);
        menu.Items.Add(fav);
        b.ContextFlyout = menu;
        return b;
    }

    /// <summary>O logotipo do canal; sem ele (ou enquanto chega), uma TV apagada.</summary>
    private static Control LogoDoCanal(CanalIptv canal, double largura, double altura)
    {
        var g = new Grid { Width = largura, Height = altura, ClipToBounds = true };
        var fundo = new Border { Background = Ui.Pincel("VidroForte"), CornerRadius = new CornerRadius(8) };
        g.Children.Add(fundo);
        var reserva = Ui.Icone(Icones.AoVivo, Math.Min(26, altura * 0.55), Ui.Pincel("Tenue"));
        reserva.HorizontalAlignment = HorizontalAlignment.Center; reserva.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(reserva);
        var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(5) };
        g.Children.Add(img);
        ImagemRemota.Carregar(canal.Logo, img, 160, () => reserva.IsVisible = false);
        return g;
    }

    /// <summary>A capa do filme ou da série, em pé (2:3), com o nome embaixo.</summary>
    private static Button CartaoDeObra(ObraIptv o, Action abrir)
    {
        var g = new Grid { Width = 150, Height = 225 };
        var reserva = Ui.Texto(o.Nome, 13, FontWeight.Bold, "tenue");
        reserva.TextAlignment = TextAlignment.Center; reserva.VerticalAlignment = VerticalAlignment.Center; reserva.Margin = new Thickness(10);
        g.Children.Add(reserva);
        var img = new Image { Stretch = Stretch.UniformToFill };
        g.Children.Add(img);
        ImagemRemota.Carregar(o.Capa, img, 300, () => reserva.IsVisible = false);
        var capa = new Border { Classes = { "capa" }, Width = 150, Height = 225, Child = g, ClipToBounds = true };
        var nome = Ui.Texto(o.Nome, 12.5, FontWeight.SemiBold);
        nome.MaxLines = 2; nome.TextTrimming = TextTrimming.CharacterEllipsis; nome.Width = 150;
        var b = new Button { Classes = { "cartao" }, Width = 162, Padding = new Thickness(6), Margin = new Thickness(0, 0, 8, 10), Content = Ui.Pilha(6, Orientation.Vertical, capa, nome) };
        ToolTip.SetTip(b, o.Nome);
        b.Click += (_, _) => abrir();
        return b;
    }

    // ───────── série ─────────

    private void MostrarSerieIptv(SerieIptv s)
    {
        int ger = _geracao;
        _corpo.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 30) });
        Task.Run(() => Iptv.Episodios(s.Conta, s.Serie.Id)).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (ger != _geracao) return;
            _corpo.Children.Clear();
            if (!t.IsCompletedSuccessfully)
            {
                var e = t.Exception?.InnerException ?? t.Exception;
                _corpo.Children.Add(Vazio(S("Não conectou"), e?.Message));
                _corpo.Children.Add(Ui.Botao(S("Tentar de novo"), Icones.Atualizar, "ouro", Montar));
                return;
            }
            var todos = t.Result;
            if (todos.Count == 0) { _corpo.Children.Add(Vazio(S("Nenhum episódio"), null)); return; }
            var temporadas = todos.Select(e => e.Temporada).Distinct().Order().ToList();
            int temporada = s.Temporada is { } tt && temporadas.Contains(tt) ? tt : temporadas[0];
            if (temporadas.Count > 1)
            {
                var fichas = new WrapPanel();
                foreach (var n in temporadas)
                {
                    var f = Ficha(F("Temporada {0}", n), n == temporada, () => { s.Temporada = n; Montar(); });
                    f.Margin = new Thickness(0, 0, 8, 8);
                    fichas.Children.Add(f);
                }
                _corpo.Children.Add(fichas);
            }
            var daTemporada = todos.Where(e => e.Temporada == temporada).ToList();
            var fila = daTemporada.Select(e => Iptv.ParaTocar(s.Conta, e.Id, $"{s.Serie.Nome} · {e.Numero}. {e.Titulo}", e.Duracao)).ToList();
            var linhas = new StackPanel { Spacing = 2 };
            for (int i = 0; i < daTemporada.Count; i++)
            {
                var e = daTemporada[i];
                int k = i;
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                var miniatura = new Grid { Width = 160, Height = 90, ClipToBounds = true };
                miniatura.Children.Add(new Border { Background = Ui.Pincel("VidroForte"), CornerRadius = new CornerRadius(8) });
                var numero = Ui.Linha(e.Numero.ToString(Cultura), 22, FontWeight.ExtraBold, "tenue");
                numero.HorizontalAlignment = HorizontalAlignment.Center; numero.VerticalAlignment = VerticalAlignment.Center;
                miniatura.Children.Add(numero);
                var img = new Image { Stretch = Stretch.UniformToFill };
                miniatura.Children.Add(img);
                ImagemRemota.Carregar(e.Capa ?? s.Serie.Capa, img, 320, () => numero.IsVisible = false);
                g.Children.Add(new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = miniatura });
                var textos = Ui.Pilha(3, Orientation.Vertical, Ui.Linha($"{e.Numero}. {e.Titulo}", 14.5, FontWeight.SemiBold));
                if (e.Sinopse is { } sin) { var tx = Ui.Texto(sin, 12.5, FontWeight.Normal, "apagado"); tx.MaxLines = 2; tx.TextTrimming = TextTrimming.CharacterEllipsis; textos.Children.Add(tx); }
                if (e.Duracao is > 0 and var d) textos.Children.Add(Ui.Linha(Tempo(d), 11.5, FontWeight.Normal, "tenue"));
                textos.Margin = new Thickness(14, 0); textos.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(textos, 1); g.Children.Add(textos);
                var b = new Button { Classes = { "linha" }, Content = g, Padding = new Thickness(8, 6) };
                b.Click += (_, _) => _tocar(fila, k);
                linhas.Children.Add(b);
            }
            _corpo.Children.Add(linhas);
        }));
    }

    // ───────── cadastro ─────────

    /// <summary>
    /// Nova conta IPTV ou edição: Xtream Codes (servidor, usuário, senha e endereços reserva) ou lista
    /// M3U (endereço ou arquivo), guia XMLTV opcional, formato e User-Agent. Salvar lê a lista — é o
    /// teste —, a não ser que só o apelido, o guia, o formato ou o User-Agent tenham mudado.
    /// </summary>
    private void FormularioIptv(Conta? existente)
    {
        bool xtream = existente == null || existente.Usuario.Length > 0;
        string segredoAtual = existente?.Segredo ?? "";
        var nome = new TextBox { Text = existente?.Nome, Watermark = S("Nome (ex.: TV de casa)") };
        var servidor = new TextBox { Text = existente != null && xtream ? existente.Endereco : "", Watermark = F("Servidor (ex.: {0})", "http://exemplo.com:80") };
        var usuario = new TextBox { Text = existente?.Usuario, Watermark = S("Usuário") };
        var senha = new TextBox { PasswordChar = '•', Watermark = existente != null && xtream ? S("Senha (em branco mantém a atual)") : S("Senha") };
        var reservas = new StackPanel { Spacing = 6 };
        void Reserva(string texto)
        {
            var linha = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var t = new TextBox { Text = texto, Watermark = F("Reserva {0}", reservas.Children.Count + 1) + " (http://outro.exemplo.com:80)" };
            linha.Children.Add(t);
            var tirar = Ui.BotaoIcone(Icones.Fechar, S("Remover"), () => reservas.Children.Remove(linha), "plano", 16);
            Grid.SetColumn(tirar, 1); linha.Children.Add(tirar);
            reservas.Children.Add(linha);
        }
        foreach (var r in existente?.Reservas ?? []) Reserva(r);
        var addReserva = Ui.Botao(S("Adicionar endereço reserva"), Icones.Adicionar, "plano", () => Reserva(""), 16);

        bool deArquivo = existente != null && !xtream && segredoAtual.StartsWith(Iptv.PrefixoDeArquivo);
        string? arquivoNovo = null;
        var enderecoLista = new TextBox { Text = existente != null && !xtream && !deArquivo ? segredoAtual : "", Watermark = F("Endereço da lista (ex.: {0})", "http://exemplo.com/lista.m3u") };
        var arquivoRotulo = Ui.Linha(deArquivo ? existente!.Endereco : "", 13.5, FontWeight.SemiBold);
        var arquivoLinha = Ui.Pilha(8, Orientation.Horizontal, Ui.Icone(Icones.Arquivo, 18, Ui.Pincel("Ouro")), arquivoRotulo);
        arquivoLinha.IsVisible = deArquivo;
        var escolher = Ui.Botao(deArquivo ? S("Trocar arquivo…") : S("Escolher arquivo .m3u…"), Icones.Pasta, "vidro", null, 16);
        escolher.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null) return;
            var achados = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = S("Escolher arquivo .m3u…"), AllowMultiple = false,
                FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType("M3U") { Patterns = ["*.m3u", "*.m3u8", "*.txt"] }, Avalonia.Platform.Storage.FilePickerFileTypes.All],
            });
            if (achados.Count == 0 || achados[0].Path is not { IsFile: true } u || u.LocalPath is not { Length: > 0 } caminho) return;
            arquivoNovo = caminho;
            arquivoRotulo.Text = Path.GetFileName(caminho);
            arquivoLinha.IsVisible = true;
            enderecoLista.IsVisible = false;
            escolher.Content = S("Trocar arquivo…");
            if (string.IsNullOrWhiteSpace(nome.Text)) nome.Text = Path.GetFileNameWithoutExtension(caminho);
        };
        enderecoLista.IsVisible = !deArquivo;

        var guiaCampo = new TextBox { Text = existente?.Guia, Watermark = S("Guia de programação (XMLTV, opcional)") };
        var ts = new RadioButton { Content = S("TS (padrão)"), GroupName = "formato", IsChecked = existente?.Formato != "m3u8" };
        var hls = new RadioButton { Content = "HLS (m3u8)", GroupName = "formato", IsChecked = existente?.Formato == "m3u8" };
        var agente = new TextBox { Text = existente?.Agente, Watermark = S("User-Agent (opcional)") };
        var erro = Ui.Texto("", 13); erro.Foreground = Ui.Pincel("Vermelho"); erro.IsVisible = false;

        var parteXtream = Ui.Pilha(10, Orientation.Vertical, servidor, usuario, senha,
            Ui.Texto(S("Endereços reserva"), 14, FontWeight.Bold), reservas, addReserva,
            Ui.Texto(S("Provedor costuma mudar de endereço quando trava. Coloque aqui os outros endereços que ele passar: se o principal não responder, o app tenta estes, na ordem, com o mesmo usuário e senha."), 12, FontWeight.Normal, "tenue"));
        var parteM3u = Ui.Pilha(10, Orientation.Vertical, enderecoLista, arquivoLinha, escolher,
            Ui.Texto(S("Cole o endereço da lista ou escolha um arquivo .m3u baixado. Endereço do tipo get.php com usuário e senha vira uma conta Xtream, que também traz filmes, séries e o guia."), 12, FontWeight.Normal, "tenue"));
        var formato = Ui.Pilha(4, Orientation.Vertical, Ui.Linha(S("Formato dos canais"), 13, FontWeight.Normal, "apagado"), Ui.Pilha(16, Orientation.Horizontal, ts, hls));
        ToggleButton fx = null!, fm = null!;
        void Modo(bool x)
        {
            xtream = x;
            fx.IsChecked = x; fm.IsChecked = !x;
            parteXtream.IsVisible = x; parteM3u.IsVisible = !x; formato.IsVisible = x;
        }
        fx = Ficha("Xtream Codes", xtream, () => Modo(true));
        fm = Ficha(S("Lista M3U"), !xtream, () => Modo(false));
        Modo(xtream);

        var salvar = Ui.Botao(S("Conectar e salvar"), null, "ouro", null);
        salvar.Click += async (_, _) =>
        {
            erro.IsVisible = false;
            var nova = new Conta
            {
                Id = existente?.Id ?? Guid.NewGuid().ToString("N")[..10], Tipo = TipoDeConta.Iptv,
                Guia = string.IsNullOrWhiteSpace(guiaCampo.Text) ? null : guiaCampo.Text.Trim(),
                Formato = hls.IsChecked == true && xtream ? "m3u8" : null,
                Agente = string.IsNullOrWhiteSpace(agente.Text) ? null : agente.Text.Trim(),
            };
            (string servidor, string usuario, string senha)? doXtream = null;
            if (xtream)
            {
                if (string.IsNullOrWhiteSpace(servidor.Text) || string.IsNullOrWhiteSpace(usuario.Text) || (senha.Text is not { Length: > 0 } && existente is not { Usuario.Length: > 0 }))
                { erro.Text = S("Digite o servidor, o usuário e a senha."); erro.IsVisible = true; return; }
                doXtream = (servidor.Text, usuario.Text.Trim(), senha.Text is { Length: > 0 } sn ? sn : segredoAtual);
            }
            else if (arquivoNovo == null && !deArquivo) doXtream = XtreamApi.DaLista(enderecoLista.Text ?? "");

            string segredo;
            if (!xtream && arquivoNovo != null)
            {
                nova.Endereco = Path.GetFileName(arquivoNovo);
                segredo = Iptv.PrefixoDeArquivo + nova.Id + ".m3u";
            }
            else if (!xtream && deArquivo && arquivoNovo == null)
            {
                nova.Endereco = existente!.Endereco;
                segredo = segredoAtual;
            }
            else if (doXtream is { } dx)
            {
                var principal = XtreamApi.Normalizar(dx.servidor);
                nova.Endereco = principal;
                nova.Usuario = dx.usuario;
                nova.Reservas = reservas.Children.OfType<Grid>().Select(g => XtreamApi.Normalizar(((TextBox)g.Children[0]).Text ?? ""))
                    .Where(e => e.Length > 0 && e != principal).Distinct().ToList();
                segredo = dx.senha;
            }
            else
            {
                var texto = enderecoLista.Text?.Trim() ?? "";
                if (!Uri.TryCreate(texto, UriKind.Absolute, out var u) || u.Host.Length == 0 || !u.Scheme.StartsWith("http"))
                { erro.Text = S("Endereço inválido."); erro.IsVisible = true; return; }
                // só o servidor fica à vista; o endereço inteiro, que costuma levar usuário e senha, vai no segredo
                nova.Endereco = $"{u.Scheme}://{u.Host}";
                segredo = texto;
            }
            nova.Segredo = segredo;
            nova.Nome = string.IsNullOrWhiteSpace(nome.Text) ? nova.EnderecoCurto : nome.Text.Trim();

            // só apelido, guia, formato ou User-Agent mudaram: salva sem ir ao provedor (ler a lista
            // inteira de novo a cada ajuste falhava quando o provedor estava segurando a conta)
            if (existente != null && arquivoNovo == null && existente.Endereco == nova.Endereco && existente.Usuario == nova.Usuario
                && existente.Reservas.SequenceEqual(nova.Reservas) && segredoAtual == segredo)
            {
                Contas.Salvar(nova);
                if (existente.Guia != nova.Guia) _ = Iptv.AtualizarGuia(nova, forcar: true);
                Dialogo.Fechar();
                AbrirConta(nova);
                return;
            }

            salvar.IsEnabled = false; salvar.Content = S("Conectando…");
            try
            {
                ListaIptv lida;
                if (!xtream && arquivoNovo != null)
                {
                    var origem = arquivoNovo;
                    lida = await Task.Run(() =>
                    {
                        using (var f = new StreamReader(origem)) { var l = LeitorM3U.Ler(f); File.Copy(origem, Iptv.ArquivoDaLista(segredo), true); return l; }
                    });
                }
                else lida = await Iptv.Ler(nova, segredo);
                Contas.Salvar(nova);
                Iptv.Guardar(nova, lida);
                _ = Iptv.AtualizarGuia(nova, forcar: true);
                Dialogo.Fechar();
                AbrirConta(nova);
                Abriu?.Invoke("conta:" + nova.Id);
            }
            catch (Exception e)
            {
                erro.Text = e is ErroIptv or ErroDeServidor ? e.Message : F("Não consegui conectar: {0}", e.Message);
                erro.IsVisible = true;
            }
            finally { salvar.IsEnabled = true; salvar.Content = S("Conectar e salvar"); }
        };
        var botoes = Ui.Pilha(10, Orientation.Horizontal, Ui.Botao(S("Cancelar"), null, "vidro", Dialogo.Fechar), salvar);
        botoes.HorizontalAlignment = HorizontalAlignment.Right;
        var corpo = Ui.Pilha(12, Orientation.Vertical,
            Ui.Texto(existente == null ? S("Nova conta IPTV") : S("Editar conta IPTV"), 20, FontWeight.ExtraBold),
            Ui.Pilha(8, Orientation.Horizontal, fx, fm),
            nome, parteXtream, parteM3u, guiaCampo,
            Ui.Texto(S("Em branco, o app usa o guia indicado pelo provedor."), 12, FontWeight.Normal, "tenue"),
            Ui.Texto(S("Avançado"), 14, FontWeight.Bold), formato, agente,
            Ui.Texto(S("Se os canais demoram a abrir ou travam ao trocar, experimente o formato HLS. O User-Agent é como o app se apresenta ao provedor: use só se o provedor pedir um. Em branco, o padrão."), 12, FontWeight.Normal, "tenue"),
            erro,
            Ui.Texto(S("O LibertyX não vende nem fornece canais, listas ou assinaturas. Use apenas listas que você tem o direito de assistir."), 11.5, FontWeight.Normal, "tenue"),
            botoes);
        Dialogo.Mostrar(corpo, 540);
    }
}

/// <summary>Imagens da internet (logotipos de canal, capas): baixadas no máximo seis de cada vez, guardadas na memória.</summary>
public static class ImagemRemota
{
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new();
    private static readonly SemaphoreSlim Vagas = new(6);

    public static void Carregar(string? url, Image img, int largura, Action? veio = null)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        var tarefa = Cache.GetOrAdd(url + "|" + largura, _ => Baixar(url, largura));
        if (tarefa.IsCompletedSuccessfully) { Pronto(tarefa.Result); return; }
        tarefa.ContinueWith(t => Dispatcher.UIThread.Post(() => Pronto(t.IsCompletedSuccessfully ? t.Result : null)));

        void Pronto(Bitmap? b)
        {
            if (b == null) return;
            img.Source = b;
            veio?.Invoke();
        }
    }

    private static async Task<Bitmap?> Baixar(string url, int largura)
    {
        await Vagas.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var bytes = await Iptv.Http.GetByteArrayAsync(url, cts.Token);
            return Bitmap.DecodeToWidth(new MemoryStream(bytes), largura);
        }
        catch { return null; }
        finally { Vagas.Release(); }
    }
}

/// <summary>
/// O guia em grade: uma linha por canal, os programas como blocos na linha do tempo, um traço dourado
/// no agora. A roda com Shift (ou os botões ‹ ›) anda no tempo; clicar num canal abre ele.
/// </summary>
public sealed class GradeDoGuia : StackPanel
{
    private const double Coluna = 170, Linha = 58, PorMinuto = 4.2, Cabeca = 26;
    private readonly Conta _conta;
    private readonly List<CanalIptv> _canais;
    private readonly Action<CanalIptv> _tocar;
    private readonly long _inicio;
    private double _desloc;
    private readonly Desenho _desenho;

    public GradeDoGuia(Conta conta, List<CanalIptv> canais, Action<CanalIptv> tocar)
    {
        _conta = conta; _canais = canais; _tocar = tocar;
        const long meiaHora = 30 * 60_000L;
        long agora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _inicio = agora - meiaHora - (agora - meiaHora) % meiaHora;
        Spacing = 6;
        var setas = Ui.Pilha(6, Orientation.Horizontal,
            Ui.BotaoIcone(Icones.Retroceder, S("Mais cedo"), () => Andar(-60), "vidro", 16),
            Ui.Botao(S("Agora"), null, "vidro", () => { _desloc = 0; _desenho!.InvalidateVisual(); }),
            Ui.BotaoIcone(Icones.Avancar, S("Mais tarde"), () => Andar(60), "vidro", 16));
        Children.Add(setas);
        _desenho = new Desenho(this) { Height = Cabeca + canais.Count * Linha, Cursor = new Cursor(StandardCursorType.Hand) };
        Children.Add(_desenho);
    }

    private void Andar(double minutos)
    {
        _desloc = Math.Clamp(_desloc + minutos, 0, 30 * 60 - 120);
        _desenho.InvalidateVisual();
    }

    private sealed class Desenho(GradeDoGuia g) : Control
    {
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Math.Abs(e.Delta.X) < 0.01) return;
            g.Andar(-(Math.Abs(e.Delta.X) > 0.01 ? e.Delta.X : e.Delta.Y) * 30);
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            var p = e.GetPosition(this);
            int i = (int)((p.Y - Cabeca) / Linha);
            if (p.Y >= Cabeca && i >= 0 && i < g._canais.Count) g._tocar(g._canais[i]);
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, area = w - Coluna;
            if (area <= 40) return;
            var texto = Ui.Pincel("Texto"); var tenue = Ui.Pincel("Tenue"); var apagado = Ui.Pincel("Apagado");
            var vidro = Ui.Pincel("Vidro"); var borda = new Pen(Ui.Pincel("VidroBorda"), 0.8);
            var ouro = (ISolidColorBrush)Ui.Pincel("Ouro");
            var noAr = new SolidColorBrush(ouro.Color, 0.22);
            var fonte = new Typeface(Ui.Fonte);
            var fonteNegrito = new Typeface(Ui.Fonte, FontStyle.Normal, FontWeight.SemiBold);
            long agora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double X(long t) => Coluna + ((t - g._inicio) / 60_000.0 - g._desloc) * PorMinuto;
            ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

            // as horas, de meia em meia
            using (ctx.PushClip(new Rect(Coluna, 0, area, Cabeca)))
                for (long t = g._inicio; t < g._inicio + 30 * 3600_000L; t += 30 * 60_000L)
                {
                    double x = X(t);
                    if (x < Coluna - 80 || x > w) continue;
                    ctx.DrawText(Txt(DateTimeOffset.FromUnixTimeMilliseconds(t).LocalDateTime.ToString("t", Textos.Cultura), 11, fonte, apagado), new Point(x + 4, 5));
                }

            for (int i = 0; i < g._canais.Count; i++)
            {
                var c = g._canais[i];
                double y = Cabeca + i * Linha;
                // o canal
                var nome = Txt(c.Rotulo, 12, fonteNegrito, texto, Coluna - 14);
                using (ctx.PushClip(new Rect(0, y, Coluna - 6, Linha)))
                    ctx.DrawText(nome, new Point(4, y + (Linha - nome.Height) / 2));
                var programas = Iptv.Programas(g._conta, c);
                using (ctx.PushClip(new Rect(Coluna, y, area, Linha)))
                {
                    if (programas.Count == 0)
                    {
                        var r = new Rect(Coluna + 1, y + 2, area - 2, Linha - 4);
                        ctx.DrawRectangle(vidro, borda, r, 6, 6);
                        ctx.DrawText(Txt(S("Sem guia"), 11, fonte, tenue), new Point(r.X + 8, r.Y + (r.Height - 15) / 2));
                    }
                    foreach (var p in programas)
                    {
                        double x0 = X(p.Inicio), x1 = X(p.Fim);
                        if (x1 < Coluna || x0 > w) continue;
                        var r = new Rect(x0 + 1, y + 2, Math.Max(2, x1 - x0 - 2), Linha - 4);
                        bool ar = p.Inicio <= agora && p.Fim > agora;
                        ctx.DrawRectangle(ar ? noAr : vidro, borda, r, 6, 6);
                        double tx = Math.Max(r.X, Coluna) + 7, larg = r.Right - tx - 6;
                        if (larg < 16) continue;
                        ctx.DrawText(Txt(p.Titulo, 11.5, fonteNegrito, texto, larg), new Point(tx, r.Y + 6));
                        ctx.DrawText(Txt(p.Horario, 10, fonte, tenue, larg), new Point(tx, r.Y + 24));
                    }
                }
            }
            // o agora
            double xa = X(agora);
            if (xa >= Coluna && xa < w) ctx.FillRectangle(ouro, new Rect(xa - 1, Cabeca - 4, 2, Bounds.Height - Cabeca + 4));
        }

        private static FormattedText Txt(string s, double tam, Typeface f, IBrush cor, double? max = null)
        {
            var ft = new FormattedText(s, Textos.Cultura, FlowDirection.LeftToRight, f, tam, cor) { MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            if (max is { } m) ft.MaxTextWidth = Math.Max(1, m);
            return ft;
        }
    }
}
