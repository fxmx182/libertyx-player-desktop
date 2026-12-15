using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using LibertyX.Player.Core;
using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace LibertyX.Player.Rede;

// O teste de velocidade do celular e do iPhone: mede cada servidor como o player o usa — primeiro a
// resposta (quanto demora a ida e volta), depois a banda, lendo um arquivo de verdade por alguns
// segundos, sem gravar nada no servidor.

/// <summary>Um servidor da lista do teste: os SMB e as contas HTTP (WebDAV, Jellyfin, Emby) numa lista só.</summary>
public sealed class AlvoDeTeste
{
    public Servidor? Smb { get; }
    public Conta? Conta { get; }

    private AlvoDeTeste(Servidor? smb, Conta? conta) { Smb = smb; Conta = conta; }

    public string Id => Smb?.Id ?? Conta!.Id;
    public string Nome => Smb?.Nome ?? Conta!.Nome;
    public string Tipo => Smb != null ? "SMB" : Conta!.NomeDoTipo;
    public string Endereco => Smb?.Host ?? Conta!.EnderecoCurto;

    /// <summary>Onde bater para medir a resposta: o mesmo servidor e a mesma porta que o player usa.</summary>
    public (string host, int porta)? HostEPorta
    {
        get
        {
            if (Smb != null)
            {
                var h = Smb.Host.Trim();
                if (h.LastIndexOf(':') is int dp and > 0 && !h.Contains(']') && h.Count(c => c == ':') == 1 && int.TryParse(h[(dp + 1)..], out var p)) return (h[..dp], p);
                return (h.Trim('[', ']'), 445);
            }
            if (!Uri.TryCreate(Conta!.Endereco, UriKind.Absolute, out var u) || u.Host.Length == 0) return null;
            return (u.Host.Trim('[', ']'), u.Port);
        }
    }

    public static List<AlvoDeTeste> Todos() =>
        [.. Servidores.Lista.Select(s => new AlvoDeTeste(s, null)), .. Contas.Lista.Where(c => c.Tipo != TipoDeConta.Iptv).Select(c => new AlvoDeTeste(null, c))];
}

public sealed record ResultadoDeVelocidade(
    /// <summary>A banda sustentada, em megabits por segundo — a unidade da operadora e do roteador.</summary>
    double Mbps,
    double Pico,
    /// <summary>Ida e volta até o servidor, em milissegundos.</summary>
    double? Resposta,
    /// <summary>Quanto a resposta varia de uma vez para outra: Wi-Fi disputado ou sinal fraco.</summary>
    double? Variacao,
    string? Ip,
    string? Interface,
    double Megabytes,
    double Segundos,
    long Quando,
    /// <summary>A banda a cada instante, para o desenho da onda.</summary>
    List<double> Amostras,
    /// <summary>O que foi lido: o nome do arquivo ou o teste do próprio servidor.</summary>
    string? Lido,
    /// <summary>Quantas vezes a leitura caiu e foi refeita durante o teste.</summary>
    int Tropecos)
{
    /// <summary>Endereço da rede de casa (ou de VPN) e não da internet.</summary>
    public bool? NaRedeDeCasa => Ip is { } i ? EhLocal(i) : null;

    public static bool EhLocal(string ip)
    {
        var p = ip.Split('.').Select(x => int.TryParse(x, out var n) ? n : -1).ToArray();
        if (p.Length == 4 && p.All(x => x >= 0))
            return p[0] is 10 or 127 || (p[0] == 192 && p[1] == 168) || (p[0] == 169 && p[1] == 254) || (p[0] == 172 && p[1] is >= 16 and <= 31)
                // Tailscale e afins: endereço de operadora, mas é a sua rede
                || (p[0] == 100 && p[1] is >= 64 and <= 127);
        var v6 = ip.ToLowerInvariant();
        return v6 == "::1" || v6.StartsWith("fe80") || v6.StartsWith("fd") || v6.StartsWith("fc");
    }
}

/// <summary>O que dá para tocar com cada banda, com folga para os picos — um filme de 40 Mb/s em média passa de 80 nas cenas de ação.</summary>
public static class DegrausDeQualidade
{
    public static readonly (string nome, double minimo)[] Todos = [("SD", 4), ("720p", 8), ("1080p", 20), ("4K", 60), ("Remux 4K", 130)];

