using System.Diagnostics;

namespace AlphaAITracker.Service;

/// <summary>Who caused an AppLocker block.</summary>
internal enum BlockOrigin
{
    /// <summary>The employee opened it (Start, Search, Explorer, desktop, or an app they use).</summary>
    User,
    /// <summary>Started by this product (tracker / service helper, e.g. a PowerShell probe).</summary>
    Product,
    /// <summary>Started by Windows or a service in the background (indexer, Defender, drivers, tasks).</summary>
    Background,
    /// <summary>Started by Windows sign-in itself (Run keys, Active Setup) in the first minutes after logon.</summary>
    LogonStartup,
}

/// <summary>The process that tried to start the blocked program (AppLocker <c>TargetProcessId</c>).</summary>
internal readonly record struct LauncherInfo(
    bool Alive,
    string Name,
    string Path,
    int SessionId,
    double AgeSeconds,
    bool ProductOwned);

/// <summary>
/// Decides whether an AppLocker block was a person opening something (→ alert) or Windows /
/// services / our own tracker starting a helper in the background (→ no alert). AppLocker logs
/// every refused start on the PC, and most of them are not a person: the Windows Search indexer
/// starting SearchProtocolHost, Defender starting DefenderSessionHelper, the Intel driver
/// service starting igfxEM, scheduled tasks starting rundll32 / mobsync, and the tracker's own
/// PowerShell probes. The deciding fact is the LAUNCHER process, not the blocked file.
/// </summary>
internal static class AppBlockLauncher
{
    /// <summary>Windows runs Run keys and Active Setup from Explorer right after sign-in.</summary>
    internal const double LogonGraceSeconds = 120;

    internal static BlockOrigin Decide(LauncherInfo launcher, bool packagedApp, string targetPath, string? targetUserSid)
    {
        // Built-in service accounts never sit at the keyboard.
        if (IsServiceAccount(targetUserSid))
            return BlockOrigin.Background;

        if (launcher.Alive && (launcher.ProductOwned || AppProcessGuard.IsProductProcessName(launcher.Name)))
            return BlockOrigin.Product;

        // Windows OS / shell component packages (widgets, web experience, Edge, frameworks) are
        // activated by Windows itself in the background — a block is never a person opening an app.
        if (packagedApp && IsWindowsComponentPackage(targetPath))
            return BlockOrigin.Background;

        if (!launcher.Alive)
        {
            // The launcher is already gone: judge by what was blocked. Store / packaged apps are
            // started on request; programs inside the Windows / Defender / driver folders are
            // Windows helpers.
            if (packagedApp) return BlockOrigin.User;
            return IsWindowsOwnedPath(targetPath) ? BlockOrigin.Background : BlockOrigin.User;
        }

        if (AppProcessGuard.IsManualShellParent(launcher.Name))
        {
            // Explorer also starts Run-key / Active Setup programs (OneDriveSetup, ie4uinit,
            // unregmp2…) by itself during sign-in.
            if (launcher.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase)
                && launcher.AgeSeconds < LogonGraceSeconds)
                return BlockOrigin.LogonStartup;
            return BlockOrigin.User;
        }

        // Packaged (Store) apps are activated through Windows' own broker (svchost / RuntimeBroker),
        // whether the person clicked them or not, so the launcher cannot tell them apart.
        if (packagedApp)
            return BlockOrigin.User;

        // A service (session 0) or a Windows background host (svchost, taskhostw, sihost,
        // RuntimeBroker, dllhost, SearchIndexer…) started it.
        if (launcher.SessionId == 0 || IsWindowsOwnedPath(launcher.Path))
            return BlockOrigin.Background;

