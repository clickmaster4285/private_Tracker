// API client for communicating with the Go backend server.
// Uses httpOnly cookies for JWT authentication (set by server).

// Use relative URL through Next.js rewrites proxy. Set NEXT_PUBLIC_API_URL to override.
const API_BASE = process.env.NEXT_PUBLIC_API_URL || '/api/v1';

interface RequestOptions {
  method?: string;
  body?: unknown;
  params?: Record<string, string | number | boolean | undefined>;
  headers?: Record<string, string>;
  /** Skip JSON parse for blob/download responses */
  raw?: boolean;
  /** Internal: this call already went through one refresh-retry cycle */
  _retried?: boolean;
  /** Cancels the request (fetch rejects with an AbortError). */
  signal?: AbortSignal;
}

class ApiError extends Error {
  status: number;
  detail?: string;

  constructor(message: string, status: number, detail?: string) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.detail = detail;
  }
}

// ──────────────────────────
// Access-token refresh (single-flight).
// The auth_token cookie lives ~15 minutes; POST /auth/refresh validates and
// rotates the 30-day refresh_token cookie and re-mints both. Concurrent 401s
// share one refresh; when it fails the session is dead → force back to /login.
// ──────────────────────────
let refreshInFlight: Promise<boolean> | null = null;

async function performRefresh(): Promise<boolean> {
  try {
    const res = await fetch(`${API_BASE}/auth/refresh`, {
      method: 'POST',
      credentials: 'include',
    });
    return res.ok;
  } catch {
    return false;
  }
}

function forceLoginRedirect() {
  if (typeof window !== 'undefined' && !window.location.pathname.startsWith('/login')) {
    window.location.replace('/login');
  }
}

async function request<T>(endpoint: string, options: RequestOptions = {}): Promise<T> {
  const { method = 'GET', body, params, headers = {}, raw = false, signal } = options;

  // Build URL with query params
  let url = `${API_BASE}${endpoint}`;
  if (params) {
    const searchParams = new URLSearchParams();
    Object.entries(params).forEach(([key, value]) => {
      if (value !== undefined && value !== '' && value !== null) {
        searchParams.set(key, String(value));
      }
    });
    const qs = searchParams.toString();
    if (qs) url += `?${qs}`;
  }

  // Build fetch options
  const fetchOptions: RequestInit = {
    method,
    credentials: 'include', // Send cookies (httpOnly JWT cookie)
    headers: {
      'Content-Type': 'application/json',
      ...headers,
    },
    signal,
  };

  if (body && method !== 'GET') {
    fetchOptions.body = JSON.stringify(body);
  }

  let response = await fetch(url, fetchOptions);

  // Access token expired → try one silent refresh, then replay the request once
  if (
    response.status === 401 &&
    !options._retried &&
    endpoint !== '/auth/login' &&
    endpoint !== '/auth/login/verify' &&
    endpoint !== '/auth/refresh'
  ) {
    if (!refreshInFlight) {
      refreshInFlight = performRefresh().finally(() => {
        refreshInFlight = null;
      });
    }
    const refreshed = await refreshInFlight;
    if (refreshed) {
      return request<T>(endpoint, { ...options, _retried: true });
    }
    forceLoginRedirect();
  }

  if (!response.ok) {
    let errorData: { message?: string; detail?: string } = {};
    try {
      errorData = await response.json();
    } catch {
      // ignore parse error
    }
    throw new ApiError(
      errorData.message || `Request failed with status ${response.status}`,
      response.status,
      errorData.detail,
    );
  }

  if (raw) return response as unknown as T;

  // 204 / empty body (e.g. DELETE allow-list rows)
  if (response.status === 204 || response.headers.get('content-length') === '0') {
    return undefined as T;
  }
  const text = await response.text();
  if (!text) return undefined as T;
  return JSON.parse(text) as T;
}

/** Multipart upload (do not set Content-Type — browser adds boundary). */
async function requestFormData<T>(endpoint: string, form: FormData, options: { _retried?: boolean } = {}): Promise<T> {
  const url = `${API_BASE}${endpoint}`;
  let response = await fetch(url, {
    method: 'POST',
    credentials: 'include',
    body: form,
  });

  if (response.status === 401 && !options._retried) {
    if (!refreshInFlight) {
      refreshInFlight = performRefresh().finally(() => {
        refreshInFlight = null;
      });
    }
    const refreshed = await refreshInFlight;
    if (refreshed) {
      return requestFormData<T>(endpoint, form, { _retried: true });
    }
    forceLoginRedirect();
  }

  if (!response.ok) {
    let errorData: { message?: string; detail?: string } = {};
    try {
      errorData = await response.json();
    } catch {
      // ignore
    }
    throw new ApiError(
      errorData.message || `Request failed with status ${response.status}`,
      response.status,
      errorData.detail,
    );
  }

  const text = await response.text();
  if (!text) return undefined as T;
  return JSON.parse(text) as T;
}

// ──────────────────────────
// Auth API
// ──────────────────────────

export interface AuthUser {
  id: string;
  employeeId: string;
  name: string;
  email: string;
  role: string;
  roleId?: number;
  shift: string;
  trackingEnabled: boolean;
  trackingStatus: string;
  isOnline: boolean;
  avatar: string;
  avatarColor: string;
  /** Granted submodule keys for the user's role (server-driven RBAC). */
  permissions?: string[];
  createdAt: string;
  updatedAt: string;
}

export interface LoginResponse {
  user: AuthUser;
}

/** What a phone authenticator app needs to add the account. */
export interface TwoFactorSetupInfo {
  /** The set-up key, typed into the app. */
  secret: string;
  /** otpauth:// link (the same information as the key). */
  url: string;
  serverTime: string;
}

/** Password accepted, but a code is still needed (no session yet). */
export interface LoginChallenge {
  /** code = enter the app's code; setup = this account must set up the app now. */
  twoFactor: 'code' | 'setup';
  challenge: string;
  setup?: TwoFactorSetupInfo;
  expiresInSeconds: number;
}

export interface LoginVerifyResponse {
  user: AuthUser;
  /** Only after a set-up at sign-in: shown once. */
  recoveryCodes?: string[] | null;
  usedRecovery: boolean;
}

export function isLoginChallenge(r: LoginResponse | LoginChallenge): r is LoginChallenge {
  return typeof (r as LoginChallenge).challenge === 'string';
}

export interface TwoFactorStatus {
  enabled: boolean;
  enabledAt: string | null;
  recoveryCodesLeft: number;
  /** The rules demand a second factor: it cannot be switched off. */
  required: boolean;
  serverTime: string;
}

/** Time left before the automatic sign-out (-1 = no limit). */
export interface SessionClock {
  idleMinutes: number;
  idleSecondsLeft: number;
  totalSecondsLeft: number;
}

export interface AllowedNetwork {
  network: string;
  label: string;
}

export interface LoginSecuritySettings {
  requireTwoFactor: boolean;
  idleMinutes: number;
  maxSessionHours: number;
  consoleOnly: boolean;
  maxFailedLogins: number;
  lockoutMinutes: number;
  networks: AllowedNetwork[];
}

export interface LoginSecurityResponse {
  settings: LoginSecuritySettings;
  updatedAt: string;
  canEdit: boolean;
  /** This PC's address as the server sees it. */
  yourAddress: string;
  youAreAtServer: boolean;
  youHaveTwoFactor: boolean;
  serverTime: string;
}

export interface LoginEvent {
  id: number;
  userId: string;
  userName: string;
  email: string;
  ipAddress: string;
  userAgent: string;
  result: string;
  detail: string;
  createdAt: string;
}

export interface LoginAccount {
  id: string;
  name: string;
  email: string;
  roleName: string;
  isAdmin: boolean;
  status: string;
  twoFactorEnabled: boolean;
  twoFactorSince: string | null;
  lockedUntil: string | null;
  lastSignInAt: string | null;
}

