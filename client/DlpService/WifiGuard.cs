using System.Diagnostics.Eventing.Reader;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Wi-Fi on the PC, both switches on the web under Runtime Policies:
/// <list type="bullet">
/// <item><c>wifiAlerts</c> (default ON) — one alert each time the PC connects to a Wi-Fi network
/// (<c>wifi_connected</c>) or tries to and fails (<c>wifi_connect_attempt</c>). Read from Windows'
/// own WLAN log (events 8001 / 8002), so the network name is the one Windows used.</item>
/// <item><c>wifiBlock</c> (default OFF) — every physical Wi-Fi adapter is switched off (the same
/// "Disable device" as Device Manager) and switched off again within seconds when someone turns it
/// back on (<c>wifi_blocked</c> alert). Only adapters this service switched off are switched on
/// again when the block ends (web switch off, administrator at the screen, restrictions removed,
/// uninstall).</item>
/// </list>
/// A Wi-Fi adapter is recognised from Windows' network-class data (interface type 71 = IEEE 802.11,
/// physical adapter flag) — no adapter or vendor names. A PC with no working wired network is NOT
/// switched off: it would lose the server and could never be given Wi-Fi back from the web.
/// </summary>
internal static class WifiGuard
{
    private const string NetClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const int IfTypeIeee80211 = 71;
    private const int NcfPhysical = 0x4;

    internal sealed record Adapter(string InstanceId, string Name);

    internal static string BlockedPath => Path.Combine(DlpDataPaths.DlpRoot, "wifi_blocked.json");

    /// <summary>Runtime Policies "Alert on Wi-Fi connection" (null = older server → on).</summary>
    internal static bool AlertsEnabled
    {
        get
        {
            var f = ClientFlagsStore.Current;
            if (f is { DlpEnabled: false }) return false;
            return f?.WifiAlerts ?? true;
        }
    }

    /// <summary>Runtime Policies "Block Wi-Fi" (null = older server → not blocked).</summary>
    internal static bool BlockWanted
    {
        get
        {
            var f = ClientFlagsStore.Current;
            if (f is { DlpEnabled: false }) return false;
            return f?.WifiBlock ?? false;
        }
    }

    /// <summary>Pure: is this network-class entry a physical Wi-Fi adapter?</summary>
    internal static bool IsWifiAdapter(int? ifType, int? characteristics, string? instanceId) =>
        ifType == IfTypeIeee80211
        && characteristics is { } c && (c & NcfPhysical) != 0
        && !string.IsNullOrWhiteSpace(instanceId);

