using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Face Gate (server migration 094, switched on per PC from the web).
///
/// The PC never shows a choice of users. Windows signs automatically into a hidden, locked-down
/// account "AlphaGate" whose only program is the camera screen (client.exe --face-gate). The
/// face of an employee assigned to this PC opens THAT employee's Windows profile:
///
///   gate screen recognises saqib → pipe "GateMatched" → this class enables saqib's account,
///   points Windows auto-logon at saqib (no password), signs the gate out → Windows signs
///   saqib in → once saqib is in, auto-logon points back at the gate → when saqib signs out
///   (or is signed out) the gate comes back.
///
/// Employee accounts stay DISABLED unless that employee is signed in or was just recognised,
/// so nobody can bypass the camera by picking an account. Ctrl+Shift+F12 on the gate screen
/// ("GateAdmin") opens the normal Windows sign-in once, for the PC's admin (Team).
/// </summary>
internal static class FaceGate
{
    internal const string GateUser = "AlphaGate";
    internal const string GateMarker = "AlphaAI-gate";
    private const string WinlogonKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const string HiddenUsersKey = WinlogonKey + @"\SpecialAccounts\UserList";

    /// <summary>
    /// "Face Gate is on" marker (readable by the tracker too: it turns face lock on for the
    /// unlock screen). Kept on disk so the service knows the gate is on from the first second
    /// after a restart — before its first sync — and never switches Windows auto sign-in off.
    /// </summary>
    internal static string MarkerPath => Path.Combine(DlpDataPaths.DlpRoot, "face_gate.on");

    /// <summary>Face Gate switched on for this PC (from the last sync; survives restarts).</summary>
    internal static volatile bool Enabled = MarkerExists();

    private static bool MarkerExists()
    {
        try { return File.Exists(MarkerPath); }
        catch { return false; }
    }

    /// <summary>
    /// PC shutting down / restarting: whatever happened, the next Windows sign-in goes to the
    /// gate (never straight into the last employee).
    /// </summary>
    internal static void OnShutdown()
    {
        if (!Enabled || !OperatingSystem.IsWindows()) return;
        try
        {
            lock (Gate) _authorizedUser = null;
            SetAutoLogon(GateUser, ReadOrCreateSecret());
        }
        catch { /* best effort */ }
    }

    private static readonly object Gate = new();
    private static Dictionary<string, string> _employeeUsers = new(StringComparer.OrdinalIgnoreCase); // employeeId → windows user
    private static bool _usersFromServer;   // _employeeUsers came from a server answer in this run
    private static bool _savedUsersTried;   // the saved copy was read once (offline start)

    /// <summary>
    /// Last employee → Windows account list the server sent for this PC. Lets the gate open a profile
    /// while the network is down right after a restart / service update (the list used to live in
    /// memory only, so offline every face match was refused). SYSTEM-owned; the server's next answer
    /// always replaces it, so an employee removed on the web loses access at the next sync.
    /// </summary>
    internal static string UsersPath => Path.Combine(DlpDataPaths.DlpRoot, "face_gate_users.json");
    private static string? _authorizedUser;          // recognised by face, not signed in yet
    private static DateTimeOffset _authorizedAt;
    private static DateTimeOffset _adminWindowUntil; // Ctrl+Shift+F12: normal sign-in for admins
    private static string _lastStatus = "";
    // Never sign the gate out more often than this to "apply" its settings (no sign-out loop).
    private static readonly TimeSpan GateRestartMinGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProfileRepairEvery = TimeSpan.FromSeconds(30);
    private static DateTimeOffset _lastGateRestart = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastTempProfileLog = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastProfileRepair = DateTimeOffset.MinValue;

    /// <summary>Repair the Windows profile entries of the gate + this PC's employee accounts (not signed in).</summary>
    private static void RepairBrokenProfiles(IEnumerable<string> users, HashSet<string> signedIn, ILogger log)
    {
        foreach (var user in users.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (signedIn.Contains(user)) continue;
            string sid;
            try { sid = new NTAccount(Environment.MachineName, user).Translate(typeof(SecurityIdentifier)).Value; }
            catch { continue; } // account does not exist (yet)
            foreach (var done in ProfileRepair.Repair(sid))
                log.LogWarning("Windows profile of {User}: {Action}", user, done);
        }
    }

