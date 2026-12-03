using System.Text;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// "Updating — this PC is locked" screen for Face Gate PCs.
///
/// The installer closes every Alpha program, including the face lock, so without this the
/// employee's desktop would be open to anyone for the length of the update. Before the
/// installer starts, the service shows a full-screen, always-on-top window in the session at
/// the screen. It runs on Windows' own PowerShell (not an Alpha program), so the installer
/// does not close it. It goes away when:
///   • the new tracker has put the face lock up (employee session), or
///   • the camera sign-in screen is back (gate session), or
///   • the service removed the marker, or 20 minutes passed (safety: never locked out for good).
///
/// Marker %ProgramData%\AlphaAITracker\dlp\update_cover.on = "&lt;utc time&gt;|&lt;windows user&gt;":
/// the new tracker of THAT user opens the face lock once ("update") when it starts.
/// </summary>
internal static class UpdateCover
{
    private static readonly TimeSpan MaxCover = TimeSpan.FromMinutes(20);

    internal static string MarkerPath => Path.Combine(DlpDataPaths.DlpRoot, "update_cover.on");
    private static string ScriptPath => Path.Combine(DlpDataPaths.DlpRoot, "update_cover.ps1");

    /// <summary>Show the cover in the session at the screen (Face Gate PCs only). Best effort.</summary>
    internal static void Show(string clientProcessName, ILogger log)
    {
        if (!OperatingSystem.IsWindows() || !FaceGate.Enabled) return;
        try
        {
            var session = MachineInventory.ActiveConsoleSessionId();
            if (session < 0) return;
            var user = MachineInventory.SessionUserName(session);
            if (user.Length == 0) return; // sign-in screen: nobody's desktop to protect
            var employee = MachineInventory.SessionUserIsAlphaManaged(session, MachineAccountWorker.ManagedMarker);
            if (!employee && !FaceGate.IsGate(user)) return; // admin / IT session: leave alone

            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            File.WriteAllText(MarkerPath, $"{DateTimeOffset.UtcNow:o}|{user}");
            File.WriteAllText(ScriptPath, BuildScript(clientProcessName), new UTF8Encoding(true));

            var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var ok = UserSessionProcessLauncher.TryLaunch(ps,
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ScriptPath}\"", log);
            log.LogInformation("Update screen for {User}: {Result}", user, ok ? "shown" : "could not be shown");
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Update screen could not be shown");
        }
    }

    /// <summary>Every ~2 s: forget the marker once it is old (the cover closes itself too).</summary>
    internal static void Tick()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(MarkerPath) > MaxCover) File.Delete(MarkerPath);
        }
        catch { /* next tick */ }
    }

    private static string BuildScript(string clientProcessName)
    {
        static string Q(string v) => v.Replace("'", "''");
        var proc = Q(clientProcessName);
        var marker = Q(MarkerPath);
        var maxSec = (int)MaxCover.TotalSeconds;
        return $$"""
            # Alpha AI Tracker - update screen (written by the Alpha service; safe to delete).
            Add-Type -AssemblyName System.Windows.Forms, System.Drawing
            Add-Type -Namespace AlphaCover -Name Win -MemberDefinition @'
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string w);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, string w);
            [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
            [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
            [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
            '@
            # Block the keys that leave a full-screen window (Windows key, Alt+Tab, Alt+Esc, Alt+F4,
            # Alt+Space, Ctrl+Esc) while the update runs. Ctrl+Alt+Del cannot be blocked by any program.
            Add-Type -TypeDefinition @'
            using System;
            using System.Runtime.InteropServices;
            public static class AlphaKeyBlock {
              delegate IntPtr Proc(int n, IntPtr w, IntPtr l);
              static readonly Proc P = Hook;
              static IntPtr h = IntPtr.Zero;
              [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, Proc fn, IntPtr mod, uint tid);
              [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hk);
              [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hk, int n, IntPtr w, IntPtr l);
              [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string m);
              [DllImport("user32.dll")] static extern short GetAsyncKeyState(int k);
              public static void Start() { if (h == IntPtr.Zero) h = SetWindowsHookEx(13, P, GetModuleHandle(null), 0); }
              public static void Stop() { if (h != IntPtr.Zero) { UnhookWindowsHookEx(h); h = IntPtr.Zero; } }
              static IntPtr Hook(int n, IntPtr w, IntPtr l) {
                if (n >= 0) {
                  int vk = Marshal.ReadInt32(l);
                  bool alt = (Marshal.ReadInt32(l, 8) & 0x20) != 0;
                  bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                  if (vk == 0x5B || vk == 0x5C || vk == 0x5D
                      || (alt && (vk == 0x09 || vk == 0x1B || vk == 0x73 || vk == 0x20))
                      || (ctrl && vk == 0x1B)) return (IntPtr)1;
                }
                return CallNextHookEx(h, n, w, l);
              }
            }
            '@
            function Set-Taskbar([int]$cmd) {
              $t = [AlphaCover.Win]::FindWindow('Shell_TrayWnd', $null)
              if ($t -ne [IntPtr]::Zero) { [AlphaCover.Win]::ShowWindow($t, $cmd) | Out-Null }
              $h = [IntPtr]::Zero
              while (($h = [AlphaCover.Win]::FindWindowEx([IntPtr]::Zero, $h, 'Shell_SecondaryTrayWnd', $null)) -ne [IntPtr]::Zero) {
                [AlphaCover.Win]::ShowWindow($h, $cmd) | Out-Null
              }
            }
            $proc = '{{proc}}'
            $marker = '{{marker}}'
            $mySession = (Get-Process -Id $PID).SessionId
            $started = Get-Date
            $script:closing = $false

            $forms = @()
            foreach ($screen in [System.Windows.Forms.Screen]::AllScreens) {
              $f = New-Object System.Windows.Forms.Form
              $f.FormBorderStyle = 'None'
              $f.StartPosition = 'Manual'
              $f.Bounds = $screen.Bounds
              $f.TopMost = $true
              $f.ShowInTaskbar = $false
              $f.KeyPreview = $true
              $f.BackColor = [System.Drawing.Color]::FromArgb(15, 18, 25)
              $f.ForeColor = [System.Drawing.Color]::White
              if ($screen.Primary) {
                $t = New-Object System.Windows.Forms.Label
                $t.Dock = 'Fill'
                $t.TextAlign = 'MiddleCenter'
                $t.Font = New-Object System.Drawing.Font('Segoe UI', 24, [System.Drawing.FontStyle]::Bold)
                $t.Text = "Updating Alpha AI Tracker`n`nThis PC is locked during the update.`nPlease wait - it takes a few minutes."
                $f.Controls.Add($t)
              }
              $f.Add_FormClosing({ param($s, $e) if (-not $script:closing) { $e.Cancel = $true } })
              $f.Add_KeyDown({ param($s, $e) if ($e.Alt -and $e.KeyCode -eq 'F4') { $e.Handled = $true } })
              $f.Add_Deactivate({ param($s, $e) if (-not $script:closing) { $s.TopMost = $true; $s.Activate() } })
              $forms += $f
            }

            function Test-Done {
              if (-not (Test-Path -LiteralPath $marker)) { return $true }
              if (((Get-Date) - $started).TotalSeconds -gt {{maxSec}}) { return $true }
              try {
                $mine = Get-CimInstance Win32_Process -Filter ("Name='{0}.exe'" -f $proc) -ErrorAction Stop |
                  Where-Object { $_.SessionId -eq $mySession -and ($_.CommandLine -like '*--face-verify*' -or $_.CommandLine -like '*--face-gate*') }
                if ($mine) { return $true }
              } catch {}
              return $false
            }

            $script:seenAt = $null
            $timer = New-Object System.Windows.Forms.Timer
            $timer.Interval = 300
            $timer.Add_Tick({
              # Stay above every window (pop-ups, always-on-top apps) and keep the taskbar hidden.
              Set-Taskbar 0
              foreach ($f in $forms) { [AlphaCover.Win]::SetWindowPos($f.Handle, [IntPtr](-1), 0, 0, 0, 0, 0x0043) | Out-Null }
              [AlphaCover.Win]::SetForegroundWindow($forms[0].Handle) | Out-Null
              if (Test-Done) {
                if ($null -eq $script:seenAt) { $script:seenAt = Get-Date }
                # Give the face lock / camera screen a moment to paint before uncovering.
                if (((Get-Date) - $script:seenAt).TotalSeconds -ge 2) {
                  $script:closing = $true
                  $timer.Stop()
                  [AlphaKeyBlock]::Stop()
                  foreach ($f in $forms) { $f.Close() }
                  Set-Taskbar 5
                  [System.Windows.Forms.Application]::Exit()
                }
              }
            })
            $timer.Start()
            Set-Taskbar 0
            foreach ($f in $forms) { $f.Show() }
            $forms[0].Activate()
            try { [AlphaKeyBlock]::Start() } catch {}
            try { [System.Windows.Forms.Application]::Run() } finally { [AlphaKeyBlock]::Stop(); Set-Taskbar 5 }
            """;
    }
}