    /// <summary>O nome e a frase de cada faixa de banda.</summary>
    public static (string nota, string veredito) Nota(double mbps) => mbps switch
    {
        >= 300 => (Textos.S("Voando"), Textos.S("Toca qualquer coisa com folga, até remux 4K.")),
        >= 130 => (Textos.S("Excelente"), Textos.S("Toca qualquer coisa com folga, até remux 4K.")),
        >= 60 => (Textos.S("Muito boa"), Textos.S("Toca 4K. Um remux 4K pesado pode engasgar nos picos.")),
        >= 20 => (Textos.S("Boa"), Textos.S("Toca 1080p com folga; 4K pode parar para carregar.")),
        >= 8 => (Textos.S("Razoável"), Textos.S("Toca 720p. Um 1080p de taxa alta pode parar para carregar.")),
        _ => (Textos.S("Fraca"), Textos.S("Lenta para vídeo. Chegue mais perto do roteador ou use a rede de 5 GHz.")),
    };
}

/// <summary>
/// O teste. Roda na linha da interface (o laço só espera e soma); quem lê da rede são tarefas à
/// parte, que contam os bytes num <see cref="Contador"/>. A tela lê o estado daqui a cada passo,
/// pelo <see cref="Mudou"/>.
/// </summary>
public static class TesteDeVelocidade
{
    public enum Fase { Parado, Resposta, Preparando, Baixando, Pronto, Falhou }

    public static string? EmTeste { get; private set; }
    public static Fase Etapa { get; private set; } = Fase.Parado;
    /// <summary>A banda neste instante, em Mb/s.</summary>
    public static double Agora { get; private set; }
    public static List<double> Amostras { get; } = [];
    /// <summary>De 0 a 1, a parte da leitura já feita.</summary>
    public static double Progresso { get; private set; }
    public static string? Lendo { get; private set; }
    public static double? Resposta { get; private set; }
    public static Dictionary<string, ResultadoDeVelocidade> Resultados { get; } = [];
    public static Dictionary<string, string> Falhas { get; } = [];
    /// <summary>Os que ainda vão ser medidos no "Testar todos".</summary>
    public static List<string> Fila { get; } = [];
    /// <summary>O último medido, que o velocímetro mostra quando nada está rodando.</summary>
    public static string? Ultimo { get; private set; }
    public static event Action? Mudou;

    /// <summary>Quanto dura a leitura. Curto demais e o Wi-Fi não chega a acelerar; longo demais e ninguém espera o "Testar todos".</summary>
    private const double Duracao = 8;
    private static string Arquivo => Path.Combine(Caminhos.Config, "velocidades.json");
    private static CancellationTokenSource? _cancelar;
    private static bool _carregado;

    public static bool Rodando => EmTeste != null || Fila.Count > 0;

    /// <summary>Os resultados guardados, uma vez por processo.</summary>
    public static void Carregar()
    {
        if (_carregado) return;
        _carregado = true;
        try
        {
            if (File.Exists(Arquivo) && JsonSerializer.Deserialize<Dictionary<string, ResultadoDeVelocidade>>(File.ReadAllText(Arquivo)) is { } d)
                foreach (var (k, v) in d) Resultados[k] = v;
        }
        catch (Exception e) { Diario.Erro(e); }
        Ultimo = Resultados.OrderByDescending(r => r.Value.Quando).Select(r => r.Key).FirstOrDefault();
    }