        // An app the person is using started it (e.g. a browser opening a downloaded .exe).
        return BlockOrigin.User;
    }

    /// <summary>Reads the launcher process. A dead / unreadable PID returns <c>Alive=false</c>.</summary>
    internal static LauncherInfo Inspect(int pid)
    {
        if (!OperatingSystem.IsWindows() || pid <= 4)
            return default;
        var path = AppProcessGuard.TryGetProcessImagePath(pid);
        if (string.IsNullOrWhiteSpace(path))
            return default;

        var session = -1;
        var age = double.MaxValue;
        try
        {
            using var p = Process.GetProcessById(pid);
            try { session = p.SessionId; } catch { /* keep -1 */ }
            try { age = (DateTime.Now - p.StartTime).TotalSeconds; } catch { /* protected: treat as old */ }
        }
        catch
        {
            return default; // exited between the two reads
        }

        return new LauncherInfo(
            Alive: true,
            Name: System.IO.Path.GetFileNameWithoutExtension(path),
            Path: path,
            SessionId: session,
            AgeSeconds: age,
            ProductOwned: AppProcessGuard.IsOwnedByProduct(pid));
    }

    /// <summary>
    /// Script / MSI blocks are logged inside the host (powershell, cmd, wscript, msiexec), so the
    /// one who asked for it is the host's parent — unless our product started the host.
    /// </summary>
    internal static LauncherInfo InspectScriptHost(int hostPid)
    {
        var host = Inspect(hostPid);
        if (!host.Alive) return host;
        if (host.ProductOwned || AppProcessGuard.IsProductProcessName(host.Name)) return host;
        var parent = AppProcessGuard.ParentPid(hostPid);
        return parent > 4 ? Inspect(parent) : default;
    }

    /// <summary>Folders only Windows, Defender and drivers install into.</summary>
    internal static bool IsWindowsOwnedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Replace('/', '\\');
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(win)) win = @"C:\Windows";
        if (p.StartsWith(win.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith("%WINDIR%", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("%SYSTEM32%", StringComparison.OrdinalIgnoreCase)) return true;
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrEmpty(pd)) pd = @"C:\ProgramData";
        return p.StartsWith(pd.TrimEnd('\\') + @"\Microsoft\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>LocalSystem, LocalService, NetworkService.</summary>
    internal static bool IsServiceAccount(string? sid) =>
        sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20";

    /// <summary>
    /// A Windows OS / shell / framework package that Windows activates in the BACKGROUND on its own
    /// (the widgets board, the web-experience feed, the Edge runtime, XAML / VCLibs / .NET frameworks,
    /// shell hosts). Blocking one is not a person opening an app, so it must not raise an alert.
    /// Matched on the package-family name — an OS-shell construct, not user software (see the
    /// No-Hardcoded-Names Rule's allowed exceptions).
    /// </summary>
    internal static bool IsWindowsComponentPackage(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        string[] prefixes =
        {
            "MicrosoftWindows.",            // Client.WebExperience, Client.CBS, Client.Core, UndockedDevKit…
            "Microsoft.Windows.",           // StartMenuExperienceHost, ShellExperienceHost, Search, CloudExperienceHost…
            "Microsoft.WidgetsPlatformRuntime",
            "Microsoft.MicrosoftEdge",      // Edge (.Stable / .Dev / legacy) — background / startup activation
            "Microsoft.UI.Xaml.",           // framework
            "Microsoft.VCLibs.",            // framework
            "Microsoft.NET.",               // framework
            "Microsoft.Services.Store",
            "Microsoft.Win32WebViewHost",
            "Microsoft.AAD.BrokerPlugin",
            "Microsoft.AccountsControl",
            "Microsoft.AsyncTextService",
            "Microsoft.CredDialogHost",
            "Microsoft.ECApp",
            "Microsoft.LockApp",
            "Microsoft.XboxGameCallableUI",
            "windows.immersivecontrolpanel",
            "Windows.CBSPreview",
            "Windows.PrintDialog",
        };
        foreach (var p in prefixes)
            if (n.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Readable name for the blocked target. Packaged apps carry an Fqbn like
    /// <c>CN=MICROSOFT CORPORATION, …\MICROSOFT.WINDOWSSTORE\APPX\22411.1401.5.0</c>.
    /// </summary>
    internal static string PackageNameFromFqbn(string? fqbn)
    {
        if (string.IsNullOrWhiteSpace(fqbn) || fqbn == "-") return "";
        var parts = fqbn.Split('\\');
        return parts.Length >= 2 ? parts[1].Trim() : "";
    }

    /// <summary>"%SYSTEM32%\NOTEPAD.EXE was prevented from running." → the path.</summary>
    internal static string TargetFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return "";
        var line = description.Split('\n')[0].Trim();
        foreach (var tail in new[] { " was prevented from running.", " was allowed to run but would have been prevented from running if the AppLocker policy were enforced." })
        {
            var i = line.IndexOf(tail, StringComparison.OrdinalIgnoreCase);
            if (i > 0) return line[..i].Trim();
        }
        return "";
    }
}
