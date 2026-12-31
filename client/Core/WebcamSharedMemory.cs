using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace client.Core;

/// <summary>
/// Shared-memory webcam frames on Windows: ONE process owns the camera
/// (<c>WebcamCaptureService</c> in the tracker) and other processes on the same sign-in
/// (<c>client.exe --face-verify</c>) read its frames without opening the camera again.
///
/// Layout: a small header + two frame slots. Each slot carries its own size/format and a
/// sequence number that is ODD while the producer is writing it (a "seqlock"). A reader copies
/// the newest slot and keeps the copy only when the sequence was even and unchanged before and
/// after — so it never returns a half-written (torn) image, even if the producer laps it.
/// </summary>
public static class WebcamSharedMemory
{
    // v2: per-slot metadata + seqlock (v1 shared one size field for both slots).
    public const string MapName = "Local\\AlphaAI_Webcam_Frame_v2";
    /// <summary>
    /// Machine-wide channel of the vision host (<c>client.exe --vision-host</c>, LocalSystem, Session 0):
    /// it owns the camera from boot and every session (Face Gate, the employee's tracker, the face
    /// lock) reads this picture. Readers prefer it over the per-session <see cref="MapName"/>.
    /// Only SYSTEM / Administrators can write it; signed-in users can only read.
    /// </summary>
    public const string GlobalMapName = "Global\\AlphaAI_Webcam_Frame_v2";
    /// <summary>
    /// Machine-wide channel with the vision host's newest ANALYSED frame, detection drawn on it (boxes,
    /// skeleton, alert banner). The tracker shows it as the live "ScreenGuard Detection" source when
    /// ScreenGuard runs in the vision host. Same ACL as <see cref="GlobalMapName"/>.
    /// </summary>
    public const string GuardMapName = "Global\\AlphaAI_Guard_Frame_v1";
    internal const string GlobalSddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;AU)";
    public const int Magic = 0x4D414357; // "WCAM"
    public const int Version = 2;
    public const int MaxSlotBytes = 1920 * 1080 * 4; // ~8.3 MB per slot
    public const int HeaderSize = 256;
    public const long TotalMappedSize = HeaderSize + (2L * MaxSlotBytes);

    public const int FormatBgr24 = 0;
    public const int FormatBgra32 = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct SlotInfo
    {
        public long Seq;          // odd = being written
        public int Width;
        public int Height;
        public int Stride;
        public int Format;        // FormatBgr24 / FormatBgra32
        public int DataLength;
        public int Reserved;
        public long FrameNumber;
        public long TimestampUnixMs;
    }

    [StructLayout(LayoutKind.Explicit, Size = HeaderSize)]
    public struct SharedHeader
    {
        [FieldOffset(0)] public int Magic;
        [FieldOffset(4)] public int Version;
        [FieldOffset(8)] public int ActiveSlot;          // newest complete slot (0/1)
        [FieldOffset(12)] public int ProducerPid;
        [FieldOffset(16)] public long HeartbeatUnixMs;   // last frame written
        [FieldOffset(64)] public SlotInfo Slot0;
        [FieldOffset(128)] public SlotInfo Slot1;
    }

    internal static unsafe SlotInfo* Slot(SharedHeader* h, int index) =>
        index == 0 ? &h->Slot0 : &h->Slot1;

    internal static long SlotOffset(int index) => HeaderSize + (long)index * MaxSlotBytes;
}