interface LoginSecurityPage<T> {
  data: T[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

// ── Self-service profile (GET /api/v1/auth/profile) ────────────────────────

/** One navigation module surfaced on the profile page, with the count of
 *  granted submodules under it. No hardcoded module names — derived from
 *  the RBAC catalog joined with the user's granted permission keys. */
export interface ProfileModule {
  id: number;
  key: string;
  name: string;
  grantedCount: number;
  submoduleCount: number;
}

/** RBAC view attached to the profile. */
export interface ProfilePermissions {
  submoduleKeys: string[];
  modules: ProfileModule[];
  /** True when the user holds the system `company_admin` role. Drives the
   *  lock messaging in the profile UI. */
  isSystemAdmin: boolean;
}

/** Aggregate profile payload returned by GET /api/v1/auth/profile. The
 *  /settings/profile page renders User, Role, Permissions and Employee
 *  directly from this shape. */
export interface ProfileResponse {
  user: AuthUser;
  role?: {
    id: number;
    name: string;
    description: string;
    isSystem: boolean;
    userCount: number;
    submoduleIds: number[];
    permissions: string[];
  };
  permissions: ProfilePermissions;
  employee?: Employee;
}

export interface AuthCheckResponse {
  authenticated: boolean;
  user?: AuthUser;
}

export const authApi = {
  /** Password step. Returns the signed-in user, or a challenge when a code is still needed. */
  login: (email: string, password: string) =>
    request<LoginResponse | LoginChallenge>('/auth/login', {
      method: 'POST',
      body: { email, password },
    }),

  /** Code step of a sign-in. */
  loginVerify: (challenge: string, code: string) =>
    request<LoginVerifyResponse>('/auth/login/verify', { method: 'POST', body: { challenge, code } }),

  /** Report activity (a person used the console) and read the time left before sign-out. */
  activity: (active: boolean) =>
    request<SessionClock>('/auth/activity', { method: 'POST', body: { active } }),

  logout: () =>
    request<{ message: string }>('/auth/logout', {
      method: 'POST',
    }),

  me: () => request<AuthUser>('/auth/me'),

  /** Aggregate self-service profile: user + role + RBAC view + linked
   *  employee. Identity is resolved from the httpOnly cookie on the
   *  server. */
  profile: () => request<ProfileResponse>('/auth/profile'),

  check: () => request<AuthCheckResponse>('/auth/check'),

  /** Rotate the refresh_token cookie into a fresh access_token cookie.
   * Resolves true when the session was revived; false when it is unrecoverable. */
  refresh: (): Promise<boolean> => performRefresh(),
};

/** The signed-in user's own second factor (Settings -> My Profile). */
export const twoFactorApi = {
  status: () => request<TwoFactorStatus>('/auth/2fa'),
  /** code is needed only when a second factor already exists (moving to another phone). */
  setup: (password: string, code?: string) =>
    request<TwoFactorSetupInfo>('/auth/2fa/setup', { method: 'POST', body: { password, code: code ?? '' } }),
  enable: (code: string) =>
    request<{ recoveryCodes: string[] }>('/auth/2fa/enable', { method: 'POST', body: { code } }),
  disable: (password: string, code: string) =>
    request<{ ok: boolean }>('/auth/2fa/disable', { method: 'POST', body: { password, code } }),
  renewRecoveryCodes: (password: string, code: string) =>
    request<{ recoveryCodes: string[] }>('/auth/2fa/recovery-codes', { method: 'POST', body: { password, code } }),
};

/** Reports -> Audit Log: admin actions + sign-ins (server migration 132). */
export interface AuditRow {
  source: 'action' | 'login';
  id: number;
  createdAt: string;
  userId: string;
  actorName: string;
  email: string;
  ipAddress: string;
  userAgent: string;
  category: string;
  action: string;
  method: string;
  route: string;
  path: string;
  target: string;
  status: number;
  result: 'success' | 'failure' | string;
  detail: string;
}

export interface AuditLogParams {
  page?: number;
  perPage?: number;
  from?: string;
  to?: string;
  category?: string;
  action?: string;
  result?: string;
  search?: string;
}

export const auditLogApi = {
  list: (params: AuditLogParams) =>
    request<LoginSecurityPage<AuditRow> & { categories: string[] }>('/audit-log', { params: params as Record<string, string | number | undefined> }),
  exportCsv: (params: AuditLogParams) =>
    request<Response>('/audit-log/export', { params: params as Record<string, string | number | undefined>, raw: true }),
};

/** Settings -> Login Security. */
export const loginSecurityApi = {
  get: () => request<LoginSecurityResponse>('/auth/security'),
  save: (settings: LoginSecuritySettings) =>
    request<LoginSecurityResponse>('/auth/security', { method: 'PUT', body: settings }),
  events: (params: { page?: number; perPage?: number; search?: string; result?: string }) =>
    request<LoginSecurityPage<LoginEvent>>('/auth/security/events', { params }),
  accounts: (params: { page?: number; perPage?: number; search?: string }) =>
    request<LoginSecurityPage<LoginAccount> & { withTwoFactor: number }>('/auth/security/accounts', { params }),
  resetTwoFactor: (userId: string) =>
    request<{ ok: boolean; sessionsEnded: number }>(`/auth/security/accounts/${encodeURIComponent(userId)}/2fa`, { method: 'DELETE' }),
  unlock: (userId: string) =>
    request<{ ok: boolean }>(`/auth/security/accounts/${encodeURIComponent(userId)}/unlock`, { method: 'POST' }),
};

// ──────────────────────────
// Departments API (dynamic CRUD)
// ──────────────────────────

export interface Department {
  id: number;
  name: string;
  employeeCount: number;
}

export interface DepartmentListResponse {
  departments: Department[];
  total: number;
}

export const departmentsApi = {
  list: () => request<DepartmentListResponse>('/departments'),

  create: (name: string) =>
    request<Department>('/departments', { method: 'POST', body: { name } }),

  update: (id: number, name: string) =>
    request<Department>('/departments/' + id, { method: 'PUT', body: { name } }),

  delete: (id: number) =>
    request<{ message: string }>('/departments/' + id, { method: 'DELETE' }),
};

// ──────────────────────────
// Employees API
// ──────────────────────────

export interface Employee {
  id: string;
  employeeId: string;
  name: string;
  email: string;
  department: string;
  departmentId: number;
  /** FK to the shifts catalog (null when the employee has no shift). */
  shiftId: number | null;
  /** Resolved shift name (joined from shifts). Empty when shiftId is null. */
  shift: string;
  trackingEnabled: boolean;
  trackingStatus: string;
  isOnline: boolean;
  clientVersion?: string;
  avatar: string;
  avatarColor: string;
  /** True when a row in the users table exists for this employee's employee_id.
   *  Projected server-side via an indexed EXISTS() so it costs O(1) per row. */
  hasUserLogin: boolean;
  /** True when an active face profile exists (enrollment complete). */
  faceEnrolled?: boolean;
  /** Where the employee came from: "" = created in Alpha, "ciis" = synced from CIIS.
   *  CIIS owns name, email and department for "ciis" rows (edits here are overwritten). */
  source?: string;
  /** Extra minutes granted for today ("Give extra time"), list endpoint only. */
  extraBeforeToday?: number;
  extraAfterToday?: number;
  createdAt: string;
  updatedAt: string;
}

export interface EmployeeListResponse {
  data: Employee[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface CreateEmployeePayload {
  name: string;
  email: string;
  departmentId: number;
  /** FK to the shifts catalog. null/undefined → "no shift". */
  shiftId?: number | null;
}

export interface UpdateEmployeePayload {
  name?: string;
  email?: string;
  departmentId?: number;
  /** FK to the shifts catalog. 0 / null / undefined → no change; pass `0`
   *  explicitly to clear an existing assignment (the service maps it to
   *  NULL on the DB). */
  shiftId?: number | null;
  trackingEnabled?: boolean;
  trackingStatus?: string;
  isOnline?: boolean;
}

export interface GenerateSecretResponse {
  secret: string;
  expiresIn: number;
}

export interface ImportEmployeeRow {
  employeeId: string;
  name: string;
  email: string;
  department: string;
  /** Spreadsheet column header. The server resolves the name to a
   *  shifts.id at import time; a blank cell falls back to "Day Shift". */
  shift?: string;
}

export interface ImportRowResult {
  rowIndex: number;
  employeeId: string;
  name: string;
  status: 'imported' | 'updated' | 'skipped';
  reason?: string;
}

export interface ImportEmployeesResponse {
  imported: number;
  updated: number;
  skipped: number;
  results: ImportRowResult[];
}

export interface EmployeeExportRow {
  employeeId: string;
  name: string;
  email: string;
  department: string;
  shift: string;
}

/** CIIS → Alpha employee sync status (GET /integration/ciis/status). */
export interface CiisSyncStatus {
  enabled: boolean;
  ciisEmployees: number;
  lastRunAt: string | null;
  lastStatus: '' | 'ok' | 'partial' | 'failed';
  lastError: string;
  lastCreated: number;
  lastUpdated: number;
  lastDeactivated: number;
  lastSkipped: number;
  lastSuccessfulAt: string | null;
  lastSkippedDetail: { sourceId: string; name: string; reason: string }[];
}

export const ciisSyncApi = {
  status: () => request<CiisSyncStatus>('/integration/ciis/status'),
};

// ─── PCs (machines registered by the DlpService at install) ──────────────────

export type MachineAssignmentStatus = 'pending' | 'created' | 'failed' | 'removing';

export interface MachineAssignment {
  employeeId: string;
  employeeName: string;
  windowsUser: string;
  windowsSid: string;
  status: MachineAssignmentStatus;
  lastError: string;
  updatedAt: string;
  /** Restrictions removed for this employee on this PC right now ("Remove restrictions", company admin). */
  trackingStopped: boolean;
  /** When they were removed (null while the restrictions are on). */
  trackingStoppedAt: string | null;
  /** Display name of the admin who removed them ('' while the restrictions are on). */
  trackingStoppedBy: string;
  /** When they come back on by themselves; null = until an admin re-adds them. */
  trackingStoppedUntil: string | null;
  /** The PC reports it has applied the removal (its pcStatus.trackingStopped lists this employee). */
  pcTrackingStopped: boolean;
}

/** One pair's outcome from POST /machines/bulk-assign. */
export interface BulkAssignOutcome {
  machineId: string;
  employeeId: string;
  status: 'assigned' | 'failed';
  windowsUser?: string;
  error?: string;
}
export interface BulkAssignResult {
  assigned: number;
  failed: number;
  results: BulkAssignOutcome[];
}

export interface Machine {
  id: string;
  machineId: string;
  hostname: string;
  ipAddresses: string[];
  macAddress: string;
  osName: string;
  osVersion: string;
  clientVersion: string;
  status: 'active' | 'disabled';
  online: boolean;
  /** Briefly offline because it is applying a tracker update (said goodbye "update"). */
  updating?: boolean;
  registeredAt: string;
  lastSeenAt: string;
  assignments: MachineAssignment[];
  hardware: MachineHardware;
  localAccounts: MachineLocalAccount[];
  pcStatus: MachinePcStatus;
  faceGate: boolean;
  /** No face at the camera for this many seconds → face lock screen. 0 = off. */
  awayLockSec: number;
  /** Webcam runs whenever an employee is signed in, not only in their shift. */
  webcamAlwaysOn: boolean;
  /** Where the PC stands — shown in alerts instead of the computer name. '' = not filled in. */
  seat: string;
  room: string;
  floor: string;
  adminAccount: string;
  adminProtect: boolean;
  adminStatus: string;
  lastPassword: { user: string; status: 'pending' | 'sent' | 'applied' | 'failed'; error: string; updatedAt: string } | null;
  /** Latest "Remove tracker" request for this PC. */
  /** user = 'local:<Windows account>' when an administrator removed it on the PC (Control Panel). */
  lastUninstall?: { user?: string; status: 'pending' | 'sent' | 'applied' | 'failed'; error: string; updatedAt: string } | null;
  /** The PC's tracker is 0.0.20 or newer and honours "Remove restrictions" per employee. */
  supportsTrackingStop: boolean;
}

export interface MachinePcStatus {
  userAtScreen?: string;
  userAtScreenIsEmployee?: boolean;
  trackers?: string[];
  updateInProgress?: boolean;
  lastAutoLogin?: string;
  faceGate?: string;
  /** Away lock's own status line from the tracker (e.g. "watching — employee at the PC"). */
  awayLock?: string;
  /** Why the PC is not blocking right now; '' = it is (PC 0.0.20+, missing on older PCs). */
  restrictionsPaused?: '' | 'admin_console' | 'tracking_stopped';
  /** Employees whose restrictions the PC has removed (applied) — PC 0.0.20+. */
  trackingStopped?: string[];
  /** Org desktop wallpaper on this PC (Settings → Runtime Policies) — PC 0.0.20+, missing on older PCs. */
  wallpaper?: {
    sha256?: string;
    state?: 'off' | 'downloading' | 'applying' | 'applied' | 'removing' | 'failed' | 'disabled_local';
    /** "applied/total" accounts, e.g. "4/5". */
    accounts?: string;
    error?: string;
  };
}

/** A Remote Tracker Removal request awaiting a second administrator (two-person approval). */
export interface RemovalRequest {
  id: string;
  machineUuid: string;
  hostname: string;
  requestedBy: string;
  requestedByName: string;
  reason: string;
  status: 'pending' | 'approved' | 'rejected' | 'cancelled';
  decidedBy: string;
  decidedByName: string;
  decidedAt?: string;
  createdAt: string;
  /** True when the signed-in admin is the requester (they cannot approve their own). */
  mine: boolean;
}

export interface MachineHardware {
  manufacturer?: string;
  model?: string;
  serial?: string;
  cpu?: string;
  cores?: number;
  ramMb?: number;
  diskGb?: number;
  diskFreeGb?: number;
  os?: string;
  osBuild?: string;
  /** Windows activation: true = activated, false = not activated. */
  windowsActivated?: boolean;
  /** Raw SoftwareLicensing LicenseStatus (1 = activated, 0 = not, 2/3/6 = grace, 5 = notify). */
  windowsLicenseStatus?: number;
  /** Full 25-char product key from the firmware (OEM machines). */
  productKey?: string;
  /** Last 5 characters of the installed product key. */
  productKeyPartial?: string;
  /** Secure Boot: true = on, false = off, null = legacy BIOS / unknown. */
  secureBoot?: boolean | null;
  tpmPresent?: boolean;
  tpmEnabled?: boolean;
  tpmVersion?: string;
  /** BitLocker: 'on' | 'off' (absent = not reported). */
  bitlocker?: string;
}

export interface MachineLocalAccount {
  name: string;
  sid: string;
  enabled: boolean;
  isAdmin: boolean;
  isBuiltinAdmin: boolean;
  alphaManaged: boolean;
  profilePath: string;
  lastUse: string;
}

/** PUT /machines/:id/assignments/:employeeId/tracking → the removal as it is in effect now. */
export interface MachineTrackingState {
  employeeId: string;
  trackingStopped: boolean;
  trackingStoppedAt: string | null;
  trackingStoppedBy: string;
  trackingStoppedUntil: string | null;
  /** false = it already was like that (no alert written, the PC was not woken). */
  changed: boolean;
}

// ─── DLP rule sets (per employee / per PC; nothing blocked by default) ─────────

export interface RuleSetApp {
  path: string;
  publisher: string;
  product: string;
  sha256: string;
}

export interface RuleSet {
  id: number;
  name: string;
  description: string;
  switches: Record<string, boolean>;
  allowHosts: string[];
  allowApps: RuleSetApp[];
  employeeCount: number;
  machineCount: number;
  updatedAt: string;
}

export type RuleSetInput = Pick<RuleSet, 'name' | 'description' | 'switches' | 'allowHosts' | 'allowApps'>;

export interface RuleSetAssignments {
  employees: { employeeId: string; name: string; department: string; ruleSetId: number | null }[];
  machines: { id: string; hostname: string; ipAddresses: string; ruleSetId: number | null }[];
}

export const ruleSetsApi = {
  list: () => request<{ ruleSets: RuleSet[]; switchKeys: string[] }>('/dlp/rule-sets'),
  create: (body: RuleSetInput) => request<{ id: number }>('/dlp/rule-sets', { method: 'POST', body }),
  update: (id: number, body: RuleSetInput) =>
    request<{ status: string }>('/dlp/rule-sets/' + id, { method: 'PUT', body }),
  remove: (id: number) => request<void>('/dlp/rule-sets/' + id, { method: 'DELETE' }),
  assignments: () => request<RuleSetAssignments>('/dlp/rule-set-assignments'),
  assignEmployee: (employeeId: string, ruleSetId: number | null) =>
    request<{ status: string }>('/dlp/rule-set-assignments/employee/' + encodeURIComponent(employeeId), {
      method: 'PUT',
      body: { ruleSetId },
    }),
  assignMachine: (machineId: string, ruleSetId: number | null) =>
    request<{ status: string }>('/dlp/rule-set-assignments/machine/' + machineId, {
      method: 'PUT',
      body: { ruleSetId },
    }),
};

export const machinesApi = {
  list: () => request<{ machines: Machine[] }>('/machines'),
  assign: (machineId: string, employeeId: string) =>
    request<{ status: string; windowsUser?: string }>('/machines/' + machineId + '/assignments', {
      method: 'POST',
      body: { employeeId },
    }),
  unassign: (machineId: string, employeeId: string) =>
    request<{ status: string }>('/machines/' + machineId + '/assignments/' + encodeURIComponent(employeeId), {
      method: 'DELETE',
    }),
  /** Assign many PC↔employee pairs at once (test setup). Each pair is reported independently. */
  bulkAssign: (pairs: { machineId: string; employeeId: string }[]) =>
    request<BulkAssignResult>('/machines/bulk-assign', { method: 'POST', body: { pairs } }),
  /**
   * A locked PC with no network shows an 8-digit request code. Returns the 6-digit answer the employee
   * types on the lock screen (company admin only; recorded with the admin's name).
   */
  offlineUnlockCode: (machineId: string, requestCode: string, lockId?: number) =>
    request<{ answer: string; pcName: string; requestCode: string }>(
      '/machines/' + encodeURIComponent(machineId) + '/offline-unlock-code',
      { method: 'POST', body: { requestCode, lockId: lockId ?? null } },
    ),
  remove: (machineId: string) =>
    request<void>('/machines/' + machineId, { method: 'DELETE' }),
  stopSiren: (machineId: string) =>
    request<{ status: string }>('/machines/' + machineId + '/stop-siren', { method: 'POST' }),
  stopSirenAll: () =>
    request<{ status: string; count: number }>('/machines/stop-siren-all', { method: 'POST' }),
  eventsTicket: () => request<{ ticket: string }>('/machines/events-ticket'),
  setFaceGate: (machineId: string, enabled: boolean) =>
    request<{ enabled: boolean }>('/machines/' + machineId + '/face-gate', { method: 'PUT', body: { enabled } }),
  setSettings: (machineId: string, settings: { awayLockSec?: number; webcamAlwaysOn?: boolean; seat?: string; room?: string; floor?: string }) =>
    request<{ ok: boolean }>('/machines/' + machineId + '/settings', { method: 'PUT', body: settings }),
  setAdmin: (machineId: string, account: string, protect: boolean) =>
    request<{ status: string }>('/machines/' + machineId + '/admin', { method: 'PUT', body: { account, protect } }),
  setPassword: (machineId: string, user: string, password: string) =>
    request<{ status: string }>('/machines/' + machineId + '/admin-password', {
      method: 'POST',
      body: { user, password },
    }),
  /** "Remove tracker": opens a removal REQUEST that a second administrator must approve. */
  uninstall: (machineId: string, reason?: string) =>
    request<{ status: 'pending_approval' | 'already_requested' | 'already_queued' }>(
      '/machines/' + machineId + '/uninstall', { method: 'POST', body: { reason: reason ?? '' } }),
  /** Removal requests awaiting (or past) a second administrator's decision. */
  removalRequests: (status: 'pending' | 'all' = 'pending') =>
    request<{ requests: RemovalRequest[] }>('/machines/removal-requests', { params: { status } }),
  approveRemoval: (reqId: string) =>
    request<{ status: string }>('/machines/removal-requests/' + reqId + '/approve', { method: 'POST' }),
  rejectRemoval: (reqId: string) =>
    request<{ status: string }>('/machines/removal-requests/' + reqId + '/reject', { method: 'POST' }),
  cancelRemoval: (reqId: string) =>
    request<{ status: string }>('/machines/removal-requests/' + reqId + '/cancel', { method: 'POST' }),
  /**
   * Change the PC's Windows computer name and/or static IP (OS-deployed PCs only). The tracker
   * applies it within seconds — a rename reboots the PC after ~45 s. Send staticIp:'' for DHCP.
   * applied: 'queued' = pushed to the PC now; 'saved_only' = kept for later (tracker offline).
   */
  updateIdentity: (machineId: string, body: { hostname?: string; staticIp?: string; gateway?: string; swap?: boolean }) =>
    request<{ ok: boolean; applied?: 'queued' | 'saved_only'; detail?: string; swappedWith?: string }>(
      '/machines/' + machineId + '/identity', { method: 'PATCH', body },
    ),
  /** Exchange this PC's IP with another PC's — each takes the other's address. */
  swapIp: (machineId: string, otherId: string) =>
    request<{ ok: boolean; applied?: 'queued'; thisIp?: string; otherIp?: string }>(
      '/machines/' + machineId + '/swap-ip', { method: 'POST', body: { otherId } },
    ),
  /**
   * "Remove restrictions" (stopped: true) / "Re-add restrictions" (stopped: false) for ONE employee
   * on ONE PC (company admin only). minutes 15..1440 = they come back on by themselves after that;
   * left out = until an admin re-adds them.
   */
  setTracking: (machineId: string, employeeId: string, body: { stopped: boolean; minutes?: number }) =>
    request<MachineTrackingState>(
      '/machines/' + machineId + '/assignments/' + encodeURIComponent(employeeId) + '/tracking',
      { method: 'PUT', body },
    ),
  /**
   * One-time sign-in password for ONE employee on ONE PC (company admin only; Face Gate PCs).
   * The employee presses F2 on the gate screen and types their user name + this password.
   * Shown once: the server keeps only a hash. minutes 5..60 (default 10).
   */
  issueGateOtp: (machineId: string, employeeId: string, minutes?: number) =>
    request<GateOtp>(
      '/machines/' + machineId + '/assignments/' + encodeURIComponent(employeeId) + '/gate-otp',
      { method: 'POST', body: minutes ? { minutes } : {} },
    ),
};

/** What a User Logs row is about. */
export type UserLogKind = 'session' | 'app' | 'web' | 'file' | 'alert' | 'face' | 'lock';

/** One event of one employee (GET /user-logs). */
export interface UserLogEntry {
  kind: UserLogKind;
  id: string;
  /** When it happened. */
  at: string;
  /** When the program / page was closed; null for instant events or while still open. */
  endedAt: string | null;
  /** session: power_on, screen_lock…; app: app_opened; web: web_page | download; alert: the alert type; face: face_verified… */
  type: string;
  title: string;
  detail: string;
  /** Alerts only: critical | high | medium | low. */
  severity: string;
  machineId: string;
  /** Employee code the event was recorded for (e.g. CIIS-0017). */
  employeeId: string;
}

/** One PC of the PC Journey picker; all ids the PC is known under (console + tracker). */
export interface UserLogPC {
  hostname: string;
  machineIds: string[];
  ip: string;
  room: string;
  seat: string;
  lastSeenAt: string | null;
}

export const userLogsApi = {
  /** Everything one employee did, newest first. Paged by cursor ('' = no more rows). */
  list: (params: { employeeId?: string; machineIds?: string; from?: string; to?: string; kinds?: string; q?: string; cursor?: string; limit?: number }) =>
    request<{ data: UserLogEntry[]; nextCursor: string; kinds: UserLogKind[] }>('/user-logs', { params }),
  /** PCs for the PC Journey picker. */
  pcs: () => request<{ data: UserLogPC[] }>('/user-logs/pcs'),
};

/** Answer of machinesApi.issueGateOtp. */
export interface GateOtp {
  /** The password as it should be read out, e.g. "1234 5678". */
  code: string;
  expiresAt: string;
  minutes: number;
  employeeId: string;
  windowsUser: string;
}

export const employeesApi = {
  list: (params?: { page?: number; perPage?: number; search?: string; department?: string; role?: string; status?: string }) =>
    request<EmployeeListResponse>('/employees', { params: params as Record<string, string | number | undefined> }),

  get: (id: string) => request<Employee>('/employees/' + id),

  // Aggregate machine picture: latest hardware, storage, network, installed apps/packages,
  // peripherals, permission checks, app status and activity stats.
  // `deviceId` is the device's machine id — it scopes every device-level surface to that
  // machine; omitted means the employee-wide aggregate ("all machines").
  detail: (id: string, deviceId?: string) =>
    request<EmployeeDetail>('/employees/' + id + '/detail', {
      params: deviceId ? { deviceId } : undefined,
    }),

  // Temporarily pause DLP lockdown on one machine (default server-side duration when omitted).
  pauseLockdown: (employeeUuid: string, machineId: string, minutes?: number) =>
    request<PauseLockdownResponse>(
      '/employees/' + employeeUuid + '/machines/' + encodeURIComponent(machineId) + '/lockdown-pause',
      { method: 'POST', body: minutes != null ? { minutes } : {} },
    ),

  create: (data: CreateEmployeePayload) =>
    request<Employee>('/employees', { method: 'POST', body: data }),

  update: (id: string, data: UpdateEmployeePayload) =>
    request<Employee>('/employees/' + id, { method: 'PUT', body: data }),

  delete: (id: string) =>
    request<{ message: string }>('/employees/' + id, { method: 'DELETE' }),

  generateSecret: (id: string) =>
    request<GenerateSecretResponse>('/employees/' + id + '/generate-secret', { method: 'POST' }),

  // Bulk Excel import — the server get-or-creates departments by name and upserts
  // each row by its exact employee_id from the spreadsheet.
  import: (rows: ImportEmployeeRow[]) =>
    request<ImportEmployeesResponse>('/employees/import', { method: 'POST', body: { employees: rows } }),

  // All non-deleted employees as flat rows for the Excel download.
  export: () => request<EmployeeExportRow[]>('/employees/export'),

  // Face enrollment (original images → server job; embeddings via FaceWorker).
  createFaceEnrollment: (id: string, form: FormData) =>
    requestFormData<FaceEnrollmentCreateResponse>('/employees/' + id + '/face-enrollment', form),

  retryFaceEnrollment: (id: string, jobId: string, form: FormData) =>
    requestFormData<FaceEnrollmentJobResponse>(
      '/employees/' + id + '/face-enrollment/' + jobId + '/retry',
      form,
    ),

  getFaceEnrollmentJob: (id: string, jobId: string) =>
    request<FaceEnrollmentJobResponse>('/employees/' + id + '/face-enrollment/' + jobId),

  getFaceProfileSamples: (id: string) =>
    request<FaceProfileSamplesResponse>('/employees/' + id + '/face-profile/samples'),

  /** "Validate & embed now": the face worker checks every image of the job again and rebuilds
   *  the face prints. Throws with status 503 when it is queued but the worker is not running. */
  reprocessFaceEnrollment: (id: string, jobId: string) =>
    request<{ queued: boolean; worker: FaceWorkerStatus }>(
      '/employees/' + id + '/face-enrollment/' + jobId + '/reprocess',
      { method: 'POST' },
    ),

  /** Is face_worker reachable from the API (and is the embedding model loaded)? */
  faceWorkerStatus: () => request<FaceWorkerStatus>('/face-worker/status'),

  getFaceProfile: (id: string) =>
    request<FaceProfile>('/employees/' + id + '/face-profile'),

  /** Face prints (embeddings) of the active profile: details + similarity, never the vectors. */
  getFaceEmbeddings: (id: string) =>
    request<FaceEmbeddingsSummary>('/employees/' + id + '/face-profile/embeddings'),
  /** Change the pose label of one face print (the PCs re-download the prints). */
  setFaceEmbeddingPose: (id: string, embeddingId: string, poseId: string) =>
    request<{ status: string }>('/employees/' + id + '/face-profile/embeddings/' + embeddingId, {
      method: 'PATCH',
      body: { poseId },
    }),
  /** Delete one face print and its photo (refused for the last one). */
  deleteFaceEmbedding: (id: string, embeddingId: string) =>
    request<{ status: string }>('/employees/' + id + '/face-profile/embeddings/' + embeddingId, { method: 'DELETE' }),

  revokeFaceProfile: (id: string) =>
    request<{
      revoked: boolean;
      deletedEmbeddings: number;
      deletedImages: number;
      deletedJobs?: number;
      deletedProfiles?: number;
    }>('/employees/' + id + '/face-profile', { method: 'DELETE' }),

  /** Same-origin image path for an enrollment sample (cookies via rewrite). */
  faceSampleImagePath: (employeeId: string, sampleId: string) =>
    '/api/v1/employees/' + employeeId + '/face-enrollment/samples/' + sampleId + '/image',
};

export interface FaceEnrollmentJob {
  id: string;
  employeeId: string;
  profileId?: string;
  status: 'pending' | 'processing' | 'succeeded' | 'failed' | 'needs_more_samples' | string;
  attemptCount: number;
  errorCode?: string;
  errorMessage?: string;
  sampleCount?: number;
  processedSamples?: number;
  rejectedSamples?: number;
  createdAt: string;
  finishedAt?: string;
}

export interface FaceEnrollmentSample {
  id: string;
  jobId: string;
  employeeId?: string;
  poseId: string;
  contentType: string;
  byteSize: number;
  qualityScore: number;
  clientSampleId?: string;
  processStatus?: 'uploaded' | 'processing' | 'validated' | 'embedded' | 'rejected' | string;
  rejectReason?: string;
  faceCount?: number;
  imageUrl?: string;
  createdAt?: string;
}

export interface FaceProfile {
  id: string;
  employeeId: string;
  status: string;
  profileVersion: number;
  enrollmentVersion: number;
  modelId: string;
  modelVersion: string;
  preprocessVersion: string;
  embeddingDims: number;
  activatedAt?: string;
  revokedAt?: string;
  lastError?: string;
  embeddingCount?: number;
}

export interface FaceEnrollmentCreateResponse {
  job: FaceEnrollmentJob;
  profile: FaceProfile;
  samples: FaceEnrollmentSample[];
}

export interface FaceEnrollmentJobResponse {
  job: FaceEnrollmentJob;
  samples: FaceEnrollmentSample[];
}

export interface FaceEmbeddingView {
  id: string;
  sampleId: string;
  poseId: string;
  qualityScore: number;
  modelId: string;
  modelVersion: string;
  embeddingDims: number;
  createdAt: string;
  /** Mean / lowest cosine similarity to the employee's other embeddings. */
  avgSimilarity: number;
  minSimilarity: number;
}

export interface FaceEmbeddingsSummary {
  employeeId: string;
  profileId: string;
  profileStatus: string;
  modelId: string;
  embeddingDims: number;
  count: number;
  embeddings: FaceEmbeddingView[];
  /** Pairwise cosine similarity matrix (rows/cols in `embeddings` order). */
  similarity: number[][];
  meanSimilarity: number;
  minSimilarity: number;
  maxSimilarity: number;
}

export interface FaceWorkerStatus {
  configured: boolean;
  online: boolean;
  /** buffalo_l loaded — without it images are only checked, not turned into face prints. */
  embedder: boolean;
  modelVersion?: string;
  error?: string;
}

export interface FaceProfileSamplesResponse {
  job?: FaceEnrollmentJob;
  samples: FaceEnrollmentSample[];
}

// ──────────────────────────
// Shifts API (relational CRUD)
// ──────────────────────────

export interface Shift {
  id: number;
  name: string;
  /** "HH:MM" 24-hour time. */
  startTime: string;
  endTime: string;
  /** Comma-separated weekday short names (e.g. "Mon,Tue,Wed,Thu,Fri"). */
  workingDays: string;
  /** IANA timezone used to interpret shift hours (e.g. "Asia/Karachi"). */
  timezone: string;
  graceMinutes: number;
  overtimeHours: number;
  description: string;
  employeeCount: number;
  createdAt: string;
  updatedAt: string;
}

export interface ShiftListResponse {
  data: Shift[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface ShiftAllResponse {
  shifts: Shift[];
  total: number;
}

export interface CreateShiftPayload {
  name: string;
  startTime: string;
  endTime: string;
  workingDays: string;
  timezone: string;
  graceMinutes: number;
  overtimeHours: number;
  description?: string;
}

export const shiftsApi = {
  /** Paginated, searchable list (admin /shifts page). */
  list: (params?: { page?: number; perPage?: number; search?: string }) =>
    request<ShiftListResponse>('/shifts', { params: params as Record<string, string | number | undefined> }),

  /** Unpaged list of every non-deleted shift — used by dropdowns. */
  listAll: () => request<ShiftAllResponse>('/shifts/all'),

  create: (data: CreateShiftPayload) =>
    request<Shift>('/shifts', { method: 'POST', body: data }),

  update: (id: number, data: CreateShiftPayload) =>
    request<Shift>('/shifts/' + id, { method: 'PUT', body: data }),

  delete: (id: number) =>
    request<{ message: string }>('/shifts/' + id, { method: 'DELETE' }),
};

// ──────────────────────────
// Employee Detail API (machine picture for the user detail page)
// ──────────────────────────

export interface DeviceHardwareDetail {
  id: string;
  macAddress: string;
  hostname: string;
  osName: string;
  osVersion: string;
  cpuModel: string;
  cpuCores: number;
  ramTotalMb: number;
  storageDevices: string;
  gpuModel: string;
  gpuVramMb: number;
  collectedAt: string;
  syncedAt?: string;
}

/** One of an employee's registered desktop devices (employee_machines).
 *  Used by the device-specs page dropdown when an employee has multiple machines.
 *
 *  `status` / `firstTrackAt` / `lastTrackAt` come from the canonical
 *  `employee_machines` lifecycle registry (server migration 049): one row per
 *  physical machine, deduplicated even though the auth-token registry
 *  (`employee_devices`) may hold several revoked rows for the same machine.
 *  `isActiveDevice` mirrors `status === 'active'` (the lifecycle row is
 *  authoritative for "is this machine current"). */
export interface EmployeeDevice {
  id: string;
  employeeId: string;
  machineId: string;
  platform: string;
  clientVersion: string;
  deviceName: string;
  /** Most recent hostname the machine itself reported (may be empty for legacy rows). */
  hostname: string;
  /** ISO timestamp — when the device last checked in. */
  lastSeenAt: string;
  /** Whether this device registration has been revoked by an admin. */
  revokedAt: string | null;
  /** True while the machine's lifecycle status is 'active'. */
  isActiveDevice: boolean;
  /** When the device was revoked (null when still active). */
  removeAt: string | null;
  /** Machine lifecycle status from `employee_machines`: 'active' | 'old'. */
  status: 'active' | 'old';
  /** ISO timestamp — when this machine was first tracked. */
  firstTrackAt: string;
  /** ISO timestamp — when this machine last reported (advances on every sync). */
  lastTrackAt: string;
  /** Set when an admin removed this device and the client still owes a local wipe. */
  wipeRequestedAt?: string | null;
}

/** Result of POST /employees/:id/machines/:machineId/lockdown-pause. */
export interface PauseLockdownResponse {
  machineId: string;
  lockdownPausedUntil: string;
}

/** Result of POST /employees/:id/devices/remove ("Remove current device"). */
export interface RemoveEmployeeDeviceResponse {
  revokedDevices: number;
  closedSessions: number;
  closedItems: number;
  trackingStatus: string;
}

export interface StorageDeviceDetail {
  id: string;
  deviceType: string;
  model: string;
  capacityMb: number;
  createdAt: string;
}

export interface NetworkInfoDetail {
  id: string;
  employeeId: string;
  publicIp: string;
  privateIp: string;
  macAddress: string;
  networkInterfaceName: string;
  collectedAt: string;
  syncedAt?: string;
}

export interface InstalledApplicationDetail {
  id: string;
  appName: string;
  binaryName?: string;
  version: string;
  publisher: string;
  installPath: string;
  installDate?: string;
  isBrowser: boolean;
  categories?: string;
  desktopId?: string;
  firstSeenAt: string;
  lastSeenAt: string;
}

export interface InstalledPackageDetail {
  id: string;
  packageName: string;
  version: string;
  category: string;
  sourceManager: string;
  installPath: string;
  publisher: string;
  description: string;
  firstSeenAt: string;
  lastSeenAt: string;
}

export interface HardwareDeviceDetail {
  id: string;
  deviceClass: string;
  vendor: string;
  product: string;
  serial: string;
  busPath?: string;
  pluggedAt: string;
  unpluggedAt?: string;
}

export interface PermissionStatusDetail {
  checkId: string;
  sessionId: string;
  sessionType: string;
  platform: string;
  checkedAt: string;
  method: string;
  works: boolean;
  details: string;
}

export interface EmployeeActivityStats {
  totalSessions: number;
  openSessions: number;
  totalItems: number;
  lastActivityAt?: string;
}

export interface EmployeeDetail {
  employee: Employee;
  deviceHardware?: DeviceHardwareDetail;
  storageDevices: StorageDeviceDetail[];
  networkInfo?: NetworkInfoDetail;
  applications: InstalledApplicationDetail[];
  packages: InstalledPackageDetail[];
  hardwareDevices: HardwareDeviceDetail[];
  appStatus: Record<string, string>;
  permissions: PermissionStatusDetail[];
  stats: EmployeeActivityStats;
  /** All registered devices for this employee (employee_devices).
   *  Used by the device-specs page to offer a dropdown when multiple exist. */
  devices: EmployeeDevice[];
}

// ──────────────────────────
// Employee Auth API (for desktop client)
// ──────────────────────────

export interface EmployeeLoginRequest {
  employeeId: string;
  secretKey: string;
}

export interface EmployeeLoginResponse {
  employee: Employee;
  token: string;
}

export const employeeAuthApi = {
  login: (data: EmployeeLoginRequest) =>
    request<EmployeeLoginResponse>('/auth/employee-login', { method: 'POST', body: data }),
};

// ──────────────────────────
// App Sessions API (replaces Activity Logs)
// ──────────────────────────

export interface AppSession {
  id: string;
  employeeId: string;
  processName: string;
  appDisplayName: string;
  startedAt: string;
  endedAt?: string;
  machineId: string;
  sessionId: string;
  platform: string;
  processId?: number;
  parentProcessId?: number;
  groupedBy?: string;
  contextLabel?: string;
  foregroundSeconds?: number;
  backgroundSeconds?: number;
  syncedAt?: string;
  // 4-state lifecycle (2026-09-02 + OFFLINE 2026-09-02). The server
  // sweeper (server/internal/jobs/session_lifecycle_sweep.go) transitions
  // ACTIVE → OFFLINE → STALE → CLOSED per machine_id based on whether any
  // row for that machine has a recent lastSyncAt. Only CLOSED is terminal
  // — a live client re-uploading with no endedAt promotes OFFLINE/STALE
  // back to ACTIVE; a CLOSED row stays CLOSED. Status defaults to ACTIVE
  // when the field is absent (pre-031 rows).
  status?: 'ACTIVE' | 'OFFLINE' | 'STALE' | 'CLOSED' | string;
  lastActivityAt?: string;
  lastSyncAt?: string;
}

export interface AppSessionListResponse {
  data: AppSession[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface AppUsageRow {
  appDisplayName: string;
  processName: string;
  sessionCount: number;
  firstOpenedAt: string;
  lastClosedAt: string;
  totalDurationSeconds: number;
  hasOpenSession: boolean;
  lastActiveAt: string;
}

export interface AppUsageListResponse {
  data: AppUsageRow[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
  totalDurationSeconds: number;
  totalSessionCount: number;
  openSessionCount: number;
}

export const appSessionsApi = {
  list: (params?: {
    page?: number; perPage?: number; employeeId?: string; search?: string; platform?: string;
    dateFrom?: string; dateTo?: string;
  }) =>
    request<AppSessionListResponse>('/app-sessions', { params: params as Record<string, string | number | undefined> }),
  /**
   * Per-app aggregate for the "App Usage" page. The page renders
   * the server-calculated `totalDurationSeconds` for the Duration cell.
   * It is the sum of each effective session duration, so inactive gaps
   * between separate sessions are not counted.
   */
  usage: (params?: {
    page?: number; perPage?: number; employeeId?: string; search?: string; platform?: string;
    dateFrom?: string; dateTo?: string;
  }) =>
    request<AppUsageListResponse>('/app-sessions/usage', { params: params as Record<string, string | number | undefined> }),
  /**
   * Per-app session list — fired when the user expands a row on
   * /employee-journey/apps to see every individual session. The
   * (appDisplayName, processName) pair is the same GROUP BY key the
   * aggregate uses, so the result is consistent with the parent row's
   * sessionCount. Paginated server-side (page/perPage) so a heavy
   * user (e.g. 200 chrome opens/week) doesn't ship every row up
   * front. The page re-keys the call when the date filter changes
   * (dateFrom/dateTo are part of the React Query key).
   */
  usageSessions: (params: {
    appDisplayName: string;
    processName: string;
    page?: number;
    perPage?: number;
    employeeId?: string;
    dateFrom?: string;
    dateTo?: string;
  }) =>
    request<AppSessionListResponse>('/app-sessions/usage/sessions', {
      params: params as Record<string, string | number | undefined>,
    }),
};

export interface AppItem {
  id: string;
  employeeId: string;
  appSessionId: string;
  parentItemId?: string;
  itemType: string;
  title: string;
  identifier: string;
  url?: string;
  domain?: string;
  openedAt: string;
  closedAt?: string;
  processId?: number;
  objectType?: string;
  action?: string;
  journeyId?: string;
  sequence?: number;
  previousPath?: string;
  currentPath?: string;
  windowId?: number;
  tabId?: number;
  metadataJson?: string;
  browserName?: string;
  syncedAt?: string;
}

export interface AppItemListResponse {
  data: AppItem[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface WebUsageRow {
  domain: string;
  visitCount: number;
  totalDurationSeconds: number;
  lastVisitedAt: string;
  firstVisitedAt: string;
}

export interface WebUsageListResponse {
  data: WebUsageRow[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
  totalDurationSeconds: number;
  totalVisitCount: number;
}

export const appItemsApi = {
  list: (params?: {
    page?: number; perPage?: number; employeeId?: string; appSessionId?: string; itemType?: string;
    domain?: string; search?: string;
    dateFrom?: string; dateTo?: string;
  }) =>
    request<AppItemListResponse>('/app-items', { params: params as Record<string, string | number | undefined> }),
  /**
   * Per-domain aggregate for the "Web Activity" page. Visits and Duration
   * are computed server-side over the full filtered set so infinite-scroll
   * page loads never inflate the parent row totals.
   */
  usage: (params?: {
    page?: number; perPage?: number; employeeId?: string; itemType?: string; search?: string;
    dateFrom?: string; dateTo?: string;
  }) =>
    request<WebUsageListResponse>('/app-items/usage', { params: params as Record<string, string | number | undefined> }),
};

// ──────────────────────────
// Monitoring Configuration API
// (types, categories, and app/site classification)
// ──────────────────────────

export type MonitoringCategoryKind = 'application' | 'website' | 'both';

export interface MonitoringType {
  id: number;
  name: string;
  color: string;
  description: string;
}

export interface MonitoringCategory {
  id: number;
  name: string;
  kind: MonitoringCategoryKind;
}

export interface MonitoredApp {
  id: string;
  appName: string;
  binaryName: string;
  categories: string;
  isBrowser: boolean;
  typeId?: number;
  typeName: string;
  typeColor: string;
  categoryId?: number;
  categoryName: string;
  /** > 0 when the server holds an icon (unix seconds of last change — cache-buster). */
  iconVersion?: number;
}

export interface MonitoredSite {
  id: number;
  domain: string;
  typeId?: number;
  typeName: string;
  typeColor: string;
  categoryId?: number;
  categoryName: string;
}

export interface MonitoredAppListResponse {
  data: MonitoredApp[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface MonitoredSiteListResponse {
  data: MonitoredSite[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface MonitoringTypePayload {
  name: string;
  color?: string;
  description?: string;
}

export interface MonitoringCategoryPayload {
  name: string;
  kind: MonitoringCategoryKind;
}

export interface ClassificationPayload {
  typeId?: number | null;
  categoryId?: number | null;
}

export const monitoringApi = {
  types: {
    list: () =>
      request<{ types: MonitoringType[]; total: number }>('/monitoring/types'),

    create: (data: MonitoringTypePayload) =>
      request<MonitoringType>('/monitoring/types', { method: 'POST', body: data }),

    update: (id: number, data: MonitoringTypePayload) =>
      request<MonitoringType>('/monitoring/types/' + id, { method: 'PUT', body: data }),

    delete: (id: number) =>
      request<{ message: string }>('/monitoring/types/' + id, { method: 'DELETE' }),
  },

  categories: {
    list: (kind?: MonitoringCategoryKind) =>
      request<{ categories: MonitoringCategory[]; total: number }>('/monitoring/categories', { params: { kind } }),

    create: (data: MonitoringCategoryPayload) =>
      request<MonitoringCategory>('/monitoring/categories', { method: 'POST', body: data }),

    update: (id: number, data: MonitoringCategoryPayload) =>
      request<MonitoringCategory>('/monitoring/categories/' + id, { method: 'PUT', body: data }),

    delete: (id: number) =>
      request<{ message: string }>('/monitoring/categories/' + id, { method: 'DELETE' }),
  },

  apps: {
    list: (params?: {
      search?: string; typeId?: number; categoryId?: number; unclassified?: boolean;
      /** 'windows' hides Linux/macOS catalog rows. */
      os?: 'windows';
      page?: number; perPage?: number;
    }) =>
      request<MonitoredAppListResponse>('/monitoring/apps', { params: params as Record<string, string | number | boolean | undefined> }),

    /** PNG icon URL for a catalog app (cookie-authenticated; same-site proxy). */
    iconSrc: (id: string, version?: number) =>
      `${API_BASE}/monitoring/apps/${encodeURIComponent(id)}/icon${version ? `?v=${version}` : ''}`,

    classify: (id: string, data: ClassificationPayload) =>
      request<{ message: string }>('/monitoring/apps/' + id, { method: 'PATCH', body: data }),
  },

  websites: {
    list: (params?: {
      search?: string; typeId?: number; categoryId?: number; unclassified?: boolean;
      page?: number; perPage?: number;
    }) =>
      request<MonitoredSiteListResponse>('/monitoring/websites', { params: params as Record<string, string | number | boolean | undefined> }),

    classify: (id: number, data: ClassificationPayload) =>
      request<{ message: string }>('/monitoring/websites/' + id, { method: 'PATCH', body: data }),

    create: (data: { domain: string; typeId?: number | null; categoryId?: number | null }) =>
      request<MonitoredSite>('/monitoring/websites', { method: 'POST', body: data }),
  },
};

// ──────────────────────────
// RBAC API (roles + module/submodule catalog)
// ──────────────────────────

export interface SubmoduleNode {
  id: number;
  moduleId: number;
  key: string;
  name: string;
  routePath: string;
}

export interface ModuleNode {
  id: number;
  key: string;
  name: string;
  sortOrder: number;
  submodules: SubmoduleNode[];
}

export interface ModuleTreeResponse {
  modules: ModuleNode[];
  total: number;
}

export interface Role {
  id: number;
  name: string;
  description: string;
  isSystem: boolean;
  userCount: number;
  submoduleIds: number[];
  permissions: string[];
}

export interface RoleListResponse {
  roles: Role[];
  total: number;
}

export interface CreateRolePayload {
  name: string;
  description?: string;
  submoduleIds?: number[];
}

export interface UpdateRolePayload {
  name?: string;
  description?: string;
  submoduleIds?: number[];
}

export const modulesApi = {
  tree: () => request<ModuleTreeResponse>('/modules'),
};

export const rolesApi = {
  list: () => request<RoleListResponse>('/roles'),

  create: (data: CreateRolePayload) =>
    request<Role>('/roles', { method: 'POST', body: data }),

  update: (id: number, data: UpdateRolePayload) =>
    request<Role>('/roles/' + id, { method: 'PUT', body: data }),

  delete: (id: number) =>
    request<{ message: string }>('/roles/' + id, { method: 'DELETE' }),
};

// ──────────────────────────
// Users API (web-dashboard login accounts)
// ──────────────────────────

export interface User {
  id: string;
  employeeId: string;
  name: string;
  email: string;
  roleId: number;
  role: string;
  shift: string;
  trackingEnabled: boolean;
  trackingStatus: string;
  /** Account status: 'active' | 'suspended'. Suspended users cannot sign in. */
  status: string;
  isOnline: boolean;
  avatar: string;
  avatarColor: string;
  createdAt: string;
  updatedAt: string;
}

export interface UserListResponse {
  data: User[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface CreateUserPayload {
  name: string;
  email: string;
  password?: string;
  employeeId?: string;
  roleId: number;
  shift?: string;
}

export interface UpdateUserPayload {
  name?: string;
  email?: string;
  password?: string;
  roleId?: number;
  shift?: string;
  status?: 'active' | 'suspended';
}

export const usersApi = {
  list: (params?: {
    page?: number;
    perPage?: number;
    search?: string;
    roleId?: number;
    /** Filters users.tracking_status ("tracked" | "untracked"). */
    status?: string;
    /** Filters the ACCOUNT status ("active" | "suspended"). */
    accountStatus?: 'active' | 'suspended';
  }) =>
    request<UserListResponse>('/users', { params: params as Record<string, string | number | undefined> }),

  get: (id: string) => request<User>('/users/' + id),

  create: (data: CreateUserPayload) =>
    request<User>('/users', { method: 'POST', body: data }),

  update: (id: string, data: UpdateUserPayload) =>
    request<User>('/users/' + id, { method: 'PUT', body: data }),

  delete: (id: string) =>
    request<{ message: string }>('/users/' + id, { method: 'DELETE' }),
};

// ──────────────────────────
// Time & Attendance API
// ──────────────────────────

export type AttendanceStatus =
  | 'present'
  | 'late'
  | 'absent'
  | 'half_day'
  | 'off_shift'
  | 'replaced'
  | 'unknown';

export interface AttendanceRecord {
  employeeId: string;
  workDate: string;
  timezone?: string;
  firstActiveAt?: string | null;
  lastActiveAt?: string | null;
  activeSeconds: number;
  idleSeconds: number;
  offShiftSeconds: number;
  status: AttendanceStatus;
  lateMinutes: number;
  /** "face_verified" when firstActiveAt is the first successful face verification. */
  arrivalSource?: 'face_verified' | 'activity';
  verifiedArrivalAt?: string | null;
  /** Only when the day has extra shifts or a replacement. */
  shifts?: AttendanceShift[];
}

export interface AttendanceShift {
  name: string;
  start: string;
  end: string;
  kind: 'own' | 'extra' | 'replacement';
  /** false = someone else covered this shift (replacedBy…). */
  active: boolean;
  machine?: string;
  replacesEmployeeId?: string;
  replacesEmployeeName?: string;
  replacedByEmployeeId?: string;
  replacedByName?: string;
}

export interface AttendanceRangeResponse {
  data: AttendanceRecord[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export type HolidayStatus = 'pending' | 'approved' | 'rejected';

export interface Holiday {
  id: number;
  date: string;
  label: string;
  status: HolidayStatus;
}

export interface HolidayListResponse {
  data: Holiday[];
  total: number;
}

export interface HolidayInput {
  date: string;
  label: string;
  status: HolidayStatus;
}

export const attendanceApi = {
  today: (employeeId: string) =>
    request<AttendanceRecord>('/attendance/today', { params: { employeeId } }),

  range: (params: {
    employeeId: string;
    from: string;
    to: string;
    page?: number;
    perPage?: number;
  }) =>
    request<AttendanceRangeResponse>('/attendance/range', {
      params: params as Record<string, string | number | undefined>,
    }),

  /** Convenience wrapper: one employee, one calendar day. */
  day: (employeeId: string, date: string) =>
    request<AttendanceRangeResponse>('/attendance/range', {
      params: { employeeId, from: date, to: date, page: 1, perPage: 1 },
    }).then(r => r.data[0] ?? null),

  events: (employeeId: string, date: string) =>
    request<DaySessionEventsResponse>('/attendance/events', {
      params: { employeeId, date },
    }),
};

export interface SessionEventRow {
  id: string;
  employeeId: string;
  eventType: string;
  osUsername: string;
  eventAt: string;
  count: number;
  firstAt: string;
  lastAt: string;
  syncedAt?: string | null;
}

export interface DaySessionEventsResponse {
  employeeId: string;
  workDate: string;
  timezone: string;
  data: SessionEventRow[];
  total: number;
}

// ── Give extra time (per employee, minutes before shift start / after shift end) ──
export interface ShiftExtension {
  id: number;
  employeeId: string;
  startDate: string; // YYYY-MM-DD
  endDate: string;   // YYYY-MM-DD
  beforeMinutes: number;
  afterMinutes: number;
  /** Shift the "before" minutes were attached to at grant time ("" = none / earliest shift that day). */
  beforeShiftName?: string;
  /** Shift the "after" minutes were attached to at grant time ("" = none / latest shift that day). */
  afterShiftName?: string;
  reason: string;
  createdBy: string;
  createdAt: string;
}

export interface ShiftExtensionInput {
  employeeId: string;
  startDate: string;
  endDate?: string;
  beforeMinutes: number;
  afterMinutes: number;
  reason?: string;
}

/** Extra shift for one employee on one PC (optionally replacing another employee there). */
export interface ShiftAssignment {
  id: string;
  employeeId: string;
  employeeName: string;
  shiftId: number;
  shiftName: string;
  startTime: string;
  endTime: string;
  workingDays: string;
  machineId: string;
  machineName: string;
  startDate: string;
  endDate: string | null;
  replacesEmployeeId?: string;
  replacesEmployeeName?: string;
  reason: string;
  createdBy: string;
  createdAt: string;
  /** True when the asked employee is the one being replaced (someone covers their shift). */
  covering: boolean;
}

export interface ShiftAssignmentInput {
  employeeId: string;
  shiftId: number;
  /** Optional: empty = the server applies the shift on EVERY PC the employee is assigned to. */
  machineId?: string;
  startDate: string;
  endDate?: string;
  replacesEmployeeId?: string;
  reason?: string;
}

export interface ShiftAssignmentList {
  mainShift: { shiftId: number; shiftName: string; startTime: string; endTime: string; workingDays: string } | null;
  data: ShiftAssignment[];
}

export const shiftAssignmentsApi = {
  /** Main shift + current/upcoming extra shifts + shifts others cover for this employee. */
  list: (employeeId: string) => request<ShiftAssignmentList>('/shift-assignments', { params: { employeeId } }),
  /** 409 with a readable message when a PC / overlap rule is broken. */
  create: (data: ShiftAssignmentInput) =>
    request<ShiftAssignment>('/shift-assignments', { method: 'POST', body: data }),
  delete: (id: string) => request<{ message: string }>(`/shift-assignments/${id}`, { method: 'DELETE' }),
};

export const shiftExtensionsApi = {
  /** Current + upcoming grants for one employee (EMP-… business id). */
  list: (employeeId: string) =>
    request<{ data: ShiftExtension[] }>('/shift-extensions', { params: { employeeId } }),

  create: (data: ShiftExtensionInput) =>
    request<ShiftExtension>('/shift-extensions', { method: 'POST', body: data }),

  delete: (id: number) =>
    request<{ message: string }>(`/shift-extensions/${id}`, { method: 'DELETE' }),
};

export const holidaysApi = {
  list: () => request<HolidayListResponse>('/holidays'),

  create: (data: HolidayInput) =>
    request<Holiday>('/holidays', { method: 'POST', body: data }),

  update: (id: number, data: HolidayInput) =>
    request<Holiday>(`/holidays/${id}`, { method: 'PUT', body: data }),

  delete: (id: number) =>
    request<{ message: string }>(`/holidays/${id}`, { method: 'DELETE' }),
};

// ──────────────────────────
// Location Samples API (Phase 3 GPS)
// ──────────────────────────

export type LocationSource = 'gps' | 'wifi' | 'ip' | 'manual';

export interface LocationSample {
  id: string;
  employeeId: string;
  employeeName?: string;
  latitude: number;
  longitude: number;
  accuracyM?: number;
  altitudeM?: number;
  source: LocationSource | string;
  address?: string;
  capturedAt: string;
  syncedAt?: string;
  geofenceStatus?: string;
}

export interface LocationSampleListResponse {
  data: LocationSample[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export const locationSamplesApi = {
  list: (params?: {
    page?: number;
    perPage?: number;
    employeeId?: string;
    dateFrom?: string;
    dateTo?: string;
  }) =>
    request<LocationSampleListResponse>('/location-samples', {
      params: params as Record<string, string | number | undefined>,
    }),
};

// ──────────────────────────
// Geofence Zones API (Phase 3 GPS B.8)
// ──────────────────────────

export interface GeofenceZone {
  id: number;
  name: string;
  latitude: number;
  longitude: number;
  radiusM: number;
  alertOnExit: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface GeofenceZoneListResponse {
  data: GeofenceZone[];
}

export const geofenceApi = {
  list: () => request<GeofenceZoneListResponse>('/geofence-zones'),
  create: (body: {
    name: string;
    latitude: number;
    longitude: number;
    radiusM: number;
    alertOnExit?: boolean;
  }) =>
    request<GeofenceZone>('/geofence-zones', {
      method: 'POST',
      body,
    }),
  update: (
    id: number,
    body: Partial<{
      name: string;
      latitude: number;
      longitude: number;
      radiusM: number;
      alertOnExit: boolean;
    }>,
  ) =>
    request<GeofenceZone>(`/geofence-zones/${id}`, {
      method: 'PUT',
      body,
    }),
  delete: (id: number) =>
    request<{ message: string }>(`/geofence-zones/${id}`, { method: 'DELETE' }),
};

// ──────────────────────────
// Health API
// ──────────────────────────

export const healthApi = {
  check: () => request<{ status: string; timestamp: string }>('/health'),
};

// ──────────────────────────
// Hours Insights API
// ──────────────────────────

export interface HoursInsightsEmployee {
  employeeId: string;
  name: string;
  department: string;
}

export interface HoursInsightsRange {
  from: string;
  to: string;
  label: string;
}

export interface HoursInsightsSummary {
  totalSeconds: number;
  productiveSeconds: number;
  unproductiveSeconds: number;
  neutralSeconds: number;
  focusScore: number;
  appCount: number;
  siteCount: number;
}

export interface HoursInsightsChartBucket {
  bucket: string;
  productive: number;
  unproductive: number;
  neutral: number;
}

export interface HoursInsightsTopItem {
  name: string;
  kind: 'app' | 'site';
  category: string;
  type: string;
  color: string;
  totalSeconds: number;
  focusScore: number;
  isBrowser: boolean;
}

export interface HoursInsightsAppBucket {
  bucket: string;
  apps: Record<string, number>;
}

export interface HoursInsightsAppMeta {
  name: string;
  totalSeconds: number;
  color: string;
  category: string;
  type: string;
  sessionCount: number;
}

export interface HoursInsightsResponse {
  employee: HoursInsightsEmployee;
  range: HoursInsightsRange;
  summary: HoursInsightsSummary;
  chart: HoursInsightsChartBucket[];
  appChart: HoursInsightsAppBucket[];
  topApps: HoursInsightsAppMeta[];
  topItems: HoursInsightsTopItem[];
}

export const hoursInsightsApi = {
  get: (params: {
    employeeId: string;
    dateFrom?: string;
    dateTo?: string;
    preset?: string;
  }) =>
    request<HoursInsightsResponse>('/hours-insights', {
      params: params as Record<string, string | number | undefined>,
    }),
};

// ──────────────────────────
// Live Stream API
// ──────────────────────────

export interface LiveStreamEmployee {
  employeeId: string;
  name: string;
  department: string;
  online: boolean;
  /** Presence control socket GET /api/v1/ws — independent of live-stream push. */
  wsConnected: boolean;
  streaming: boolean;
  streamAvailable: boolean;
  /** Live-stream WebRTC push signaling socket. */
  clientConnected: boolean;
  /** Whether the desktop client has an active or detected webcam available. */
  hasWebcam?: boolean;
}

export interface IceServerConfig {
  urls: string | string[];
  username?: string;
  credential?: string;
}

export const liveStreamApi = {
  employees: (params?: {
    onlineOnly?: boolean;
    limit?: number;
    departmentId?: number;
  }) =>
    request<{ data: LiveStreamEmployee[]; total: number }>('/live-stream/employees', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  watchTicket: (employeeId: string) =>
    request<{
      ticket: string;
      expiresIn: number;
      iceServers?: IceServerConfig[];
      /** Phase 2: publisher SFU on another instance — open the watch WS here. */
      watchBaseUrl?: string;
    }>('/live-stream/watch-ticket', { params: { employeeId } }),
};

// ──────────────────────────
// Screenshots (offline-first WebP; lazy image URLs)
// ──────────────────────────

export interface ScreenshotRow {
  id: string;
  employeeId: string;
  employeeName?: string;
  machineId: string;
  capturedAt: string;
  byteSize: number;
  width: number;
  height: number;
  contentType: string;
  /** Relative API path — load with credentials / same-origin rewrite. */
  imageUrl: string;
}

export const screenshotsApi = {
  list: (params?: {
    employeeId?: string;
    /** YYYY-MM-DD or RFC3339 — server expands date-only to day bounds. */
    from?: string;
    to?: string;
    /** HH:mm clock filter (server-side, optional). */
    timeFrom?: string;
    timeTo?: string;
    /** IANA zone for timeFrom/timeTo (default UTC on server). */
    timeZone?: string;
    cursor?: string;
    limit?: number;
  }) =>
    request<{ data: ScreenshotRow[]; nextCursor: string; hasMore: boolean }>('/screenshots', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  /** Absolute path for <img src> through the Next rewrite (cookies included). */
  imageSrc: (id: string) => `${API_BASE}/screenshots/${encodeURIComponent(id)}/image`,
};

// ──────────────────────────
// ScreenGuard (phone-capture detection + P01 face session)
// ──────────────────────────

export type ScreenGuardEventType =
  | 'SESSION_START'
  | 'PERSON_ENTER'
  | 'PERSON_ABSENT'
  | 'PERSON_RETURN'
  | 'CAPTURE_ALERT'
  | 'PERSON_ALERT'
  | 'WRISTWATCH_ALERT'
  | 'EARBUDS_ALERT'
  | 'USB_ALERT'
  | 'SESSION_END';

export interface ScreenGuardEvent {
  id: string;
  employeeId: string;
  employeeName: string;
  machineId: string;
  sessionId: string;
  eventType: ScreenGuardEventType;
  personId: string;
  occurredAt: string;
  frontS: number | null;
  presentTotalS: number;
  absentTotalS: number;
  captureProb: number | null;
  payload: Record<string, unknown>;
  snapshotBytes: number;
  hasSnapshot: boolean;
  /** Desktop screenshot taken at the moment of the alert (before the lock screen). */
  screenBytes: number;
  hasScreen: boolean;
  syncedAt: string;
}

export interface ScreenGuardSummary {
  alerts: number;
  sessions: number;
  employees: number;
  presentTotalS: number;
  absentTotalS: number;
  lastAlertAt: string | null;
  maxCaptureProb: number;
}

export interface ScreenGuardFilter {
  employeeId?: string;
  /** Comma list of event types (e.g. CAPTURE_ALERT). */
  type?: string;
  /** YYYY-MM-DD or RFC3339. */
  from?: string;
  to?: string;
}

export const screenGuardApi = {
  list: (params: ScreenGuardFilter & { cursor?: string; limit?: number }) =>
    request<{ data: ScreenGuardEvent[]; nextCursor: string; hasMore: boolean }>('/screen-guard/events', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  summary: (params: ScreenGuardFilter) =>
    request<ScreenGuardSummary>('/screen-guard/summary', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  /** Absolute path for <img src> through the Next rewrite (cookies included). */
  snapshotSrc: (id: string) => `${API_BASE}/screen-guard/events/${encodeURIComponent(id)}/snapshot`,
  /** Desktop screenshot captured with the alert. */
  screenSrc: (id: string) => `${API_BASE}/screen-guard/events/${encodeURIComponent(id)}/screen`,
  /** Same webcam picture without the detection drawings (404 for alerts from PCs older than 0.0.92). */
  cleanSrc: (id: string) => `${API_BASE}/screen-guard/events/${encodeURIComponent(id)}/clean`,
  /** Blocked screens (status=active: still locked; all: full history, newest first, cursor paged). */
  locks: (params: {
    status?: 'active' | 'all';
    employeeId?: string;
    from?: string;
    to?: string;
    cursor?: string;
    limit?: number;
  }) =>
    request<{ data: ScreenGuardLock[]; nextCursor?: string; hasMore?: boolean }>('/screen-guard/locks', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  /** Admin unlock of every still-locked PC (optionally one employee's) with one message. */
  unlockAll: (note?: string, employeeId?: string) =>
    request<{ unlocked: number }>('/screen-guard/locks/unlock-all', {
      method: 'POST',
      body: { note: note ?? '', employeeId: employeeId ?? '' },
    }),
  /** Admin unlock: the PC removes its lock screen within a few seconds. */
  unlock: (id: number, note?: string) =>
    request<{ unlocked: boolean; id: number }>(`/screen-guard/locks/${id}/unlock`, {
      method: 'POST',
      body: { note: note ?? '' },
    }),
};

export interface ScreenGuardLock {
  id: number;
  eventId: string;
  employeeId: string;
  employeeName: string;
  machineId: string;
  lockedAt: string;
  captureProb: number | null;
  unlockedAt: string | null;
  unlockedBy: string;
  unlockNote: string;
  hasSnapshot: boolean;
  hasScreen: boolean;
  /** Why the PC locked: capture | multiple_persons | unknown_person | camera_blocked | wristwatch | earbuds | usb. */
  reason: string;
  /** Did the unlock reach the PC? (server-decided, migration 134) */
  delivery: 'locked' | 'sending' | 'waiting_pc' | 'delivered' | 'applied';
  /** The PC last asked the server about this lock (it asks every 5 s while locked). */
  lastPollAt: string | null;
  deliveredAt: string | null;
  /** The PC confirmed the lock screen is gone (PCs on 0.0.98 or newer). */
  appliedAt: string | null;
  pcName: string;
  pcLastSeenAt: string | null;
  /** machines.id of that PC ('' when the PC is not known). */
  pcId: string;
  /** An answer code for a PC with no network was given for this lock (migration 135). */
  offlineCodeAt: string | null;
}

// ──────────────────────────
// Dashboard summary (home)
// ──────────────────────────

export interface DashboardVersionRow {
  version: string;
  count: number;
}

export interface DashboardTopApp {
  appDisplayName: string;
  processName: string;
  sessionCount: number;
  openNow: number;
}

export interface DashboardTopDomain {
  domain: string;
  visits: number;
}

export interface DashboardRecentSession {
  id: string;
  employeeId: string;
  employeeName: string;
  appDisplayName: string;
  processName: string;
  status: string;
  startedAt: string;
  endedAt?: string | null;
  lastSyncAt?: string | null;
}

export interface DashboardSummaryResponse {
  range: { from: string; to: string };
  employees: { total: number; tracked: number; untracked: number };
  activity: {
    sessions: number;
    webPages: number;
    openSessions: number;
    staleSessions: number;
  };
  monitoring: { unclassifiedApps: number; unclassifiedSites: number };
  devices: {
    active: number;
    seen15m: number;
    seen24h: number;
    stale7d: number;
    versions: DashboardVersionRow[];
  };
  machines: {
    total: number;
    online: number;
    offline: number;
    updating: number;
    unassigned: number;
  };
  alerts: {
    open: number;
    critical: number;
    high: number;
    last24h: number;
  };
  attendance: {
    date: string;
    total: number;
    present: number;
    late: number;
    absent: number;
    halfDay: number;
    offShift: number;
    unknown: number;
  };
  live: {
    online: number;
    streaming: number;
    presenceAvailable: boolean;
  };
  topApps: DashboardTopApp[];
  topDomains: DashboardTopDomain[];
  recentSessions: DashboardRecentSession[];
}

export const dashboardApi = {
  summary: (params: {
    from: string;
    to: string;
    departmentId?: number;
    topN?: number;
    recentLimit?: number;
  }) =>
    request<DashboardSummaryResponse>('/dashboard/summary', {
      params: params as Record<string, string | number | undefined>,
    }),
};

// ──────────────────────────
// Log Insights (digest)
// ──────────────────────────

export interface LogInsightsHighlight {
  severity: 'info' | 'warning' | 'success';
  title: string;
  detail: string;
}

export interface LogInsightsOutlier {
  employeeId: string;
  employeeName: string;
  kind: 'idle' | 'sessions' | 'web' | string;
  value: number;
  label: string;
}

export interface LogInsightsResponse {
  range: { from: string; to: string };
  metrics: {
    sessions: number;
    webPages: number;
    activeEmployees: number;
    openSessions: number;
    staleSessions: number;
    idleEvents: number;
    employeesWithIdle: number;
  };
  productivity: {
    totalSeconds: number;
    productiveSeconds: number;
    unproductiveSeconds: number;
    neutralSeconds: number;
    productivePct: number;
    unproductivePct: number;
    neutralPct: number;
  };
  topApps: DashboardTopApp[];
  topDomains: DashboardTopDomain[];
  outliers: LogInsightsOutlier[];
  highlights: LogInsightsHighlight[];
}

export const logInsightsApi = {
  get: (params: {
    from: string;
    to: string;
    departmentId?: number;
    employeeId?: string;
    topN?: number;
  }) =>
    request<LogInsightsResponse>('/logs/insights', {
      params: params as Record<string, string | number | undefined>,
    }),
};

// ──────────────────────────
// Log Graphical (charts)
// ──────────────────────────

export interface LogGraphicalActivityPt {
  bucket: string;
  at: string;
  sessions: number;
  webPages: number;
  idleEvents: number;
}

export interface LogGraphicalProductivityPt {
  bucket: string;
  at: string;
  productiveSeconds: number;
  unproductiveSeconds: number;
  neutralSeconds: number;
}

export interface LogGraphicalResponse {
  range: { from: string; to: string };
  bucket: 'hour' | 'day' | string;
  summary: {
    sessions: number;
    webPages: number;
    idleEvents: number;
    totalSeconds: number;
    productiveSeconds: number;
    unproductiveSeconds: number;
    neutralSeconds: number;
  };
  activity: LogGraphicalActivityPt[];
  productivity: LogGraphicalProductivityPt[];
  topApps: DashboardTopApp[];
  topDomains: DashboardTopDomain[];
}

export const logGraphicalApi = {
  get: (params: {
    from: string;
    to: string;
    departmentId?: number;
    employeeId?: string;
    topN?: number;
  }) =>
    request<LogGraphicalResponse>('/logs/graphical', {
      params: params as Record<string, string | number | undefined>,
    }),
};

// ─── Security & DLP ───────────────────────────────────────────────────────────

export type DlpTrigger =
  | 'usb_storage'
  | 'usb_file'
  | 'web_navigate'
  | 'software_install'
  | 'software_uninstall'
  | 'cloud_sync_folder'
  | 'file_transfer'
  | 'email'
  | 'file_download'
  | 'file_upload';

export type DlpAction = 'alert' | 'block' | 'alert_block';
export type DlpSeverity = 'critical' | 'high' | 'medium' | 'low';
export type DlpAlertStatus = 'open' | 'investigating' | 'resolved' | 'false_positive';

export interface DlpRule {
  id: string;
  name: string;
  enabled: boolean;
  trigger: DlpTrigger;
  action: DlpAction;
  severity: DlpSeverity;
  scopeAll: boolean;
  extensions: string[];
  patterns: string[];
  createdAt: string;
  updatedAt: string;
}

/** Snapshot taken before each classic DLP rule UPDATE. */
export interface DlpRuleRevision {
  id: number;
  ruleId: string;
  revision: number;
  name: string;
  enabled: boolean;
  trigger: DlpTrigger;
  action: DlpAction;
  severity: DlpSeverity;
  scopeAll: boolean;
  extensions: string[];
  patterns: string[];
  changedBy?: string;
  changedByName: string;
  createdAt: string;
}

export interface WebBlockerRule {
  id: string;
  name: string;
  enabled: boolean;
  action: DlpAction;
  severity: DlpSeverity;
  scopeAll: boolean;
  domains: string[];
  paths: string[];
  scheduleEnabled: boolean;
  scheduleStart: string;
  scheduleEnd: string;
  scheduleTimezone: string;
  scheduleDays: string[];
  createdAt: string;
  updatedAt: string;
}

/** Snapshot taken before each Web Blocker rule UPDATE. */
export interface WebBlockerRuleRevision {
  id: number;
  ruleId: string;
  revision: number;
  name: string;
  enabled: boolean;
  action: DlpAction;
  severity: DlpSeverity;
  scopeAll: boolean;
  domains: string[];
  paths: string[];
  scheduleEnabled: boolean;
  scheduleStart: string;
  scheduleEnd: string;
  scheduleTimezone: string;
  scheduleDays: string[];
  changedBy?: string;
  changedByName: string;
  createdAt: string;
}

export interface ExpandWebBlockerDomainsResponse {
  domains: string[];
  suggested: string[];
}

export interface DlpAlert {
  id: string;
  ruleId?: string;
  policyVersion: number;
  employeeId: string;
  employeeName?: string;
  machineId: string;
  type: string;
  severity: DlpSeverity;
  actionTaken: string;
  occurredAt: string;
  evidence: Record<string, string>;
  status: DlpAlertStatus;
  assignedTo: string;
  notes: string;
  syncedAt: string;
  createdAt: string;
  updatedAt: string;
  /** PC name (hostname) the alert came from. */
  pcName?: string;
  /** ScreenGuard alerts: camera photo / desktop screenshot (same id as the ScreenGuard event). */
  hasSnapshot?: boolean;
  hasScreen?: boolean;
  /** Grouped (dedup) view: how many identical alerts this row stands for, and the most recent one's time. */
  occurrenceCount?: number;
  lastOccurredAt?: string;
}

/** Alert counts of one employee on one system, or of a whole system. */
export interface AlertGroupCounts {
  total: number;
  /** Open + being investigated. */
  open: number;
  critical: number;
  high: number;
  medium: number;
  low: number;
  /** Newest alert in the group. */
  lastAt: string;
}

export interface AlertUserGroup extends AlertGroupCounts {
  /** '' = raised while nobody was signed in. */
  employeeId: string;
  employeeName: string;
}

export interface AlertPcGroup extends AlertGroupCounts {
  /** PC name; the machine id when no name is known; '' = the alert carries no PC. */
  pc: string;
  users: AlertUserGroup[];
}

export interface AlertsByPcResponse {
  systems: AlertPcGroup[];
  total: number;
  truncated: boolean;
}

/** One new alert pushed live by GET /alerts/feed (WebSocket). */
export interface FeedAlert {
  id: string;
  type: string;
  severity: DlpSeverity;
  actionTaken: string;
  occurredAt: string;
  notes: string;
  employeeId: string;
  employeeName: string;
  pcName: string;
  hasSnapshot: boolean;
  hasScreen: boolean;
}

/** Live alert feed + bell (unread count). */
export const alertFeedApi = {
  ticket: () => request<{ ticket: string }>('/alerts/feed-ticket'),
  unreadCount: () => request<{ count: number; allowed: boolean; seenAt?: string }>('/alerts/unread-count'),
  markSeen: () => request<{ count: number }>('/alerts/seen', { method: 'POST' }),
};

/** One triage field change (status / assigned_to / notes). */
export interface DlpAlertHistoryEvent {
  id: number;
  alertId: string;
  changedBy?: string;
  changedByName: string;
  field: 'status' | 'assigned_to' | 'notes' | string;
  oldValue: string;
  newValue: string;
  createdAt: string;
}

export interface DlpAlertHistoryResponse {
  events: DlpAlertHistoryEvent[];
}

export interface DlpAlertListResponse {
  alerts: DlpAlert[];
  total: number;
  page: number;
  perPage: number;
  open: number;
  investigating: number;
  resolved: number;
  /** Alerts dismissed as a false positive. */
  falsePositive: number;
  /** Distinct alert types present under the current filters. */
  types: string[];
}

export interface ShadowItApp {
  id: number;
  name: string;
  nameNormalized: string;
  kind: string;
  authStatus: 'approved' | 'unauthorized' | 'under_review';
  risk: 'high' | 'medium' | 'low';
  firstDetectedAt: string;
  userCount: number;
  lastSeenAt: string;
  createdAt: string;
  updatedAt: string;
}

export interface ShadowItListResponse {
  apps: ShadowItApp[];
  total: number;
  page: number;
  perPage: number;
  approved: number;
  unauthorized: number;
  underReview: number;
}

export interface PublishDlpPolicyResponse {
  policyVersion: number;
  hash: string;
  publishedAt: string;
  ruleCount: number;
}

export interface IssueRemovalCodeResponse {
  code: string;
  expiresAt: string;
  purpose: string;
  machineId: string;
}

/** Draft allowlist / lockdown policy (GET/PUT /dlp/lockdown). Enforced only after Publish. */
export interface DlpLockdownAllowApp {
  publisher?: string;
  product?: string;
  sha256?: string;
  path?: string;
}

export interface DlpLockdownConfig {
  lockdown: boolean;
  allowHosts: string[];
  allowApps: DlpLockdownAllowApp[];
  platformAllow: string[];
  maxAllowHosts: number;
  maxAllowApps: number;
  hostCount: number;
  appCount: number;
}

export interface AllowHostRow {
  id: number;
  host: string;
  note?: string;
  enabled: boolean;
  createdBy?: string;
  createdByName?: string;
  updatedBy?: string;
  updatedByName?: string;
  createdAt: string;
  updatedAt: string;
}

export interface AllowHostListResponse {
  hosts: AllowHostRow[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export interface AllowAppRow {
  id: number;
  installedApplicationId?: string;
  appName?: string;
  publisher?: string;
  product?: string;
  sha256?: string;
  installPath?: string;
  note?: string;
  enabled: boolean;
  createdBy?: string;
  createdByName?: string;
  updatedBy?: string;
  updatedByName?: string;
  createdAt: string;
  updatedAt: string;
}

export interface AllowAppListResponse {
  apps: AllowAppRow[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export const dlpApi = {
  lockdown: {
    get: () => request<DlpLockdownConfig>('/dlp/lockdown'),
    update: (data: {
      lockdown?: boolean;
      allowHosts?: string[];
      allowApps?: DlpLockdownAllowApp[];
    }) => request<DlpLockdownConfig>('/dlp/lockdown', { method: 'PUT', body: data }),
    hosts: {
      list: (params?: {
        q?: string;
        createdBy?: string;
        enabled?: string;
        page?: number;
        perPage?: number;
      }) => {
        const sp = new URLSearchParams();
        if (params?.q) sp.set('q', params.q);
        if (params?.createdBy) sp.set('createdBy', params.createdBy);
        if (params?.enabled) sp.set('enabled', params.enabled);
        if (params?.page) sp.set('page', String(params.page));
        if (params?.perPage) sp.set('perPage', String(params.perPage));
        const qs = sp.toString();
        return request<AllowHostListResponse>('/dlp/lockdown/hosts' + (qs ? `?${qs}` : ''));
      },
      create: (data: { host: string; note?: string; enabled?: boolean }) =>
        request<AllowHostRow>('/dlp/lockdown/hosts', { method: 'POST', body: data }),
      update: (id: number, data: { host?: string; note?: string; enabled?: boolean }) =>
        request<AllowHostRow>(`/dlp/lockdown/hosts/${id}`, { method: 'PATCH', body: data }),
      remove: (id: number) =>
        request<void>(`/dlp/lockdown/hosts/${id}`, { method: 'DELETE' }),
    },
    apps: {
      list: (params?: {
        q?: string;
        createdBy?: string;
        enabled?: string;
        page?: number;
        perPage?: number;
      }) => {
        const sp = new URLSearchParams();
        if (params?.q) sp.set('q', params.q);
        if (params?.createdBy) sp.set('createdBy', params.createdBy);
        if (params?.enabled) sp.set('enabled', params.enabled);
        if (params?.page) sp.set('page', String(params.page));
        if (params?.perPage) sp.set('perPage', String(params.perPage));
        const qs = sp.toString();
        return request<AllowAppListResponse>('/dlp/lockdown/apps' + (qs ? `?${qs}` : ''));
      },
      create: (data: {
        installedApplicationId?: string;
        publisher?: string;
        product?: string;
        sha256?: string;
        path?: string;
        note?: string;
        enabled?: boolean;
      }) => request<AllowAppRow>('/dlp/lockdown/apps', { method: 'POST', body: data }),
      update: (
        id: number,
        data: {
          publisher?: string;
          product?: string;
          sha256?: string;
          path?: string;
          note?: string;
          enabled?: boolean;
        },
      ) => request<AllowAppRow>(`/dlp/lockdown/apps/${id}`, { method: 'PATCH', body: data }),
      remove: (id: number) =>
        request<void>(`/dlp/lockdown/apps/${id}`, { method: 'DELETE' }),
    },
  },

  rules: {
    list: () => request<{ rules: DlpRule[]; total: number }>('/dlp/rules'),
    get: (id: string) => request<DlpRule>(`/dlp/rules/${id}`),
    create: (data: {
      name: string;
      trigger: string;
      action?: string;
      severity?: string;
      scopeAll?: boolean;
      extensions?: string[];
      patterns?: string[];
      enabled?: boolean;
    }) => request<DlpRule>('/dlp/rules', { method: 'POST', body: data }),
    update: (id: string, data: Partial<{
      name: string; enabled: boolean; trigger: string;
      action: string; severity: string; scopeAll: boolean;
      extensions: string[]; patterns: string[];
    }>) => request<DlpRule>(`/dlp/rules/${id}`, { method: 'PATCH', body: data }),
    delete: (id: string) =>
      request<{ message: string }>(`/dlp/rules/${id}`, { method: 'DELETE' }),
    history: (id: string) =>
      request<{ revisions: DlpRuleRevision[]; total: number }>(
        `/dlp/rules/${id}/history`,
      ),
    publish: () =>
      request<PublishDlpPolicyResponse>('/dlp/rules/publish', { method: 'POST' }),
  },

  webBlocker: {
    list: () => request<{ rules: WebBlockerRule[]; total: number }>('/web-blocker/rules'),
    create: (data: {
      name: string;
      action?: string;
      severity?: string;
      scopeAll?: boolean;
      domains?: string[];
      paths?: string[];
      scheduleEnabled?: boolean;
      scheduleStart?: string;
      scheduleEnd?: string;
      scheduleTimezone?: string;
      scheduleDays?: string[];
      enabled?: boolean;
      expandRelated?: boolean;
    }) => request<WebBlockerRule>('/web-blocker/rules', { method: 'POST', body: data }),
    update: (id: string, data: Partial<{
      name: string; enabled: boolean; action: string; severity: string; scopeAll: boolean;
      domains: string[]; paths: string[];
      scheduleEnabled: boolean; scheduleStart: string; scheduleEnd: string;
      scheduleTimezone: string; scheduleDays: string[];
      expandRelated: boolean;
    }>) => request<WebBlockerRule>(`/web-blocker/rules/${id}`, { method: 'PATCH', body: data }),
    delete: (id: string) =>
      request<{ message: string }>(`/web-blocker/rules/${id}`, { method: 'DELETE' }),
    history: (id: string) =>
      request<{ revisions: WebBlockerRuleRevision[]; total: number }>(
        `/web-blocker/rules/${id}/history`,
      ),
    expandDomains: (domains: string[]) =>
      request<ExpandWebBlockerDomainsResponse>('/web-blocker/domains/expand', {
        method: 'POST',
        body: { domains },
      }),
  },

  alerts: {
    list: (params?: {
      q?: string; status?: string; severity?: string; type?: string; employeeId?: string;
      /** One system, as byPc names it (PC name, or the machine id when no name is known). */
      pc?: string;
      /** '1' = only alerts that carry no PC. */
      noPc?: string;
      /** '1' = only alerts raised while nobody was signed in. */
      noEmployee?: string;
      /** '1' = collapse identical repeats (same PC, type, severity, employee) into one row with a count. */
      grouped?: string;
      dateFrom?: string; dateTo?: string;
      page?: number; perPage?: number;
    }) =>
      request<DlpAlertListResponse>('/dlp/alerts', {
        params: params as Record<string, string | number | undefined>,
      }),
    /** Alerts per system (PC) and, inside each system, per employee — same filters as list. */
    byPc: (params?: {
      q?: string; status?: string; severity?: string; type?: string; employeeId?: string;
      dateFrom?: string; dateTo?: string;
    }) =>
      request<AlertsByPcResponse>('/dlp/alerts/by-pc', {
        params: params as Record<string, string | number | undefined>,
      }),
    update: (id: string, data: { status?: DlpAlertStatus; assignedTo?: string; notes?: string }) =>
      request<DlpAlert>(`/dlp/alerts/${id}`, { method: 'PATCH', body: data }),
    history: (id: string) =>
      request<DlpAlertHistoryResponse>(`/dlp/alerts/${id}/history`),
  },
};

// ── Hardware & Port Control ──────────────────────────────────────────────────

export interface MachinePort {
  id: number;
  machineId: string;
  instanceId: string;
  category: number; // 1=external 2=internal 3=wireless/virtual
  pnpClass: string;
  classGuid: string;
  busType: string;
  friendlyName: string;
  manufacturer: string;
  present: boolean;
  status: string;
  blockable: boolean;
  lastSeenAt: string;
}

export type DeviceControlScope = 'global' | 'department' | 'employee' | 'machine';

export interface DeviceControlRule {
  id: number;
  targetKind: 'class' | 'instance';
  targetValue: string;
  label: string;
  pnpClass: string;
  action: 'block' | 'allow' | 'alert';
  scope: DeviceControlScope;
  scopeValue: string;
  enabled: boolean;
  note: string;
  createdAt: string;
  updatedAt: string;
}

export const portControlApi = {
  listPorts: (employeeId: string, machineId?: string) =>
    request<{ ports: MachinePort[] }>('/hardware-ports', {
      params: { employeeId, machineId },
    }),
  listRules: () => request<{ rules: DeviceControlRule[] }>('/device-control/rules'),
  createRule: (data: {
    targetKind: 'class' | 'instance';
    targetValue: string;
    label?: string;
    pnpClass?: string;
    action?: 'block' | 'allow' | 'alert';
    scope?: DeviceControlScope;
    scopeValue?: string;
    note?: string;
  }) => request<DeviceControlRule>('/device-control/rules', { method: 'POST', body: data }),
  updateRule: (id: number, data: { action?: string; enabled?: boolean; note?: string }) =>
    request<DeviceControlRule>(`/device-control/rules/${id}`, { method: 'PATCH', body: data }),
  removeRule: (id: number) =>
    request<void>(`/device-control/rules/${id}`, { method: 'DELETE' }),
};

export const shadowItApi = {
  list: (params?: {
    q?: string; authStatus?: string; page?: number; perPage?: number;
  }) =>
    request<ShadowItListResponse>('/shadow-it/apps', {
      params: params as Record<string, string | number | undefined>,
    }),
  update: (id: number, data: {
    authStatus?: string; risk?: string; action?: 'approve' | 'block' | 'flag';
  }) =>
    request<ShadowItApp>(`/shadow-it/apps/${id}`, { method: 'PATCH', body: data }),
};

export interface FaceVerifyEvent {
  id: string;
  clientEventId: string;
  employeeId: string;
  employeeName?: string;
  machineId: string;
  mode: string;
  trigger: string;
  poseId?: string;
  result: string;
  score?: number | null;
  threshold?: number | null;
  detail?: string;
  clientCreatedAt: string;
  syncedAt: string;
}

export interface FaceVerifyEventListResponse {
  events: FaceVerifyEvent[];
  total: number;
  page: number;
  perPage: number;
}

export const faceVerifyApi = {
  list: (params?: {
    q?: string;
    employeeId?: string;
    result?: string;
    mode?: string;
    dateFrom?: string;
    dateTo?: string;
    page?: number;
    perPage?: number;
  }) => {
    const sp = new URLSearchParams();
    if (params?.q) sp.set('q', params.q);
    if (params?.employeeId) sp.set('employeeId', params.employeeId);
    if (params?.result) sp.set('result', params.result);
    if (params?.mode) sp.set('mode', params.mode);
    if (params?.dateFrom) sp.set('dateFrom', params.dateFrom);
    if (params?.dateTo) sp.set('dateTo', params.dateTo);
    if (params?.page) sp.set('page', String(params.page));
    if (params?.perPage) sp.set('perPage', String(params.perPage));
    const qs = sp.toString();
    return request<FaceVerifyEventListResponse>('/face-verify/events' + (qs ? `?${qs}` : ''));
  },
  get: (id: string) => request<FaceVerifyEvent>(`/face-verify/events/${id}`),
};

// ─── Antivirus (24/7 guard fleet view) ────────────────────────────────────────

export type AntivirusHealth =
  | 'protected'
  | 'outdated'
  | 'realtime_off'
  | 'disabled'
  | 'third_party'
  | 'unavailable'
  | 'unknown';

export interface AntivirusStatusRow {
  id: number;
  employeeId: string;
  employeeName: string;
  machineId: string;
  hostname: string;
  health: AntivirusHealth;
  productName: string;
  runningMode: string;
  realTimeEnabled: boolean;
  behaviorMonitorEnabled: boolean;
  onAccessEnabled: boolean;
  ioavEnabled: boolean;
  tamperProtected: boolean;
  cloudEnabled: boolean;
  puaEnabled: boolean;
  networkProtectionEnabled: boolean;
  signatureVersion: string;
  signatureAgeDays: number;
  signatureUpdatedAt: string | null;
  quickScanAt: string | null;
  fullScanAt: string | null;
  engineVersion: string;
  thirdPartyProducts: string;
  exclusionCount: number;
  /** Advanced hardening state (Phase 2). */
  asrConfigured: number;
  asrBlock: number;
  controlledFolderAccess: 'off' | 'audit' | 'block';
  networkProtectionMode: 'off' | 'audit' | 'block';
  smartScreenEnabled: boolean;
  memoryIntegrityEnabled: boolean;
  credentialGuardEnabled: boolean;
  emailScanEnabled: boolean;
  exploitProtectionEnabled: boolean;
  quarantinedThreatCount: number;
  hardeningEnabled: boolean;
  guardEnabled: boolean;
  lastEnforceAt: string | null;
  lastTamperAt: string | null;
  tamperCount24h: number;
  agentVersion: string;
  error: string;
  reportedAt: string;
  syncedAt: string;
  /** Server-projected: no report for 30 min (agent offline / PC off). */
  isStale: boolean;
  /** Server-projected: malware alerts on this machine in the last 24 h. */
  threats24h: number;
}

export interface AntivirusHealthCounts {
  total: number;
  protected: number;
  outdated: number;
  realtimeOff: number;
  disabled: number;
  thirdParty: number;
  unavailable: number;
  stale: number;
  threats24h: number;
  tampered24h: number;
}

export interface AntivirusStatusListResponse {
  data: AntivirusStatusRow[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
  counts: AntivirusHealthCounts;
}

export type AntivirusCommandType =
  | 'scan_quick'
  | 'scan_full'
  | 'scan_custom'
  | 'scan_offline'
  | 'update_signatures'
  | 'remove_threats'
  | 'remove_threat'
  | 'restore_threat';

export type AntivirusCommandStatus = 'pending' | 'running' | 'done' | 'failed' | 'expired';

export interface AntivirusCommandRow {
  id: number;
  employeeId: string;
  employeeName: string;
  machineId: string;
  hostname: string;
  type: AntivirusCommandType;
  arg: string;
  status: AntivirusCommandStatus;
  result: string;
  requestedBy: string | null;
  requestedByName: string;
  createdAt: string;
  dispatchedAt: string | null;
  completedAt: string | null;
}

export interface AntivirusCommandListResponse {
  data: AntivirusCommandRow[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export const antivirusApi = {
  /** history=1 lists every old install too (default: newest report per PC only). */
  listStatus: (params?: { search?: string; health?: string; history?: string; page?: number; perPage?: number }) =>
    request<AntivirusStatusListResponse>('/antivirus/status', {
      params: params as Record<string, string | number | undefined>,
    }),
  queueCommand: (body: { employeeId: string; machineId: string; type: AntivirusCommandType; arg?: string }) =>
    request<{ id: number; queued: boolean; reused?: boolean }>('/antivirus/commands', { method: 'POST', body }),
  listCommands: (params: {
    employeeId: string;
    machineId?: string;
    status?: AntivirusCommandStatus | '';
    type?: AntivirusCommandType | '';
    search?: string;
    page?: number;
    perPage?: number;
  }) =>
    request<AntivirusCommandListResponse>('/antivirus/commands', {
      params: params as Record<string, string | number | undefined>,
    }),
};

// ──────────────────────────
// PC Backups (migration 108) — restic + VSS on each PC, repositories on the server
// ──────────────────────────
export type BackupStatus = 'never' | 'running' | 'ok' | 'partial' | 'failed';

export interface BackupSettings {
  enabled: boolean;
  intervalDays: number;
  keepLast: number;
  uploadKbps: number;
  excludes: string[];
  updatedAt: string;
}

export interface BackupMachine {
  id: string;
  hostname: string;
  online: boolean;
  clientVersion: string;
  employees: string[];
  lastStatus: BackupStatus;
  lastBackupAt: string | null;
  lastAttemptAt: string | null;
  lastError: string;
  lastSnapshotId: string;
  totalBytes: number;
  repoBytes: number;
  snapshotCount: number;
  overdue: boolean;
  pendingCommand: '' | 'backup_now' | 'backup_restore';
  /** Internal drives the PC reported. */
  drivesAvailable: BackupDrive[];
  /** Drives chosen for backup; null = not chosen yet (the PC does not back up). */
  drivesSelected: string[] | null;
  drivesReportedAt: string | null;
}

export interface BackupDrive {
  root: string; // "C:\"
  label: string;
  fileSystem: string;
  totalBytes: number;
  freeBytes: number;
  system: boolean;
}

export interface BackupListResponse {
  data: BackupMachine[];
  page: number;
  perPage: number;
  total: number;
  totalPages: number;
  summary: { total: number; ok: number; failed: number; never: number; overdue: number; repoBytes: number };
  settings: BackupSettings;
}

export interface BackupSnapshot {
  id: number;
  snapshotId: string;
  status: 'ok' | 'partial' | 'failed';
  startedAt: string;
  endedAt: string;
  filesNew: number;
  filesChanged: number;
  filesTotal: number;
  bytesAdded: number;
  bytesTotal: number;
  errors: number;
  drives: string;
  error: string;
}

export interface BackupEntry {
  name: string;
  type: 'file' | 'dir' | 'symlink';
  path: string;
  size: number;
  mtime: string;
}

export const backupsApi = {
  getSettings: () => request<BackupSettings>('/backups/settings'),
  updateSettings: (body: Partial<Omit<BackupSettings, 'updatedAt'>>) =>
    request<BackupSettings>('/backups/settings', { method: 'PUT', body }),
  list: (params?: { search?: string; status?: string; page?: number; perPage?: number }) =>
    request<BackupListResponse>('/backups', { params: params as Record<string, string | number | undefined> }),
  snapshots: (machineId: string, params?: { page?: number; perPage?: number }) =>
    request<{ data: BackupSnapshot[]; page: number; totalPages: number; total: number }>(
      `/backups/${machineId}/snapshots`,
      { params: params as Record<string, string | number | undefined> },
    ),
  browse: (machineId: string, snapshotId: string, path: string) =>
    request<{ path: string; entries: BackupEntry[] }>(`/backups/${machineId}/snapshots/${snapshotId}/ls`, {
      params: { path },
    }),
  /** Plain link (browser download, cookie auth): a file as-is, a folder as .zip. */
  downloadUrl: (machineId: string, snapshotId: string, path: string, isDir: boolean) =>
    `${API_BASE}/backups/${machineId}/snapshots/${snapshotId}/download?path=${encodeURIComponent(path)}${isDir ? '&dir=1' : ''}`,
  backupNow: (machineId: string) =>
    request<{ status: string }>(`/backups/${machineId}/backup-now`, { method: 'POST' }),
  /** machineId = the PC the backup belongs to; targetMachineId = restore onto another PC (empty = same PC). */
  restore: (machineId: string, body: { snapshotId: string; path: string; type: 'file' | 'dir'; target: string; targetMachineId?: string }) =>
    request<{ status: string }>(`/backups/${machineId}/restore`, { method: 'POST', body }),
  setDrives: (machineId: string, drives: string[]) =>
    request<{ drives: string[] }>(`/backups/${machineId}/drives`, { method: 'PUT', body: { drives } }),
};

// ──────────────────────────
// Windows & Antivirus Updates — offline update source (server updates folder, migration 127)
// ──────────────────────────

export type OsUpdateState = 'current' | 'behind' | 'restart' | 'failed' | 'never';

/** One Microsoft update file in the server's updates folder. */
export interface OsUpdateFile {
  id: number;
  kind: 'defender' | 'windows';
  name: string;
  kb: string;
  arch: string;
  family: string;
  /** Sub-folder = Windows build the file is for; "" = every build. */
  build: string;
  size: number;
  sha256: string;
  modifiedAt: string;
}

export interface OsUpdatePc {
  id: string;
  hostname: string;
  online: boolean;
  clientVersion: string;
  employees: string[];
  state: OsUpdateState;
  osVersion: string;
  osBuild: string;
  signatureVersion: string;
  signatureUpdatedAt: string | null;
  /** The PC has the definition package that is on the server now. */
  defenderCurrent: boolean;
  defenderInstalledAt: string | null;
  installedUpdates: number;
  pendingUpdates: number;
  failedUpdates: number;
  pendingReboot: boolean;
  lastError: string;
  reportedAt: string | null;
}

export interface OsUpdateListResponse {
  data: OsUpdatePc[];
  page: number;
  perPage: number;
  total: number;
  totalPages: number;
  summary: {
    total: number; current: number; behind: number; restart: number; failed: number; never: number;
    definitionsOld: number; definitionsLatest: number;
  };
  source: { dir: string; rev: string; files: OsUpdateFile[]; settling: number; checkEveryMin: number };
}

export interface OsUpdateInstall {
  sha256: string;
  name: string;
  kind: 'defender' | 'windows';
  kb: string;
  result: 'installed' | 'already_installed' | 'not_applicable' | 'failed';
  exitCode: number;
  detail: string;
  updatedAt: string;
}

export const osUpdatesApi = {
  list: (params?: { search?: string; state?: string; page?: number; perPage?: number }) =>
    request<OsUpdateListResponse>('/os-updates', { params: params as Record<string, string | number | undefined> }),
  installs: (machineId: string) => request<{ data: OsUpdateInstall[] }>(`/os-updates/${machineId}/installs`),
};

// ──────────────────────────
// OS Deployment — network boot (PXE) + unattended Windows install on new PCs
// ──────────────────────────

export type OsDeployStatus =
  | 'waiting' | 'approved' | 'installing' | 'windows_ready' | 'installed' | 'failed' | 'ignored';

export interface OsDeploySettings {
  enabled: boolean;
  adminUser: string;
  hasPassword: boolean;
  computerPrefix: string;
  edition: string;
  productKey: string;
  timeZone: string;
  autoInstallUntil: string | null;
  updatedAt: string;
  /** Network used with every per-PC static IP. */
  staticPrefix: number;
  staticGateway: string;
  staticDns: string;
}

export interface OsDeployReadiness {
  key: string;
  label: string;
  ok: boolean;
  detail: string;
}

export interface OsDeployOverview {
  settings: OsDeploySettings;
  readiness: OsDeployReadiness[];
  /** Per page tab: waiting | planned | installing | installed | failed | ignored | withStaticIp. */
  counts: Partial<Record<OsDeployStatus | 'planned' | 'withStaticIp', number>>;
  serverIp: string;
}

export interface OsDeployPc {
  id: number;
  mac: string;
  platform: '' | 'efi' | 'pcbios';
  manufacturer: string;
  product: string;
  serial: string;
  ip: string;
  hostname: string;
  computerName: string;
  status: OsDeployStatus;
  stage: 'dhcp' | 'tftp' | 'ipxe' | 'winpe' | 'windows' | 'tracker';
  lastError: string;
  diskState: '' | 'empty' | 'data' | 'none';
  diskBytes: number;
  autoApproved: boolean;
  firstSeenAt: string;
  lastSeenAt: string;
  approvedAt: string | null;
  installStartedAt: string | null;
  installedAt: string | null;
  /** Live view, recomputed on every request. */
  activity: string;
  activityTone: 'active' | 'ok' | 'warn' | 'idle';
  percent: number | null;
  trackerVersion: string;
  trackerLastSeenAt: string | null;
  trackerOnline: boolean;
  /** IPv4 the PC switches to at the end of setup ('' = keeps DHCP). */
  staticIp: string;
  /** false = added from an imported list and not connected yet. */
  bootSeen: boolean;
  /** Driver packages installed on the first start (0 total = none reported). */
  driversTotal: number;
  driversDone: number;
  driversCurrent: string;
  driversFailed: string[];
  driversUpdatedAt: string | null;
  /** Product key assigned to this PC (0 = none yet: the pool gives one at install). */
  keyId: number;
  keyMasked: string;
  keyUsed: boolean;
}

export interface OsDeployKey {
  id: number;
  /** Masked: *****-*****-*****-*****-ABCDE */
  key: string;
  label: string;
  pcId: number | null;
  pcName: string;
  pcMac: string;
  usedAt: string | null;
  createdAt: string;
}

export const osDeployApi = {
  overview: () => request<OsDeployOverview>('/os-deploy/overview'),
  updateSettings: (
    body: Partial<Omit<OsDeploySettings, 'hasPassword' | 'updatedAt' | 'autoInstallUntil'>> & {
      adminPassword?: string;
      autoInstallHours?: number;
    },
  ) =>
    request<OsDeployOverview>('/os-deploy/settings', { method: 'PUT', body }),
  list: (params?: { search?: string; status?: string; page?: number; perPage?: number }) =>
    request<{ data: OsDeployPc[]; page: number; perPage: number; total: number; totalPages: number }>('/os-deploy/pcs', {
      params: params as Record<string, string | number | undefined>,
    }),
  install: (body: { ids?: number[]; allWaiting?: boolean }) =>
    request<{ approved: number }>('/os-deploy/pcs/install', { method: 'POST', body }),
  ignore: (ids: number[]) => request<{ updated: number }>('/os-deploy/pcs/ignore', { method: 'POST', body: { ids } }),
  /** ids, or all: true = every ignored PC. */
  unignore: (body: { ids?: number[]; all?: boolean }) =>
    request<{ updated: number }>('/os-deploy/pcs/unignore', {
      method: 'POST',
      body: body.all ? { allWaiting: true } : { ids: body.ids },
    }),
  wake: (ids: number[]) => request<{ sent: number }>('/os-deploy/pcs/wake', { method: 'POST', body: { ids } }),
  /** Clear static IP(s) → DHCP. ids, or all: true = every PC that currently has a static IP.
   *  Installed PCs with a registered tracker get apply_identity (releaseStatic) queued. */
  releaseStaticIp: (body: { ids?: number[]; all?: boolean }) =>
    request<{ released: number; queued: number; savedOnly: number }>(
      '/os-deploy/pcs/release-static-ip',
      { method: 'POST', body },
    ),
  rename: (id: number, hostname: string) =>
    request<{ hostname: string }>(`/os-deploy/pcs/${id}`, { method: 'PATCH', body: { hostname } }),
  remove: (id: number) => request<void>(`/os-deploy/pcs/${id}`, { method: 'DELETE' }),
  /** Change any of: computer name, static IP ('' = DHCP), product key (0 = none / from the pool).
   *  On an installed PC, hostname/staticIp also queues apply_identity (applied: queued | saved_only). */
  updatePc: (id: number, body: { hostname?: string; staticIp?: string; keyId?: number }) =>
    request<{ ok: boolean; applied?: 'queued' | 'saved_only'; detail?: string }>(
      `/os-deploy/pcs/${id}`,
      { method: 'PATCH', body },
    ),
  keys: () =>
    request<{ data: OsDeployKey[]; free: number; assigned: number; used: number; total: number }>('/os-deploy/keys'),
  importKeys: (text: string, label?: string) =>
    request<{ found: number; added: number; duplicates: number }>('/os-deploy/keys/import', {
      method: 'POST',
      body: { text, label },
    }),
  deleteKey: (id: number) => request<void>(`/os-deploy/keys/${id}`, { method: 'DELETE' }),
  /** PC plan from an Excel / CSV sheet: one row per PC. */
  importPcs: (rows: { mac: string; hostname: string; staticIp: string; productKey: string }[]) =>
    request<{
      ok: number; added: number; failed: number;
      results: { row: number; mac: string; ok: boolean; new: boolean; error?: string }[];
    }>('/os-deploy/pcs/import', { method: 'POST', body: { rows } }),
};

export { ApiError };

// ──────────────────────────
// Network Deploy — scan a subnet, see which PCs have the tracker, get an install/update command
// ──────────────────────────

/** What our own tracker reported about a PC (only for PCs that already have it). */
export interface NetDeployTracker {
  machineUuid: string;
  osName: string;
  osVersion: string;
  hardware?: MachineHardware;
  userAtScreen: string;
  seat: string;
  room: string;
  floor: string;
  employees: string[];
  allIps: string[];
  registeredAt?: string;
}

/** One PC that answered the scan (offline addresses are never returned). */
export interface NetDeployRow {
  ip: string;
  reachable: boolean;
  /** -1 = no ping reply (the PC answered on a port instead). */
  pingMs: number;
  openPorts: number[];
  fileSharing: boolean;
  /** PowerShell remoting (5985) answers. */
  winrm: boolean;
  /** Windows remote management (135) answers. */
  remoteMgmt: boolean;
  rdp: boolean;
  /** Remote install can be tried (winrm or remoteMgmt). */
  canPush: boolean;
  hostname: string;
  dnsName: string;
  netbiosName: string;
  workgroup: string;
  mac: string;
  netbiosUser: string;
  /** Answered only at the network level (ARP): its firewall drops ping and every port. */
  networkOnly?: boolean;
  /** One of the server's own addresses. */
  isServer?: boolean;
  /** up_to_date | outdated | installed_unknown | not_tracked */
  status: string;
  installed: boolean;
  version: string;
  latestKnown: string;
  needsInstall: boolean;
  lastSeen?: string;
  tracker?: NetDeployTracker;
}

export interface NetDeployScan {
  latestVersion: string;
  /** Addresses checked. */
  scanned: number;
  /** PCs that answered (= rows.length). */
  online: number;
  rows: NetDeployRow[];
}

export interface NetDeployCommand {
  version: string;
  downloadUrl: string;
  available: boolean;
  powershell: string;
  runOnPc: string;
  note: string;
  /** OS Deployment admin account ('' = none). */
  deployAdminUser: string;
  deployAdminReady: boolean;
}

export interface NetDeployInstallJob {
  id: string;
  ip: string;
  hostname: string;
  status: 'queued' | 'running' | 'done' | 'failed';
  method: '' | 'winrm' | 'dcom';
  message: string;
  version: string;
  startedAt: string;
  finishedAt?: string;
}

export const netDeployApi = {
  /** Pass a signal to let the admin stop a scan; the server stops probing when the request closes. */
  scan: (targets: string, signal?: AbortSignal) =>
    request<NetDeployScan>('/net-deploy/scan', { method: 'POST', body: { targets }, signal }),
  installCommand: () => request<NetDeployCommand>('/net-deploy/install-command'),
  install: (body: { ip: string; hostname?: string; user?: string; password?: string; useDeployAdmin?: boolean }) =>
    request<NetDeployInstallJob>('/net-deploy/install', { method: 'POST', body }),
  installs: () => request<{ installs: NetDeployInstallJob[] }>('/net-deploy/installs'),
};

// ──────────────────────────
// CCTV API — sites → NVRs → cameras (the server probes each stream over RTSP)
// ──────────────────────────

/** URL style the server detected for the NVR. */
export type CctvVendor = 'hikvision' | 'dahua' | 'uniview';
export type CctvStatus = 'unknown' | 'online' | 'offline' | 'auth_failed' | 'not_found' | 'error';

export interface CctvSite {
  id: number;
  name: string;
  address: string;
  timezone: string;
  notes: string;
  nvrCount: number;
  cameraCount: number;
  onlineCount: number;
  createdAt: string;
  updatedAt: string;
}

export interface CctvNvr {
  id: number;
  siteId: number;
  siteName: string;
  name: string;
  vendor: CctvVendor;
  host: string;
  username: string;
  hasPassword: boolean;
  status: CctvStatus;
  lastCheckedAt: string | null;
  lastError: string;
  notes: string;
  cameraCount: number;
  onlineCount: number;
  sampleRtspUrl: string;
  createdAt: string;
  updatedAt: string;
}

export interface CctvCamera {
  id: number;
  nvrId: number;
  nvrName: string;
  siteId: number;
  siteName: string;
  name: string;
  channel: number;
  stream: 'main' | 'sub';
  rtspUrl: string;
  status: CctvStatus;
  codec: string;
  audioCodec: string;
  lastLatencyMs: number | null;
  lastCheckedAt: string | null;
  lastError: string;
  notes: string;
  createdAt: string;
  updatedAt: string;
}

export interface CctvTestResult {
  status: CctvStatus;
  statusCode?: number;
  codec?: string;
  audioCodec?: string;
  latencyMs: number;
  error?: string;
  rtspUrl: string;
  checkedAt: string;
}

export interface CctvBulkResult {
  created: number;
  /** Channels that already had a camera on that stream. */
  skipped: number;
  channels: number[];
}

export interface CctvSummary {
  sites: number;
  nvrs: number;
  cameras: number;
  online: number;
  offline: number;
  authFailed: number;
  unknown: number;
}

export interface CctvSitePayload {
  name: string;
  address?: string;
  timezone?: string;
  notes?: string;
}

/** password: omit to keep the stored one, '' to clear it. The server always uses RTSP port 554 over TCP. */
export interface CctvNvrPayload {
  siteId: number;
  name: string;
  host: string;
  username?: string;
  password?: string;
  notes?: string;
}

export interface CctvCameraPayload {
  nvrId: number;
  name: string;
  channel: number;
  stream: 'main' | 'sub';
  notes?: string;
}

export interface CctvBulkCameraPayload {
  nvrId: number;
  channelFrom: number;
  channelTo: number;
  stream: 'main' | 'sub';
}

export const cctvApi = {
  summary: () => request<CctvSummary>('/cctv/summary'),

  listSites: () => request<{ sites: CctvSite[]; total: number }>('/cctv/sites'),
  createSite: (body: CctvSitePayload) => request<CctvSite>('/cctv/sites', { method: 'POST', body }),
  updateSite: (id: number, body: CctvSitePayload) => request<CctvSite>(`/cctv/sites/${id}`, { method: 'PUT', body }),
  deleteSite: (id: number) => request<{ message: string }>(`/cctv/sites/${id}`, { method: 'DELETE' }),

  listNvrs: (siteId?: number) =>
    request<{ nvrs: CctvNvr[]; total: number }>('/cctv/nvrs', { params: { siteId } }),
  createNvr: (body: CctvNvrPayload) => request<CctvNvr>('/cctv/nvrs', { method: 'POST', body }),
  updateNvr: (id: number, body: CctvNvrPayload) => request<CctvNvr>(`/cctv/nvrs/${id}`, { method: 'PUT', body }),
  deleteNvr: (id: number) => request<{ message: string }>(`/cctv/nvrs/${id}`, { method: 'DELETE' }),
  testNvr: (id: number) => request<CctvTestResult>(`/cctv/nvrs/${id}/test`, { method: 'POST', body: {} }),

  listCameras: (params: { siteId?: number; nvrId?: number; status?: string; search?: string; page?: number; perPage?: number }) =>
    request<{ data: CctvCamera[]; total: number; page: number; perPage: number; totalPages: number }>('/cctv/cameras', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  createCamera: (body: CctvCameraPayload) => request<CctvCamera>('/cctv/cameras', { method: 'POST', body }),
  /** One camera per channel in [channelFrom, channelTo]; existing channels are skipped. */
  createCamerasBulk: (body: CctvBulkCameraPayload) =>
    request<CctvBulkResult>('/cctv/cameras/bulk', { method: 'POST', body }),
  updateCamera: (id: number, body: CctvCameraPayload) =>
    request<CctvCamera>(`/cctv/cameras/${id}`, { method: 'PUT', body }),
  deleteCamera: (id: number) => request<{ message: string }>(`/cctv/cameras/${id}`, { method: 'DELETE' }),
  testCamera: (id: number) => request<CctvTestResult>(`/cctv/cameras/${id}/test`, { method: 'POST', body: {} }),
};

// ──────────────────────────
// Control room (max-viewer seats) + live CCTV camera video
// ──────────────────────────

export interface ControlRoomViewer {
  userId: string;
  name: string;
  isAdmin: boolean;
  joinedAt: string;
}

export interface ControlRoomState {
  viewers: ControlRoomViewer[];
  maxViewers: number;
}

/** 409 body when the room is full. */
export class ControlRoomFullError extends Error {
  constructor(public state: ControlRoomState, message: string) {
    super(message);
  }
}

/** 410 body: the seat was taken by an admin, opened in another tab, or expired. */
export class ControlRoomKickedError extends Error {
  constructor(public reason: 'admin_priority' | 'opened_elsewhere' | 'expired' | string) {
    super(reason);
  }
}

async function controlRoomPost<T>(path: string): Promise<T> {
  const res = await fetch(`${API_BASE}${path}`, {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: '{}',
  });
  const body = await res.json().catch(() => ({}));
  if (res.status === 409) throw new ControlRoomFullError(body as ControlRoomState, body.message || 'Control room is full');
  if (res.status === 410) throw new ControlRoomKickedError(body.reason || 'expired');
  if (res.status === 401) {
    // Let the shared helper refresh the session and retry once.
    return request<T>(path, { method: 'POST', body: {} });
  }
  if (!res.ok) throw new ApiError(body.message || `Request failed with status ${res.status}`, res.status, body.detail);
  return body as T;
}

export const controlRoomApi = {
  status: () => request<ControlRoomState>('/control-room/status'),
  join: () =>
    controlRoomPost<ControlRoomState & { sessionId: string; iceServers?: IceServerConfig[] }>('/control-room/sessions'),
  heartbeat: (sessionId: string) =>
    controlRoomPost<ControlRoomState>(`/control-room/sessions/${encodeURIComponent(sessionId)}/heartbeat`),
  /** Fire-and-forget; survives page unload. */
  leave: (sessionId: string) => {
    const url = `${API_BASE}/control-room/sessions/${encodeURIComponent(sessionId)}/leave`;
    if (typeof navigator !== 'undefined' && navigator.sendBeacon?.(url)) return;
    void fetch(url, { method: 'POST', credentials: 'include', keepalive: true }).catch(() => {});
  },
};

export const cctvLiveApi = {
  config: () => request<{ iceServers: IceServerConfig[] }>('/cctv/live/config'),
  /** Non-trickle WebRTC: send the complete offer, get the complete answer. */
  watch: (cameraId: number, sdp: string) =>
    request<{ sessionId: string; sdp: string }>(`/cctv/cameras/${cameraId}/live`, { method: 'POST', body: { sdp } }),
  close: (sessionId: string) => {
    const url = `${API_BASE}/cctv/live/${encodeURIComponent(sessionId)}/close`;
    if (typeof navigator !== 'undefined' && navigator.sendBeacon?.(url)) return;
    void fetch(url, { method: 'POST', credentials: 'include', keepalive: true }).catch(() => {});
  },
};

// ──────────────────────────
// Camera Attendance (camera_worker detections from CCTV)
// ──────────────────────────

export type CameraAttendanceStatus = 'present' | 'not_seen' | 'no_face' | 'no_shift';

export interface CameraAttendanceRow {
  employeeId: string;
  employeeName: string;
  department: string;
  status: CameraAttendanceStatus;
  firstSeenAt: string | null;
  lastSeenAt: string | null;
  detections: number;
  bestScore: number;
  firstEventId: string;
  firstCameraName: string;
  hasSnapshot: boolean;
  hasFace: boolean;
  hasShift: boolean;
}

export interface CameraAttendanceEvent {
  id: string;
  employeeId: string;
  employeeName: string;
  cameraId: number | null;
  cameraName: string;
  siteName: string;
  detectedAt: string;
  workDate: string;
  score: number;
  facePx: number;
  hasSnapshot: boolean;
}

export interface CameraWorkerCamera {
  id: number;
  name: string;
  state: 'streaming' | 'connecting' | 'error' | string;
  fps: number;
  faces: number;
  lastFrameAt?: string | null;
  lastError?: string;
}

export interface CameraAttendanceSummary {
  date: string;
  employees: number;
  present: number;
  notSeen: number;
  noFace: number;
  detections: number;
  gateEnabled: boolean;
  worker: {
    online: boolean;
    workerId: string;
    device: string;
    templates: number;
    lastHeartbeatAt: string | null;
    cameras: CameraWorkerCamera[];
    streaming: number;
  };
}

interface CameraPage<T> {
  data: T[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
}

export const cameraAttendanceApi = {
  day: (params: { date?: string; search?: string; status?: string; page?: number; perPage?: number }) =>
    request<CameraPage<CameraAttendanceRow> & { date: string }>('/camera-attendance', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  events: (params: { employeeId?: string; date?: string; cameraId?: number; page?: number; perPage?: number }) =>
    request<CameraPage<CameraAttendanceEvent>>('/camera-attendance/events', {
      params: params as Record<string, string | number | boolean | undefined>,
    }),
  summary: (date?: string) =>
    request<CameraAttendanceSummary>('/camera-attendance/summary', { params: { date } }),
  /** Absolute path for <img src> through the Next rewrite (cookies included). */
  snapshotSrc: (id: string) => `${API_BASE}/camera-attendance/events/${encodeURIComponent(id)}/snapshot`,
};

export interface RuntimeSettings {
  usbBlock: boolean;
  fileTransferBlock: boolean;
  networkLockdown: boolean;
  appBlock: boolean;
  faceVerify: boolean;
  screenGuard: boolean;
  webcam: boolean;
  screenshots: boolean;
  liveStream: boolean;
  antivirus: boolean;
  cameraGate: boolean;
  loginReboot: boolean;
  logonHours: boolean;
  policyGate: boolean;
  dlpEnabled: boolean;
  downloadBlock: boolean;
  uploadBlock: boolean;
  /** Port Control (Device Specs → Ports) on the PCs. */
  portBlock: boolean;
  /** ScreenGuard: alert when a wristwatch / smartwatch is seen on the employee (alert only). */
  screenguardWatch: boolean;
  /** ScreenGuard: alert when earbuds / a handsfree are seen on the employee (alert only). */
  screenguardEarbuds: boolean;
  /** PC clock + time zone set from the server (install, then every 15 min). Default on. */
  clockSync: boolean;
  /** Block screenshots & screen recording on the PCs (Snipping Tool, Game Bar, Print Screen, browser capture). */
  screenCaptureBlock: boolean;
  /** Alert when a fixed disk / volume is removed, added, or changed. */
  diskChangeAlerts: boolean;
  /** Speaker siren for unusual activity while the PC cannot reach the server. */
  offlineTamperSiren: boolean;
  /** Alert when a PC connects, or tries to connect, to a Wi-Fi network. Default on. */
  wifiAlerts: boolean;
  /** Switch the Wi-Fi adapters of the PCs off. Default off. */
  wifiBlock: boolean;
  /** Faint, click-through on-screen watermark (officer / seat / time) across every monitor. Default on. */
  watermark: boolean;
  updatedAt: string;
  updatedBy?: string | null;
  hybridKeys: string[];
}

export type RuntimeSettingsPatch = Partial<
  Omit<RuntimeSettings, 'updatedAt' | 'updatedBy' | 'hybridKeys'>
>;

export const runtimeSettingsApi = {
  get: () => request<RuntimeSettings>('/settings/runtime'),
  update: (data: RuntimeSettingsPatch) =>
    request<RuntimeSettings>('/settings/runtime', { method: 'PUT', body: data }),
};

// ──────────────────────────
// Desktop wallpaper (Settings → Runtime Policies) — one picture for every PC
// ──────────────────────────

export type WallpaperStyle = 'fill' | 'fit' | 'stretch' | 'center' | 'tile' | 'span';

/** GET|POST|PATCH|DELETE /settings/wallpaper (mirrors server dto.WallpaperResponse). */
export interface OrgWallpaper {
  active: boolean;
  sha256: string;
  contentType: string;
  bytes: number;
  width: number;
  height: number;
  style: WallpaperStyle;
  originalName: string;
  version: number;
  updatedAt: string;
  updatedBy?: string | null;
  updatedByName: string;
  /** The server has the wallpaper set but its picture file is gone — upload it again. */
  fileMissing: boolean;
  /** Active PCs that reported this picture as applied. */
  appliedPcs: number;
  failedPcs: number;
  /** PCs that never reported a wallpaper state (tracker older than 0.0.20). */
  notSupportedPcs: number;
  onlinePcs: number;
  totalPcs: number;
}

export const wallpaperApi = {
  get: () => request<OrgWallpaper>('/settings/wallpaper'),
  upload: (file: File, style: WallpaperStyle = 'stretch') => {
    const f = new FormData();
    f.append('file', file);
    f.append('style', style);
    return requestFormData<OrgWallpaper>('/settings/wallpaper', f);
  },
  setStyle: (style: WallpaperStyle) =>
    request<OrgWallpaper>('/settings/wallpaper', { method: 'PATCH', body: { style } }),
  remove: () => request<OrgWallpaper>('/settings/wallpaper', { method: 'DELETE' }),
  /** <img src> through the Next rewrite (cookies included); ?v busts the cache per picture. */
  imageSrc: (sha: string) => `${API_BASE}/settings/wallpaper/image?v=${encodeURIComponent(sha)}`,
};

// ──────────────────────────
// Web sessions (Settings → Active Sessions)
// ──────────────────────────

export interface WebSession {
  id: string;
  userId: string;
  userName: string;
  userEmail: string;
  roleName: string;
  isAdmin: boolean;
  ipAddress: string;
  userAgent: string;
  createdAt: string;
  lastSeenAt: string;
  expiresAt: string;
  /** At least one browser tab of this session is open right now. */
  online: boolean;
  /** The session making this request (cannot be logged out from the list). */
  isCurrent: boolean;
}

export interface WebSessionListResponse {
  data: WebSession[];
  total: number;
  page: number;
  perPage: number;
  totalPages: number;
  onlineCount: number;
}

export const sessionsApi = {
  list: (params: { page?: number; perPage?: number; search?: string; status?: 'online' | 'all'; userId?: string }) =>
    request<WebSessionListResponse>('/auth/sessions', { params }),
  revoke: (id: string) =>
    request<{ revoked: number }>(`/auth/sessions/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  revokeUser: (userId: string) =>
    request<{ revoked: number }>(`/auth/sessions/users/${encodeURIComponent(userId)}`, { method: 'DELETE' }),
  /** One-time ticket for the /auth/session-events WebSocket. */
  ticket: () => request<{ ticket: string }>('/auth/session-ticket'),
};
