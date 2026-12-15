using Avalonia;
using Avalonia.Media;
using LibertyX.Player.Core;

namespace LibertyX.Player;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Diario.Erro(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Diario.Erro(e.Exception); e.SetObserved(); };
        if (args.Contains("--version")) { Console.WriteLine("LibertyX Player " + Views.AjustesView.Versao()); return; }
        int at = Array.IndexOf(args, "--autoteste");
        if (at >= 0)
        {
            Environment.Exit(Autoteste.Rodar(at + 1 < args.Length ? args[at + 1] : "autoteste.txt", at + 2 < args.Length ? args[at + 2] : null));
            return;
        }
        Diario.Iniciar(Views.AjustesView.Versao());
        Textos.Iniciar(Prefs.Atual.Idioma);
        if (!OperatingSystem.IsWindows()) Escala.Aplicar(Prefs.Atual.Escala);
        Pro.Iniciar();
        var app = BuildAvaloniaApp();
        // (depois do Setup: tocar no Dispatcher antes cria um sem a plataforma e o app não abre)
        if (OperatingSystem.IsWindows())
            app = app.AfterSetup(_ => Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                // o OpenGL do vídeo quebrando ao desenhar não fecha o app: o player passa a desenhar por software
                if (e.Exception.StackTrace?.Contains("OpenGlControlBase") != true) return;
                e.Handled = true;
                Diario.Erro(e.Exception);
                Mpv.MpvGlView.Quebrar(e.Exception.Message);
            });
        app.StartWithClassicDesktopLifetime(args);
        Diario.Encerrar();
    }

    /// <summary>
    /// O japonês (e nomes de canal em chinês ou coreano) cai numa fonte sem serifa do sistema, e não
    /// na primeira que aparecer — no Linux era uma Mincho. Só as que existem nesta máquina: a lista
    /// dentro do recurso de fonte do App.axaml deixava o vídeo preto.
    /// </summary>
    private static FontFallback[] FontesDeReserva()
    {
        string[] preferidas = ["Yu Gothic UI", "Meiryo UI", "Meiryo", "Noto Sans CJK JP", "Noto Sans JP", "Source Han Sans JP", "IPAexGothic", "IPAGothic", "Droid Sans Fallback"];
        try
        {
            var instaladas = new HashSet<string>(SkiaSharp.SKFontManager.Default.GetFontFamilies(), StringComparer.OrdinalIgnoreCase);
            return preferidas.Where(instaladas.Contains).Select(f => new FontFallback { FontFamily = new FontFamily(f) }).ToArray();
        }
        catch { return []; }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var b = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                WmClass = "libertyx-player",
                // LIBERTYX_LLVMPIPE=1: aceita o OpenGL por software do Mesa (testes no Xvfb); o Avalonia o recusa por padrão
                GlxRendererBlacklist = Environment.GetEnvironmentVariable("LIBERTYX_LLVMPIPE") == "1" ? [] : ["llvmpipe"],
            })
            .With(new Win32PlatformOptions
            {
                // Windows: o padrão do Avalonia é o ANGLE (OpenGL ES sobre Direct3D 11), que o mpv conhece;
                // LIBERTYX_GL=wgl troca pelo OpenGL do driver, para comparar se uma placa der problema
                RenderingMode = Environment.GetEnvironmentVariable("LIBERTYX_GL") == "wgl"
                    ? [Win32RenderingMode.Wgl, Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
                    : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software],
            })
            .With(new FontManagerOptions { FontFallbacks = FontesDeReserva() });
        // LIBERTYX_LOG=1: o diário do Avalonia no terminal (escolha de OpenGL, janelas)
        return Environment.GetEnvironmentVariable("LIBERTYX_LOG") == "1"
            ? b.LogToTextWriter(Console.Out, Avalonia.Logging.LogEventLevel.Debug)
            : b.LogToTrace();
    }
}
