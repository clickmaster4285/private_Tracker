using System.Runtime.InteropServices;
using System.Text;

namespace client.Core;

/// <summary>
/// Present Plug and Play devices read in-process through SetupAPI / cfgmgr32 — the same
/// data <c>Get-PnpDevice -PresentOnly</c> shows (Class, FriendlyName, Manufacturer,
/// InstanceId, Status, ClassGuid), without starting PowerShell.
///
/// Why not PowerShell: under app lockdown AppLocker allows powershell.exe for SYSTEM only,
/// so the tracker (running as the employee) got "blocked by your organization" every
/// 30–60 s and the hardware / port pages stayed empty.
/// </summary>
internal static class WindowsPnpEnumerator
{
    internal sealed record PnpDevice(
        string Class,
        string FriendlyName,
        string Manufacturer,
        string InstanceId,
        string Status,
        string ClassGuid);

    public static IReadOnlyList<PnpDevice> EnumeratePresent()
    {
        var list = new List<PnpDevice>();
        if (!OperatingSystem.IsWindows())
            return list;

        var set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return list;
        try
        {
            var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
            {
                var id = InstanceId(set, ref info);
                if (string.IsNullOrEmpty(id))
                    continue;
                var cls = Property(set, ref info, SPDRP_CLASS);
                var friendly = Property(set, ref info, SPDRP_FRIENDLYNAME);
                if (string.IsNullOrEmpty(friendly))
                    friendly = Property(set, ref info, SPDRP_DEVICEDESC);
                list.Add(new PnpDevice(
                    cls,
                    friendly,
                    Property(set, ref info, SPDRP_MFG),
                    id,
                    Status(info.DevInst),
                    info.ClassGuid == Guid.Empty ? "" : info.ClassGuid.ToString("B")));
            }
        }
        catch
        {
            // Best-effort: callers treat an empty list as "probe failed" and keep their rows.
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return list;
    }

    private static string InstanceId(IntPtr set, ref SP_DEVINFO_DATA info)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceIdW(set, ref info, sb, sb.Capacity, out _) ? sb.ToString() : "";
    }

    private static string Property(IntPtr set, ref SP_DEVINFO_DATA info, uint prop)
    {
        var buf = new byte[1024];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref info, prop, out _, buf, (uint)buf.Length, out var need))
        {
            if (need <= buf.Length || need > 65536)
                return "";
            buf = new byte[need];
            if (!SetupDiGetDeviceRegistryPropertyW(set, ref info, prop, out _, buf, (uint)buf.Length, out need))
                return "";
        }
        var len = (int)Math.Min(need, (uint)buf.Length);
        return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0').Split('\0')[0];
    }

    /// <summary>Same words Get-PnpDevice uses: OK, Error (problem code set), Unknown.</summary>
    private static string Status(uint devInst)
    {
        try
        {
            return CM_Get_DevNode_Status(out var status, out var problem, devInst, 0) != 0
                ? "Unknown"
                : problem != 0 || (status & DN_HAS_PROBLEM) != 0 ? "Error" : "OK";
        }
        catch
        {
            return "Unknown";
        }
    }

    private const uint DIGCF_PRESENT = 0x2;
    private const uint DIGCF_ALLCLASSES = 0x4;
    private const uint SPDRP_DEVICEDESC = 0x0;
    private const uint SPDRP_CLASS = 0x7;
    private const uint SPDRP_MFG = 0xB;
    private const uint SPDRP_FRIENDLYNAME = 0xC;
    private const uint DN_HAS_PROBLEM = 0x400;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA info);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA info, StringBuilder id, int size, out int required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr set, ref SP_DEVINFO_DATA info, uint property, out uint regType,
        byte[] buffer, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
}