    internal static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ServiceIdentity.AppMutex, "gate");
    internal static string FaceRoot => Path.Combine(DataDir, "face");          // FacePaths root for the gate app
    internal static string ModelsDir => Path.Combine(FaceRoot, "models");
    internal static string FacesPath => Path.Combine(DataDir, "faces.json");
    private static string SecretPath => Path.Combine(DataDir, "gate.secret");

    internal static string Status => _lastStatus;

    // ─── Sync (every round from MachineAccountWorker) ───────────────────────

    /// <summary>Apply the web switch + the employees assigned to this PC.</summary>
    internal static void Apply(bool enabled, IEnumerable<(string EmployeeId, string WindowsUser)> employees, ILogger log)
    {
        Dictionary<string, string> map;
        bool listChanged;
        lock (Gate)
        {
            map = employees.Where(e => e.WindowsUser.Length > 0)
                .GroupBy(e => e.EmployeeId).ToDictionary(g => g.Key, g => g.First().WindowsUser, StringComparer.OrdinalIgnoreCase);
            listChanged = !_usersFromServer || !SameUsers(map, _employeeUsers);
            _employeeUsers = map;
            _usersFromServer = true;
            _savedUsersTried = true;
        }
        if (listChanged) SaveUsers(map, log);

        if (enabled)
        {
            if (!Enabled) log.LogWarning("Face Gate switched ON for this PC");
            Enabled = true;
            try
            {
                Directory.CreateDirectory(DlpDataPaths.DlpRoot);
                if (!File.Exists(MarkerPath)) File.WriteAllText(MarkerPath, DateTimeOffset.UtcNow.ToString("o"));
            }
            catch { /* best effort */ }
            try
            {
                EnsureGateAccount();
                Tick(log);
            }
            catch (Exception ex)
            {
                _lastStatus = "error: " + ex.Message;
                log.LogWarning(ex, "Face Gate setup failed");
            }
        }
        else if (Enabled || File.Exists(SecretPath))
        {
            log.LogWarning("Face Gate switched OFF for this PC — normal sign-in restored");
            Enabled = false;
            TurnOff();
            _lastStatus = "";
        }
    }

    /// <summary>
    /// Every ~2 s (SessionSwitchWorker): hand-over bookkeeping, keep employee accounts locked,
    /// make sure the gate screen runs in the gate session.
    /// </summary>
    internal static void Tick(ILogger log)
    {
        if (!Enabled || !OperatingSystem.IsWindows()) return;
        var sessions = SessionGuardEnforcer.SignedInSessions();
        var signedIn = new HashSet<string>(sessions.Select(s => s.User), StringComparer.OrdinalIgnoreCase);
        var active = MachineInventory.ActiveConsoleSessionId();
        var atScreen = active >= 0 ? MachineInventory.SessionUserName(active) : "";
        var now = DateTimeOffset.UtcNow;

        string? authorized;
        lock (Gate)
        {
            // Recognised employee is now signed in → next sign-out returns to the gate.
            if (_authorizedUser != null && signedIn.Contains(_authorizedUser))
                _authorizedUser = null;
            // Recognised but never signed in (1 min) → withdraw.
            if (_authorizedUser != null && now - _authorizedAt > TimeSpan.FromMinutes(1))
            {
                log.LogWarning("Face Gate: {User} was recognised but did not sign in — withdrawn", _authorizedUser);
                _authorizedUser = null;
            }
            authorized = _authorizedUser;
        }

        // Admin window ends as soon as someone who is not an employee / the gate signs in.
        var employeeUsers = EmployeeUsers();
        if (_adminWindowUntil > now && atScreen.Length > 0 && !IsGate(atScreen) && !employeeUsers.Contains(atScreen))
            _adminWindowUntil = DateTimeOffset.MinValue;

        // 1. Employee accounts: enabled only while signed in or just recognised.
        foreach (var user in employeeUsers)
        {
            var allowed = signedIn.Contains(user) ||
                          string.Equals(user, authorized, StringComparison.OrdinalIgnoreCase);
            SetEnabled(user, allowed);
        }

        // 2. Where Windows signs in next.
        if (authorized != null)
            SetAutoLogon(authorized, "");                 // the recognised employee (no password)
        else if (_adminWindowUntil > now)
            ClearAutoLogon();                             // normal sign-in screen for the admin
        else
            SetAutoLogon(GateUser, ReadOrCreateSecret()); // default: the gate

        // 3. Gate session: lock it down; make sure the camera screen is running.
        var gateSession = sessions.FirstOrDefault(s => IsGate(s.User));
        if (gateSession == null)
        {
            // Signed out: a profile Windows can no longer load (folder deleted by hand, ".bak" entry)
            // would give the gate / an employee a TEMPORARY profile on every sign-in. Fix it now.
            if (now - _lastProfileRepair > ProfileRepairEvery)
            {
                _lastProfileRepair = now;
                RepairBrokenProfiles(employeeUsers.Append(GateUser), signedIn, log);
            }
        }
        else
        {
            var sid = GateSid();
            if (sid != null && ProfileRepair.IsTemporary(sid))
            {
                // Windows could not load the gate's own profile and gave it a temporary one: every
                // setting written now is thrown away at sign-out, so "sign out to apply" would loop
                // forever (one C:\Users\TEMP.* folder per round). Sign out at most once in a while;
                // the repair above runs while it is signed out and the next sign-in gets a fresh profile.
                if (now - _lastTempProfileLog > TimeSpan.FromMinutes(10))
                {
                    _lastTempProfileLog = now;
                    log.LogError("Face Gate: {User} is signed in with a TEMPORARY profile (its profile folder is missing) — repairing", GateUser);
                }
                if (ProfileRepair.RemoveDeadBackup(sid) is { } dead)
                    log.LogWarning("Face Gate: removed {User}'s profile entry for the missing folder {Path} — the next sign-in creates a fresh profile",
                        GateUser, dead);
                if (now - _lastGateRestart > GateRestartMinGap)
                {
                    _lastGateRestart = now;
                    SessionGuardEnforcer.LogoffSession(gateSession.Id);
                }
            }
            else if (sid != null && ConfigureGateProfile(sid) && now - _lastGateRestart > GateRestartMinGap)
            {
                // Shell / restrictions only apply from the next gate sign-in.
                _lastGateRestart = now;
                log.LogWarning("Face Gate: gate profile locked down — restarting the gate session");
                SessionGuardEnforcer.LogoffSession(gateSession.Id);
            }
            else if (gateSession.Id == active && !GateAppRunning(gateSession.Id))
            {
                var exe = TrackerWatchdogWorker.ResolveClientExe();
                if (exe != null) UserSessionProcessLauncher.TryLaunch(exe, "--face-gate", log);
            }
        }

        _lastStatus = authorized != null ? $"opening {authorized}'s profile"
            : _adminWindowUntil > now ? "admin sign-in screen (Ctrl+Shift+F12)"
            : gateSession != null ? "gate screen waiting for a face"
            : atScreen.Length > 0 ? $"{atScreen} signed in"
            : "starting the gate";
    }

    // ─── Pipe requests from the gate screen ─────────────────────────────────

    /// <summary>The gate screen recognised <paramref name="employeeId"/>.</summary>
    internal static object OpenProfile(string employeeId, int callerSession, ILogger log, bool byFace = true)
    {
        if (!Enabled) return new { ok = false, error = "face_gate_off" };
        string? user;
        bool fromServer;
        lock (Gate)
        {
            if (UseSavedUsers())
                log.LogWarning("Face Gate: no server answer yet — using the saved employee list ({Count} employee(s))", _employeeUsers.Count);
            _employeeUsers.TryGetValue(employeeId, out user);
            fromServer = _usersFromServer;
        }
        if (string.IsNullOrEmpty(user))
        {
            var message = fromServer
                ? "You are not assigned to this PC. Ask your administrator to assign you on the web."
                : "This PC has not received its employee list from the server yet. Connect the network once, or ask the administrator (Ctrl + Shift + F12).";
            if (ShouldLogRefusal(employeeId + "|not_assigned", DateTimeOffset.UtcNow))
                log.LogWarning("Face Gate: recognised {Employee} but no Windows account is known for them on this PC (server list received: {FromServer})",
                    employeeId, fromServer);
            return new { ok = false, error = "employee_not_assigned_to_this_pc", message };
        }

        // Restrictions removed on the web for this employee on this PC ("Remove restrictions"):
        // no shift check and no reservation for them — their sign-in hours are lifted too.
        var now = DateTimeOffset.UtcNow;
        var unrestricted = TrackingStop.InForceEmployeeIds(TrackingStop.Accounts, now)
            .Contains(employeeId, StringComparer.OrdinalIgnoreCase);

        // a) Another employee is signed in and still inside their (extended) shift: the PC is
        //    theirs until they sign out or their time ends.
        var reserved = unrestricted ? null : ShiftReservation.ReservedBy(employeeId);
        if (reserved != null)
        {
            var message = $"This PC is in use by {reserved.WindowsUser} until {ShiftReservation.Clock(reserved.Until, reserved.Zone)}. Please wait.";
            if (ShouldLogRefusal(employeeId + "|pc_in_use", now))
                log.LogWarning("Face Gate: recognised {Employee} but the PC is reserved by {Other} ({User}) until {Until:o}",
                    employeeId, reserved.EmployeeId, reserved.WindowsUser, reserved.Until);
            return new { ok = false, error = "pc_in_use", message };
        }

        // b) The employee's own shift (service shift store). No (recent) stored copy → allow as
        //    before; the tracker's end-of-shift check still applies once signed in.
        var state = unrestricted
            ? new ShiftReservation.State(ShiftReservation.Kind.Unknown, null, null, TimeZoneInfo.Local)
            : ShiftReservation.ShiftState(employeeId, now);
        if (state.Kind is ShiftReservation.Kind.NoShift or ShiftReservation.Kind.Closed)
        {
            var error = state.Kind == ShiftReservation.Kind.NoShift ? "no_shift" : "outside_shift";
            var message = ShiftReservation.ClosedMessage(state, now);
            if (ShouldLogRefusal(employeeId + "|" + error, now))
            {
                log.LogWarning("Face Gate: recognised {Employee} outside their shift ({Error}) — profile not opened", employeeId, error);
                // Refresh the stored shifts so extra time granted a moment ago lets them in on a
                // later try (at most once a minute per employee: every pass re-downloads all shifts).
                DlpSignals.RequestLogonHours();
            }
            return new { ok = false, error, message };
        }

        lock (Gate)
        {
            _authorizedUser = user;
            _authorizedAt = DateTimeOffset.UtcNow;
        }
        SetEnabled(user, true);
        SetAutoLogon(user, "");
        log.LogWarning("Face Gate: recognised {Employee} — opening Windows profile '{User}'", employeeId, user);
        // Face match (not the F2 password path): the tracker's sign-in face check may rely on it
        // when the vision host keeps the same camera running (no second face check needed).
        if (byFace) GateMatch.Write(employeeId, user);
        else GateMatch.Clear();

        // Reply first, then sign the gate out; Windows signs the employee in automatically.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            SessionGuardEnforcer.LogoffSession(callerSession);
        });
        return new { ok = true, user };
    }

    /// <summary>Started without network: use the list the server sent last time. Call inside the lock;
    /// true only when the saved list was taken over just now.</summary>
    private static bool UseSavedUsers()
    {
        if (_usersFromServer || _savedUsersTried) return false;
        _savedUsersTried = true;
        var saved = LoadUsers();
        if (saved.Count == 0) return false;
        _employeeUsers = saved;
        return true;
    }

    /// <summary>Employees assigned to this PC (server list, or the saved one while offline).</summary>
    internal static List<string> AssignedEmployeeIds()
    {
        lock (Gate)
        {
            UseSavedUsers();
            return _employeeUsers.Keys.ToList();
        }
    }

    private static bool SameUsers(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.OrdinalIgnoreCase));

    /// <summary>Pure: <c>{"employees":[{"employeeId":"…","windowsUser":"…"}]}</c> → map (bad entries skipped).</summary>
    internal static Dictionary<string, string> ParseUsers(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("employees", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return map;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var id = e.TryGetProperty("employeeId", out var i) && i.ValueKind == JsonValueKind.String ? (i.GetString() ?? "").Trim() : "";
            var user = e.TryGetProperty("windowsUser", out var u) && u.ValueKind == JsonValueKind.String ? (u.GetString() ?? "").Trim() : "";
            if (id.Length > 0 && user.Length > 0) map.TryAdd(id, user);
        }
        return map;
    }

    internal static string SerializeUsers(Dictionary<string, string> map, DateTimeOffset at) =>
        JsonSerializer.Serialize(new
        {
            savedAt = at.ToString("o"),
            employees = map.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new { employeeId = kv.Key, windowsUser = kv.Value }),
        });

    private static Dictionary<string, string> LoadUsers()
    {
        try
        {
            // Only a file the service wrote (SYSTEM / Administrators owner, no link) is believed.
            if (!TrackingStop.IsTrusted(UsersPath)) return new(StringComparer.OrdinalIgnoreCase);
            return ParseUsers(File.ReadAllText(UsersPath));
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static void SaveUsers(Dictionary<string, string> map, ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return;
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            tmp = UsersPath + ".tmp";
            File.WriteAllText(tmp, SerializeUsers(map, DateTimeOffset.UtcNow));
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.SetOwner(system);
            sec.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(tmp).SetAccessControl(sec);
            File.Move(tmp, UsersPath, overwrite: true);
            tmp = null;
        }
        catch (Exception ex) { log.LogDebug(ex, "Face Gate: employee list not saved (retried next sync)"); }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { /* ignore */ } }
        }
    }

    /// <summary>Ctrl+Shift+F12: show the normal Windows sign-in once (admin / IT).</summary>
    internal static object OpenAdminSignIn(int callerSession, ILogger log)
    {
        if (!Enabled) return new { ok = false, error = "face_gate_off" };
        _adminWindowUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        ClearAutoLogon();
        log.LogWarning("Face Gate: admin sign-in requested from the gate screen");
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000);
            SessionGuardEnforcer.LogoffSession(callerSession);
        });
        return new { ok = true };
    }

    // ─── One-time password (F2 on the gate screen; server migration 122) ────

    private static readonly HttpClient OtpHttp = MachineRequestSigningHandler.NewClient(TimeSpan.FromSeconds(12)); // signed: per-PC certificate
    private static readonly SemaphoreSlim OtpGate = new(1, 1);
    private static DateTimeOffset _otpNextTry = DateTimeOffset.MinValue;
    internal static readonly TimeSpan OtpMinGap = TimeSpan.FromSeconds(3);

    internal const string OtpRefusedMessage =
        "Wrong user name or one-time password, or the password has ended. Ask your administrator for a new one.";

    /// <summary>Digits only ("1234 5678" → "12345678"); anything that is not 8 digits → "".</summary>
    internal static string NormalizeOtp(string? raw)
    {
        var sb = new System.Text.StringBuilder(8);
        foreach (var ch in raw ?? "")
        {
            if (ch is >= '0' and <= '9') sb.Append(ch);
            else if (ch is ' ' or '-' or '\t') continue;
            else return "";
        }
        return sb.Length == 8 ? sb.ToString() : "";
    }

    /// <summary>Server answer of POST /machines/self/gate-otp/verify → (ok, employee id, message).</summary>
    internal static (bool Ok, string EmployeeId, string Message) ParseOtpReply(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (false, "", "");
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, "", "");
            string Str(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
            var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            var emp = Str("employeeId");
            return ok && emp.Length > 0 ? (true, emp, "") : (false, "", Str("message"));
        }
        catch (JsonException)
        {
            return (false, "", "");
        }
    }

    /// <summary>
    /// The gate screen sent a user name + one-time password. The SERVER decides (the password is
    /// created on the web, works once, ends after 5 wrong tries); on yes the employee's profile
    /// opens through the same checks as a recognised face (shift, PC in use).
    /// </summary>
    internal static async Task<object> OpenProfileWithPasswordAsync(
        string user, string password, int callerSession, DlpConfig cfg, ILogger log, CancellationToken ct)
    {
        if (!Enabled) return new { ok = false, error = "face_gate_off", message = "Face Gate is off for this PC." };
        user = (user ?? "").Trim();
        var code = NormalizeOtp(password);
        if (user.Length == 0 || user.Length > 100 || code.Length == 0)
            return new { ok = false, error = "refused", message = "Type your user name and the 8-digit one-time password." };

        // One attempt at a time, never faster than one every few seconds (no guessing by script).
        await OtpGate.WaitAsync(ct);
        try
        {
            var wait = _otpNextTry - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _otpNextTry = DateTimeOffset.UtcNow + OtpMinGap;

            if (MachineAccountWorker.CurrentMachineAuth(cfg) is not { } auth)
                return new { ok = false, error = "not_registered", message = "This PC is not connected to the server yet. Try again in a minute." };

            string body;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/gate-otp/verify");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Machine", auth.Token);
                req.Content = System.Net.Http.Json.JsonContent.Create(new { user, code });
                using var resp = await OtpHttp.SendAsync(req, ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return new { ok = false, error = "server_too_old", message = "The server does not support one-time passwords yet." };
                if (!resp.IsSuccessStatusCode)
                    return new { ok = false, error = "server_error", message = "The server could not check the password. Try again." };
                body = await resp.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                log.LogWarning("Face Gate: one-time password could not be checked — server not reachable ({Error})", ex.Message);
                return new { ok = false, error = "offline", message = "This PC cannot reach the server, so a one-time password cannot be checked." };
            }

            var (ok, employeeId, message) = ParseOtpReply(body);
            if (!ok)
            {
                log.LogWarning("Face Gate: one-time password refused for user name '{User}'", user);
                return new { ok = false, error = "refused", message = message.Length > 0 ? message : OtpRefusedMessage };
            }
            log.LogWarning("Face Gate: one-time password accepted for {Employee}", employeeId);
            return OpenProfile(employeeId, callerSession, log, byFace: false);
        }
        finally
        {
            OtpGate.Release();
        }
    }

    /// <summary>True when the pipe caller is the gate account (only it may open profiles).</summary>
    internal static bool IsGateSid(string? sid) => sid != null && string.Equals(sid, GateSid(), StringComparison.OrdinalIgnoreCase);

    internal static bool IsGate(string user) => string.Equals(user, GateUser, StringComparison.OrdinalIgnoreCase);

    // ─── Gate data (written by MachineAccountWorker) ────────────────────────

    /// <summary>Save the faces of this PC's employees for the gate screen (gate account + SYSTEM only).</summary>
    internal static void SaveFaces(string json)
    {
        Directory.CreateDirectory(DataDir);
        try
        {
            if (File.Exists(FacesPath) && File.ReadAllText(FacesPath) == json) return; // unchanged
        }
        catch { /* rewrite */ }
        var tmp = FacesPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, FacesPath, overwrite: true);
        Protect(FacesPath, readerSid: GateSid());
    }

    // ─── Windows plumbing ───────────────────────────────────────────────────

    private static readonly Dictionary<string, DateTimeOffset> RefusalAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True at most once a minute per key (gate refusals repeat every few seconds).</summary>
    private static bool ShouldLogRefusal(string key, DateTimeOffset now)
    {
        lock (RefusalAt)
        {
            if (RefusalAt.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(1)) return false;
            RefusalAt[key] = now;
            return true;
        }
    }

    /// <summary>
    /// Employee assigned to this PC whose Windows account is <paramref name="windowsUser"/>, or
    /// null. The map comes from every machine sync (filled even while the gate is off).
    /// </summary>
    internal static string? EmployeeForUser(string windowsUser)
    {
        if (string.IsNullOrWhiteSpace(windowsUser)) return null;
        lock (Gate)
        {
            UseSavedUsers();
            foreach (var (emp, user) in _employeeUsers)
            {
                var plain = user.Contains('\\') ? user[(user.LastIndexOf('\\') + 1)..] : user;
                if (string.Equals(user, windowsUser, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(plain, windowsUser, StringComparison.OrdinalIgnoreCase))
                    return emp;
            }
        }
        return null;
    }

    private static HashSet<string> EmployeeUsers()
    {
        lock (Gate) return new HashSet<string>(_employeeUsers.Values, StringComparer.OrdinalIgnoreCase);
    }

    private static string? GateSid()
    {
        try { return new NTAccount(Environment.MachineName, GateUser).Translate(typeof(SecurityIdentifier)).Value; }
        catch { return null; }
    }

    private static string ReadOrCreateSecret()
    {
        Directory.CreateDirectory(DataDir);
        if (File.Exists(SecretPath))
        {
            var s = File.ReadAllText(SecretPath).Trim();
            if (s.Length >= 20) return s;
        }
        var pw = "Ag!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('/', 'x').Replace('+', 'y');
        File.WriteAllText(SecretPath, pw);
        Protect(SecretPath, readerSid: null);
        return pw;
    }

    private static void EnsureGateAccount()
    {
        var pw = ReadOrCreateSecret();
        if (NetUserGetInfo(null, GateUser, 1, out var buf) == 0)
        {
            NetApiBufferFree(buf);
            var p = new USER_INFO_1003 { usri1003_password = pw };
            _ = NetUserSetInfo(null, GateUser, 1003, ref p, out _);
            SetEnabled(GateUser, true);
        }
        else
        {
            var ui = new USER_INFO_1
            {
                usri1_name = GateUser,
                usri1_password = pw,
                usri1_priv = 1, // USER_PRIV_USER
                usri1_comment = GateMarker,
                usri1_flags = UF_SCRIPT | UF_DONT_EXPIRE_PASSWD | UF_PASSWD_CANT_CHANGE,
            };
            var rc = NetUserAdd(null, 1, ref ui, out _);
            if (rc != 0) throw new InvalidOperationException($"could not create the {GateUser} account (error {rc})");
        }
        // Never shown as a tile on the Windows sign-in screen.
        using (var hide = Registry.LocalMachine.CreateSubKey(HiddenUsersKey, writable: true))
        {
            if (hide.GetValue(GateUser) is not int h || h != 0)
                hide.SetValue(GateUser, 0, RegistryValueKind.DWord);
        }
        EnsureDataDirAcl();
    }

    /// <summary>
    /// The gate screen runs as AlphaGate and must read the face models + faces.json; the
    /// parent Alpha folder may be SYSTEM-only. SYSTEM/Admins full, gate account read.
    /// </summary>
    private static void EnsureDataDirAcl()
    {
        var sid = GateSid();
        if (sid == null) return;
        try
        {
            Directory.CreateDirectory(ModelsDir);
            var di = new DirectoryInfo(DataDir);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid),
                FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);

            // The parent only needs "traverse" for the gate account to reach this folder.
            var parent = di.Parent;
            if (parent != null)
            {
                var psec = parent.GetAccessControl();
                psec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid),
                    FileSystemRights.Traverse | FileSystemRights.ReadAttributes, InheritanceFlags.None,
                    PropagationFlags.None, AccessControlType.Allow));
                parent.SetAccessControl(psec);
            }
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Gate profile (loaded while the gate is signed in): the camera screen is the shell, no
    /// Task Manager / lock / password change. Returns true when something had to change.
    /// </summary>
    private static bool ConfigureGateProfile(string sid)
    {
        using var root = Registry.Users.OpenSubKey(sid, writable: true);
        if (root == null) return false;
        var exe = TrackerWatchdogWorker.ResolveClientExe();
        if (exe == null) return false;
        var shell = $"\"{exe}\" --face-gate";
        var changed = false;

        using (var wl = root.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", writable: true))
        {
            if (!string.Equals(wl.GetValue("Shell") as string, shell, StringComparison.OrdinalIgnoreCase))
            {
                wl.SetValue("Shell", shell, RegistryValueKind.String);
                changed = true;
            }
        }
        using (var pol = root.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\System", writable: true))
        {
            foreach (var v in new[] { "DisableTaskMgr", "DisableLockWorkstation", "DisableChangePassword", "DisableRegistryTools" })
            {
                if (pol.GetValue(v) is not int x || x != 1)
                {
                    pol.SetValue(v, 1, RegistryValueKind.DWord);
                    changed = true;
                }
            }
        }
        AllowGateCamera(root);
        return changed;
    }

    private const string WebcamConsentKey =
        @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    /// <summary>
    /// Camera for the gate screen. The gate account's shell is client.exe (no Explorer), and on
    /// current Windows 11 builds a desktop app's first camera use asks the user for permission,
    /// a prompt Explorer shows. Without Explorer the prompt never appears, Windows refuses the
    /// camera and the gate loops on "The camera stopped (Could not open webcam.)". So camera
    /// access for desktop apps is set to Allow for the whole PC and inside the gate account.
    /// Does not count as a profile change (no gate sign-out): the gate re-opens the camera itself.
    /// </summary>
    private static void AllowGateCamera(RegistryKey userRoot)
    {
        static void Allow(RegistryKey baseKey)
        {
            using var cam = baseKey.CreateSubKey(WebcamConsentKey, writable: true);
            if (!string.Equals(cam.GetValue("Value") as string, "Allow", StringComparison.OrdinalIgnoreCase))
                cam.SetValue("Value", "Allow", RegistryValueKind.String);
            using var np = cam.CreateSubKey("NonPackaged", writable: true);
            if (!string.Equals(np.GetValue("Value") as string, "Allow", StringComparison.OrdinalIgnoreCase))
                np.SetValue("Value", "Allow", RegistryValueKind.String);
        }
        try { Allow(userRoot); } catch { /* best effort: retried on the next tick */ }
        try { Allow(Registry.LocalMachine); } catch { /* best effort */ }
    }

    private static bool GateAppRunning(int session)
    {
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(ServiceIdentity.ExecutableName))
        {
            using (p)
            {
                try
                {
                    if (p.SessionId == session) return true;
                }
                catch { /* gone */ }
            }
        }
        return false;
    }

    private static void SetAutoLogon(string user, string password)
    {
        using var wl = Registry.LocalMachine.OpenSubKey(WinlogonKey, writable: true);
        if (wl == null) return;
        void Set(string name, string value)
        {
            if (!string.Equals(wl.GetValue(name) as string, value, StringComparison.Ordinal))
                wl.SetValue(name, value, RegistryValueKind.String);
        }
        Set("DefaultUserName", user);
        Set("DefaultDomainName", Environment.MachineName);
        Set("DefaultPassword", password);
        Set("AutoAdminLogon", "1");
        Set("ForceAutoLogon", "1"); // also after a sign-out, not only at boot
    }

    private static void ClearAutoLogon()
    {
        using var wl = Registry.LocalMachine.OpenSubKey(WinlogonKey, writable: true);
        if (wl == null) return;
        if (wl.GetValue("AutoAdminLogon") as string != "0") wl.SetValue("AutoAdminLogon", "0", RegistryValueKind.String);
        if (wl.GetValue("ForceAutoLogon") as string != "0") wl.SetValue("ForceAutoLogon", "0", RegistryValueKind.String);
        wl.DeleteValue("DefaultPassword", throwOnMissingValue: false);
    }

    private static void TurnOff()
    {
        try { ClearAutoLogon(); } catch { /* best effort */ }
        try { SetEnabled(GateUser, false); } catch { /* best effort */ }
        // Employee accounts: MachineAccountWorker re-enables assigned ones on its next round.
        try { if (File.Exists(FacesPath)) File.Delete(FacesPath); } catch { /* ignore */ }
        try { if (File.Exists(MarkerPath)) File.Delete(MarkerPath); } catch { /* ignore */ }
        try { if (File.Exists(SecretPath)) File.Delete(SecretPath); } catch { /* ignore */ }
        lock (Gate)
        {
            _authorizedUser = null;
            _adminWindowUntil = DateTimeOffset.MinValue;
        }
    }

    private static void SetEnabled(string user, bool enabled)
    {
        if (NetUserGetInfo(null, user, 1, out var buf) != 0) return;
        uint flags;
        try { flags = Marshal.PtrToStructure<USER_INFO_1_FLAGS>(buf).flags; }
        finally { NetApiBufferFree(buf); }
        var disabled = (flags & UF_ACCOUNTDISABLE) != 0;
        if (disabled == !enabled) return;
        var f = new USER_INFO_1008 { usri1008_flags = enabled ? flags & ~UF_ACCOUNTDISABLE : flags | UF_ACCOUNTDISABLE };
        _ = NetUserSetInfo(null, user, 1008, ref f, out _);
    }

    /// <summary>SYSTEM + Administrators full control; optionally one reader (the gate account).</summary>
    private static void Protect(string path, string? readerSid)
    {
        try
        {
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            if (readerSid != null)
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(readerSid),
                    FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(sec);
        }
        catch { /* best effort */ }
    }

    // ─── P/Invoke ───────────────────────────────────────────────────────────

    private const uint UF_SCRIPT = 0x0001;
    private const uint UF_ACCOUNTDISABLE = 0x0002;
    private const uint UF_PASSWD_CANT_CHANGE = 0x0040;
    private const uint UF_DONT_EXPIRE_PASSWD = 0x10000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string? usri1_password;
        public uint usri1_password_age;
        public uint usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1_FLAGS
    {
        public IntPtr name;
        public IntPtr password;
        public uint password_age;
        public uint priv;
        public IntPtr home_dir;
        public IntPtr comment;
        public uint flags;
        public IntPtr script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1003 { public string usri1003_password; }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1008 { public uint usri1008_flags; }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? server, int level, ref USER_INFO_1 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string user, int level, out IntPtr buf);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref USER_INFO_1003 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref USER_INFO_1008 buf, out int parmErr);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);
}