    /// <summary>Every physical Wi-Fi adapter Windows knows, switched on or off.</summary>
    internal static List<Adapter> ListAdapters()
    {
        var list = new List<Adapter>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(NetClassKey);
            if (cls == null) return list;
            foreach (var sub in cls.GetSubKeyNames())
            {
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k == null) continue;
                    var id = k.GetValue("DeviceInstanceID") as string;
                    if (!IsWifiAdapter(ToInt(k.GetValue("*IfType")), ToInt(k.GetValue("Characteristics")), id)) continue;
                    list.Add(new Adapter(id!, k.GetValue("DriverDesc") as string ?? "Wi-Fi adapter"));
                }
                catch { /* "Properties" and other keys SYSTEM may not read */ }
            }
        }
        catch { /* registry not readable: nothing to do this pass */ }
        return list;
    }

    internal static int? ToInt(object? v) => v switch
    {
        int i => i,
        string s when int.TryParse(s, out var i) => i,
        _ => null,
    };

    /// <summary>A wired network that is up and has a gateway — the PC stays reachable without Wi-Fi.</summary>
    internal static bool HasWiredNetwork()
    {
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                if (n.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit))
                    continue;
                if (n.GetIPProperties().GatewayAddresses.Any(g => g.Address != null && !g.Address.Equals(System.Net.IPAddress.Any)
                        && !g.Address.Equals(System.Net.IPAddress.IPv6Any)))
                    return true;
            }
        }
        catch { /* treated as "no wired network": never cut a PC off on a guess */ }
        return false;
    }

    internal static HashSet<string> LoadBlocked(string path)
    {
        try
        {
            if (File.Exists(path))
                return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch { /* unreadable = nothing recorded */ }
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    internal static void SaveBlocked(string path, HashSet<string> ids)
    {
        try
        {
            if (ids.Count == 0) { if (File.Exists(path)) File.Delete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(ids.ToList()));
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* best effort; the next pass writes it again */ }
    }

    /// <summary>Switch back on every adapter this service switched off (block ended / uninstall).</summary>
    internal static string Clear()
    {
        if (!OperatingSystem.IsWindows()) return "n/a";
        var ids = LoadBlocked(BlockedPath);
        if (ids.Count == 0) return "nothing_blocked";
        var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var on = 0;
        foreach (var id in ids)
        {
            var st = CfgMgrDevices.Query(id).State;
            if (st == CfgMgrDevices.DevState.Disabled)
            {
                if (CfgMgrDevices.Enable(id) == CfgMgrDevices.ChangeResult.Ok) on++;
                else left.Add(id); // try again on the next pass
            }
            // Enabled / Missing / Problem: nothing of ours left on it.
        }
        SaveBlocked(BlockedPath, left);
        return left.Count == 0 ? $"enabled={on}" : $"enabled={on} failed={left.Count}";
    }

    // ---- connection alerts -------------------------------------------------------------------

    internal sealed record WlanEvent(int Id, string Ssid, string Profile, string Mode, string Adapter, string Reason);

    /// <summary>Pure: read one WLAN-AutoConfig event (XML) — 8001 connected, 8002 failed.</summary>
    internal static WlanEvent? ParseEvent(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            if (!int.TryParse(doc.Root?.Element(ns + "System")?.Element(ns + "EventID")?.Value, out var id)) return null;
            if (id is not (8001 or 8002)) return null;
            var data = doc.Root!.Element(ns + "EventData")?.Elements(ns + "Data")
                .Where(d => d.Attribute("Name") != null)
                .GroupBy(d => d.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Value.Trim(), StringComparer.OrdinalIgnoreCase) ?? [];
            string V(string k) => data.TryGetValue(k, out var v) ? v : "";
            return new WlanEvent(id, V("SSID"), V("ProfileName"), V("ConnectionMode"), V("InterfaceDescription"), V("FailureReason"));
        }
        catch { return null; }
    }

    /// <summary>Pure: alert type, level and text for one event.</summary>
    internal static (string Type, string Severity, string Detail) Describe(WlanEvent e)
    {
        var name = e.Ssid.Length > 0 ? e.Ssid : e.Profile.Length > 0 ? e.Profile : "(hidden network)";
        var tail = (e.Adapter.Length > 0 ? $" Adapter: {e.Adapter}." : "") + (e.Mode.Length > 0 ? $" How: {e.Mode}." : "");
        return e.Id == 8001
            ? ("wifi_connected", "medium", $"This PC connected to the Wi-Fi network \"{name}\".{tail}")
            : ("wifi_connect_attempt", "medium",
                $"Someone tried to connect this PC to the Wi-Fi network \"{name}\" — it did not connect"
                + (e.Reason.Length > 0 ? $" ({e.Reason.TrimEnd('.')})." : ".") + tail);
    }
}

/// <summary>Runs <see cref="WifiGuard"/>: Wi-Fi connection alerts and the Wi-Fi block.</summary>
public sealed class WifiGuardWorker : BackgroundService
{
    private const string WlanLog = "Microsoft-Windows-WLAN-AutoConfig/Operational";
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SameAlertGap = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReblockAlertGap = TimeSpan.FromMinutes(2);

    private readonly ILogger<WifiGuardWorker> _log;
    private readonly Dictionary<string, DateTime> _lastAlert = new(StringComparer.OrdinalIgnoreCase);
    private long _lastRecord = -1;
    private bool _logMissingSaid;
    private bool? _lastBlocking;
    private bool _noWiredSaid;