/// <summary>Producer: writes raw camera frames into the double buffer.</summary>
public unsafe sealed class WebcamSharedMemoryWriter : IDisposable
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private byte* _ptr;
    private long _frameNumber;
    private bool _disposed;

    private IntPtr _globalSection; // native section handle that carries the Global\ ACL

    public WebcamSharedMemoryWriter() : this(global: false) { }

    /// <param name="global">true = the machine-wide vision-host channel (needs LocalSystem /
    /// SeCreateGlobalPrivilege); false = this sign-in only (the tracker).</param>
    public WebcamSharedMemoryWriter(bool global) : this(global, WebcamSharedMemory.GlobalMapName) { }

    /// <param name="globalName">Machine-wide channel name (used when <paramref name="global"/>).</param>
    public WebcamSharedMemoryWriter(bool global, string globalName)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (global)
            {
                _globalSection = GlobalSection.Create(globalName,
                    WebcamSharedMemory.TotalMappedSize, WebcamSharedMemory.GlobalSddl);
                _mmf = MemoryMappedFile.OpenExisting(globalName, MemoryMappedFileRights.ReadWrite);
            }
            else
            _mmf = MemoryMappedFile.CreateOrOpen(
                WebcamSharedMemory.MapName,
                WebcamSharedMemory.TotalMappedSize,
                MemoryMappedFileAccess.ReadWrite);
            _accessor = _mmf.CreateViewAccessor(0, WebcamSharedMemory.TotalMappedSize, MemoryMappedFileAccess.ReadWrite);
            byte* ptr = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            _ptr = ptr;

            var header = (WebcamSharedMemory.SharedHeader*)_ptr;
            header->Version = WebcamSharedMemory.Version;
            header->ProducerPid = Environment.ProcessId;
            Volatile.Write(ref header->Magic, WebcamSharedMemory.Magic);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WebcamSharedMemoryWriter] Init failed: {ex.Message}");
            Dispose();
        }
    }

    public bool IsReady => !_disposed && _ptr != null;

    public bool WriteFrame(int width, int height, IntPtr data, int stride, bool isBgra = false)
    {
        if (_disposed || _ptr == null || width <= 0 || height <= 0 || data == IntPtr.Zero || stride <= 0)
            return false;

        var dataLength = (long)height * stride;
        if (dataLength > WebcamSharedMemory.MaxSlotBytes)
            return false;

        try
        {
            var header = (WebcamSharedMemory.SharedHeader*)_ptr;
            var writeIndex = Volatile.Read(ref header->ActiveSlot) == 0 ? 1 : 0;
            var slot = WebcamSharedMemory.Slot(header, writeIndex);

            // Seqlock: odd while writing.
            var seq = Volatile.Read(ref slot->Seq);
            Volatile.Write(ref slot->Seq, seq | 1);
            Interlocked.MemoryBarrier();

            Buffer.MemoryCopy((void*)data, _ptr + WebcamSharedMemory.SlotOffset(writeIndex),
                WebcamSharedMemory.MaxSlotBytes, dataLength);

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            slot->Width = width;
            slot->Height = height;
            slot->Stride = stride;
            slot->Format = isBgra ? WebcamSharedMemory.FormatBgra32 : WebcamSharedMemory.FormatBgr24;
            slot->DataLength = (int)dataLength;
            slot->FrameNumber = ++_frameNumber;
            slot->TimestampUnixMs = nowMs;

            Interlocked.MemoryBarrier();
            Volatile.Write(ref slot->Seq, (seq | 1) + 1); // even = complete
            Volatile.Write(ref header->ActiveSlot, writeIndex);
            Volatile.Write(ref header->HeartbeatUnixMs, nowMs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ptr != null && _accessor != null)
        {
            try
            {
                var header = (WebcamSharedMemory.SharedHeader*)_ptr;
                Volatile.Write(ref header->HeartbeatUnixMs, 0);
                Volatile.Write(ref header->Magic, 0);
            }
            catch { /* best effort */ }
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _ptr = null;
        }
        _accessor?.Dispose();
        _mmf?.Dispose();
        _accessor = null;
        _mmf = null;
        if (_globalSection != IntPtr.Zero) { GlobalSection.Close(_globalSection); _globalSection = IntPtr.Zero; }
    }
}

/// <summary>Creates a named pagefile-backed section with an explicit security descriptor
/// (.NET's MemoryMappedFile has no ACL overload any more).</summary>
internal static class GlobalSection
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(IntPtr hFile, ref SECURITY_ATTRIBUTES sa, uint protect,
        uint maxHigh, uint maxLow, string name);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision,
        out IntPtr sd, IntPtr sdSize);

    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private const uint PAGE_READWRITE = 0x04;
    private static readonly IntPtr InvalidHandle = new(-1);

    public static IntPtr Create(string name, long size, string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var sd, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "security descriptor");
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
            var h = CreateFileMappingW(InvalidHandle, ref sa, PAGE_READWRITE, (uint)(size >> 32), (uint)(size & 0xFFFFFFFF), name);
            if (h == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateFileMapping " + name);
            return h;
        }
        finally { LocalFree(sd); }
    }

    public static void Close(IntPtr h) { try { CloseHandle(h); } catch { /* ignore */ } }
}

/// <summary>Reads the vision host's analysed frame with the ScreenGuard detection drawn on it.</summary>
public sealed class GuardFrameReader : IDisposable
{
    private readonly WebcamSharedMemoryReader.MapView _view = new(WebcamSharedMemory.GuardMapName);

    /// <summary>True when the vision host published a detection frame within <paramref name="maxAgeMs"/>.</summary>
    public static bool IsActive(int maxAgeMs = 3000) =>
        OperatingSystem.IsWindows() && WebcamSharedMemoryReader.MapView.IsFresh(WebcamSharedMemory.GuardMapName, maxAgeMs);

