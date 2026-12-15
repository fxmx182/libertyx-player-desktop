using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using LibertyX.Player.Core;

namespace LibertyX.Player.Rede;

// IPTV, como no celular e no iPhone: contas Xtream Codes (com endereços reserva) e listas M3U (por
// endereço ou arquivo), com guia de programação XMLTV, favoritos, filmes e séries. O app não vende
// nem fornece canais: lê a lista que a pessoa cadastra.

/// <summary>
/// Um canal ao vivo. O id é <c>live:&lt;stream_id&gt;</c> no Xtream e <c>m3u:&lt;hash do endereço&gt;</c> na
/// M3U — estável entre leituras, para os favoritos sobreviverem a uma lista que mudou de ordem.
/// </summary>
public sealed record CanalIptv(string Id, string Nome, string Grupo, string? Logo, string? Guia, int? Numero, string? Url)
{
    public string Rotulo => Numero is { } n ? $"{n} · {Nome}" : Nome;
}

/// <summary>Um filme, ou uma série inteira: <c>movie:&lt;id&gt;.&lt;ext&gt;</c> e <c>serie:&lt;id&gt;</c> no Xtream; <c>m3uv:&lt;hash&gt;</c> na M3U.</summary>
public sealed record ObraIptv(string Id, string Nome, string Grupo, string? Capa, double? Nota, string? Url);

/// <summary>Um episódio de série do Xtream: <c>series:&lt;id&gt;.&lt;ext&gt;</c>.</summary>
public sealed record EpisodioIptv(string Id, int Temporada, int Numero, string Titulo, string? Capa, string? Sinopse, double? Duracao);

/// <summary>Um programa do guia, com início e fim em milissegundos (UTC).</summary>
public sealed record ProgramaIptv(long Inicio, long Fim, string Titulo, string? Descricao)
{
    public double Andamento(long agora) => Fim > Inicio ? Math.Clamp((double)(agora - Inicio) / (Fim - Inicio), 0, 1) : 0;

    public string Horario =>
        DateTimeOffset.FromUnixTimeMilliseconds(Inicio).LocalDateTime.ToString("t", Textos.Cultura) + " – "
        + DateTimeOffset.FromUnixTimeMilliseconds(Fim).LocalDateTime.ToString("t", Textos.Cultura);
}

/// <summary>Tudo o que se leu de uma conta, guardado em disco para abrir na hora.</summary>
public sealed class ListaIptv
{
    public List<CanalIptv> Canais { get; set; } = [];
    public List<ObraIptv> Filmes { get; set; } = [];
    public List<ObraIptv> Series { get; set; } = [];
    /// <summary>Na ordem do provedor.</summary>
    public List<string> GruposDeCanais { get; set; } = [];
    public List<string> GruposDeFilmes { get; set; } = [];
    public List<string> GruposDeSeries { get; set; } = [];
    /// <summary>O guia que a própria lista indica (<c>url-tvg</c> da M3U, <c>xmltv.php</c>).</summary>
    public string? Guia { get; set; }
    public long LidaEm { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    /// <summary>Xtream: quando a assinatura vence (ms).</summary>
    public long? Vence { get; set; }

    private Dictionary<string, CanalIptv>? _porId;
    public Dictionary<string, CanalIptv> CanalPorId => _porId ??= Canais.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
}

/// <summary>O guia lido: programas por canal do XMLTV (id em minúsculas) e, para os canais sem tvg-id, o id achado pelo nome.</summary>
public sealed class GuiaIptv
{
    public Dictionary<string, List<ProgramaIptv>> Programas { get; set; } = [];
    public Dictionary<string, string> PorNome { get; set; } = [];
    public long LidoEm { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed class ErroIptv(string msg, ErroIptv.Tipos tipo, int codigo = 0) : IOException(msg)
{
    public enum Tipos { Http, NaoEhXtream, ListaVazia, Assinatura }
    public Tipos Tipo => tipo;
    public int Codigo => codigo;

    public static ErroIptv Http(HttpStatusCode c) => new(ErroDeServidor.Http(c).Message, Tipos.Http, (int)c);
    public static ErroIptv NaoEhXtream() => new(Textos.S("Esse endereço não respondeu como um servidor Xtream. Confira o endereço, a porta, o usuário e a senha."), Tipos.NaoEhXtream);
    public static ErroIptv ListaVazia() => new(Textos.S("A lista não tem nenhum canal ou vídeo."), Tipos.ListaVazia);
    public static ErroIptv Assinatura(string estado) => new(Textos.F("O provedor diz que a conta está {0}.", estado), Tipos.Assinatura);
}

// ───────── Xtream Codes ─────────

/// <summary>
/// A API do Xtream Codes, que quase todo provedor de IPTV usa: <c>player_api.php</c> para entrar e
/// listar, e um endereço por canal ou filme com usuário e senha no caminho.
/// </summary>
public sealed class XtreamApi(string baseUrl, string usuario, string senha, string formato = "ts", string? agente = null)
{
    public string Base => baseUrl;

    /// <summary><c>exemplo.com:80/</c> → <c>http://exemplo.com:80</c>. Aceita o endereço colado inteiro, com player_api.php ou get.php.</summary>
    public static string Normalizar(string texto)
    {
        var t = texto.Trim();
        if (t.Length == 0) return "";
        if (!t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) t = "http://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u)) return t;
        var caminho = u.AbsolutePath;
        foreach (var fim in new[] { "player_api.php", "get.php", "xmltv.php" })
            if (caminho.EndsWith(fim)) caminho = caminho[..^fim.Length];
        caminho = caminho.TrimEnd('/');
        return $"{u.Scheme.ToLowerInvariant()}://{u.Authority}{caminho}";
    }

    /// <summary>Uma lista colada que na verdade é do Xtream (<c>get.php?username=…</c>): vira conta Xtream, que traz filmes, séries e guia.</summary>
    public static (string servidor, string usuario, string senha)? DaLista(string texto)
    {
        if (!Uri.TryCreate(texto.Trim(), UriKind.Absolute, out var u) || !u.AbsolutePath.EndsWith("get.php")) return null;
        var q = System.Web.HttpUtility.ParseQueryString(u.Query);
        if (q["username"] is not { Length: > 0 } us || q["password"] is not { } pw) return null;
        return (Normalizar(texto), us, pw);
    }

    private string Consulta(params (string k, string v)[] extra) =>
        string.Join('&', new[] { ("username", usuario), ("password", senha) }.Concat(extra).Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));

    public string Api(string? acao, params (string, string)[] extra) =>
        $"{baseUrl}/player_api.php?" + Consulta([.. acao != null ? [("action", acao)] : Array.Empty<(string, string)>(), .. extra]);

    public string Guia => $"{baseUrl}/xmltv.php?" + Consulta();

    /// <summary>O endereço de um canal, filme ou episódio.</summary>
    public string? Url(string item)
    {
        string u = Uri.EscapeDataString(usuario), s = Uri.EscapeDataString(senha);
        if (item.StartsWith("live:")) return $"{baseUrl}/live/{u}/{s}/{item[5..]}.{(formato == "m3u8" ? "m3u8" : "ts")}";
        if (item.StartsWith("movie:")) return $"{baseUrl}/movie/{u}/{s}/{item[6..]}";
        if (item.StartsWith("series:")) return $"{baseUrl}/series/{u}/{s}/{item[7..]}";
        return null;
    }

    private async Task<JsonDocument> Pedir(string url, int prazoS, CancellationToken ct = default)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
        prazo.CancelAfter(TimeSpan.FromSeconds(prazoS));
        using var pedido = new HttpRequestMessage(HttpMethod.Get, url);
        pedido.Headers.TryAddWithoutValidation("User-Agent", agente ?? "LibertyX");
        using var r = await Iptv.Http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, prazo.Token);
        if (!r.IsSuccessStatusCode) throw ErroIptv.Http(r.StatusCode);
        await using var corpo = await r.Content.ReadAsStreamAsync(prazo.Token);
        // JSON que não é JSON: página de erro, servidor que não é Xtream
        try { return await JsonDocument.ParseAsync(corpo, new JsonDocumentOptions { AllowTrailingCommas = true }, prazo.Token); }
        catch (JsonException) { throw ErroIptv.NaoEhXtream(); }
    }

