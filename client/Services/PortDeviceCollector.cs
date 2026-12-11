using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using client.Configuration;
using client.Core.Abstractions;
using client.Core.Models;

namespace client.Services;

/// <summary>
/// Hardware &amp; Port Control scanner. Enumerates every port / interface / device
/// on this machine (3 categories: external ports, internal interfaces, wireless/
/// virtual), writes the full inventory to SQLite (machine_ports), and lets
/// SyncService drain it to the server. The DlpService enforces block/allow.
///
/// Windows: Get-PnpDevice (the OS device tree). Other platforms: no-op for now.
/// </summary>
public class PortDeviceCollector : BackgroundService
{
    private readonly AppConfig _config;
    private readonly ILogStore _store;
    private readonly ILogger<PortDeviceCollector> _logger;

    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(60);

    public PortDeviceCollector(AppConfig config, ILogStore store, ILogger<PortDeviceCollector> logger)
    {
        _config = config;
        _store = store;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (client.Core.ClientProcessMode.ParkTrackingWork)
        {
            try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }
            return;
        }
        if (!_config.PortScanEnabled)
        {
            _logger.LogInformation("PortDeviceCollector disabled (ALPHA_PORT_SCAN_ENABLED=false)");
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogInformation("PortDeviceCollector: no scanner for this platform yet");
            return;
        }

        await _store.InitializeAsync(stoppingToken);
        _logger.LogInformation("PortDeviceCollector starting (Windows PnP port scan)");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (client.Core.UpdatePriority.ShouldYield || client.Core.FaceVerifyYield.ShouldYield
                    || client.Core.TrackingStop.Stopped) // restrictions removed on the web: nothing recorded
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                var ports = await ScanWindowsAsync(stoppingToken);
                if (ports.Count > 0)
                {
                    await _store.ReplaceMachinePortScanAsync(ports, stoppingToken);
                    _logger.LogDebug("Port scan stored {Count} device(s)", ports.Count);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Port scan failed");
            }

            try { await Task.Delay(ScanInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    // Classes we treat as real ports/interfaces. Everything else (System, Processor,
    // Volume, Software*, Firmware…) is OS noise and skipped.
    private static readonly Dictionary<string, int> ClassCategory = new(StringComparer.OrdinalIgnoreCase)
    {
        // 1 = external physical ports
        ["USB"] = 1, ["USBDevice"] = 1, ["Keyboard"] = 1, ["Mouse"] = 1, ["HIDClass"] = 1,
        ["Camera"] = 1, ["Image"] = 1, ["Media"] = 1, ["AudioEndpoint"] = 1,
        ["Monitor"] = 1, ["Printer"] = 1, ["WPD"] = 1, ["PortableDevice"] = 1,
        ["SmartCardReader"] = 1, ["Ports"] = 1, ["Biometric"] = 1, ["SCMDisk"] = 1,
        // 2 = internal interfaces
        ["DiskDrive"] = 2, ["SCSIAdapter"] = 2, ["HDC"] = 2, ["Display"] = 2, ["CDROM"] = 2,
        // 3 = wireless / virtual
        ["Net"] = 3, ["Bluetooth"] = 3, ["Modem"] = 3,
    };

    // Not individually blockable: video outputs, NICs (use Network Lockdown for
    // internet), + internal disks are alert-only.
    private static readonly HashSet<string> AlertOnlyClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Display", "Monitor",
        "Net", // never Disable-PnpDevice — kills path to the management server
    };

    private Task<IReadOnlyList<MachinePort>> ScanWindowsAsync(CancellationToken ct)
    {
        // In-process SetupAPI (same data as Get-PnpDevice) — PowerShell is SYSTEM-only
        // under app lockdown, so the old probe was refused for the employee.
        var devices = client.Core.WindowsPnpEnumerator.EnumeratePresent();
        var ports = new List<MachinePort>();
        foreach (var d in devices)
        {
            ct.ThrowIfCancellationRequested();
            var cls = d.Class;
            var instanceId = d.InstanceId;
            if (string.IsNullOrWhiteSpace(instanceId)) continue;
            if (!ClassCategory.TryGetValue(cls, out var category)) continue; // skip OS noise

            var name = d.FriendlyName;
            ports.Add(new MachinePort
            {
                InstanceId = instanceId,
                Category = category,
                PnpClass = cls,
                ClassGuid = d.ClassGuid,
                BusType = BusFromInstanceId(instanceId),
                FriendlyName = string.IsNullOrWhiteSpace(name) ? instanceId : name,
                Manufacturer = d.Manufacturer,
                Present = true,
                Status = d.Status,
                Blockable = ComputeBlockable(cls, instanceId),
            });
        }
        return Task.FromResult<IReadOnlyList<MachinePort>>(ports);
    }

    private static bool ComputeBlockable(string cls, string instanceId)
    {
        if (AlertOnlyClasses.Contains(cls)) return false; // video outputs
        // Internal (non-USB) disks are the system/data disks — never hard-block.
        if (cls.Equals("DiskDrive", StringComparison.OrdinalIgnoreCase)
            && !instanceId.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase)
            && !instanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static string BusFromInstanceId(string id)
    {
        if (id.StartsWith("NVME\\", StringComparison.OrdinalIgnoreCase)) return "NVMe";
        if (id.StartsWith("SCSI\\", StringComparison.OrdinalIgnoreCase)) return "SATA/SAS";
        if (id.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase)) return "USB";
        if (id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) return "USB";
        if (id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) return "PCIe";
        if (id.StartsWith("BTH\\", StringComparison.OrdinalIgnoreCase)) return "Bluetooth";
        if (id.StartsWith("ACPI\\", StringComparison.OrdinalIgnoreCase)) return "ACPI";
        if (id.StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase)) return "Software";
        return "";
    }
}