    public static async void Testar(List<AlvoDeTeste> alvos)
    {
        Cancelar();
        if (alvos.Count == 0) return;
        var cts = _cancelar = new CancellationTokenSource();
        Fila.AddRange(alvos.Select(a => a.Id));
        Mudou?.Invoke();
        try
        {
            foreach (var a in alvos)
            {
                if (cts.IsCancellationRequested) break;
                Fila.Remove(a.Id);
                await Medir(a, cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Diario.Erro(e); }
        if (_cancelar == cts)
        {
            EmTeste = null;
            Fila.Clear();
            _cancelar = null;
        }
        Mudou?.Invoke();
    }

    public static void Cancelar()
    {
        _cancelar?.Cancel();
        _cancelar = null;
        Fila.Clear();
        if (EmTeste != null)
        {
            EmTeste = null;
            Etapa = Fase.Parado;
            Agora = 0;
        }
        Mudou?.Invoke();
    }

    private static async Task Medir(AlvoDeTeste alvo, CancellationToken ct)
    {
        EmTeste = alvo.Id;
        Ultimo = alvo.Id;
        Falhas.Remove(alvo.Id);
        Agora = 0; Amostras.Clear(); Progresso = 0; Lendo = null; Resposta = null;
        Etapa = Fase.Resposta;
        Mudou?.Invoke();

        if (alvo.HostEPorta is not { } hp) { Falhar(alvo, Textos.S("Endereço inválido.")); return; }
        var medida = await MedirResposta(hp.host, hp.porta, ct);
        if (medida == null) { Falhar(alvo, Textos.S("O servidor não respondeu. Ele está ligado e na mesma rede?")); return; }
        Resposta = medida.Value.mediana;

        Etapa = Fase.Preparando;
        Mudou?.Invoke();
        var contador = new Contador();
        using var parar = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var leitura = Task.Run(async () =>
        {
            try { await Fonte.Ler(alvo, contador, parar.Token); }
            catch (OperationCanceledException) { }
            catch (Exception e) { contador.Erro = e; }
            finally { contador.Terminou = true; }
        });

        double comeco = Relogio();
        (double t, long bytes)? inicio = null, marco = null;
        int depoisDoMarco = 0;
        var chegadas = new Queue<(double t, long bytes)>();
        var ultima = (t: comeco, bytes: 0L);
        try
        {
            while (true)
            {
                await Task.Delay(200, ct);
                double t = Relogio();
                var chegada = contador.Chegada;
                if (Lendo == null && contador.Arquivo is { } arq) Lendo = arq;

                if (inicio is not { } primeira)
                {
                    if (chegada.bytes > 0)
                    {
                        inicio = chegada; ultima = chegada;
                        chegadas.Clear(); chegadas.Enqueue(chegada);
                        Etapa = Fase.Baixando;
                    }
                    else if (contador.Terminou || t - comeco > 30) break;
                    Mudou?.Invoke();
                    continue;
                }

                if (chegada.bytes > ultima.bytes)
                {
                    ultima = chegada;
                    chegadas.Enqueue(chegada);
                    // o primeiro segundo fica de fora da média: é a conexão acelerando, não a banda do servidor
                    if (marco == null && chegada.t - primeira.t >= 1) marco = chegada;
                    else if (marco != null) depoisDoMarco++;
                }
                // contado entre chegadas, e não pela hora da amostra: o SMB entrega em blocos, e medir
                // pelo relógio fazia o número pular entre zero e o dobro
                var referencia = Partida(marco, depoisDoMarco, contador.InicioDaLeitura ?? (primeira.t - 0.2));
                if (ultima.t > referencia.t) Agora = (ultima.bytes - referencia.bytes) * 8 / 1e6 / (ultima.t - referencia.t);
                // a onda: a banda em janelas de um segundo e meio
                while (chegadas.Count > 2 && ultima.t - chegadas.Peek().t > 1.5) chegadas.Dequeue();
                if (chegadas.Count > 0 && chegadas.Peek() is var velha && ultima.t > velha.t)
                    Amostras.Add((ultima.bytes - velha.bytes) * 8 / 1e6 / (ultima.t - velha.t));
                Progresso = Math.Min(1, (t - primeira.t) / Duracao);
                Mudou?.Invoke();
                if (t - primeira.t >= Duracao || contador.Terminou) break;
            }
        }
        finally
        {
            contador.Parar = true;
            parar.Cancel();
        }

        var partida = Partida(marco, depoisDoMarco, contador.InicioDaLeitura ?? ((inicio?.t ?? comeco) - 0.2));
        // chegou alguma coisa e depois nada: o servidor parou no meio — "0 Mb/s" enganaria
        if (inicio is not { } ini || ultima.bytes <= partida.bytes || ultima.t <= partida.t)
        {
            var erro = contador.Erro;
            string motivo = erro switch
            {
                ErroDeServidor or ErroDoTeste or SmbErro => erro.Message,
                not null => Textos.F("A leitura falhou: {0}", erro.Message),
                null when inicio == null && contador.Arquivo != null => Textos.S("Lenta demais para medir: menos de 4 Mb/s, pouco para vídeo."),
                null when inicio == null => Textos.S("O servidor não mandou nada a tempo."),
                _ => Textos.S("O servidor parou de responder no meio da leitura."),
            };
            Falhar(alvo, motivo);
            return;
        }

        double mbps = (ultima.bytes - partida.bytes) * 8 / 1e6 / (ultima.t - partida.t);
        var r = new ResultadoDeVelocidade(mbps, Math.Max(mbps, Amostras.DefaultIfEmpty(0).Max()), medida.Value.mediana, medida.Value.variacao,
            medida.Value.ip, medida.Value.interfaceDeRede, ultima.bytes / 1e6, ultima.t - ini.t, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Resumir(Amostras, 48), contador.Arquivo, contador.Tropecos);
        Resultados[alvo.Id] = r;
        Agora = mbps; Progresso = 1; Etapa = Fase.Pronto; EmTeste = null;
        Guardar();
        Diario.Escrever($"velocidade: {alvo.Tipo} {alvo.Endereco} → {(int)mbps} Mb/s, resposta {medida.Value.mediana:0.0} ms, {r.Megabytes:0} MB");
        Mudou?.Invoke();
    }

    private static void Falhar(AlvoDeTeste alvo, string motivo)
    {
        Falhas[alvo.Id] = motivo;
        Etapa = Fase.Falhou; Agora = 0; EmTeste = null;
        Diario.Escrever($"velocidade: {alvo.Tipo} {alvo.Endereco} falhou: {motivo}");
        Mudou?.Invoke();
    }

    private static void Guardar()
    {
        try
        {
            var tmp = Arquivo + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Resultados));
            File.Move(tmp, Arquivo, true);
        }
        catch (Exception e) { Diario.Erro(e); }
    }