    /// <summary>Entra e devolve o vencimento da assinatura (ms), se o provedor disser.</summary>
    public async Task<long?> Entrar(CancellationToken ct = default)
    {
        using var doc = await Pedir(Api(null), 15, ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("user_info", out var info) || info.ValueKind != JsonValueKind.Object)
            throw ErroIptv.NaoEhXtream();
        if (J.Texto(info, "auth") == "0") throw ErroIptv.Http(HttpStatusCode.Unauthorized);
        var estado = J.Texto(info, "status");
        if (estado != null && !estado.Equals("active", StringComparison.OrdinalIgnoreCase)) throw ErroIptv.Assinatura(estado);
        // quantas telas a conta permite e quantas o provedor vê abertas: é o que explica canal que só
        // abre na segunda tentativa (a conexão do canal anterior ainda conta lá por alguns segundos)
        if (J.Inteiro(info, "max_connections") is { } maximo)
            Diario.Escrever($"iptv: o provedor vê {J.Inteiro(info, "active_cons") ?? 0} de {maximo} conexões em uso");
        return J.Numero(info, "exp_date") is > 0 and var v ? (long)(v * 1000) : null;
    }

    public async Task<ListaIptv> LerTudo(CancellationToken ct = default)
    {
        var vence = await Entrar(ct);
        var (gruposAoVivo, nomesAoVivo) = await Categorias("get_live_categories", ct);
        var canais = new List<CanalIptv>();
        using (var doc = await Pedir(Api("get_live_streams"), 90, ct))
            foreach (var c in Objetos(doc))
            {
                if (J.Texto(c, "stream_id") is not { } id || J.Texto(c, "name") is not { } nome) continue;
                canais.Add(new CanalIptv("live:" + id, nome, J.Texto(c, "category_id") is { } g && nomesAoVivo.TryGetValue(g, out var gn) ? gn : "",
                    J.Texto(c, "stream_icon"), J.Texto(c, "epg_channel_id"), J.Inteiro(c, "num"), null));
            }

        // filmes e séries são opcionais: provedor só de canais responde vazio ou com erro, e isso não impede a TV ao vivo
        List<ObraIptv> filmes = [], series = [];
        List<string> gruposDeFilmes = [], gruposDeSeries = [];
        try
        {
            var (grupos, nomes) = await Categorias("get_vod_categories", ct);
            using var doc = await Pedir(Api("get_vod_streams"), 90, ct);
            foreach (var f in Objetos(doc))
            {
                if (J.Texto(f, "stream_id") is not { } id || J.Texto(f, "name") is not { } nome) continue;
                filmes.Add(new ObraIptv($"movie:{id}.{J.Texto(f, "container_extension") ?? "mp4"}", nome,
                    J.Texto(f, "category_id") is { } g && nomes.TryGetValue(g, out var gn) ? gn : "", J.Texto(f, "stream_icon"), J.Numero(f, "rating"), null));
            }
            gruposDeFilmes = grupos;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { Diario.Escrever($"iptv: filmes não vieram ({e.Message})"); }
        try
        {
            var (grupos, nomes) = await Categorias("get_series_categories", ct);
            using var doc = await Pedir(Api("get_series"), 90, ct);
            foreach (var s in Objetos(doc))
            {
                if (J.Texto(s, "series_id") is not { } id || J.Texto(s, "name") is not { } nome) continue;
                series.Add(new ObraIptv("serie:" + id, nome, J.Texto(s, "category_id") is { } g && nomes.TryGetValue(g, out var gn) ? gn : "",
                    J.Texto(s, "cover"), J.Numero(s, "rating"), null));
            }
            gruposDeSeries = grupos;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { Diario.Escrever($"iptv: séries não vieram ({e.Message})"); }

        return new ListaIptv
        {
            Canais = canais, Filmes = filmes, Series = series, GruposDeCanais = gruposAoVivo,
            GruposDeFilmes = gruposDeFilmes, GruposDeSeries = gruposDeSeries, Guia = Guia, Vence = vence,
        };
    }

    /// <summary>Resposta que não é lista (o provedor sem filmes responde <c>{}</c>) vira lista vazia.</summary>
    private static IEnumerable<JsonElement> Objetos(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    private async Task<(List<string> ordem, Dictionary<string, string> nomes)> Categorias(string acao, CancellationToken ct)
    {
        var ordem = new List<string>();
        var nomes = new Dictionary<string, string>();
        using var doc = await Pedir(Api(acao), 30, ct);
        foreach (var c in Objetos(doc))
        {
            if (J.Texto(c, "category_id") is not { } id || J.Texto(c, "category_name") is not { } nome) continue;
            nomes[id] = nome;
            ordem.Add(nome);
        }
        return (ordem, nomes);
    }

    public async Task<List<EpisodioIptv>> Episodios(string serie, CancellationToken ct = default)
    {
        using var doc = await Pedir(Api("get_series_info", ("series_id", serie.StartsWith("serie:") ? serie[6..] : serie)), 30, ct);
        var brutos = new List<JsonElement>();
        // "episodes" vem como objeto por temporada, ou às vezes como lista de listas
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("episodes", out var ep))
        {
            IEnumerable<JsonElement> temporadas = ep.ValueKind switch
            {
                JsonValueKind.Object => ep.EnumerateObject().Select(p => p.Value),
                JsonValueKind.Array => ep.EnumerateArray(),
                _ => [],
            };
            foreach (var t in temporadas.Where(t => t.ValueKind == JsonValueKind.Array))
                brutos.AddRange(t.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object));
        }
        var saida = new List<EpisodioIptv>();
        foreach (var e in brutos)
        {
            if (J.Texto(e, "id") is not { } id) continue;
            e.TryGetProperty("info", out var info);
            int numero = J.Inteiro(e, "episode_num") ?? 0;
            saida.Add(new EpisodioIptv($"series:{id}.{J.Texto(e, "container_extension") ?? "mp4"}", J.Inteiro(e, "season") ?? 1, numero,
                J.Texto(e, "title") ?? Textos.F("Episódio {0}", numero), J.Texto(info, "movie_image"), J.Texto(info, "plot"), J.Numero(info, "duration_secs")));
        }
        return saida.OrderBy(x => x.Temporada).ThenBy(x => x.Numero).ToList();
    }
}

/// <summary>O JSON do Xtream é inconsistente: o mesmo campo vem como texto num provedor e como número no outro.</summary>
internal static class J
{
    public static string? Texto(JsonElement o, string nome)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(nome, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String when v.GetString()?.Trim() is { Length: > 0 } s && s != "null" => s,
            JsonValueKind.Number => v.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : v.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => null,
        };
    }

