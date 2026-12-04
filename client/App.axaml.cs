using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using client.Core;
using client.Services;
using client.ViewModels;
using client.Views;
using Microsoft.Extensions.DependencyInjection;

namespace client;

public partial class App : Application
{
    public static IServiceProvider? ServiceProvider { get; internal set; }
    public static bool AllowShutdown { get; set; }

    /// <summary>
    /// Dedicated <c>--timedatewarning</c> subprocess: small Avalonia warning only,
    /// no DI host / collectors. Set before <c>StartWithClassicDesktopLifetime</c>.
    /// </summary>
    public static bool TimeDateWarningMode { get; set; }

    /// <summary>
    /// Dedicated Windows <c>--face-verify</c> subprocess: maximized Topmost webcam
    /// verify UI; no DI host / collectors.
    /// </summary>
    public static bool FaceVerifyMode { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (TimeDateWarningMode)
            {
                AllowShutdown = true;
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new TimeDateWarningWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            if (FaceVerifyMode)
            {
                AllowShutdown = true;
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new FaceVerifyWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            // The main window (login / dashboard / pages + tray) was removed 2026-12-04: the
            // tracker runs headless. Nothing else should start Avalonia; exit cleanly if it does.
            AllowShutdown = true;
            desktop.Shutdown();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
