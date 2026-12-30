using System.Diagnostics;
using client.Configuration;
using client.Core;
using client.Core.Models;
using client.Services;
using Microsoft.Data.Sqlite;

namespace client.Services.FaceVerify;

/// <summary>
/// Soft-gate spawn of <c>--face-verify</c> on every Windows session start
/// (process boot restore, GUI restore, login, unlock). Never skipped because of a prior
/// successful local verify — only skipped if a verify window is already open.
/// Tracking never awaits this process.
/// </summary>
public static class FaceVerifyLauncher
{
    private static FaceVerifySupervisor? _supervisor;

    /// <summary>Alias for <see cref="TryLaunchOnSessionStart"/> (login / restore call sites).</summary>
    public static void TryLaunchAfterLogin(AppConfig config, EmployeeInfo info) =>
        TryLaunchOnSessionStart(config, info, trigger: "login");

    private static FaceVerifySupervisor GetSupervisor(AppConfig config) =>
        _supervisor ??= new FaceVerifySupervisor(config);

    /// <summary>
    /// Early launch before Host.Build on --background: read employee from tracker SQLite
    /// with no DI host.
    /// </summary>
    public static void TryLaunchEarly(AppConfig config, string trigger = "boot")
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!RuntimeFeatureFlags.FaceVerify(config)) return;
        // Face Gate PCs also lock at sign-in: the desktop stays covered until the employee's
        // camera is running and their face is verified again (the camera is handed over from
        // the gate session, so there is a moment without a picture — never an open desktop).
        if (FaceVerifySession.IsVerifyProcessRunning()) return;

        if (!TryReadEmployeeLight(config, out var info) || info == null)
            return;

        TryLaunchOnSessionStart(config, info, trigger);
    }

    public static void TryLaunchOnSessionStart(AppConfig config, EmployeeInfo info, string trigger = "boot")
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!RuntimeFeatureFlags.FaceVerify(config)) return;
        // Face Gate PCs: lock at sign-in ("login" / "boot") until the camera runs and the face is
        // verified, plus unlock / away / update / camera_off. Other triggers (GUI restore, …)
        // would only be a second lock on top of an already verified session.
        if (RuntimeFeatureFlags.FaceGateOn
            && trigger is not ("login" or "boot" or "unlock" or "away" or "update" or "camera_off" or "stranger" or "multiple_persons")) return;
        // Soft-lock uses local biometric.db only; token/server optional (warmup still needs them).
        if (FaceVerifySession.IsVerifyProcessRunning()) return;
        if (string.IsNullOrWhiteSpace(info.EmployeeId)) return;

        // Vision host PCs: the gate just recognised this employee by face and the same camera kept
        // running (phone / person detection already live) → no second face check, desktop at once.
        if (RuntimeFeatureFlags.FaceGateOn && trigger is ("login" or "boot")
            && GateHandoff.TryConsume(info.EmployeeId, Environment.UserName,
                client.Core.WebcamSharedMemoryReader.IsVisionHostActive(), DateTime.UtcNow))
        {
            FaceVerifySuccessGate.MarkSuccess(info.EmployeeId);
            Console.Error.WriteLine($"[face] Sign-in by the Face Gate ({info.EmployeeId}) with the vision host live — no second face check");
            return;
        }

        // Supervisor owns spawn + crash relaunch (fail-closed).
        GetSupervisor(config).RequestLaunch(info, trigger);
    }

    internal static void SpawnProcess(AppConfig config, EmployeeInfo info, string trigger)
    {
        if (FaceVerifySession.IsVerifyProcessRunning()) return;

        // Locker is zero-network: do not hand a device token to the soft-lock process.
        FaceVerifySession.Write(new FaceVerifySession
        {
            EmployeeId = info.EmployeeId,
            EmployeeName = info.Name,
            DeviceToken = "",
            ApiBase = "",
            MachineId = config.ClientId,
            MatchThreshold = config.FaceMatchThreshold,
            Trigger = string.IsNullOrWhiteSpace(trigger) ? "boot" : trigger,
            RecModelUrl = null,
        });

        try
        {
            FaceVerifyYield.Set("soft_lock");
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--face-verify",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            // Keep Normal priority — High stole cores from the rest of the desktop on weak PCs.
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[client] Failed to launch --face-verify: {ex.Message}");
        }
    }

    private static bool TryReadEmployeeLight(AppConfig config, out EmployeeInfo? info)
    {
        info = null;
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var paths = TrackerDeviceTokenReader.CandidatePaths(local, profile, config.DbPath);
            if (!TrackerDeviceTokenReader.TryPickNewest(paths, out var token, out var employeeId, out var sourcePath, out _))
                return false;
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sourcePath))
                return false;

            using var conn = new SqliteConnection($"Data Source={sourcePath};Mode=ReadOnly");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT employee_id, name, COALESCE(device_token, token) FROM employee_info " +
                "WHERE length(COALESCE(device_token, token, '')) > 0 LIMIT 1";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return false;
            var empId = r.IsDBNull(0) ? employeeId ?? "" : r.GetString(0);
            var name = r.IsDBNull(1) ? "" : r.GetString(1);
            var tok = r.IsDBNull(2) ? token : r.GetString(2);
            if (string.IsNullOrWhiteSpace(empId) || string.IsNullOrWhiteSpace(tok)) return false;
            info = new EmployeeInfo
            {
                EmployeeId = empId,
                Name = name,
                DeviceToken = tok,
                Token = tok,
            };
            return true;
        }
        catch
        {
            return false;
        }
    }
}
