using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LibertyX.Player.Views;
using static LibertyX.Player.Core.Textos;

namespace LibertyX.Player.Core;

/// <summary>
/// Pede a nota da Microsoft Store na hora certa, como o iPhone pede a da App Store: depois de a pessoa
/// ter visto vídeos de verdade. A nota é o que mais pesa na busca da loja, e quem pede cedo demais (na
/// primeira abertura, no meio de um filme) só colhe estrela baixa. Aqui o pedido espera:
/// <list type="bullet">
/// <item><b>4 sessões boas</b>: um vídeo assistido por 10 minutos ou até o fim;</item>
/// <item><b>3 dias</b> desde a primeira sessão boa — a pessoa já voltou ao app outras vezes;</item>
/// <item>o <b>player fechado</b>: nunca no meio do vídeo;</item>
/// <item><b>uma vez por versão</b> do app.</item>
/// </list>
/// Só no app da Microsoft Store: a Snap Store não tem notas, e o instalador do site não está em loja nenhuma.
/// </summary>
public static class Avaliacao
{
    public const string IdNaLoja = "9N4QCW9D95JV";
    private const int SessoesMinimas = 4;
    private const double DiasMinimos = 3;
    /// <summary>Assistir isso de um vídeo já conta como sessão boa.</summary>
    private const double SegundosMinimos = 600;

    /// <summary>O vídeo saiu de cena depois de <paramref name="segundos"/> no player (ou chegou ao fim, com <paramref name="acabou"/>).</summary>
    public static void Registrar(double segundos, bool acabou)
    {
        if (!acabou && segundos < SegundosMinimos) return;
        var p = Prefs.Atual;
        p.AvaliacaoSessoes++;
        p.AvaliacaoPrimeira ??= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        p.Salvar();
    }

    /// <summary>Chamado com o player já fechado, de volta à biblioteca.</summary>
    public static void TalvezPedir(string versao)
    {
        var p = Prefs.Atual;
        if ((!PlayerPadrao.Msix && Environment.GetEnvironmentVariable("LIBERTYX_AVALIACAO") != "1") || p.AvaliacaoVersao == versao
            || p.AvaliacaoSessoes < SessoesMinimas || p.AvaliacaoPrimeira is not { } primeira
            || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - primeira < DiasMinimos * 86_400) return;
        p.AvaliacaoVersao = versao;
        p.Salvar();
        // um instante depois de a biblioteca aparecer: por cima da troca de tela, o pedido passaria despercebido
        Avalonia.Threading.DispatcherTimer.RunOnce(Mostrar, TimeSpan.FromMilliseconds(1200));
    }

    private static void Mostrar()
    {
        var estrelas = Ui.Pilha(4, Orientation.Horizontal, [.. Enumerable.Range(0, 5).Select(_ => (Control)Ui.Icone(Icones.Estrela, 26, Ui.Pincel("Ouro")))]);
        estrelas.HorizontalAlignment = HorizontalAlignment.Center;
        var avaliar = Ui.Botao(S("Avaliar na loja"), Icones.Estrela, "ouro", () =>
        {
            Dialogo.Fechar();
            Ui.Abrir("ms-windows-store://review/?ProductId=" + IdNaLoja);
        });
        var botoes = Ui.Pilha(10, Orientation.Horizontal, Ui.Botao(S("Agora não"), null, "vidro", Dialogo.Fechar), avaliar);
        botoes.HorizontalAlignment = HorizontalAlignment.Right;
        Dialogo.Mostrar(Ui.Pilha(14, Orientation.Vertical,
            estrelas,
            Ui.Texto(S("Está gostando do LibertyX Player?"), 20, FontWeight.ExtraBold),
            Ui.Texto(S("Uma nota na Microsoft Store ajuda muito: é ela que faz outras pessoas acharem o app. Leva menos de um minuto."), 13.5, FontWeight.Normal, "apagado"),
            botoes), 460);
    }
}