    internal static double Relogio() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>
    /// De onde contar a banda. Com muitos pedaços chegando, a partir de um segundo depois do primeiro
    /// (o começo é a conexão acelerando). Com poucos (numa rede lenta chegam cinco ou seis blocos em
    /// todo o teste), desde o pedido: deixar o primeiro de fora inflava o número.
    /// </summary>
    private static (double t, long bytes) Partida((double t, long bytes)? marco, int depoisDoMarco, double inicio) =>
        marco is { } m && depoisDoMarco >= 8 ? m : (inicio, 0L);

    /// <summary>A onda guardada com poucos pontos: é só para o desenho.</summary>
    private static List<double> Resumir(List<double> v, int pontos)
    {
        if (v.Count <= pontos) return [.. v];
        double passo = (double)v.Count / pontos;
        return Enumerable.Range(0, pontos).Select(i =>
        {
            int de = (int)(i * passo), ate = Math.Min(v.Count, Math.Max(de + 1, (int)((i + 1) * passo)));
            return v.Skip(de).Take(ate - de).Average();
        }).ToList();
    }

    /// <summary>Fração de 0 a 1 na escala logarítmica do velocímetro, de 1 a 1000 Mb/s.</summary>
    public static double Fracao(double mbps) => Math.Clamp(Math.Log10(Math.Max(mbps, 1)) / 3, 0, 1);

    // ───────── resposta ─────────

    /// <summary>
    /// A ida e volta até o servidor, medida abrindo a conexão TCP na porta que o player usa. É o mesmo
    /// aperto de mão de toda abertura de vídeo e de toda busca — e não depende de o servidor ter "ping".
    /// </summary>
    private static async Task<(double mediana, double variacao, string? ip, string? interfaceDeRede)?> MedirResposta(string host, int porta, CancellationToken ct)
    {
        var tempos = new List<double>();
        string? ip = null, rede = null;
        IPAddress? alvo = null;
        try { alvo = IPAddress.TryParse(host, out var a) ? a : (await Dns.GetHostAddressesAsync(host, ct)).OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault(); }
        catch (OperationCanceledException) { throw; }
        catch { }
        if (alvo == null) return null;
        for (int i = 0; i < 7; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var s = new Socket(alvo.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
            prazo.CancelAfter(3000);
            var sw = Stopwatch.StartNew();
            try { await s.ConnectAsync(alvo, porta, prazo.Token); }
            catch when (!ct.IsCancellationRequested) { continue; }
            tempos.Add(sw.Elapsed.TotalMilliseconds);
            ip ??= alvo.ToString();
            rede ??= InterfaceDe((s.LocalEndPoint as IPEndPoint)?.Address);
        }
        if (tempos.Count == 0) return null;
        var ordem = tempos.Order().ToList();
        double variacao = tempos.Count > 1 ? tempos.Zip(tempos.Skip(1), (a, b) => Math.Abs(a - b)).Average() : 0;
        return (ordem[ordem.Count / 2], variacao, ip, rede);
    }

    /// <summary>Wi-Fi ou cabo: a placa de rede que tem o endereço de onde a conexão saiu.</summary>
    private static string? InterfaceDe(IPAddress? local)
    {
        if (local == null || IPAddress.IsLoopback(local)) return null;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!ni.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local))) continue;
                return ni.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => Textos.S("Wi-Fi"),
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx => Textos.S("Cabo"),
                    // no Linux o .NET chama o Wi-Fi de Ethernet às vezes; o nome da placa conta
                    _ when ni.Name.StartsWith("wl") => Textos.S("Wi-Fi"),
                    _ => null,
                };
            }
        }
        catch { }
        return null;
    }
}