    public static double? Numero(JsonElement o, string nome) =>
        Texto(o, nome) is { } t && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;

    public static int? Inteiro(JsonElement o, string nome) => Numero(o, nome) is { } d && Math.Abs(d) < 2e9 ? (int)d : null;
}

// ───────── Lista M3U ─────────

public static class LeitorM3U
{
    private static readonly HashSet<string> ExtensoesDeVideo = ["mp4", "mkv", "avi", "mov", "m4v", "wmv", "flv", "webm", "mpg", "mpeg"];

    public static ListaIptv Ler(TextReader leitor)
    {
        var canais = new List<CanalIptv>();
        var filmes = new List<ObraIptv>();
        var gruposDeCanais = new List<string>();
        var gruposDeFilmes = new List<string>();
        var vistosC = new HashSet<string>();
        var vistosF = new HashSet<string>();
        var ids = new HashSet<string>();
        string? guia = null;
        bool viuExtinf = false;
        string? pendenteNome = null;
        Dictionary<string, string> pendenteAttrs = [];
        string? pendenteGrupo = null;

        while (leitor.ReadLine() is { } bruta)
        {
            var linha = bruta.Trim().TrimStart('﻿');
            if (linha.Length == 0) continue;
            if (linha.StartsWith("#EXTM3U"))
            {
                var a = Atributos(linha);
                if ((a.GetValueOrDefault("url-tvg") ?? a.GetValueOrDefault("x-tvg-url")) is { } g) guia = g.Split(',')[0].Trim();
                continue;
            }
            if (linha.StartsWith("#EXTINF"))
            {
                viuExtinf = true;
                var (cabeca, nome) = SepararNome(linha);
                pendenteNome = nome;
                pendenteAttrs = Atributos(cabeca);
                pendenteGrupo = null;
                continue;
            }
            if (linha.StartsWith("#EXTGRP:")) { pendenteGrupo = linha[8..].Trim(); continue; }
            if (linha.StartsWith('#')) continue;
            if (pendenteNome is not { } nomeLido) continue;
            pendenteNome = null;

            var at = pendenteAttrs;
            var grupo = at.GetValueOrDefault("group-title") ?? pendenteGrupo ?? "";
            var nomeFinal = nomeLido.Length > 0 ? nomeLido : at.GetValueOrDefault("tvg-name") ?? linha;
            var chave = Hash(linha);
            var semConsulta = linha.Split('?')[0].Split('#')[0];
            var arq = semConsulta[(semConsulta.LastIndexOf('/') + 1)..];
            var ext = arq.Contains('.') ? arq[(arq.LastIndexOf('.') + 1)..].ToLowerInvariant() : "";
            bool video = ExtensoesDeVideo.Contains(ext) || linha.Contains("/movie/") || linha.Contains("/series/");
            if (video)
            {
                if (!ids.Add("m3uv:" + chave)) continue;
                filmes.Add(new ObraIptv("m3uv:" + chave, nomeFinal, grupo, at.GetValueOrDefault("tvg-logo"), null, linha));
                if (vistosF.Add(grupo)) gruposDeFilmes.Add(grupo);
            }
            else
            {
                if (!ids.Add("m3u:" + chave)) continue;
                canais.Add(new CanalIptv("m3u:" + chave, nomeFinal, grupo, at.GetValueOrDefault("tvg-logo"), at.GetValueOrDefault("tvg-id"),
                    int.TryParse(at.GetValueOrDefault("tvg-chno"), out var n) ? n : null, linha));
                if (vistosC.Add(grupo)) gruposDeCanais.Add(grupo);
            }
        }
        if (!viuExtinf || (canais.Count == 0 && filmes.Count == 0)) throw ErroIptv.ListaVazia();
        return new ListaIptv { Canais = canais, Filmes = filmes, GruposDeCanais = gruposDeCanais, GruposDeFilmes = gruposDeFilmes, Guia = guia };
    }

