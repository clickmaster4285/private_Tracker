using System.Runtime.InteropServices;
using System.Text;

namespace AlphaAITracker.Service;

/// <summary>
/// Runtime USB storage switch for sticks that are ALREADY plugged in.
/// USBSTOR Start=4 (<see cref="UsbStorEnforcer"/>) only stops the next plug-in; a stick already in
/// kept working until it was pulled out, and after an unblock a stick inserted while blocked stayed
/// dead until it was re-plugged. This turns the connected USB mass-storage devices (USB devnodes
/// driven by USBSTOR / UASPStor) off at once on block, and back on at once on unblock.
/// Windows only, needs LocalSystem / Administrator (the DLP service).
/// </summary>
internal static class UsbLiveDevices
{
    public sealed record Result(int Found, int Changed, int Failed, string Detail);

    private static readonly string[] StorageServices = ["USBSTOR", "UASPStor"];

    /// <summary>Block: disable every connected USB storage device (open files are forced closed).</summary>
    public static Result DisableConnected() => Run(block: true);

    /// <summary>Unblock: enable / restart every connected USB storage device — no re-plug needed.</summary>
    public static Result EnableConnected() => Run(block: false);

    private static Result Run(bool block)
    {
        if (!OperatingSystem.IsWindows()) return new Result(0, 0, 0, "unsupported_os");
        int found = 0, changed = 0, failed = 0;
        var notes = new List<string>();
        foreach (var id in ListPresent("USB"))
        {
            if (CM_Locate_DevNodeW(out var dev, id, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS) continue;
            var service = GetService(dev);
            if (service is null || !StorageServices.Contains(service, StringComparer.OrdinalIgnoreCase)) continue;
            found++;

            CM_Get_DevNode_Status(out var status, out var problem, dev, 0);
            var disabled = problem == CM_PROB_DISABLED;
            int cr;
            if (block)
            {
                if (disabled) continue;
                // Polite first (lets Windows flush), then forced: a security block must not be vetoed
                // by a file left open on the stick.
                cr = CM_Disable_DevNode(dev, 0);
                if (cr != CR_SUCCESS) cr = CM_Disable_DevNode(dev, CM_DISABLE_ABSOLUTE);
            }
            else
            {
                cr = CR_SUCCESS;
                if (disabled) cr = CM_Enable_DevNode(dev, 0);
                // A stick inserted while USBSTOR was disabled has a "service disabled" problem:
                // re-run its driver setup now that the service is allowed again.
                if (cr == CR_SUCCESS && problem != 0)
                    cr = CM_Reenumerate_DevNode(dev, CM_REENUMERATE_RETRY_INSTALLATION);
                if (!disabled && problem == 0) continue; // already working
            }
            if (cr == CR_SUCCESS) changed++;
            else
            {
                failed++;
                if (notes.Count < 3) notes.Add($"{id}:cr={cr}");
            }
        }
        var detail = $"{(block ? "disable" : "enable")} found={found} changed={changed} failed={failed}"
                     + (notes.Count > 0 ? " " + string.Join(",", notes) : "");
        return new Result(found, changed, failed, detail);
    }

    public sealed record StorageDevice(string Id, string Name, bool Working);

    /// <summary>
    /// Every USB storage device plugged in right now (USB devnodes driven by USBSTOR / UASPStor) —
    /// also the ones Windows refuses while USB storage is blocked (they still appear, with a
    /// "service disabled" problem). Working = no problem code (the stick opens).
    /// </summary>
    public static List<StorageDevice> ListStorage()
    {
        var list = new List<StorageDevice>();
        if (!OperatingSystem.IsWindows()) return list;
        foreach (var id in ListPresent("USB"))
        {
            if (CM_Locate_DevNodeW(out var dev, id, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS) continue;
            var service = GetService(dev);
            if (service is null || !StorageServices.Contains(service, StringComparer.OrdinalIgnoreCase)) continue;
            CM_Get_DevNode_Status(out _, out var problem, dev, 0);
            var name = GetString(dev, CM_DRP_FRIENDLYNAME) ?? GetString(dev, CM_DRP_DEVICEDESC) ?? "USB storage device";
            list.Add(new StorageDevice(id, name, problem == 0));
        }
        return list;
    }

    private static string? GetString(uint dev, uint prop)
    {
        var buf = new byte[1024];
        var len = (uint)buf.Length;
        if (CM_Get_DevNode_Registry_PropertyW(dev, prop, out _, buf, ref len, 0) != CR_SUCCESS) return null;
        var s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(len, (uint)buf.Length)).TrimEnd('\0').Trim();
        return s.Length == 0 ? null : s;
    }

    private static List<string> ListPresent(string enumerator)
    {
        var flags = CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT;
        if (CM_Get_Device_ID_List_SizeW(out var len, enumerator, flags) != CR_SUCCESS || len == 0) return [];
        var buf = new char[len];
        if (CM_Get_Device_ID_ListW(enumerator, buf, len, flags) != CR_SUCCESS) return [];
        return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string? GetService(uint dev)
    {
        var buf = new byte[512];
        var len = (uint)buf.Length;
        if (CM_Get_DevNode_Registry_PropertyW(dev, CM_DRP_SERVICE, out _, buf, ref len, 0) != CR_SUCCESS) return null;
        return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(len, (uint)buf.Length)).TrimEnd('\0');
    }

    private const int CR_SUCCESS = 0;
    private const uint CM_LOCATE_DEVNODE_NORMAL = 0;
    private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x1;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x100;
    private const uint CM_DRP_SERVICE = 0x5;
    private const uint CM_DRP_DEVICEDESC = 0x1;
    private const uint CM_DRP_FRIENDLYNAME = 0xD;
    private const uint CM_DISABLE_ABSOLUTE = 0x1;
    private const uint CM_REENUMERATE_RETRY_INSTALLATION = 0x2;
    private const uint CM_PROB_DISABLED = 22;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint len, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint regType,
        [Out] byte[] buffer, ref uint length, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Disable_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Enable_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Reenumerate_DevNode(uint devInst, uint flags);
}