/// <summary>Os bytes que chegaram, contados por quem lê e lidos por quem mede.</summary>
internal sealed class Contador
{
    private readonly object _trava = new();
    private long _bytes;
    private (double t, long bytes) _chegada;
    private double? _inicio;
    private int _tropecos;

    public volatile bool Parar;
    public volatile bool Terminou;
    public volatile string? Arquivo;
    public volatile Exception? Erro;

    public long Total { get { lock (_trava) return _bytes; } }
    public (double t, long bytes) Chegada { get { lock (_trava) return _chegada; } }
    public double? InicioDaLeitura { get { lock (_trava) return _inicio; } }
    public int Tropecos { get { lock (_trava) return _tropecos; } }

    public void Somar(int n) { lock (_trava) { _bytes += n; _chegada = (TesteDeVelocidade.Relogio(), _bytes); } }
    public void MarcarInicio() { lock (_trava) _inicio ??= TesteDeVelocidade.Relogio(); }
    public void Tropecar() { lock (_trava) _tropecos++; }
}

internal sealed class ErroDoTeste(string msg) : Exception(msg);

/// <summary>O servidor respondeu, mas recusou o pedido: não adianta insistir.</summary>
internal sealed class Recusado(int codigo) : Exception("HTTP " + codigo);

/// <summary>
/// De onde vêm os bytes de cada tipo de servidor. Sempre duas leituras ao mesmo tempo, como os testes
/// de velocidade conhecidos: uma só deixa a conexão parada a cada ida e volta, e o número sai mais
/// baixo e mais instável do que a rede é — sobretudo pela internet.
/// </summary>
internal static class Fonte
{
    /// <summary>Abaixo disto o arquivo acaba antes de o teste terminar.</summary>
    private const long Minimo = 16L << 20;
    /// <summary>Achou um desse tamanho, para de procurar.</summary>
    private const long Bastante = 300L << 20;
    private const int LeiturasJuntas = 2;
    /// <summary>Quantas vezes uma leitura pode cair e recomeçar antes de o teste desistir.</summary>
    private const int TropecosPermitidos = 4;

    /// <summary>Sem prazo total: quem para é o teste; uma leitura parada por 10 s é queda (ver <see cref="Baixar"/>).</summary>
    private static readonly HttpClient Http = CriarHttp();