    /// <summary>Newest detection frame as BGR (caller disposes); false when none is fresh.</summary>
    public bool TryRead(out OpenCvSharp.Mat? frameBgr, int maxAgeMs = 3000)
    {
        frameBgr = null;
        if (!OperatingSystem.IsWindows()) return false;
        return _view.TryRead(out frameBgr, out _, maxAgeMs);
    }

    public void Dispose() => _view.Dispose();
}

/// <summary>Consumer: copies the newest complete frame into an OpenCV BGR <c>Mat</c>.
/// Reads the vision host's machine-wide picture when it is live, else this sign-in's tracker.</summary>
public unsafe sealed class WebcamSharedMemoryReader : IDisposable
{
    private readonly MapView _global = new(WebcamSharedMemory.GlobalMapName);
    private readonly MapView _local = new(WebcamSharedMemory.MapName);
    private bool _disposed;

    /// <summary>Frame number of the last frame returned (to tell new frames from repeats).</summary>
    public long LastFrameNumber { get; private set; } = -1;

    /// <summary>True when the last frame came from the vision host (machine-wide channel).</summary>
    public bool LastFromVisionHost { get; private set; }

    public WebcamSharedMemoryReader() { }

    /// <summary>True when a producer (vision host or this sign-in's tracker) wrote a frame within
    /// <paramref name="maxAgeMs"/>.</summary>
    public static bool IsProducerActive(int maxAgeMs = 2000) =>
        MapView.IsFresh(WebcamSharedMemory.GlobalMapName, maxAgeMs) || MapView.IsFresh(WebcamSharedMemory.MapName, maxAgeMs);

    /// <summary>True when the vision host (LocalSystem, owns the camera from boot) is publishing.</summary>
    public static bool IsVisionHostActive(int maxAgeMs = 2000) =>
        MapView.IsFresh(WebcamSharedMemory.GlobalMapName, maxAgeMs);

    /// <summary>Wait up to <paramref name="timeoutMs"/> for a producer (e.g. the tracker reopening the camera).</summary>
    public static bool WaitForProducer(int timeoutMs, int maxAgeMs = 2000)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            if (IsProducerActive(maxAgeMs)) return true;
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Copies the newest complete frame into a new BGR <c>Mat</c> (caller disposes). The vision
    /// host's picture wins when it is live. False when there is no fresh frame (retry later).
    /// </summary>
    public bool TryReadLatest(out OpenCvSharp.Mat? frameBgr, int maxAgeMs = 2000)
    {
        frameBgr = null;
        if (_disposed || !OperatingSystem.IsWindows()) return false;
        if (_global.TryRead(out frameBgr, out var no, maxAgeMs))
        {
            LastFrameNumber = no; LastFromVisionHost = true; return true;
        }
        if (_local.TryRead(out frameBgr, out no, maxAgeMs))
        {
            LastFrameNumber = no; LastFromVisionHost = false; return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _global.Dispose();
        _local.Dispose();
    }

    /// <summary>One named mapping, opened read-only on demand and re-opened after the producer restarts.</summary>
    internal sealed class MapView : IDisposable
    {
        private readonly string _name;
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private byte* _ptr;
        private long _nextOpenAt;

        private readonly bool _throttle;

        public MapView(string name)
        {
            _name = name;
            _throttle = name.StartsWith("Global\\", StringComparison.Ordinal);
        }

        private bool TryOpen()
        {
            if (_ptr != null) return true;
            if (!OperatingSystem.IsWindows()) return false;
            // The machine-wide channel is absent on most PCs: do not hammer OpenExisting on every
            // frame (2 tries/s at most). The per-session one is retried at once (face lock start-up).
            if (_throttle && Environment.TickCount64 < _nextOpenAt) return false;
            try
            {
                _mmf = MemoryMappedFile.OpenExisting(_name, MemoryMappedFileRights.Read);
                _accessor = _mmf.CreateViewAccessor(0, WebcamSharedMemory.TotalMappedSize, MemoryMappedFileAccess.Read);
                byte* ptr = null;
                _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                _ptr = ptr;
                return true;
            }
            catch
            {
                Close();
                _nextOpenAt = Environment.TickCount64 + 500;
                return false;
            }
        }

        private void Close()
        {
            if (_ptr != null && _accessor != null)
            {
                try { _accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { /* ignore */ }
            }
            _ptr = null;
            _accessor?.Dispose();
            _mmf?.Dispose();
            _accessor = null;
            _mmf = null;
        }

        public static bool IsFresh(string name, int maxAgeMs)
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
                using var acc = mmf.CreateViewAccessor(0, WebcamSharedMemory.HeaderSize, MemoryMappedFileAccess.Read);
                byte* ptr = null;
                acc.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                try { return HeaderFresh((WebcamSharedMemory.SharedHeader*)ptr, maxAgeMs); }
                finally { acc.SafeMemoryMappedViewHandle.ReleasePointer(); }
            }
            catch { return false; }
        }

        private static bool HeaderFresh(WebcamSharedMemory.SharedHeader* header, int maxAgeMs)
        {
            if (Volatile.Read(ref header->Magic) != WebcamSharedMemory.Magic) return false;
            if (header->Version != WebcamSharedMemory.Version) return false;
            var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref header->HeartbeatUnixMs);
            return age >= 0 && age <= maxAgeMs;
        }

