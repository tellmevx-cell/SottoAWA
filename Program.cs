using System;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using SottoAwA.Core;
using SottoAwA.Platform;
using SottoAwA.UI;

namespace SottoAwA;

public static class Program
{
    public static bool StartMinimized { get; private set; }

    public static int Main(string[] args)
    {
        // Fast-path: same-EXE short-lived PaddleOCR worker subprocess (0 UI/AwAUI overhead, 100% RAM reclaimed on exit)
        if (args.Length >= 3 && args[0] == "--ocr-worker")
            return PaddleOcrWorker.Run(args[1], args[2]);

        bool useGpu = Array.Exists(args, static a => a.Equals("--gpu", StringComparison.OrdinalIgnoreCase));
        StartMinimized = Array.Exists(args, static a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        var builder = AwAppBuilder.Create()
            .UseShadcnTheme()
            .UseShutdownMode(ShutdownMode.OnExplicitShutdown);

        // Software renderer cuts idle Private Memory ~50% (~44 MB vs ~89 MB GPU) with crisp 2D text/UI.
        if (!useGpu)
            builder = builder.UseSoftwareRenderer();

#if DEBUG
        builder = builder.UseDevToolsPanel();
#endif
        return builder.Run<SottoApplication>(args);
    }
}

public sealed class SottoApplication : Application
{
    private AppController? _controller;

    protected override Node? CreateMainView()
    {
        _controller ??= new AppController(Platform);
        return new TranslationBubble();
    }

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "SottoAwA";
        options.Size = new Size(460, 480);
        options.MinWidth = 380;
        options.MinHeight = 320;
        options.Decorations = WindowDecorations.None;
        options.CornerPreference = WindowCornerPreference.Round;
        options.StartupLocation = WindowStartupLocation.CenterScreen;
        options.Resizable = true;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();

        if (Lifetime is DesktopApplicationLifetime desktop && desktop.MainWindow is { } mainWindow)
        {
            _controller ??= new AppController(Platform);
            _controller.AttachMainWindow(mainWindow);
            if (Program.StartMinimized)
                _controller.HideMainWindow();
        }
    }

    public override void OnExit(int exitCode)
    {
        _controller?.Dispose();
        base.OnExit(exitCode);
    }
}
