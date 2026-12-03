using System.Runtime.InteropServices;

namespace client.Services.ScreenGuard;

/// <summary>
/// Finds graphics cards for the phone worker (DirectML device index = DXGI adapter index).
/// NVIDIA, AMD and Intel (incl. Arc / Core Ultra built-in graphics) are all candidates; the engine
/// times a test check on each and only keeps a card that is really fast.
/// Uses DXGI directly (no WMI): the same adapter order DirectML uses.
/// </summary>
public static class SgGpu
{
    public sealed record Adapter(int Index, string Name, uint VendorId, long VideoMemoryMb);

    private const uint VendorNvidia = 0x10DE;
    private const uint VendorAmd = 0x1002;
    private const uint VendorIntel = 0x8086;
    private const uint DxgiAdapterFlagSoftware = 2;

    private static Adapter? _cached;
    private static bool _probed;
    private static readonly object Gate = new();

    /// <summary>The first NVIDIA adapter, or null when the PC has none (cached after the first call).</summary>
    public static Adapter? FindNvidia()
    {
        lock (Gate)
        {
            if (_probed) return _cached;
            _probed = true;
            try
            {
                _cached = Enumerate().FirstOrDefault(a => a.VendorId == VendorNvidia);
            }
            catch
            {
                _cached = null;
            }
            return _cached;
        }
    }

    /// <summary>
    /// Hardware graphics adapters DirectML can use, best first: NVIDIA, then AMD, then Intel
    /// (within a vendor: more dedicated memory first). Software adapters are never listed.
    /// </summary>
    public static List<Adapter> Candidates()
    {
        try
        {
            static int Rank(uint v) => v switch { VendorNvidia => 0, VendorAmd => 1, VendorIntel => 2, _ => 3 };
            return Enumerate().Where(a => Rank(a.VendorId) < 3)
                .OrderBy(a => Rank(a.VendorId)).ThenByDescending(a => a.VideoMemoryMb).ToList();
        }
        catch
        {
            return [];
        }
    }

    public static List<Adapter> Enumerate()
    {
        var list = new List<Adapter>();
        if (!OperatingSystem.IsWindows()) return list;
        var iid = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(ref iid, out var factoryObj) != 0 || factoryObj is not IDXGIFactory1 factory) return list;
        try
        {
            for (uint i = 0; i < 16; i++)
            {
                if (factory.EnumAdapters1(i, out var adapter) != 0 || adapter is null) break; // DXGI_ERROR_NOT_FOUND
                try
                {
                    if (adapter.GetDesc1(out var d) == 0 && (d.Flags & DxgiAdapterFlagSoftware) == 0)
                        list.Add(new Adapter((int)i, d.Description.TrimEnd('\0'), d.VendorId, (long)(d.DedicatedVideoMemory / (1024 * 1024))));
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
        return list;
    }

    // ── DXGI interop (vtable order matters) ──

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        // IDXGIFactory
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        // IDXGIFactory1
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1? adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        // IDXGIAdapter
        void EnumOutputs();
        void GetDesc();
        void CheckInterfaceSupport();
        // IDXGIAdapter1
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    }
}