    public WifiGuardWorker(ILogger<WifiGuardWorker> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        _lastRecord = NewestRecord(); // only what happens from now on
        while (!ct.IsCancellationRequested)
        {
            try { BlockPass(); } catch (Exception ex) { _log.LogDebug(ex, "Wi-Fi block pass failed"); }
            try { AlertPass(); } catch (Exception ex) { _log.LogDebug(ex, "Wi-Fi alert pass failed"); }
            try { await Task.Delay(Tick, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private void BlockPass()
    {
        // Same rule as every other blocker: off for an administrator at the screen / removed
        // restrictions / while the tracker is being removed.
        var want = WifiGuard.BlockWanted && !ConsolePause.Active && !RemoteUninstall.Active;
        if (!want)
        {
            if (_lastBlocking != false)
            {
                var r = WifiGuard.Clear();
                if (_lastBlocking == true || r != "nothing_blocked") _log.LogWarning("Wi-Fi block OFF: {Result}", r);
                if (!r.Contains("failed")) _lastBlocking = false;
            }
            _noWiredSaid = false;
            return;
        }

        var adapters = WifiGuard.ListAdapters();
        var ours = WifiGuard.LoadBlocked(WifiGuard.BlockedPath);
        var changed = false;
        foreach (var a in adapters)
        {
            if (CfgMgrDevices.Query(a.InstanceId).State != CfgMgrDevices.DevState.Enabled) continue;
            var again = ours.Contains(a.InstanceId);
            // Never cut the PC off from the server: no wired network = leave Wi-Fi on and say so once.
            if (!again && !WifiGuard.HasWiredNetwork())
            {
                if (!_noWiredSaid)
                {
                    _noWiredSaid = true;
                    _log.LogWarning("Wi-Fi block skipped: no wired network on this PC ({Adapter})", a.Name);
                    MachineAccountWorker.RaiseSecurityAlert("wifi_block_skipped", "medium",
                        $"Wi-Fi is set to blocked, but this PC has no working network cable — \"{a.Name}\" was left on so the PC stays connected to the server. Connect a cable and Wi-Fi is switched off by itself.",
                        action: "alerted");
                }
                continue;
            }
            var res = CfgMgrDevices.Disable(a.InstanceId);
            if (res == CfgMgrDevices.ChangeResult.Ok)
            {
                changed |= ours.Add(a.InstanceId);
                _log.LogWarning("Wi-Fi adapter switched off: {Adapter} (again={Again})", a.Name, again);
                if (again && Due("reblock|" + a.InstanceId, ReblockAlertGap))
                    MachineAccountWorker.RaiseSecurityAlert("wifi_blocked", "high",
                        $"Someone switched the Wi-Fi adapter \"{a.Name}\" back on. Wi-Fi is blocked on this PC, so it was switched off again.",
                        action: "blocked");
                if (again) OfflineTamperGuard.OnUnusualActivity("Wi-Fi switched on while blocked");
            }
            else if (Due("fail|" + a.InstanceId, TimeSpan.FromMinutes(10)))
            {
                _log.LogWarning("Wi-Fi adapter could not be switched off: {Adapter} ({Result})", a.Name, res);
            }
        }
        if (changed) WifiGuard.SaveBlocked(WifiGuard.BlockedPath, ours);
        if (_lastBlocking != true)
        {
            _log.LogWarning("Wi-Fi block ON ({Count} Wi-Fi adapter(s) on this PC)", adapters.Count);
            _lastBlocking = true;
        }
    }

    private void AlertPass()
    {
        var events = ReadNew();
        if (events.Count == 0) return;
        if (!WifiGuard.AlertsEnabled || TrackingStop.Active) return; // read and dropped: no flood later
        foreach (var e in events)
        {
            var (type, severity, detail) = WifiGuard.Describe(e);
            // Windows retries a failing network many times a minute: one alert per network a minute.
            if (!Due(type + "|" + e.Ssid + "|" + e.Profile, SameAlertGap)) continue;
            _log.LogWarning("Wi-Fi: {Type} {Ssid}", type, e.Ssid);
            MachineAccountWorker.RaiseSecurityAlert(type, severity, detail, action: "alerted");
            OfflineTamperGuard.OnUnusualActivity(e.Id == 8001 ? "Wi-Fi connected" : "Wi-Fi connection attempt");
        }
    }

    private bool Due(string key, TimeSpan gap)
    {
        var now = DateTime.UtcNow;
        if (_lastAlert.TryGetValue(key, out var t) && now - t < gap) return false;
        _lastAlert[key] = now;
        if (_lastAlert.Count > 500) _lastAlert.Clear();
        return true;
    }

    private long NewestRecord()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(WlanLog, PathType.LogName) { ReverseDirection = true });
            using var ev = reader.ReadEvent();
            return ev?.RecordId ?? 0;
        }
        catch { return 0; } // no Wi-Fi service on this PC (desktop without Wi-Fi): nothing to read
    }

    private List<WifiGuard.WlanEvent> ReadNew()
    {
        var list = new List<WifiGuard.WlanEvent>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            var xpath = $"*[System[(EventID=8001 or EventID=8002) and EventRecordID>{_lastRecord}]]";
            using var reader = new EventLogReader(new EventLogQuery(WlanLog, PathType.LogName, xpath));
            for (var i = 0; i < 200; i++)
            {
                using var ev = reader.ReadEvent();
                if (ev == null) break;
                if (ev.RecordId is { } rid && rid > _lastRecord) _lastRecord = rid;
                var parsed = WifiGuard.ParseEvent(ev.ToXml());
                if (parsed != null) list.Add(parsed);
            }
        }
        catch (Exception ex)
        {
            if (!_logMissingSaid)
            {
                _logMissingSaid = true;
                _log.LogInformation("Wi-Fi alerts: Windows WLAN log not readable ({Message}) — a PC without Wi-Fi has none", ex.Message);
            }
        }
        return list;
    }
}