    private static HttpClient CriarHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = DecompressionMethods.None })
        { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("LibertyXPlayer/1.0");
        return h;
    }

    private static ErroDoTeste SemArquivo() =>
        new(Textos.S("Não achei um arquivo grande o bastante para medir. O teste precisa de um vídeo de pelo menos 16 MB no servidor."));

    public static Task Ler(AlvoDeTeste alvo, Contador contador, CancellationToken ct) =>
        alvo.Smb is { } s ? LerSmb(s, contador, ct)
        : alvo.Conta!.Tipo == TipoDeConta.WebDav ? LerWebDav(alvo.Conta, contador, ct)
        : LerMidia(alvo.Conta, contador, ct);

    /// <summary>Roda as leituras juntas e só falha se todas desistirem sem ler nada.</summary>
    private static async Task Juntas(Contador contador, Func<int, Task> leitura)
    {
        contador.MarcarInicio();
        var erros = await Task.WhenAll(Enumerable.Range(0, LeiturasJuntas).Select(async k =>
        {
            try { await leitura(k); return null; }
            catch (OperationCanceledException) { return null; }
            catch (Exception e) { return e; }
        }));
        if (erros.LastOrDefault(e => e != null) is { } ultimo && contador.Total == 0) throw ultimo;
    }

    /// <summary>Repete a leitura quando ela cai no meio: a queda entra no resultado, mas não joga fora o que já foi medido.</summary>
    private static async Task Insistindo(Contador contador, CancellationToken ct, Func<Task> passo)
    {
        int quedas = 0;
        while (!contador.Parar && !ct.IsCancellationRequested)
        {
            try { await passo(); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (contador.Parar) return;
                if (e is Recusado or ErroDeServidor or ErroDoTeste) throw;
                quedas++;
                contador.Tropecar();
                if (quedas > TropecosPermitidos) throw;
                await Task.Delay(150, ct);
            }
        }
    }

    /// <summary>Um download que só conta os bytes, sem guardá-los.</summary>
    private static async Task Baixar(HttpRequestMessage pedido, Contador contador, CancellationToken ct)
    {
        using var _ = pedido;
        using var r = await Http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, ct);
        if (r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw ErroDeServidor.Http(r.StatusCode);
        if (!r.IsSuccessStatusCode) throw new Recusado((int)r.StatusCode);
        await using var entrada = await r.Content.ReadAsStreamAsync(ct);
        var buf = new byte[64 * 1024];
        while (!contador.Parar)
        {
            using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
            prazo.CancelAfter(TimeSpan.FromSeconds(10));
            int n;
            try { n = await entrada.ReadAsync(buf, prazo.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("leitura parada por 10 s"); }
            if (n <= 0) break;
            contador.Somar(n);
        }
    }

    // ───────── WebDAV ─────────

    private static async Task LerWebDav(Conta conta, Contador contador, CancellationToken ct)
    {
        var dav = new WebDav(conta);
        var prazo = Environment.TickCount64 + 10_000;
        var fila = new Queue<string>([dav.Raiz]);
        int listadas = 0;
        WebDav.Entrada? melhor = null;
        while (fila.Count > 0 && listadas < 30 && Environment.TickCount64 < prazo)
        {
            ct.ThrowIfCancellationRequested();
            var atual = fila.Dequeue();
            listadas++;
            List<WebDav.Entrada> itens;
            try { itens = await dav.Listar(atual, ct); }
            // senha errada ou endereço que não é WebDAV aparece já na primeira pasta, e é isso que a pessoa precisa saber
            catch (Exception) when (listadas > 1 && !ct.IsCancellationRequested) { continue; }
            foreach (var i in itens)
            {
                if (i.Pasta) fila.Enqueue(i.Caminho);
                else if (i.Tamanho > (melhor?.Tamanho ?? 0)) melhor = i;
            }
            if ((melhor?.Tamanho ?? 0) >= Bastante) break;
        }
        if (melhor is not { } arquivo || arquivo.Tamanho < Minimo) throw SemArquivo();
        contador.Arquivo = arquivo.Nome;
        // cada leitura a partir de um ponto diferente; a segunda, do meio. Ponto fixo, e não sorteado:
        // com a criptografia do Nextcloud ligada, começar no meio de um bloco faz o servidor decifrar antes de mandar
        await Juntas(contador, k =>
        {
            long desde = k == 0 ? 0 : arquivo.Tamanho / 2 - arquivo.Tamanho / 2 % (1L << 20);
            return Insistindo(contador, ct, () =>
            {
                var p = new HttpRequestMessage(HttpMethod.Get, dav.Url(arquivo.Caminho, false));
                if (dav.Autorizacao is { } a) p.Headers.TryAddWithoutValidation("Authorization", a);
                if (desde > 0) p.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(desde, null);
                return Baixar(p, contador, ct);
            });
        });
    }

    // ───────── Jellyfin e Emby ─────────

    /// <summary>O teste de banda do próprio servidor (o que os apps oficiais usam para escolher a qualidade); sem ele, o arquivo de um vídeo.</summary>
    private static async Task LerMidia(Conta conta, Contador contador, CancellationToken ct)
    {
        var s = new ServidorDeMidia(conta);
        try
        {
            contador.Arquivo = Textos.S("teste de banda do servidor");
            await Juntas(contador, _ => Insistindo(contador, ct, () => Baixar(new HttpRequestMessage(HttpMethod.Get, s.UrlDoTesteDeBanda(50_000_000)), contador, ct)));
            return;
        }
        // servidor sem o teste: segue para o vídeo
        catch (Recusado) when (contador.Total == 0) { }
        var item = await s.VideoParaTeste() ?? throw SemArquivo();
        contador.Arquivo = item.Nome;
        await Juntas(contador, _ => Insistindo(contador, ct, () => Baixar(new HttpRequestMessage(HttpMethod.Get, s.UrlDoVideo(item.Id)), contador, ct)));
    }

    // ───────── SMB ─────────

    /// <summary>O maior arquivo que este usuário consegue ler, num dos compartilhamentos; lido em blocos, como o player pede.</summary>
    private static async Task LerSmb(Servidor servidor, Contador contador, CancellationToken ct)
    {
        var (comp, caminho, tamanho) = await Task.Run(() => AcharArquivo(servidor, ct), ct);
        contador.Arquivo = caminho[(caminho.LastIndexOf('/') + 1)..];
        await Juntas(contador, k => Insistindo(contador, ct, () => Task.Run(() =>
        {
            long pos = k == 0 ? 0 : tamanho / 2 - tamanho / 2 % (1L << 20);
            using var con = ConexaoSmb.Abrir(servidor);
            var arv = con.Arvore(comp);
            var st = arv.CreateFile(out var h, out _, ConexaoSmb.Win(caminho), AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                FileAttributes.Normal, ShareAccess.Read | ShareAccess.Write, CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
            if (st != NTStatus.STATUS_SUCCESS) throw new SmbErro(Textos.S("Este usuário não tem permissão para ler os arquivos grandes deste servidor."));
            try
            {
                int bloco = (int)Math.Min(con.MaxLeitura, 1u << 20);
                while (!contador.Parar && !ct.IsCancellationRequested)
                {
                    if (pos >= tamanho) pos = 0;
                    st = arv.ReadFile(out var dados, h, pos, bloco);
                    if (st != NTStatus.STATUS_SUCCESS && st != NTStatus.STATUS_END_OF_FILE) throw new IOException("SMB: " + st);
                    if (dados == null || dados.Length == 0) { if (pos == 0) throw new IOException("SMB: leitura vazia"); pos = 0; continue; }
                    pos += dados.Length;
                    contador.Somar(dados.Length);
                }
            }
            finally { try { arv.CloseFile(h); } catch { } }
        }, ct)));
    }

    private static (string comp, string caminho, long tamanho) AcharArquivo(Servidor servidor, CancellationToken ct)
    {
        using var con = ConexaoSmb.Abrir(servidor);
        var comps = servidor.Compartilhamento is { Length: > 0 } c ? [c] : con.Compartilhamentos();
        if (comps.Count == 0) throw SemArquivo();
        var prazo = Environment.TickCount64 + 12_000;
        (string comp, string caminho, long tamanho)? melhor = null;
        Exception? negado = null;
        foreach (var comp in comps)
        {
            var fila = new Queue<string>([""]);
            int listadas = 0;
            while (fila.Count > 0 && listadas < 40 && Environment.TickCount64 < prazo)
            {
                ct.ThrowIfCancellationRequested();
                var atual = fila.Dequeue();
                listadas++;
                List<ItemSmb> itens;
                try { itens = con.Listar(comp, atual, tudo: true); }
                catch (Exception e) { negado ??= e; break; }
                foreach (var i in itens)
                {
                    if (i.Pasta) fila.Enqueue(i.Caminho);
                    else if (i.Tamanho > (melhor?.tamanho ?? 0)) melhor = (comp, i.Caminho, i.Tamanho);
                }
                if ((melhor?.tamanho ?? 0) >= Bastante) return melhor!.Value;
            }
            if (Environment.TickCount64 >= prazo) break;
        }
        if (melhor is { } m && m.tamanho >= Minimo) return m;
        if (negado != null && (servidor.Convidado || servidor.Usuario.Length == 0))
            throw new ErroDoTeste(Textos.S("O teste de velocidade não consegue entrar como convidado neste servidor. Cadastre-o com usuário e senha para medir."));
        throw negado != null ? new ErroDoTeste(Textos.S("Este usuário não tem permissão para ler os arquivos grandes deste servidor.")) : SemArquivo();
    }
}
