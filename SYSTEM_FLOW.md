# Alpha AI Tracker — Full System Flow (Start to End)

_As of 2026-12-02 · client version 0.2.1_

This file explains how the whole system works, from starting the server to an employee using a PC,
including Face Gate, tracking, DLP rules, the admin account, real-time updates, auto-update and removal.

---

## 0. The parts of the system

```
                    ┌──────────────────────────────────────────────┐
                    │                  SERVER (Go)                 │
                    │  192.168.88.51:8000                          │
                    │  - REST API  /api/v1/...                     │
                    │  - Postgres (migrations run at boot)         │
                    │  - Redis (one-time secrets, 5-min TTL)       │
                    │  - WebSocket /api/v1/machines/events         │
                    │  - server/setup  (installers for update)     │
                    └───────▲───────────────▲───────────────▲──────┘
                            │               │               │
          JWT (admin login) │   Machine token (per PC)      │ Device token (per employee)
                            │               │               │
   ┌────────────────────────┴──┐   ┌────────┴─────────┐  ┌──┴──────────────────────┐
   │ WEB (Next.js)             │   │ DLP SERVICE      │  │ TRACKER (client.exe)    │
   │ Admin dashboard           │   │ Windows service, │  │ Runs inside each        │
   │ - PCs list + PC detail    │   │ runs as SYSTEM   │  │ employee's Windows      │
   │ - Employees               │   │ - registers PC   │  │ profile (headless,      │
   │ - Rule sets               │   │ - creates users  │  │ --background)           │
   │ - Face Gate switch        │   │ - Face Gate      │  │ - activity tracking     │
   │ - Admin password          │   │ - DLP blocking   │  │ - face lock (unlock)    │
   └───────────────────────────┘   │ - auto-update    │  │ - --face-gate camera    │
                                   └──────────────────┘  └─────────────────────────┘
                                            ▲
                         Face embeddings come from CIIS (enrolled faces of employees)
```

| Part | Where | Job |
|---|---|---|
| Server | `server/` (Go + Echo, Postgres, Redis) | Stores PCs, employees, assignments, rule sets, faces; hands out commands |
| Web | `web/` (Next.js) | Admin UI: PCs, employees, rule sets, Face Gate, admin password |
| DLP service | `client/DlpService` (Windows service, SYSTEM) | PC owner: registration, Windows accounts, Face Gate, one-user rule, DLP, updates |
| Tracker | `client/` (`client.exe`) | Runs per employee: tracking, face lock; `--face-gate` mode = the camera sign-in screen |
| CIIS | face enrolment | Source of the employees' face images and embeddings (512-number vectors) |

---

## 1. Start the system (server side)

1. Run the stack in one terminal: `run-alpha.ps1 -NoClient` (server + web + Python services).
2. The server starts, applies database migrations automatically (090–094 add machines, assignments,
   rule sets, admin/hardware, PC status, Face Gate).
3. Server settings that matter (`server/.env`):
   - `SERVER_HOST=192.168.88.51`, port `8000`
   - `MACHINE_INSTALL_KEY` — the key a PC must show to register (same value as
     `ALPHA_MACHINE_INSTALL_KEY` in `client/.env`, baked into the installer).
   - `CORS_ALLOWED_ORIGINS` — the web addresses allowed to open the WebSocket.
4. The admin opens the web dashboard and logs in (JWT).

---

## 2. Install Alpha on a PC and the PC registers itself

```
 Installer (Inno Setup, run as admin)
   │  copies client.exe + DLP service
   │  writes %ProgramData%\AlphaAITracker\dlp\service.env  (server URL, install key, switches)
   ▼
 DLP service starts (SYSTEM)
   │  POST /api/v1/machines/register   header X-Install-Key
   │  sends: hostname, machine id, IPs, Windows version, hardware, local accounts, admin status
   ▼
 Server saves the PC → returns a MACHINE TOKEN (used for every later call)
   ▼
 PC appears in the web: Device Specs → PCs   (live, through the WebSocket)
```

- Build version: `client/VERSION` (now `0.2.1`). Build with `bash publish/build-installer.sh -b win`.
- **Defaults after install: all DLP blocking is OFF** (web, ports, delete, startup blocking = false).
  Nothing is blocked until you assign a rule set.
- If the PC's IP changes, nothing breaks: the PC is identified by its machine id + token, not the IP.

---

## 3. Bind employees to the PC → Windows profiles are created automatically

