using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace AlphaAITracker.Service;

/// <summary>
/// "Collect diagnostics" from the web (machine command <c>collect_diagnostics</c>, migration 122).
/// Runs read-only checks as SYSTEM and uploads the text report to
/// <c>POST /api/v1/machines/self/diagnostics</c> over this PC's own machine token — no port is
/// opened on the PC, the network lockdown stays as it is. Nothing on the PC is changed.
/// </summary>
internal static class DiagnosticsCollector
{
    private static int _running;

    // PowerShell, read-only. Sections are plain text so the report reads well on the server.
    private const string Script = """
$ErrorActionPreference = 'SilentlyContinue'
function S($t) { "`n===== $t =====" }
S 'PC'; "$env:COMPUTERNAME  $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')"
(Get-CimInstance Win32_ComputerSystemProduct | Select-Object Vendor, Name, Version | Format-List | Out-String).Trim()
S 'Cameras (all, including disconnected)'
Get-PnpDevice -Class Camera, Image | Select-Object Status, Present, FriendlyName, Problem, InstanceId | Format-Table -AutoSize | Out-String -Width 260
S 'Camera drivers'
Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceClass -in 'CAMERA','IMAGE' } | Select-Object DeviceName, DriverProviderName, DriverVersion, DriverDate | Format-Table -AutoSize | Out-String -Width 260
S 'Display adapter'
Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, Status | Format-Table -AutoSize | Out-String -Width 200
S 'Camera privacy (machine + policy)'
$base = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam'
"machine webcam = " + (Get-ItemProperty $base -Name Value).Value
"machine webcam\NonPackaged = " + (Get-ItemProperty "$base\NonPackaged" -Name Value).Value
"policy LetAppsAccessCamera = " + (Get-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppPrivacy' -Name LetAppsAccessCamera).LetAppsAccessCamera
"policy AllowCamera = " + (Get-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Camera' -Name AllowCamera).AllowCamera
S 'Who uses the webcam (per user: app, last start/stop; stop=0 means IN USE NOW)'
New-PSDrive -Name HKU -PSProvider Registry -Root HKEY_USERS | Out-Null
foreach ($u in Get-ChildItem HKU:\ | Where-Object { $_.PSChildName -match '^S-1-5-21-[\d-]+$' }) {
  $name = try { (New-Object System.Security.Principal.SecurityIdentifier($u.PSChildName)).Translate([System.Security.Principal.NTAccount]).Value } catch { $u.PSChildName }
  $k = "HKU:\$($u.PSChildName)\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam"
  "-- $name  user webcam = $((Get-ItemProperty $k -Name Value).Value)  desktop apps = $((Get-ItemProperty "$k\NonPackaged" -Name Value).Value)"
  Get-ChildItem "$k\NonPackaged" | ForEach-Object {
    $p = Get-ItemProperty $_.PSPath
    $start = if ($p.LastUsedTimeStart) { [DateTime]::FromFileTime($p.LastUsedTimeStart).ToString('MM-dd HH:mm:ss') } else { '-' }
    $stop  = if ($p.LastUsedTimeStop)  { [DateTime]::FromFileTime($p.LastUsedTimeStop).ToString('MM-dd HH:mm:ss') } else { 'IN USE NOW' }
    "   $($_.PSChildName -replace '#','\')   start $start   stop $stop"
  }
}
S 'Vision host (camera owned by the service from boot; pilot)'
$vh = Join-Path $env:ProgramData 'AlphaAITracker'
"status: " + (Get-Content (Join-Path $vh 'dlp\vision_host.json') -Raw)
Get-Content (Join-Path $vh 'vision-host.log') -Tail 25
S 'Face Gate screen log (last 40 lines)'
Get-ChildItem 'C:\Users\*\AppData\Local\AlphaAITracker\gate.log' -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.FullName)"; Get-Content $_.FullName -Tail 40 }
S 'Face lock steps per employee (last 30 lines each)'
Get-ChildItem 'C:\Users\*\AppData\Local\AlphaAITracker\face-lock.log' -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.FullName)"; Get-Content $_.FullName -Tail 30 }
S 'Tracker start-up per employee (ready / ScreenGuard lines, last 15 each)'
Get-ChildItem 'C:\Users\*\AppData\Local\AlphaAITracker\dotnetrunlog.txt' -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.FullName)"; Select-String -Path $_.FullName -Pattern 'Tracker ready|ScreenGuard' | Select-Object -Last 15 | ForEach-Object { $_.Line } }
S 'Trusted organisation certificates (LocalMachine Root) + Face Gate saved employee list'
Get-ChildItem Cert:\LocalMachine\Root -ErrorAction SilentlyContinue | Where-Object { $_.Subject -match 'Fortinet|mkcert' } | ForEach-Object { "$($_.Thumbprint)  $($_.Subject)  until $($_.NotAfter)" }
Get-ChildItem (Join-Path $env:ProgramFiles 'Alpha*\tls') -Recurse -Filter '*.log' -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.Name)"; Get-Content $_.FullName -Tail 3 }
$fg = Join-Path $vh 'dlp\face_gate_users.json'; if (Test-Path $fg) { 'face_gate_users.json: ' + (Get-Content $fg -Raw) } else { 'face_gate_users.json: not written yet' }
S 'Network watchdog (last 40 lines) + offline unlock codes waiting to be reported'
$nw = Join-Path $vh 'dlp\network_watchdog.log'; if (Test-Path $nw) { Get-Content $nw -Tail 40 } else { 'no outage recorded yet' }
$ne = Join-Path $vh 'dlp\network_watchdog.json'; if (Test-Path $ne) { 'outage in progress: ' + (Get-Content $ne -Raw) }
$ou = Join-Path $vh 'dlp\offline_unlock_used.json'; if (Test-Path $ou) { 'used codes not reported yet: ' + (Get-Content $ou -Raw) } else { 'used codes not reported yet: none' }
S 'Lock screen shell settings (saved earlier values, per account SID)'
$ls = Join-Path $vh 'dlp\lock_shell.json'; if (Test-Path $ls) { Get-Content $ls -Raw } else { 'none written yet' }
Get-ChildItem Registry::HKEY_USERS -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match '^S-1-5-21-[\d-]+$' } | ForEach-Object {
  $h = $_.PSChildName
  $w = (Get-ItemProperty "Registry::HKEY_USERS\$h\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer" -ErrorAction SilentlyContinue).NoWinKeys
  $t = (Get-ItemProperty "Registry::HKEY_USERS\$h\Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad" -ErrorAction SilentlyContinue).ThreeFingerTapEnabled
  $n = (Get-ItemProperty "Registry::HKEY_USERS\$h\Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications" -ErrorAction SilentlyContinue).NoToastApplicationNotification
  "  $h  NoWinKeys=$w  ThreeFingerTap=$t  NoToasts=$n"
}
S 'Local accounts (name, enabled, administrator)'
$admSid = 'S-1-5-32-544'
$adm = @(Get-CimInstance Win32_Group -Filter "LocalAccount=True AND SID='$admSid'" | ForEach-Object { Get-CimAssociatedInstance -InputObject $_ -ResultClassName Win32_UserAccount } | ForEach-Object { $_.Name })
Get-CimInstance Win32_UserAccount -Filter 'LocalAccount=True' | ForEach-Object { "{0,-22} enabled={1,-5} admin={2}" -f $_.Name, (-not $_.Disabled), ($adm -contains $_.Name) }
S 'Signed-in sessions'
(query user 2>&1 | Out-String).Trim()
S 'Tracker / gate processes'
Get-CimInstance Win32_Process | Where-Object { $_.Name -match 'client|AlphaAITracker|Iriun|Camera|Teams|Zoom|obs' } | Select-Object ProcessId, SessionId, Name, @{n='Started';e={$_.CreationDate}}, CommandLine | Format-Table -AutoSize -Wrap | Out-String -Width 300
S 'Application log, last 2 h (errors / crashes / Alpha)'
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddHours(-2) } | Where-Object { $_.LevelDisplayName -in 'Error','Critical' -or $_.ProviderName -match 'Alpha' } | Select-Object -First 60 TimeCreated, ProviderName, Id, @{n='Msg';e={ $m = ($_.Message -replace '\s+',' '); $m.Substring(0,[Math]::Min(300,$m.Length)) }} | Format-Table -AutoSize -Wrap | Out-String -Width 360
S 'Alpha log files (newest, last 50 lines each)'
$roots = @("$env:ProgramData") + (Get-ChildItem 'C:\Users' -Directory | ForEach-Object { Join-Path $_.FullName 'AppData\Local' })
$logs = foreach ($r in $roots) { Get-ChildItem $r -Directory | Where-Object Name -match 'Alpha' | ForEach-Object { Get-ChildItem $_.FullName -Recurse -Include *.log,*.txt -File | Where-Object Length -lt 20MB } }
$logs = $logs | Sort-Object LastWriteTime -Descending
$logs | Select-Object -First 12 FullName, Length, LastWriteTime | Format-Table -AutoSize | Out-String -Width 260
$logs | Select-Object -First 4 | ForEach-Object { "--- $($_.FullName)"; Get-Content $_.FullName -Tail 50 }
""";

    /// <summary>Starts one collection in the background (a second request while one runs is ignored).</summary>
    public static void Start(string commandId, string serverUrl, string token, IHttpClientFactory httpFactory, ILogger log)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var report = await RunAsync(log);
                var client = httpFactory.CreateClient("dlp");
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl.TrimEnd('/')}/api/v1/machines/self/diagnostics")
                {
                    Content = JsonContent.Create(new { commandId, report }),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", token);
                using var resp = await client.SendAsync(req);
                log.LogInformation("Diagnostics uploaded ({Len} chars): {Code}", report.Length, (int)resp.StatusCode);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Diagnostics: collection / upload failed");
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    }

    private static async Task<string> RunAsync(ILogger log)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Script));
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* gone */ }
            log.LogWarning("Diagnostics: script took over 3 minutes, stopped");
        }
        var text = (await outTask) + (string.IsNullOrWhiteSpace(await errTask) ? "" : "\n===== script errors =====\n" + await errTask);
        return text.Length > 1_900_000 ? text[..1_900_000] + "\n…(truncated)" : text;
    }
}