    /// <summary><c>#EXTINF:-1 tvg-id="x" group-title="a, b",Nome</c> → (atributos, "Nome"). A vírgula é a primeira fora de aspas.</summary>
    private static (string, string) SepararNome(string linha)
    {
        bool dentro = false;
        for (int i = 0; i < linha.Length; i++)
        {
            if (linha[i] == '"') dentro = !dentro;
            if (linha[i] == ',' && !dentro) return (linha[..i], linha[(i + 1)..].Trim());
        }
        return (linha, "");
    }

    /// <summary>Os pares <c>chave="valor"</c> de uma linha.</summary>
    public static Dictionary<string, string> Atributos(string linha)
    {
        var saida = new Dictionary<string, string>();
        int i = 0;
        while (i < linha.Length)
        {
            if (linha[i] != '=' || i + 1 >= linha.Length || linha[i + 1] != '"') { i++; continue; }
            int k = i - 1;
            while (k >= 0 && linha[k] != ' ' && linha[k] != ':') k--;
            var chave = linha[(k + 1)..i].ToLowerInvariant();
            int j = i + 2;
            while (j < linha.Length && linha[j] != '"') j++;
            var valor = linha[(i + 2)..Math.Min(j, linha.Length)].Trim();
            if (chave.Length > 0 && valor.Length > 0) saida[chave] = valor;
            i = j + 1;
        }
        return saida;
    }

    /// <summary>FNV-1a de 64 bits: o id do item não pode levar o endereço, que traz usuário e senha.</summary>
    public static string Hash(string texto)
    {
        ulong h = 0xcbf29ce484222325;
        foreach (var b in Encoding.UTF8.GetBytes(texto)) { h ^= b; h *= 0x100000001b3; }
        return h.ToString("x");
    }
}

// ───────── o guarda-tudo ─────────

/// <summary>
/// As listas, os guias e os favoritos de cada conta IPTV, na memória e no disco (para abrir na hora).
/// O endereço de uma conta M3U vai no segredo dela (costuma levar usuário e senha); a de arquivo
/// guarda a lista numa pasta do app (<c>arquivo:&lt;nome&gt;</c> no segredo).
/// </summary>
public static class Iptv
{
    public const string PrefixoDeArquivo = "arquivo:";

    public static readonly HttpClient Http = CriarHttp();

