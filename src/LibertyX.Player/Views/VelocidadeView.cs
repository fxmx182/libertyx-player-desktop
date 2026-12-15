using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LibertyX.Player.Core;
using LibertyX.Player.Rede;
using static LibertyX.Player.Core.Textos;

namespace LibertyX.Player.Views;

/// <summary>
/// Ajustes › Teste de velocidade, como no celular e no iPhone: o velocímetro (escala logarítmica de 1
/// a 1000 Mb/s), a onda da banda, o veredito do que dá para tocar e a lista dos servidores, cada um
/// com o último resultado. O teste segue rodando com a janela fechada; ao voltar, ela mostra onde está.
/// </summary>
public static class VelocidadeView
{
    public static void Mostrar()
    {
        TesteDeVelocidade.Carregar();
        var alvos = AlvoDeTeste.Todos();
        if (alvos.Count == 0)
        {
            Dialogo.Mostrar(Ui.Pilha(12, Orientation.Vertical,
                Ui.Texto(S("Nenhum servidor para medir"), 20, FontWeight.ExtraBold),
                Ui.Texto(S("Cadastre um servidor SMB, Jellyfin, Emby ou WebDAV em Arquivos e volte aqui."), 13.5, FontWeight.Normal, "apagado"),
                Direita(Ui.Botao(S("Fechar"), null, "vidro", Dialogo.Fechar))), 520);
            return;
        }

        var medidor = new Velocimetro { Width = 230, Height = 176 };
        var numero = Ui.Linha("—", 36, FontWeight.ExtraBold);
        numero.HorizontalAlignment = HorizontalAlignment.Center;
        var unidade = Ui.Linha("Mb/s", 13, FontWeight.SemiBold, "apagado");
        unidade.HorizontalAlignment = HorizontalAlignment.Center;
        var centro = Ui.Pilha(0, Orientation.Vertical, numero, unidade);
        centro.VerticalAlignment = VerticalAlignment.Center;
        centro.Margin = new Thickness(0, 28, 0, 0);
        var mostrador = new Grid { Width = 230, Height = 176, HorizontalAlignment = HorizontalAlignment.Center };
        mostrador.Children.Add(medidor);
        mostrador.Children.Add(centro);

        var estado = Ui.Texto("", 14, FontWeight.SemiBold);
        estado.TextAlignment = TextAlignment.Center;
        var detalhe = Ui.Texto("", 12.5, FontWeight.Normal, "apagado");
        detalhe.TextAlignment = TextAlignment.Center;
        var barra = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, Margin = new Thickness(40, 2) };
        var onda = new Onda { Height = 46, Margin = new Thickness(10, 0) };
        var degraus = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var numeros = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };

        var lista = new StackPanel { Spacing = 2 };
        var todos = Ui.Botao(S("Testar todos"), Icones.Velocidade, "ouro", null);
        todos.Click += (_, _) =>
        {
            if (TesteDeVelocidade.Rodando) TesteDeVelocidade.Cancelar();
            else TesteDeVelocidade.Testar(AlvoDeTeste.Todos());
        };

        string chaveDaLista = "";
        void Atualizar()
        {
            var t = TesteDeVelocidade.EmTeste;
            var alvosAgora = AlvoDeTeste.Todos();
            var foco = t ?? TesteDeVelocidade.Ultimo;
            var alvo = alvosAgora.FirstOrDefault(a => a.Id == foco);
            ResultadoDeVelocidade? r = foco != null && t == null && TesteDeVelocidade.Resultados.TryGetValue(foco, out var x) ? x : null;
            string? falha = foco != null && t == null && TesteDeVelocidade.Falhas.TryGetValue(foco, out var f) ? f : null;

            double mbps = t != null ? TesteDeVelocidade.Agora : r?.Mbps ?? 0;
            medidor.Fracao = TesteDeVelocidade.Fracao(mbps);
            medidor.Ativo = t != null || r != null;
            numero.Text = t == null && r == null ? "—" : mbps >= 100 ? mbps.ToString("0", Cultura) : mbps.ToString("0.0", Cultura);
            barra.IsVisible = t != null;
            barra.Value = TesteDeVelocidade.Progresso;
            onda.Pontos = t != null ? [.. TesteDeVelocidade.Amostras] : r?.Amostras ?? [];
            onda.IsVisible = onda.Pontos.Count > 1;

            if (t != null)
            {
                estado.Text = alvo?.Nome ?? "";
                detalhe.Text = TesteDeVelocidade.Etapa switch
                {
                    TesteDeVelocidade.Fase.Resposta => S("Medindo a resposta"),
                    TesteDeVelocidade.Fase.Preparando => S("Procurando o que ler"),
                    _ => TesteDeVelocidade.Lendo is { } l ? F("Lendo {0}", l) : S("Lendo do servidor"),
                } + (TesteDeVelocidade.Resposta is { } ms ? $" · {S("Resposta")} {Ms(ms)}" : "");
            }
            else if (r != null && alvo != null)
            {
                var (nota, veredito) = DegrausDeQualidade.Nota(r.Mbps);
                estado.Text = $"{alvo.Nome} · {nota}";
                detalhe.Text = veredito;
            }
            else if (falha != null && alvo != null) { estado.Text = alvo.Nome + " · " + S("Não deu para medir"); detalhe.Text = falha; }
            else { estado.Text = S("Teste de velocidade"); detalhe.Text = S("Quanto cada servidor entrega até este computador"); }

            degraus.Children.Clear();
            numeros.Children.Clear();
            if (r != null && t == null)
            {
                foreach (var (nome, minimo) in DegrausDeQualidade.Todos)
                {
                    bool da = r.Mbps >= minimo;
                    var chip = Ui.Selo(nome, da ? Ui.Pincel("Ouro") : Ui.Pincel("VidroBorda"), da ? Brushes.Black : Ui.Pincel("Tenue"));
                    chip.Margin = new Thickness(3);
                    degraus.Children.Add(chip);
                }
                void Num(string rotulo, string valor)
                {
                    var p = Ui.Pilha(0, Orientation.Vertical, Ui.Linha(valor, 15, FontWeight.Bold), Ui.Linha(rotulo, 11.5, FontWeight.Normal, "tenue"));
                    p.Margin = new Thickness(14, 4);
                    numeros.Children.Add(p);
                }
                if (r.Resposta is { } resp) Num(S("Resposta"), Ms(resp));
                if (r.Variacao is { } v) Num(S("Variação"), "±" + Ms(v));
                Num(S("Pico"), r.Pico.ToString("0", Cultura) + " Mb/s");
                var rede = string.Join(" · ", new[] { r.Interface, r.NaRedeDeCasa is { } casa ? (casa ? S("Rede de casa") : S("Internet")) : null }.Where(s => s != null));
                if (rede.Length > 0) Num(S("Rede"), rede);
                Num(S("Lido"), F("{0} em {1} s", Tamanho((long)(r.Megabytes * 1e6)), Math.Round(r.Segundos)));
            }

            // a lista só é refeita quando muda o que ela mostra (não a cada passo do teste)
            var chave = string.Join("|", alvosAgora.Select(a => a.Id + ":" + (a.Id == t) + ":" + TesteDeVelocidade.Fila.Contains(a.Id)
                + ":" + (TesteDeVelocidade.Resultados.TryGetValue(a.Id, out var rr) ? rr.Quando : 0) + ":" + TesteDeVelocidade.Falhas.ContainsKey(a.Id)));
            if (chave != chaveDaLista)
            {
                chaveDaLista = chave;
                lista.Children.Clear();
                foreach (var a in alvosAgora) lista.Children.Add(LinhaDoServidor(a));
            }
            todos.Content = Ui.Pilha(8, Orientation.Horizontal,
                Ui.Icone(TesteDeVelocidade.Rodando ? Icones.Fechar : Icones.Velocidade, 18, Brushes.Black),
                Ui.Linha(TesteDeVelocidade.Rodando ? S("Parar") : S("Testar todos"), 14, FontWeight.Bold, "escuro"));
        }

        var rolagem = new ScrollViewer { MaxHeight = 200, Content = lista, Margin = new Thickness(-6, 0) };
        var rodape = Ui.Texto(S("O teste lê um arquivo de verdade, do jeito que o player lê ao tocar, e não grava nada no servidor. No SMB e no WebDAV ele usa o maior arquivo que achar; no Jellyfin e no Emby, o teste de banda do próprio servidor. A resposta é o tempo de ida e volta até o servidor: quanto menor, mais rápido o vídeo abre e a busca assenta."),
            11.5, FontWeight.Normal, "tenue");
        // o "Testar todos" no alto, à vista mesmo numa tela baixa
        var cabecalho = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titulo = Ui.Texto(S("Teste de velocidade"), 20, FontWeight.ExtraBold);
        titulo.VerticalAlignment = VerticalAlignment.Center;
        cabecalho.Children.Add(titulo);
        Grid.SetColumn(todos, 1);
        cabecalho.Children.Add(todos);
        var conteudo = Ui.Pilha(8, Orientation.Vertical,
            cabecalho, mostrador, estado, detalhe, barra, onda, numeros, degraus,
            new Border { Height = 1, Background = Ui.Pincel("VidroBorda"), Margin = new Thickness(0, 4) },
            rolagem, rodape,
            Direita(Ui.Botao(S("Fechar"), null, "vidro", Dialogo.Fechar)));

        void AoMudar() => Atualizar();
        TesteDeVelocidade.Mudou += AoMudar;
        conteudo.DetachedFromVisualTree += (_, _) => TesteDeVelocidade.Mudou -= AoMudar;
        Atualizar();
        Dialogo.Mostrar(conteudo, 640);
    }

    private static Control LinhaDoServidor(AlvoDeTeste a)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(6, 6) };
        Control icone = a.Smb != null ? MainWindow.Logo("smb", 22)
            : a.Conta!.Tipo == TipoDeConta.Jellyfin ? MainWindow.Logo("jellyfin", 22)
            : Ui.Icone(a.Conta.Tipo == TipoDeConta.WebDav ? Icones.Nuvem : Icones.Servidor, 22, Ui.Pincel("Ouro"));
        icone.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(icone);
        var textos = Ui.Pilha(1, Orientation.Vertical, Ui.Linha(a.Nome, 14, FontWeight.SemiBold), Ui.Linha($"{a.Tipo} · {a.Endereco}", 12, FontWeight.Normal, "tenue"));
        textos.Margin = new Thickness(12, 0); textos.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(textos, 1); g.Children.Add(textos);

        string valor; string? classe = "apagado";
        if (TesteDeVelocidade.EmTeste == a.Id) { valor = S("Medindo…"); classe = null; }
        else if (TesteDeVelocidade.Fila.Contains(a.Id)) valor = S("Na fila");
        else if (TesteDeVelocidade.Falhas.ContainsKey(a.Id)) valor = S("Não deu para medir");
        else if (TesteDeVelocidade.Resultados.TryGetValue(a.Id, out var r))
        {
            valor = r.Mbps.ToString(r.Mbps >= 100 ? "0" : "0.0", Cultura) + " Mb/s" + (r.Resposta is { } ms ? " · " + Ms(ms) : "");
            classe = null;
        }
        else valor = S("Ainda não medido");
        var v = Ui.Linha(valor, 13, FontWeight.SemiBold, classe);
        v.VerticalAlignment = VerticalAlignment.Center; v.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(v, 2); g.Children.Add(v);
        var b = Ui.Botao(S("Testar"), null, "vidro", () => TesteDeVelocidade.Testar([a]));
        b.IsEnabled = TesteDeVelocidade.EmTeste != a.Id;
        Grid.SetColumn(b, 3); g.Children.Add(b);
        ToolTip.SetTip(g, TesteDeVelocidade.Falhas.TryGetValue(a.Id, out var falha) ? falha : null);
        return g;
    }

    private static string Ms(double ms) => (ms < 10 ? ms.ToString("0.0", Cultura) : ms.ToString("0", Cultura)) + " ms";

    private static Control Direita(params Control[] botoes)
    {
        var p = Ui.Pilha(10, Orientation.Horizontal, botoes);
        p.HorizontalAlignment = HorizontalAlignment.Right;
        return p;
    }

    /// <summary>O arco do velocímetro, 270°, de 1 a 1000 Mb/s em escala logarítmica, com as marcas 1, 10, 100 e 1000.</summary>
    private sealed class Velocimetro : Control
    {
        private double _fracao;
        public double Fracao { get => _fracao; set { _fracao = value; InvalidateVisual(); } }
        private bool _ativo;
        public bool Ativo { get => _ativo; set { _ativo = value; InvalidateVisual(); } }

        private const double Inicio = 135, Varredura = 270;

        public override void Render(DrawingContext ctx)
        {
            double cx = Bounds.Width / 2, cy = Bounds.Height * 0.56, r = Math.Min(Bounds.Width / 2, Bounds.Height * 0.56) - 14;
            Arco(ctx, cx, cy, r, 0, 1, new Pen(Ui.Pincel("VidroBorda"), 12, lineCap: PenLineCap.Round));
            if (_ativo && _fracao > 0.001) Arco(ctx, cx, cy, r, 0, _fracao, new Pen(Ui.Pincel("Ouro"), 12, lineCap: PenLineCap.Round));
            var tenue = Ui.Pincel("Tenue");
            string[] rotulos = ["1", "10", "100", "1000"];
            for (int i = 0; i < 4; i++)
            {
                double ang = (Inicio + Varredura * i / 3.0) * Math.PI / 180;
                var p = new Point(cx + Math.Cos(ang) * (r - 24), cy + Math.Sin(ang) * (r - 24));
                var ft = new FormattedText(rotulos[i], Textos.Cultura, FlowDirection.LeftToRight, new Typeface(Ui.Fonte), 10.5, tenue);
                ctx.DrawText(ft, new Point(p.X - ft.Width / 2, p.Y - ft.Height / 2));
            }
        }

        private static void Arco(DrawingContext ctx, double cx, double cy, double r, double de, double ate, Pen caneta)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                int passos = Math.Max(2, (int)((ate - de) * 90));
                for (int i = 0; i <= passos; i++)
                {
                    double ang = (Inicio + Varredura * (de + (ate - de) * i / passos)) * Math.PI / 180;
                    var p = new Point(cx + Math.Cos(ang) * r, cy + Math.Sin(ang) * r);
                    if (i == 0) c.BeginFigure(p, false); else c.LineTo(p);
                }
                c.EndFigure(false);
            }
            ctx.DrawGeometry(null, caneta, g);
        }
    }

    /// <summary>A banda ao longo da leitura: uma linha dourada sobre um preenchimento suave.</summary>
    private sealed class Onda : Control
    {
        private List<double> _pontos = [];
        public List<double> Pontos { get => _pontos; set { _pontos = value; InvalidateVisual(); } }

        public override void Render(DrawingContext ctx)
        {
            if (_pontos.Count < 2) return;
            double w = Bounds.Width, h = Bounds.Height, max = Math.Max(1, _pontos.Max());
            var g = new StreamGeometry();
            var area = new StreamGeometry();
            Point P(int i) => new(w * i / (_pontos.Count - 1), h - 2 - (h - 4) * _pontos[i] / max);
            using (var c = g.Open())
            {
                c.BeginFigure(P(0), false);
                for (int i = 1; i < _pontos.Count; i++) c.LineTo(P(i));
                c.EndFigure(false);
            }
            using (var c = area.Open())
            {
                c.BeginFigure(new Point(0, h), true);
                for (int i = 0; i < _pontos.Count; i++) c.LineTo(P(i));
                c.LineTo(new Point(w, h));
                c.EndFigure(true);
            }
            var ouro = (ISolidColorBrush)Ui.Pincel("Ouro");
            ctx.DrawGeometry(new SolidColorBrush(ouro.Color, 0.16), null, area);
            ctx.DrawGeometry(null, new Pen(ouro, 2, lineJoin: PenLineJoin.Round), g);
        }
    }
}