```
 Web: PC detail page → "Employees" → assign  Umer, Sohaib, Saqib
   │
   ▼
 Server: machine_assignments row + marks PC "dirty" + wakes the PC (long-poll)
   │
   ▼
 DLP service (within ~1 second):
   - creates a LOCAL Windows user per employee
       name     = employee name (e.g. "Umer")
       password = NONE
       domain   = none (local account)
   - hides nothing, adds them to the sign-in list
   - reports the account list back → web updates live
```

- Creation and deletion work **even while the PC is locked** (the service runs as SYSTEM).
- Unassigning an employee: the service signs that user out first, then disables the account.
- Accounts not created by Alpha (for example Team, the admin) are never touched.

---

## 4. Sign-in: the Face Gate (when Face Gate is ON for the PC)

Switch: Web → PC detail → **Face Gate** → On.

### 4.1 What happens

```
 PC starts / restarts
   │
   ▼
 Windows signs in automatically to the hidden account "AlphaGate"
   (its shell is NOT Explorer — it is:  client.exe --face-gate)
   │
   ▼
 Full-screen camera window: "Look at the camera to sign in"
   │  compares the live face to the faces of the employees assigned to THIS PC
   │  (faces.json, refreshed from the server every 2 minutes)
   │
   ├── face = Umer   ──► service enables Umer, sets auto sign-in = Umer,
   │                     signs out AlphaGate → Windows opens Umer's desktop
   ├── face = Saqib  ──► same, Saqib's desktop
   ├── face = Sohaib ──► same, Sohaib's desktop
   │
   └── Ctrl + Shift + F12 (admin escape) ──► normal Windows sign-in screen
                                             for 5 minutes (sign in as Team/admin)
```

### 4.2 Rules the service enforces (checked every 2 seconds)

1. Employee accounts are **disabled** unless they are the one signed in or the one the face just
   authorised → nobody can click "Umer" on the sign-in screen and get in without the face.
2. After a restart or shut down, sign-in always goes back to **AlphaGate** (never straight into the
   last employee). The "Face Gate on" marker file
   `%ProgramData%\AlphaAITracker\dlp\face_gate.on` makes this work from the first second after boot,
   before the PC has talked to the server.
3. If the camera app closes, the service starts it again.

### 4.3 Locking and unlocking (face lock)

- When Face Gate is ON, **face lock is ON automatically** (`FaceGateOn ⇒ FaceVerify`).
- Win + L → to unlock, the employee's face is checked by the tracker. Employee accounts have no
  password, so the face is the lock.
- The tracker does **not** ask for the face again right after sign-in (the gate already checked it).

### 4.4 Face matching

- Model: InsightFace buffalo_l (detector + w600k_r50 recogniser), files downloaded once from the
  server into `%ProgramData%\AlphaAITracker\gate\face\models`.
- Match: cosine similarity ≥ 0.8 for several frames in a row, plus a movement check (anti-photo).
- Each employee must have their **face enrolled in CIIS**. An employee with no face cannot pass the gate.

### 4.5 When Face Gate is OFF

- The normal Windows sign-in screen shows the user list; the user clicks their name (no password).
- Auto sign-in of the last user after restart is switched off.

---

## 5. Tracker logs in automatically inside the employee profile

```
 Employee's desktop opens
   │
   ▼
 DLP service sees an Alpha employee at the screen → starts client.exe --background in that session
   │
   ▼
 Tracker asks the service (named pipe) for a one-time login code
   │  service → server: POST /machines/self/login-code   (code stored in Redis, 5 min)
   ▼
 Tracker logs in as that employee → gets its DEVICE TOKEN → tracking starts
   (activity, apps, screenshots etc. as configured)
```

- The web Employees page shows the device and the client version.
- Only one tracker runs per PC: trackers in sessions that are not at the screen are closed.

---

## 6. One user at a time, and removing an employee

- **One user at a time:** when a new user signs in, every other signed-in user is signed out by force.
  (Can be turned off with `ALPHA_MACHINE_ONE_USER=false`.)
- **Remove an employee from a PC** (web → Unassign):
  1. the user is signed out, and the Windows account is disabled;
  2. the server revokes that employee's device on that PC and marks it untracked;
  3. tracking for that employee on that PC stops.

---

## 7. DLP rules (blocking) — per employee and per PC

```
 Default: everything OFF (nothing blocked)

 Web → DLP Rules → Rule Sets → create a set:
     switches (web blocking, port blocking, delete blocking, startup blocking, ...)
     + its own allowed websites and allowed apps

 Assign:  to an EMPLOYEE   and/or   to a PC

 Which one applies?
     employee has a set  ──► employee's set wins
     else PC has a set   ──► PC's set
     else                ──► nothing blocked
```

- The DLP service pulls the policy from the server; when the set changes, the new version is
  applied on its next pull (re-applied even when only the rule-set content changed).