    private static HttpClient CriarHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = DecompressionMethods.All })
        { Timeout = Timeout.InfiniteTimeSpan };
        return h;
    }

    private static readonly object Trava = new();
    private static readonly Dictionary<string, ListaIptv> Listas = [];
    private static readonly Dictionary<string, GuiaIptv> Guias = [];
    private static readonly HashSet<string> LendoGuias = [];
    /// <summary>A lista ou o guia de uma conta mudou (o id dela). Pode vir de outra linha.</summary>
    public static event Action<string>? Mudou;

    private static string Pasta => Directory.CreateDirectory(Path.Combine(Caminhos.Cache, "iptv")).FullName;
    private static string Arquivo(string contaId, string nome) => Path.Combine(Pasta, $"{contaId}-{nome}.json");

    /// <summary>Onde fica a lista de uma conta de arquivo: na pasta de configuração, e não no cache.</summary>
    public static string ArquivoDaLista(string segredo) =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(Caminhos.Config, "listas-iptv")).FullName, Path.GetFileName(segredo[PrefixoDeArquivo.Length..]));

    public static bool EhAoVivo(string item) => item.StartsWith("live:") || item.StartsWith("m3u:");
    public static bool EhXtream(Conta c) => c.Usuario.Length > 0;
    public static bool LendoGuia(string contaId) { lock (Trava) return LendoGuias.Contains(contaId); }

    // ───────── lista ─────────

    /// <summary>A lista na memória ou, na primeira vez, a do disco.</summary>
    public static ListaIptv? Lista(Conta c)
    {
        lock (Trava) if (Listas.TryGetValue(c.Id, out var l)) return l;
        ListaIptv? lida = null;
        try { if (File.Exists(Arquivo(c.Id, "lista"))) lida = JsonSerializer.Deserialize<ListaIptv>(File.ReadAllText(Arquivo(c.Id, "lista"))); }
        catch (Exception e) { Diario.Escrever($"iptv: lista guardada ilegível ({e.Message})"); }
        if (lida == null) return null;
        lock (Trava) return Listas.TryAdd(c.Id, lida) ? lida : Listas[c.Id];
    }

    /// <summary>Lê a lista do provedor e guarda. Sem <paramref name="forcar"/>, só se a guardada tem mais de 12 horas.</summary>
    public static async Task Atualizar(Conta c, bool forcar = false, CancellationToken ct = default)
    {
        if (!forcar && Lista(c) is { } atual && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - atual.LidaEm < 12 * 3600_000L) return;
        Guardar(c, await Ler(c, null, ct));
    }

    /// <summary>Lê a lista sem guardar — é também o teste do cadastro.</summary>
    public static async Task<ListaIptv> Ler(Conta c, string? segredo = null, CancellationToken ct = default)
    {
        var s = segredo ?? c.Segredo;
        if (EhXtream(c)) return await ComServidor(c, (x, t) => x.LerTudo(t), segredo, ct);
        if (s.StartsWith(PrefixoDeArquivo))
        {
            using var f = new StreamReader(ArquivoDaLista(s));
            return LeitorM3U.Ler(f);
        }
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw ErroIptv.NaoEhXtream();
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
        prazo.CancelAfter(TimeSpan.FromSeconds(120));
        using var pedido = new HttpRequestMessage(HttpMethod.Get, s);
        pedido.Headers.TryAddWithoutValidation("User-Agent", c.Agente ?? "LibertyX");
        using var r = await Http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, prazo.Token);
        if (!r.IsSuccessStatusCode) throw ErroIptv.Http(r.StatusCode);
        using var leitor = new StreamReader(await r.Content.ReadAsStreamAsync(prazo.Token));
        return LeitorM3U.Ler(leitor);
    }

    public static void Guardar(Conta c, ListaIptv nova)
    {
        lock (Trava) Listas[c.Id] = nova;
        try
        {
            var tmp = Arquivo(c.Id, "lista") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(nova));
            File.Move(tmp, Arquivo(c.Id, "lista"), true);
        }
        catch (Exception e) { Diario.Escrever($"iptv: não gravou a lista ({e.Message})"); }
        Mudou?.Invoke(c.Id);
    }

    // ───────── servidor que responde ─────────

    /// <summary>O principal e os reservas da conta, já normalizados.</summary>
    private static List<string> Enderecos(Conta c) => new[] { c.Endereco }.Concat(c.Reservas).Select(XtreamApi.Normalizar).Where(e => e.Length > 0).Distinct().ToList();

    public static XtreamApi? Xtream(Conta c)
    {
        if (!EhXtream(c)) return null;
        var lista = Enderecos(c);
        if (lista.Count == 0) return null;
        string? salvo;
        lock (Trava) salvo = Prefs.Atual.ServidorIptv.GetValueOrDefault(c.Id);
        var ativo = salvo is { } a && lista.Contains(a) ? a : lista[0];
        return new XtreamApi(ativo, c.Usuario, c.Segredo, c.Formato ?? "ts", c.Agente);
    }

    /// <summary>
    /// Faz o trabalho no endereço que respondeu por último e, se ele não conecta, nos outros da conta,
    /// na ordem. O que funcionar passa a ser o ativo — inclusive para tocar.
    /// </summary>
    public static async Task<T> ComServidor<T>(Conta c, Func<XtreamApi, CancellationToken, Task<T>> trabalho, string? segredo = null, CancellationToken ct = default)
    {
        var lista = Enderecos(c);
        if (lista.Count == 0) throw ErroIptv.NaoEhXtream();
        string? ativo;
        lock (Trava) ativo = Prefs.Atual.ServidorIptv.GetValueOrDefault(c.Id);
        var ordem = (ativo != null && lista.Contains(ativo) ? [ativo] : new List<string>()).Concat(lista.Where(e => e != ativo)).ToList();
        Exception ultimo = ErroIptv.NaoEhXtream();
        for (int i = 0; i < ordem.Count; i++)
        {
            try
            {
                var r = await trabalho(new XtreamApi(ordem[i], c.Usuario, segredo ?? c.Segredo, c.Formato ?? "ts", c.Agente), ct);
                if (ordem[i] != ativo)
                {
                    // já vale para o que vier logo depois (o guia, o canal); gravar no disco fica para a linha da tela
                    lock (Trava) Prefs.Atual.ServidorIptv[c.Id] = ordem[i];
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => Prefs.Atual.Salvar());
                    if (ordem.Count > 1) Diario.Escrever($"iptv: endereço ativo trocado ({i + 1} de {ordem.Count})");
                }
                return r;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && ValeTentarOutro(e)) { ultimo = e; }
        }
        throw ultimo;
    }

    /// <summary>Erro de endereço (não conecta, não responde, não é Xtream): vale tentar o próximo. Senha recusada ou conta vencida, não.</summary>
    private static bool ValeTentarOutro(Exception e) => e switch
    {
        ErroIptv { Tipo: ErroIptv.Tipos.NaoEhXtream } => true,
        ErroIptv { Tipo: ErroIptv.Tipos.Http } x => x.Codigo >= 500 || x.Codigo == 404,
        ErroIptv => false,
        HttpRequestException or IOException or TaskCanceledException => true,
        _ => false,
    };

    /// <summary>Antes de reabrir um canal: confere que o endereço ativo responde e, se não, acha outro da conta.</summary>
    public static async Task GarantirServidor(string contaId)
    {
        if (Contas.Achar(contaId) is not { Tipo: TipoDeConta.Iptv } c || !EhXtream(c)) return;
        try { await ComServidor(c, async (x, t) => await x.Entrar(t)); } catch { }
    }

    public static Task<List<EpisodioIptv>> Episodios(Conta c, string serie, CancellationToken ct = default) =>
        ComServidor(c, (x, t) => x.Episodios(serie, t), null, ct);

    // ───────── tocar ─────────

    /// <summary>lxiptv://&lt;conta&gt;/&lt;item&gt;: o endereço que fica no histórico, sem usuário nem senha.</summary>
    public static string Endereco(Conta c, string item) => "lxiptv://" + c.Id + "/" + Uri.EscapeDataString(item);

    public static (Conta conta, string item)? Partes(string endereco)
    {
        if (!endereco.StartsWith("lxiptv://")) return null;
        var resto = endereco[9..];
        int barra = resto.IndexOf('/');
        if (barra <= 0 || Contas.Achar(resto[..barra]) is not { } c) return null;
        return (c, Uri.UnescapeDataString(resto[(barra + 1)..]));
    }

    /// <summary>O que o mpv abre, com o User-Agent que o provedor pede.</summary>
    public static (string url, string? cabecalho)? ParaMpv(string endereco)
    {
        if (Partes(endereco) is not { } p) return null;
        string? url;
        if (p.item.StartsWith("m3u:") || p.item.StartsWith("m3uv:"))
        {
            var l = Lista(p.conta);
            url = l?.CanalPorId.GetValueOrDefault(p.item)?.Url ?? l?.Filmes.FirstOrDefault(f => f.Id == p.item)?.Url;
        }
        else url = Xtream(p.conta)?.Url(p.item);
        if (url == null) return null;
        return (url, p.conta.Agente is { Length: > 0 } a ? "User-Agent: " + a : null);
    }

    public static Midia ParaTocar(Conta c, string id, string titulo, double? duracao = null) => new()
    {
        Endereco = Endereco(c, id), Titulo = titulo, Origem = Origem.Iptv, Pasta = c.Nome, Duracao = duracao, AoVivo = EhAoVivo(id),
    };

    // ───────── guia ─────────

    public static GuiaIptv? Guia(Conta c)
    {
        lock (Trava) if (Guias.TryGetValue(c.Id, out var g)) return g;
        GuiaIptv? lido = null;
        try { if (File.Exists(Arquivo(c.Id, "guia"))) lido = JsonSerializer.Deserialize<GuiaIptv>(File.ReadAllText(Arquivo(c.Id, "guia"))); }
        catch { }
        if (lido == null) return null;
        lock (Trava) return Guias.TryAdd(c.Id, lido) ? lido : Guias[c.Id];
    }

    public static List<ProgramaIptv> Programas(Conta c, CanalIptv canal)
    {
        GuiaIptv? g;
        lock (Trava) Guias.TryGetValue(c.Id, out g);
        if (g == null) return [];
        if (canal.Guia?.ToLowerInvariant() is { } id && g.Programas.TryGetValue(id, out var l)) return l;
        if (g.PorNome.TryGetValue(GuiaXmltv.ChaveDeNome(canal.Nome), out var porNome) && g.Programas.TryGetValue(porNome, out var l2)) return l2;
        return [];
    }

    public static ProgramaIptv? Agora(Conta c, CanalIptv canal, long momento) =>
        Programas(c, canal).FirstOrDefault(p => p.Inicio <= momento && p.Fim > momento);

    /// <summary>Baixa o guia da conta, se há um e o guardado tem mais de 6 horas.</summary>
    public static async Task AtualizarGuia(Conta c, bool forcar = false)
    {
        if (Lista(c) is not { } l) return;
        lock (Trava) if (!LendoGuias.Add(c.Id)) return;
        try
        {
            if (!forcar && Guia(c) is { } g && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - g.LidoEm < 6 * 3600_000L) return;
            if (c.Guia is not { Length: > 0 } && !EhXtream(c) && l.Guia == null) return;
            Mudou?.Invoke(c.Id);
            var ids = l.Canais.Where(x => x.Guia != null).Select(x => x.Guia!.ToLowerInvariant()).ToHashSet();
            var nomes = l.Canais.Where(x => x.Guia == null).Select(x => GuiaXmltv.ChaveDeNome(x.Nome)).ToHashSet();
            GuiaIptv Baixar(string endereco) => GuiaXmltv.Baixar(endereco, ids, nomes, Pasta, c.Agente);
            // o guia escolhido na conta; senão o do Xtream, pelo endereço que responde (o principal pode estar fora do ar); senão o da lista
            var lido = c.Guia is { Length: > 0 } meu ? await Task.Run(() => Baixar(meu))
                : EhXtream(c) ? await ComServidor(c, (x, t) => Task.Run(() => Baixar(x.Guia), t))
                : await Task.Run(() => Baixar(l.Guia!));
            lock (Trava) Guias[c.Id] = lido;
            try { File.WriteAllText(Arquivo(c.Id, "guia"), JsonSerializer.Serialize(lido)); } catch { }
            Diario.Escrever($"iptv: guia com {lido.Programas.Count} canais");
        }
        catch (Exception e) { Diario.Escrever($"iptv: guia não leu: {e.Message}"); }
        finally
        {
            lock (Trava) LendoGuias.Remove(c.Id);
            Mudou?.Invoke(c.Id);
        }
    }

    // ───────── favoritos ─────────

    public static List<string> Favoritos(Conta c) => Prefs.Atual.FavoritosIptv.GetValueOrDefault(c.Id) ?? [];

    public static void AlternarFavorito(Conta c, string id)
    {
        var f = Favoritos(c).ToList();
        if (!f.Remove(id)) f.Add(id);
        Prefs.Atual.FavoritosIptv[c.Id] = f;
        Prefs.Atual.Salvar();
        Mudou?.Invoke(c.Id);
    }

    /// <summary>A conta saiu: some o que foi guardado dela.</summary>
    public static void Esquecer(Conta c)
    {
        lock (Trava) { Listas.Remove(c.Id); Guias.Remove(c.Id); }
        foreach (var n in new[] { "lista", "guia" }) try { File.Delete(Arquivo(c.Id, n)); } catch { }
        if (c.Segredo.StartsWith(PrefixoDeArquivo)) try { File.Delete(ArquivoDaLista(c.Segredo)); } catch { }
        Prefs.Atual.FavoritosIptv.Remove(c.Id);
        Prefs.Atual.ServidorIptv.Remove(c.Id);
        Prefs.Atual.GrupoIptv.Remove(c.Id);
        Prefs.Atual.Salvar();
    }
}