        public bool TryRead(out OpenCvSharp.Mat? frameBgr, out long frameNumber, int maxAgeMs)
        {
            frameBgr = null;
            frameNumber = -1;
            if (_ptr == null && !TryOpen()) return false;
            var header = (WebcamSharedMemory.SharedHeader*)_ptr;
            try
            {
                if (!HeaderFresh(header, maxAgeMs))
                {
                    // Producer gone (restarted / camera closed): drop the mapping so the next
                    // call opens the new one a restarted producer creates.
                    if (Volatile.Read(ref header->Magic) != WebcamSharedMemory.Magic)
                        Close();
                    return false;
                }

                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var index = Volatile.Read(ref header->ActiveSlot) == 1 ? 1 : 0;
                    var slot = WebcamSharedMemory.Slot(header, index);

                    var seq1 = Volatile.Read(ref slot->Seq);
                    if ((seq1 & 1) != 0) continue; // being written — retry
                    Interlocked.MemoryBarrier();

                    var w = slot->Width;
                    var h = slot->Height;
                    var stride = slot->Stride;
                    var format = slot->Format;
                    var frameNo = slot->FrameNumber;
                    var bpp = format == WebcamSharedMemory.FormatBgra32 ? 4 : 3;
                    if (w <= 0 || h <= 0 || stride < w * bpp || (long)stride * h > WebcamSharedMemory.MaxSlotBytes)
                        return false;

                    var mat = new OpenCvSharp.Mat(h, w, bpp == 4 ? OpenCvSharp.MatType.CV_8UC4 : OpenCvSharp.MatType.CV_8UC3);
                    var src = _ptr + WebcamSharedMemory.SlotOffset(index);
                    var rowBytes = w * bpp;
                    var dstStride = (long)mat.Step();
                    var dst = (byte*)mat.Data;
                    for (var y = 0; y < h; y++)
                        Buffer.MemoryCopy(src + (long)y * stride, dst + y * dstStride, rowBytes, rowBytes);

                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref slot->Seq) != seq1)
                    {
                        mat.Dispose(); // lapped mid-copy: torn — retry
                        continue;
                    }

                    if (bpp == 4)
                    {
                        var bgr = new OpenCvSharp.Mat();
                        OpenCvSharp.Cv2.CvtColor(mat, bgr, OpenCvSharp.ColorConversionCodes.BGRA2BGR);
                        mat.Dispose();
                        mat = bgr;
                    }
                    frameBgr = mat;
                    frameNumber = frameNo;
                    return true;
                }
                return false;
            }
            catch
            {
                frameBgr?.Dispose();
                frameBgr = null;
                return false;
            }
        }

        public void Dispose() => Close();
    }
}

/// <summary>
/// Fallback hand-off: when the face check cannot get shared frames (tracker not running, camera
/// owner stopped), it asks the tracker to release the camera and opens it directly. Flag file:
/// LocalAppData …/face/camera_request (stale after 10 min so a crash never blocks the camera).
/// </summary>
public static class FaceCameraHandoff
{
    private static readonly object Gate = new();
    private static bool _cached;
    private static long _cachedAt;
    private static bool _hasCache;

    public static bool IsRequested
    {
        get
        {
            lock (Gate)
            {
                var now = Environment.TickCount64;
                if (_hasCache && now - _cachedAt < 500) return _cached;
                _cached = ReadActive();
                _cachedAt = now;
                _hasCache = true;
                return _cached;
            }
        }
    }

    public static void Request()
    {
        try
        {
            var path = FlagPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{DateTime.UtcNow:o}\n{Environment.ProcessId}\n");
        }
        catch { /* ignore */ }
        lock (Gate) _hasCache = false;
    }

    public static void Clear()
    {
        try
        {
            var path = FlagPath();
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* ignore */ }
        lock (Gate) _hasCache = false;
    }

    private static bool ReadActive()
    {
        try
        {
            var path = FlagPath();
            if (!File.Exists(path)) return false;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(10))
            {
                try { File.Delete(path); } catch { /* ignore */ }
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FlagPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AlphaAITracker", "face", "camera_request");
}
