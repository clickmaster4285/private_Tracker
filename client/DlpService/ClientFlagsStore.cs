using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// Persists the last published <see cref="ClientFlags"/> under ProgramData so the
/// user-session tracker can honour face/ScreenGuard/webcam/screenshot/stream toggles.
/// </summary>
internal static class ClientFlagsStore
{
    private static readonly object Gate = new();
    private static ClientFlags? _current;

    public static ClientFlags? Current
    {
        get { lock (Gate) return _current; }
    }

    public static string FilePath =>
        Path.Combine(DlpDataPaths.DlpRoot, "client_flags.json");

    public static void LoadFromDisk()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var flags = JsonSerializer.Deserialize<ClientFlagsDto>(json);
            if (flags is null) return;
            lock (Gate) _current = flags.ToFlags();
        }
        catch
        {
            // Best-effort; env defaults remain.
        }
    }

    /// <summary>
    /// Re-reads clientFlags from the last applied policy (<c>policy\policy.lkg.json</c>) with THIS build's
    /// parser. Needed after an update: an older build saved client_flags.json without the switches it
    /// did not know, and the same policy version is never downloaded again. No stored policy → no change.
    /// </summary>
    public static void RebuildFromStoredPolicy(string policyDir)
    {
        try
        {
            var lkg = Path.Combine(policyDir, "policy.lkg.json");
            if (!File.Exists(lkg)) return;
            var flags = PolicyBundleParser.Parse(File.ReadAllText(lkg)).ClientFlags;
            if (flags is not null) Save(flags);
        }
        catch
        {
            // Keep what LoadFromDisk read.
        }
    }

    public static void Save(ClientFlags? flags)
    {
        lock (Gate) _current = flags;
        if (flags is null) return;
        try
        {
            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            var dto = ClientFlagsDto.From(flags);
            var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            var path = FilePath;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
        }
        catch
        {
            // Tracker will keep last good file / env defaults.
        }
    }

    private sealed class ClientFlagsDto
    {
        public bool UsbBlock { get; set; } = true;
        public bool FileTransferBlock { get; set; } = true;
        public bool NetworkLockdown { get; set; } = true;
        public bool AppBlock { get; set; } = true;
        public bool FaceVerify { get; set; } = true;
        public bool ScreenGuard { get; set; } = true;
        public bool Webcam { get; set; } = true;
        public bool Screenshots { get; set; } = true;
        public bool LiveStream { get; set; } = true;
        public bool Antivirus { get; set; } = true;
        public bool CameraGate { get; set; } = true;
        public bool LoginReboot { get; set; } = true;
        public bool LogonHours { get; set; } = true;
        public bool PolicyGate { get; set; } = true;
        public bool DlpEnabled { get; set; } = true;
        public bool? DownloadBlock { get; set; }
        public bool? UploadBlock { get; set; }
        // Read by the tracker (RuntimeFeatureFlags): null = not published yet → detection on.
        public bool? ScreenGuardWatch { get; set; }
        public bool? ScreenGuardEarbuds { get; set; }
        public bool? ClockSync { get; set; }
        // Read by the tracker (ScreenCaptureKeyBlocker): null = not published → keys left alone.
        public bool? ScreenCaptureBlock { get; set; }
        public bool? DiskChangeAlerts { get; set; }
        public bool? OfflineTamperSiren { get; set; }
        public bool? WifiAlerts { get; set; }
        public bool? WifiBlock { get; set; }
        // Read by the tracker (RuntimeFeatureFlags/WatermarkService): null = not published → watermark on.
        public bool? Watermark { get; set; }

        public static ClientFlagsDto From(ClientFlags f) => new()
        {
            UsbBlock = f.UsbBlock,
            FileTransferBlock = f.FileTransferBlock,
            NetworkLockdown = f.NetworkLockdown,
            AppBlock = f.AppBlock,
            FaceVerify = f.FaceVerify,
            ScreenGuard = f.ScreenGuard,
            Webcam = f.Webcam,
            Screenshots = f.Screenshots,
            LiveStream = f.LiveStream,
            Antivirus = f.Antivirus,
            CameraGate = f.CameraGate,
            LoginReboot = f.LoginReboot,
            LogonHours = f.LogonHours,
            PolicyGate = f.PolicyGate,
            DlpEnabled = f.DlpEnabled,
            DownloadBlock = f.DownloadBlock,
            UploadBlock = f.UploadBlock,
            ScreenGuardWatch = f.ScreenGuardWatch,
            ScreenGuardEarbuds = f.ScreenGuardEarbuds,
            ClockSync = f.ClockSync,
            ScreenCaptureBlock = f.ScreenCaptureBlock,
            DiskChangeAlerts = f.DiskChangeAlerts,
            OfflineTamperSiren = f.OfflineTamperSiren,
            WifiAlerts = f.WifiAlerts,
            WifiBlock = f.WifiBlock,
            Watermark = f.Watermark,
        };

        public ClientFlags ToFlags() => new()
        {
            UsbBlock = UsbBlock,
            FileTransferBlock = FileTransferBlock,
            NetworkLockdown = NetworkLockdown,
            AppBlock = AppBlock,
            FaceVerify = FaceVerify,
            ScreenGuard = ScreenGuard,
            Webcam = Webcam,
            Screenshots = Screenshots,
            LiveStream = LiveStream,
            Antivirus = Antivirus,
            CameraGate = CameraGate,
            LoginReboot = LoginReboot,
            LogonHours = LogonHours,
            PolicyGate = PolicyGate,
            DlpEnabled = DlpEnabled,
            DownloadBlock = DownloadBlock,
            UploadBlock = UploadBlock,
            ScreenGuardWatch = ScreenGuardWatch,
            ScreenGuardEarbuds = ScreenGuardEarbuds,
            ClockSync = ClockSync,
            ScreenCaptureBlock = ScreenCaptureBlock,
            DiskChangeAlerts = DiskChangeAlerts,
            OfflineTamperSiren = OfflineTamperSiren,
            WifiAlerts = WifiAlerts,
            WifiBlock = WifiBlock,
            Watermark = Watermark,
        };
    }
}