// ───────── guia XMLTV ─────────

/// <summary>
/// O guia de programação no formato XMLTV, que é o que todo provedor de IPTV oferece (o xmltv.php do
/// Xtream, o url-tvg da M3U). O arquivo pode passar de 100 MB, quase sempre em gzip: baixa para o
/// disco e lê em fluxo, guardando só os canais da lista e só de 3 horas atrás a 30 horas à frente.
/// </summary>
public static class GuiaXmltv
{
    public static GuiaIptv Baixar(string endereco, HashSet<string> ids, HashSet<string> nomes, string pasta, string? agente)
    {
        var bruto = Path.Combine(pasta, $"guia-{Guid.NewGuid():N}.baixado");
        try
        {
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180)))
            using (var pedido = new HttpRequestMessage(HttpMethod.Get, endereco))
            {
                pedido.Headers.TryAddWithoutValidation("User-Agent", agente ?? "LibertyX");
                using var r = Iptv.Http.Send(pedido, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!r.IsSuccessStatusCode) throw ErroIptv.Http(r.StatusCode);
                using var saida = File.Create(bruto);
                r.Content.ReadAsStream(cts.Token).CopyTo(saida, 256 * 1024);
            }
            long agora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var entrada = Abrir(bruto);
            return Ler(entrada, ids, nomes, agora - 3 * 3600_000L, agora + 30 * 3600_000L);
        }
        finally { try { File.Delete(bruto); } catch { } }
    }

    /// <summary>O arquivo, descompactado no caminho se vier em gzip.</summary>
    private static Stream Abrir(string arquivo)
    {
        var f = new BufferedStream(File.OpenRead(arquivo), 256 * 1024);
        int a = f.ReadByte(), b = f.ReadByte();
        f.Seek(0, SeekOrigin.Begin);
        return a == 0x1f && b == 0x8b ? new BufferedStream(new GZipStream(f, CompressionMode.Decompress), 256 * 1024) : f;
    }

    private static readonly string[] Marcas = ["fhd", "uhd", "4k", "hd", "sd", "h265", "hevc"];

    /// <summary>O nome do canal sem o que varia de uma lista para outra: maiúsculas, espaços, "HD", "FHD", pontuação, acentos.</summary>
    public static string ChaveDeNome(string nome)
    {
        var t = new string(nome.ToLowerInvariant().Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray());
        foreach (var m in Marcas) t = t.Replace(m, "");
        return new string(t.Where(char.IsLetterOrDigit).ToArray());
    }

    public static GuiaIptv Ler(Stream entrada, HashSet<string> ids, HashSet<string> nomes, long de, long ate)
    {
        var programas = new Dictionary<string, List<ProgramaIptv>>();
        var porNome = new Dictionary<string, string>();
        var desejados = new HashSet<string>(ids);
        var cfg = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, CheckCharacters = false, IgnoreComments = true, IgnoreWhitespace = true, XmlResolver = null };
        string? canalDoXml = null, atualCanal = null, titulo = null, descricao = null;
        long ini = 0, fim = 0;
        try
        {
            // guia de provedor traz &nbsp; e outras entidades de HTML: o filtro as troca antes do leitor de XML ver
            using var x = XmlReader.Create(new SemEntidadesDeHtml(new StreamReader(entrada, Encoding.UTF8, true, 256 * 1024)), cfg);
            while (x.Read())
            {
                if (x.NodeType == XmlNodeType.Element)
                {
                    switch (x.Name)
                    {
                        case "channel":
                            canalDoXml = x.GetAttribute("id")?.ToLowerInvariant();
                            break;
                        case "display-name" when canalDoXml != null && nomes.Count > 0:
                            var chave = ChaveDeNome(x.ReadElementContentAsString());
                            if (nomes.Contains(chave) && porNome.TryAdd(chave, canalDoXml)) desejados.Add(canalDoXml);
                            break;
                        case "programme":
                            var canal = x.GetAttribute("channel")?.ToLowerInvariant();
                            long? i0 = Data(x.GetAttribute("start")), f0 = Data(x.GetAttribute("stop"));
                            if (canal != null && desejados.Contains(canal) && i0 is { } i1 && f0 is { } f1 && f1 > de && i1 < ate)
                            { atualCanal = canal; ini = i1; fim = f1; titulo = null; descricao = null; }
                            else atualCanal = null;
                            if (x.IsEmptyElement) atualCanal = null;
                            break;
                        case "title" when atualCanal != null && titulo == null:
                            titulo = x.ReadElementContentAsString().Trim();
                            break;
                        case "desc" when atualCanal != null && descricao == null:
                            descricao = x.ReadElementContentAsString().Trim();
                            break;
                    }
                }
                else if (x.NodeType == XmlNodeType.EndElement)
                {
                    if (x.Name == "channel") canalDoXml = null;
                    else if (x.Name == "programme" && atualCanal != null)
                    {
                        if (!programas.TryGetValue(atualCanal, out var l)) programas[atualCanal] = l = [];
                        l.Add(new ProgramaIptv(ini, fim, titulo ?? "", string.IsNullOrEmpty(descricao) ? null : descricao));
                        atualCanal = null;
                    }
                }
            }
        }
        // XML cortado no fim ainda serve: o que foi lido até ali vale
        catch (Exception) when (programas.Count > 0) { }
        return new GuiaIptv { Programas = programas.ToDictionary(p => p.Key, p => p.Value.OrderBy(x => x.Inicio).ToList()), PorNome = porNome };
    }

    /// <summary><c>20261214183000 +0900</c>, feito à mão: são centenas de milhares de datas.</summary>
    public static long? Data(string? t)
    {
        if (t == null) return null;
        int? N(int de, int ateExcl)
        {
            if (ateExcl > t.Length) return null;
            int v = 0;
            for (int i = de; i < ateExcl; i++) { int d = t[i] - '0'; if (d is < 0 or > 9) return null; v = v * 10 + d; }
            return v;
        }
        if (N(0, 4) is not { } ano || N(4, 6) is not { } mes || N(6, 8) is not { } dia || N(8, 10) is not { } hora || N(10, 12) is not { } minuto) return null;
        int segundo = N(12, 14) ?? 0, fuso = 0;
        int sinal = t.IndexOfAny(['+', '-'], Math.Min(12, t.Length));
        if (sinal >= 12 && N(sinal + 1, sinal + 3) is { } hh && N(sinal + 3, sinal + 5) is { } mm) fuso = (hh * 3600 + mm * 60) * (t[sinal] == '-' ? -1 : 1);
        if (mes is < 1 or > 12 || dia is < 1 or > 31) return null;
        try { return (new DateTimeOffset(ano, mes, 1, hora % 24, minuto % 60, segundo % 60, TimeSpan.Zero).AddDays(dia - 1).ToUnixTimeSeconds() - fuso) * 1000; }
        catch { return null; }
    }

    /// <summary>
    /// Troca as entidades de HTML (<c>&amp;nbsp;</c>, <c>&amp;eacute;</c>…) que o XML não conhece por
    /// <c>&amp;amp;nome;</c>: o leitor de XML do .NET pararia na primeira.
    /// </summary>
    private sealed class SemEntidadesDeHtml(TextReader dentro) : TextReader
    {
        private static readonly HashSet<string> DoXml = ["amp", "lt", "gt", "quot", "apos"];
        private readonly Queue<char> _fila = new();

        public override int Peek() { Encher(); return _fila.Count > 0 ? _fila.Peek() : -1; }
        public override int Read() { Encher(); return _fila.Count > 0 ? _fila.Dequeue() : -1; }

        public override int Read(char[] buffer, int index, int count)
        {
            int n = 0;
            while (n < count)
            {
                Encher();
                if (_fila.Count == 0) break;
                while (n < count && _fila.Count > 0) buffer[index + n++] = _fila.Dequeue();
            }
            return n;
        }

        private readonly char[] _bloco = new char[64 * 1024];

        private void Encher()
        {
            if (_fila.Count > 0) return;
            int lidos = dentro.Read(_bloco, 0, _bloco.Length);
            if (lidos <= 0) return;
            int fimSeguro = lidos;
            // uma entidade cortada no fim do bloco: guarda para o próximo
            int amp = Array.LastIndexOf(_bloco, '&', lidos - 1, Math.Min(lidos, 12));
            var extra = new StringBuilder();
            if (amp >= 0 && Array.IndexOf(_bloco, ';', amp, lidos - amp) < 0)
            {
                fimSeguro = amp;
                for (int i = amp; i < lidos; i++) extra.Append(_bloco[i]);
                // completa a entidade com o que vier, até o ";" ou 12 letras
                while (extra.Length < 12 && dentro.Peek() is >= 0 and var c) { extra.Append((char)dentro.Read()); if (c == ';') break; }
            }
            var texto = new string(_bloco, 0, fimSeguro) + extra;
            for (int i = 0; i < texto.Length; i++)
            {
                char ch = texto[i];
                if (ch == '&')
                {
                    int pv = texto.IndexOf(';', i + 1);
                    var nome = pv > i + 1 && pv - i <= 12 ? texto[(i + 1)..pv] : null;
                    bool valida = nome != null && (DoXml.Contains(nome) || (nome.StartsWith('#') && nome.Length > 1 && nome[1..].All(char.IsAsciiHexDigit) || nome.StartsWith("#x")));
                    if (!valida)
                    {
                        // &nbsp; vira espaço; outra entidade de HTML, ou um "&" solto (Tom & Jerry), vira texto
                        var troca = nome == "nbsp" ? " " : nome != null && nome.All(char.IsLetterOrDigit) ? "&amp;" + nome + ";" : "&amp;";
                        foreach (var c in troca) _fila.Enqueue(c);
                        if (nome != null && nome.All(char.IsLetterOrDigit)) i = pv;
                        continue;
                    }
                }
                _fila.Enqueue(ch);
            }
        }
    }
}