- `ALPHA_DLP_PRODUCTION_PROFILE` is OFF so rules can be removed again (the production profile
  refuses to "fail open").

---

## 8. Administrator account

- The service reports the PC's local administrator accounts to the server.
- Web → PC detail → **Admin**: choose the admin account (Team), set its password from the web.
  - The password is handed to the PC once and then wiped from the server.
- The chosen admin profile is **protected** (it cannot be deleted or removed by employees).
- The built-in "Administrator" (RID 500) is never switched on by Alpha.

---

## 9. Real-time updates (no reloads)

```
  Web page ◄── WebSocket ── Server ◄── long-poll ── DLP service on the PC
     (instant refresh)        │         (/machines/self/wait)
                              │
     Admin clicks "assign"  ──┘──► wakes the waiting PC immediately (or sets a "dirty" flag
                                   so the PC's next call picks it up)
```

- Web: opens `/api/v1/machines/events` with a one-time ticket (valid 30 s). Any PC change
  (online, accounts, status) refreshes the page at once. The "Live" badge shows the connection.
- PC: keeps a long-poll open; a change on the server answers it instantly, so assignments,
  removals, password changes and Face Gate switching reach the PC in about a second.
- The Windows sign-in screen is **never** restarted or refreshed (that caused blinking before).

### PC detail page (Web → Device Specs → PCs → click a PC)

| Section | Shows / does |
|---|---|
| Status | Who is at the screen, tracker state, Face Gate state |
| Employees | Assign / unassign employees |
| Accounts | Windows accounts on the PC (enabled, last used) |
| Face Gate | On / Off switch |
| Overview | Hardware, IPs, version, last seen |
| Admin | Admin account choice + set password |
| Rule set | The DLP rule set applied to the PC |
| Forget PC | Removes the PC (it registers again on its next contact) |

---

## 10. Auto-update

```
 1. Build new version:  printf '0.2.2\n' > client/VERSION && bash publish/build-installer.sh -b win
 2. Copy the installer into  server/setup   (remove older ones)
 3. Each PC's service checks /api/v1/releases every 60 s (+ random delay up to 120 s)
 4. Newer version found → downloads → installs silently → service restarts
 5. New version shows in the web (PC page and Employees page)
```

- Typical time for a PC to update: about 3 minutes.
- Settings, accounts, faces and the Face Gate marker survive the update.

---

## 11. Full day, one picture

```
 Install ─► Register PC ─► Assign employees ─► Windows users created (no password)
                                                     │
                                   Face Gate ON?  ───┤
                          yes ▼                      ▼ no
                  Camera screen at boot        User list at boot
                  face ─► opens profile        click name ─► profile
                                 └──────────┬──────────┘
                                            ▼
                              Tracker auto-logs in as that employee
                                            ▼
                     Tracking + DLP rules (employee set > PC set > none)
                                            ▼
                     Win+L ─► face to unlock (when Face Gate is ON)
                                            ▼
                     Another user signs in ─► previous user signed out
                                            ▼
                     Restart ─► back to camera screen / user list
                                            ▼
                     Unassign ─► signed out, account disabled, tracking stops
```

---

## 12. Uninstall

Run as administrator on the PC: the full-removal PowerShell command (removes the service, tracker,
Alpha-created users, registry keys, DLP rules and `%ProgramData%\AlphaAITracker`). Use Safe Mode if
the service refuses to stop. Then "Forget PC" in the web.

---

## 13. Troubleshooting checklist

| Problem | Check |
|---|---|
| PC not in the web | Service running? `service.env` has the server URL + install key? PC can reach 192.168.88.51:8000? |
| PC shows offline | PC on and on the network; service "Alpha AI Tracker DLP" running |
| "Other user" at boot with Face Gate on | `face_gate.on` marker exists; service on 0.2.1 or newer |
| Face not recognised | Employee has faces enrolled in CIIS; employee assigned to this PC; good light |
| Tracker not logged in | Employee assigned; account is an Alpha account; tracker version current |
| Something blocked | Which rule set applies (employee set wins over PC set)? Defaults are all off |
| Need admin access on a gate PC | Ctrl + Shift + F12 on the camera screen → 5 minutes of normal sign-in |

---

## 14. Known open items

- **Not yet tested on a real PC:** full Face Gate hand-over after restart, face unlock in gate mode.
- **Rule pulls may use a stale employee token:** the DLP service can pull policy with the token of
  the previous employee, so a rule set could apply to the wrong person until fixed.
- Gate face matches are not reported to the server yet (you can't see *how* someone signed in).
- Planned: "Delete account and files" button for removed employees; update hardening
  (installer checksum, staged rollout).
