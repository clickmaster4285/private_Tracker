package router

import (
	"strings"

	"github.com/alpha-ai-tracker/server/internal/admit"
	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/handlers"
	appMiddleware "github.com/alpha-ai-tracker/server/internal/middleware"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
	"github.com/labstack/echo/v4/middleware"
)

// Setup configures all routes and middleware on the Echo instance.
func Setup(
	e *echo.Echo,
	cfg *config.Config,
	authService *services.AuthService,
	deviceRepo *repository.DeviceRepo,
	userRepo *repository.UserRepo,
	authHandler *handlers.AuthHandler,
	userHandler *handlers.UserHandler,
	employeeHandler *handlers.EmployeeHandler,
	departmentHandler *handlers.DepartmentHandler,
	newSchemaHandler *handlers.NewSchemaHandler,
	monitoringHandler *handlers.MonitoringHandler,
	rbacHandler *handlers.RBACHandler,
	shiftHandler *handlers.ShiftHandler,
	timeAttendanceHandler *handlers.TimeAttendanceHandler,
	geofenceHandler *handlers.GeofenceHandler,
	streamHandler *handlers.StreamHandler,
	wsHandler *handlers.WsHandler,
	dashboardHandler *handlers.DashboardHandler,
	logInsightsHandler *handlers.LogInsightsHandler,
	logGraphicalHandler *handlers.LogGraphicalHandler,
	dlpHandler *handlers.DlpHandler,
	portHandler *handlers.PortHandler,
	releaseHandler *handlers.ReleaseHandler,
	screenshotHandler *handlers.ScreenshotHandler,
	faceHandler *handlers.FaceHandler,
	antivirusHandler *handlers.AntivirusHandler,
	screenGuardHandler *handlers.ScreenGuardHandler,
	cctvHandler *handlers.CCTVHandler,
	controlRoomHandler *handlers.ControlRoomHandler,
	cameraAttendanceHandler *handlers.CameraAttendanceHandler,
	runtimeSettingsHandler *handlers.RuntimeSettingsHandler,
	webSessionHandler *handlers.WebSessionHandler,
	loginSecurityHandler *handlers.LoginSecurityHandler,
) {
	// ─────────────────────────────
	// Global Middleware
	// ─────────────────────────────
	e.Use(middleware.LoggerWithConfig(middleware.LoggerConfig{
		Format: `{"time":"${time_rfc3339}","method":"${method}","uri":"${uri}","status":${status},"latency":"${latency_human}"}` + "\n",
	}))
	e.Use(middleware.Recover())

	// Sync ingestion: body cap 20MB & transparent gzip decompression
	e.Use(BodyLimit())
	e.Use(middleware.Decompress())

	// CORS — allow frontend origin with credentials
	e.Use(middleware.CORSWithConfig(middleware.CORSConfig{
		AllowOrigins:     cfg.CORS.AllowedOrigins,
		AllowMethods:     []string{echo.GET, echo.HEAD, echo.POST, echo.PUT, echo.PATCH, echo.DELETE, echo.OPTIONS},
		AllowHeaders:     []string{"Content-Type", "Authorization", "X-Requested-With", "Range"},
		ExposeHeaders:    []string{"Content-Disposition", "Content-Length", "Content-Range", "Accept-Ranges"},
		AllowCredentials: true,
		MaxAge:           300,
	}))

	// ─────────────────────────────
	// Health Check
	// ─────────────────────────────
	e.GET("/api/v1/health", func(c echo.Context) error {
		return c.JSON(200, map[string]string{
			"status":    "ok",
			"timestamp": c.RealIP(),
		})
	})
	e.GET("/api/v1/server-time", timeAttendanceHandler.ServerTime)

	// FaceWorker internal claim API (shared secret; disabled when FACE_WORKER_API_KEY empty).
	if faceHandler != nil {
		internalFace := e.Group("/api/v1/internal/face-worker")
		internalFace.POST("/claim", faceHandler.WorkerClaimJob)
		internalFace.POST("/jobs/:jobId/lease", faceHandler.WorkerLeaseJob)
		internalFace.POST("/jobs/:jobId/fail", faceHandler.WorkerFailJob)
		internalFace.POST("/jobs/:jobId/complete", faceHandler.WorkerCompleteJob)
		internalFace.POST("/jobs/:jobId/embeddings", faceHandler.WorkerSubmitEmbeddings)
		internalFace.POST("/jobs/:jobId/samples/:sampleId/result", faceHandler.WorkerSampleResult)
		internalFace.GET("/samples/:sampleId/image", faceHandler.WorkerSampleImage)
	}

	// camera_worker internal API (X-Camera-Worker-Key; 503 when CAMERA_WORKER_API_KEY empty).
	if cameraAttendanceHandler != nil {
		internalCam := e.Group("/api/v1/internal/camera-worker")
		internalCam.GET("/config", cameraAttendanceHandler.WorkerConfig)
		internalCam.GET("/templates", cameraAttendanceHandler.WorkerTemplates)
		internalCam.POST("/heartbeat", cameraAttendanceHandler.WorkerHeartbeat)
		internalCam.POST("/detections", cameraAttendanceHandler.WorkerDetection)
	}

	// ─────────────────────────────
	// Admission control (1000-agent scale)
	// ─────────────────────────────
	loginRL := admit.NewLimiter(cfg.Scale.LoginRPS, cfg.Scale.LoginBurst)
	syncRL := admit.NewLimiter(cfg.Scale.SyncRPS, cfg.Scale.SyncBurst)
	screenshotRL := admit.NewLimiter(cfg.Scale.ScreenshotUploadRPS, cfg.Scale.ScreenshotUploadBurst)
	adminRL := admit.NewLimiter(cfg.Scale.AdminSearchRPS, cfg.Scale.AdminSearchBurst)
	syncGate := admit.NewSyncGate(int64(cfg.Scale.SyncMaxConcurrent))
	byIP := func(c echo.Context) string { return c.RealIP() }

	// ─────────────────────────────
	// Public Routes (no auth required)
	// ─────────────────────────────
	a := e.Group("/api/v1/auth")
	a.POST("/login", authHandler.Login, loginRL.Middleware(byIP))
	a.POST("/refresh", authHandler.Refresh)
	if loginSecurityHandler != nil {
		// Second step of a sign-in (code from the authenticator app); same limiter as /login.
		a.POST("/login/verify", loginSecurityHandler.LoginVerify, loginRL.Middleware(byIP))
	}
	a.POST("/employee-login", authHandler.EmployeeLogin, loginRL.Middleware(byIP))

	// Public releases from the server's setup folder (RELEASES_DIR).
	// No JWT / DeviceAuth — /releases visitors and desktop updaters download without login.
	if releaseHandler != nil {
		e.GET("/api/v1/releases", releaseHandler.ListReleases)
		e.GET("/api/v1/downloads/:assetId", releaseHandler.DownloadAsset)
		e.HEAD("/api/v1/downloads/:assetId", releaseHandler.DownloadAsset)
	}

	// ─────────────────────────────
	// Sync Ingestion Routes (Device Authorization Middleware)
	// ─────────────────────────────
	syncGroup := e.Group("/api/v1")
	if deviceRepo != nil {
		syncGroup.Use(appMiddleware.DeviceAuth(deviceRepo, userRepo, authService))
	}
	// Rate-limit + gate only the *sync POST* surface (not presence WS / live push).
	syncAdmit := e.Group("/api/v1")
	if deviceRepo != nil {
		syncAdmit.Use(appMiddleware.DeviceAuth(deviceRepo, userRepo, authService))
	}
	syncAdmit.Use(syncRL.Middleware(byIP))
	syncAdmit.Use(syncGate.Middleware())

	// Phase 1–3 sync POSTs (admission-controlled)
	syncAdmit.POST("/device-hardware/sync", newSchemaHandler.SyncDeviceHardware)
	syncAdmit.POST("/installed-apps/sync", newSchemaHandler.SyncInstalledApps)
	syncAdmit.POST("/installed-packages/sync", newSchemaHandler.SyncInstalledPackages)
	syncAdmit.POST("/network-info/sync", newSchemaHandler.SyncNetworkInfo)
	syncAdmit.POST("/session-events/sync", newSchemaHandler.SyncSessionEvents)
	syncAdmit.POST("/app-sessions/sync", newSchemaHandler.SyncAppSessions)
	syncAdmit.POST("/app-items/sync", newSchemaHandler.SyncAppItems)
	syncAdmit.POST("/app-status/sync", newSchemaHandler.SyncAppStatus)
	syncAdmit.POST("/hardware-devices/sync", newSchemaHandler.SyncHardwareDevices)
	syncAdmit.POST("/permission-status/sync", newSchemaHandler.SyncPermissionStatus)
	syncAdmit.POST("/storage-devices/sync", newSchemaHandler.SyncStorageDevices)
	syncAdmit.POST("/location-samples/sync", newSchemaHandler.SyncLocationSamples)
	if portHandler != nil {
		syncAdmit.POST("/hardware-ports/sync", portHandler.SyncPorts)
	}
	// 24/7 antivirus guard — Windows DlpService engine-health report (DeviceAuth).
	if antivirusHandler != nil {
		syncAdmit.POST("/antivirus/status/sync", antivirusHandler.SyncStatus)
		// Remote-fix command channel: device claims pending commands and reports results.
		syncAdmit.GET("/antivirus/commands/pending", antivirusHandler.PullCommands)
		syncAdmit.POST("/antivirus/commands/result", antivirusHandler.ReportResult)
	}
	// "Remove the account" signal (R4/R5): called by the client AFTER it has drained its
	// unsynced rows. Marks the CALLING machine 'old' and the employee untracked; the client
	// then wipes its local DB + machine id. Lives in the DeviceAuth group because a device
	// token (not a web-admin session) identifies the machine.
	syncAdmit.POST("/devices/self-remove", newSchemaHandler.SelfRemoveAccount)

	syncGroup.GET("/schedules/me", timeAttendanceHandler.GetMySchedule)
	if cameraAttendanceHandler != nil {
		// DLP camera gate: internet stays server-only until a camera sees the employee this shift.
		syncGroup.GET("/camera-attendance/me/gate", cameraAttendanceHandler.MyGate)
	}
	if faceHandler != nil {
		syncGroup.GET("/face-profiles/me", faceHandler.GetMyFaceProfile)
		syncGroup.GET("/face-profiles/me/embeddings", faceHandler.GetMyEmbeddings)
		syncGroup.GET("/face-profiles/me/samples", faceHandler.ListMySamples)
		syncGroup.GET("/face-profiles/me/samples/:sampleId/image", faceHandler.GetMySampleImage)
		syncGroup.POST("/face-profiles/sync-ack", faceHandler.SyncAck)
		syncGroup.POST("/face-profiles/verify-event", faceHandler.VerifyEvent)
		syncAdmit.POST("/face-profiles/verify-events/sync", faceHandler.SyncVerifyEvents)
		syncGroup.GET("/face-models/manifest", faceHandler.ModelManifest)
		syncGroup.GET("/face-models/packages/:packageId", faceHandler.DownloadModelPackage)
	}

	// Security & DLP — device surface (policy pull, alert sync, health, removal verify)
	if dlpHandler != nil {
		syncGroup.GET("/dlp/policy", dlpHandler.GetPolicy)
		syncAdmit.POST("/dlp/policy/ack", dlpHandler.AckPolicy)
		syncAdmit.POST("/dlp/alerts/sync", dlpHandler.SyncAlerts)
		syncAdmit.POST("/dlp/health", dlpHandler.PostHealth)
		syncAdmit.POST("/devices/removal-verify", dlpHandler.VerifyRemovalCode)
	}

	// Live stream — client push socket (DeviceAuth). Web watch/employees live under JWTAuth.
	if streamHandler != nil {
		syncGroup.GET("/live-stream/push", streamHandler.Push)
		syncGroup.POST("/live-stream/uplink-probe", streamHandler.UplinkProbe)
	}

	// Control / presence WebSocket (DeviceAuth) — keep-alive channel, not frame streaming.
	if wsHandler != nil {
		syncGroup.GET("/ws", wsHandler.Connect)
	}

	// Offline-first screenshots upload (DeviceAuth) — separate RL so bursts do not starve sync.
	if screenshotHandler != nil {
		syncGroup.POST("/screenshots/upload", screenshotHandler.Upload, screenshotRL.Middleware(byIP))
	}

	// ScreenGuard (DeviceAuth): model manifest + download, event / alert-snapshot upload.
	if screenGuardHandler != nil {
		syncGroup.GET("/screen-guard/models", screenGuardHandler.ListModels)
		syncGroup.GET("/screen-guard/models/:name", screenGuardHandler.DownloadModel)
		syncGroup.POST("/screen-guard/events/upload", screenGuardHandler.Upload, screenshotRL.Middleware(byIP))
		syncGroup.GET("/screen-guard/lock/:eventId", screenGuardHandler.LockStatus)
		syncGroup.POST("/screen-guard/lock/:eventId/ack", screenGuardHandler.LockAck)
	}

	// ─────────────────────────────
	// Semi-Protected Routes (optional auth)
	// ─────────────────────────────
	semiProtected := e.Group("/api/v1")
	semiProtected.Use(appMiddleware.OptionalAuth(authService))

	semiProtected.GET("/auth/check", authHandler.CheckAuth)

	// ─────────────────────────────
	// Protected Routes (auth required)
	// ─────────────────────────────
	protected := e.Group("/api/v1")
	protected.Use(appMiddleware.JWTAuth(authService))
	// Soft rate-limit admin list/search GETs (100 concurrent admins).
	adminMW := adminRL.Middleware(byIP)
	protected.Use(func(next echo.HandlerFunc) echo.HandlerFunc {
		return func(c echo.Context) error {
			if c.Request().Method != echo.GET {
				return next(c)
			}
			path := c.Path()
			if strings.Contains(path, "/employees") ||
				strings.Contains(path, "/app-sessions") ||
				strings.Contains(path, "/app-items") ||
				strings.Contains(path, "/attendance") ||
				strings.Contains(path, "/dashboard") ||
				strings.Contains(path, "/live-stream/employees") ||
				strings.Contains(path, "/screenshots") {
				return adminMW(next)(c)
			}
			return next(c)
		}
	})

	// Auth
	protected.GET("/auth/me", authHandler.Me)
	protected.GET("/auth/profile", authHandler.GetProfile)
	protected.POST("/auth/logout", authHandler.Logout)

	// Web sessions: Settings → Active Sessions (list + log out now) and the per-tab push
	// socket that logs a revoked browser out immediately. The WS uses a one-time ticket.
	if webSessionHandler != nil {
		protected.GET("/auth/sessions", webSessionHandler.List)
		protected.DELETE("/auth/sessions/:id", webSessionHandler.Revoke)
		protected.DELETE("/auth/sessions/users/:userId", webSessionHandler.RevokeUser)
		protected.GET("/auth/session-ticket", webSessionHandler.Ticket)
		e.GET("/api/v1/auth/session-events", webSessionHandler.Events)
	}

	// Stronger sign-in (migration 129): own second factor, automatic sign-out clock, and
	// Settings → Login Security.
	if loginSecurityHandler != nil {
		protected.POST("/auth/activity", loginSecurityHandler.Activity)
		protected.GET("/auth/2fa", loginSecurityHandler.TwoFactorStatus)
		protected.POST("/auth/2fa/setup", loginSecurityHandler.TwoFactorSetup)
		protected.POST("/auth/2fa/enable", loginSecurityHandler.TwoFactorEnable)
		protected.POST("/auth/2fa/disable", loginSecurityHandler.TwoFactorDisable)
		protected.POST("/auth/2fa/recovery-codes", loginSecurityHandler.TwoFactorRecoveryCodes)
		protected.GET("/auth/security", loginSecurityHandler.GetSettings)
		protected.PUT("/auth/security", loginSecurityHandler.PutSettings)
		protected.GET("/auth/security/events", loginSecurityHandler.Events)
		protected.GET("/auth/security/accounts", loginSecurityHandler.Accounts)
		protected.DELETE("/auth/security/accounts/:id/2fa", loginSecurityHandler.ResetAccount)
		protected.POST("/auth/security/accounts/:id/unlock", loginSecurityHandler.UnlockAccount)
	}

	// Users
	users := protected.Group("/users")
	users.GET("", userHandler.ListUsers)
	users.GET("/:id", userHandler.GetUser)
	users.POST("", userHandler.CreateUser)
	users.PUT("/:id", userHandler.UpdateUser)
	users.DELETE("/:id", userHandler.DeleteUser)

	// Employees
	employees := protected.Group("/employees")
	employees.GET("", employeeHandler.ListEmployees)
	employees.GET("/:id/detail", newSchemaHandler.GetEmployeeDetail)
	employees.GET("/:id/devices", authHandler.ListEmployeeDevices)
	employees.POST("/:id/devices/remove", newSchemaHandler.RemoveEmployeeDevice)
	if dlpHandler != nil {
		employees.POST("/:id/machines/:machineId/lockdown-pause", dlpHandler.PauseMachineLockdown)
	}
	employees.POST("/import", employeeHandler.ImportEmployees)
	employees.GET("/export", employeeHandler.ExportEmployees)
	employees.GET("/:id", employeeHandler.GetEmployee)
	employees.POST("", employeeHandler.CreateEmployee)
	employees.PUT("/:id", employeeHandler.UpdateEmployee)
	employees.DELETE("/:id", employeeHandler.DeleteEmployee)
	employees.POST("/:id/generate-secret", employeeHandler.GenerateSecret)
	if faceHandler != nil {
		employees.POST("/:id/face-enrollment", faceHandler.CreateEnrollment)
		employees.POST("/:id/face-enrollment/:jobId/retry", faceHandler.RetryEnrollment)
		employees.POST("/:id/face-enrollment/:jobId/reprocess", faceHandler.ReprocessEnrollment)
		protected.GET("/face-worker/status", faceHandler.WorkerStatus)
		// Static "samples" segment before :jobId so image URLs never bind jobId="samples".
		employees.GET("/:id/face-enrollment/samples/:sampleId/image", faceHandler.GetEnrollmentSampleImage)
		employees.GET("/:id/face-enrollment/:jobId", faceHandler.GetEnrollmentJob)
		employees.GET("/:id/face-profile/samples", faceHandler.ListProfileSamples)
		employees.GET("/:id/face-profile/embeddings", faceHandler.GetProfileEmbeddings)
		employees.PATCH("/:id/face-profile/embeddings/:embeddingId", faceHandler.UpdateProfileEmbedding)
		employees.DELETE("/:id/face-profile/embeddings/:embeddingId", faceHandler.DeleteProfileEmbedding)
		employees.GET("/:id/face-profile", faceHandler.GetFaceProfile)
		employees.DELETE("/:id/face-profile", faceHandler.DeleteFaceProfile)
		protected.GET("/face-verify/events", faceHandler.ListVerifyEvents)
		protected.GET("/face-verify/events/:id", faceHandler.GetVerifyEvent)
	}

	// Device Revocation
	protected.POST("/devices/:id/revoke", authHandler.RevokeDevice)

	// App Sessions listing (protected — web admin access)
	if dashboardHandler != nil {
		protected.GET("/dashboard/summary", dashboardHandler.GetSummary)
	}
	if logInsightsHandler != nil {
		protected.GET("/logs/insights", logInsightsHandler.GetInsights)
	}
	if logGraphicalHandler != nil {
		protected.GET("/logs/graphical", logGraphicalHandler.GetGraphical)
	}

	protected.GET("/app-sessions/usage/sessions", newSchemaHandler.ListAppSessionsForApp)
	protected.GET("/app-sessions/usage", newSchemaHandler.ListAppSessionsUsage)
	protected.GET("/app-sessions", newSchemaHandler.ListAppSessions)

	// Hours Insights
	protected.GET("/hours-insights", newSchemaHandler.GetHoursInsights)

	// App Items listing (protected — web admin access)
	// usage MUST be registered before the bare /app-items list route.
	protected.GET("/app-items/usage", newSchemaHandler.ListAppItemsUsage)
	protected.GET("/app-items", newSchemaHandler.ListAppItems)

	// Location samples (Phase 3 GPS — web admin access)
	protected.GET("/location-samples", newSchemaHandler.ListLocationSamples)

	// Geofence zones (Phase 3 GPS B.8)
	geofence := protected.Group("/geofence-zones")
	geofence.GET("", geofenceHandler.ListZones)
	geofence.POST("", geofenceHandler.CreateZone)
	geofence.PUT("/:id", geofenceHandler.UpdateZone)
	geofence.DELETE("/:id", geofenceHandler.DeleteZone)

	// CCTV: sites → NVRs → cameras (the server probes each stream over RTSP)
	if cctvHandler != nil {
		cctv := protected.Group("/cctv")
		cctv.GET("/summary", cctvHandler.Summary)
		cctv.GET("/sites", cctvHandler.ListSites)
		cctv.POST("/sites", cctvHandler.CreateSite)
		cctv.PUT("/sites/:id", cctvHandler.UpdateSite)
		cctv.DELETE("/sites/:id", cctvHandler.DeleteSite)
		cctv.GET("/nvrs", cctvHandler.ListNVRs)
		cctv.POST("/nvrs", cctvHandler.CreateNVR)
		cctv.PUT("/nvrs/:id", cctvHandler.UpdateNVR)
		cctv.DELETE("/nvrs/:id", cctvHandler.DeleteNVR)
		cctv.POST("/nvrs/:id/test", cctvHandler.TestNVR)
		cctv.GET("/cameras", cctvHandler.ListCameras)
		cctv.POST("/cameras", cctvHandler.CreateCamera)
		cctv.POST("/cameras/bulk", cctvHandler.CreateCamerasBulk)
		cctv.PUT("/cameras/:id", cctvHandler.UpdateCamera)
		cctv.DELETE("/cameras/:id", cctvHandler.DeleteCamera)
		cctv.POST("/cameras/:id/test", cctvHandler.TestCamera)
	}

	// Control room: max-viewer seats + live CCTV video (server pulls RTSP, serves WebRTC)
	if controlRoomHandler != nil {
		protected.GET("/control-room/status", controlRoomHandler.Status)
		protected.POST("/control-room/sessions", controlRoomHandler.Join)
		protected.POST("/control-room/sessions/:id/heartbeat", controlRoomHandler.Heartbeat)
		protected.POST("/control-room/sessions/:id/leave", controlRoomHandler.Leave)
		protected.GET("/cctv/live/config", controlRoomHandler.LiveConfig)
		protected.POST("/cctv/cameras/:id/live", controlRoomHandler.CameraLive)
		protected.POST("/cctv/live/:sessionId/close", controlRoomHandler.CameraLiveClose)
	}

	// Departments
	depts := protected.Group("/departments")
	depts.GET("", departmentHandler.ListDepartments)
	depts.POST("", departmentHandler.CreateDepartment)
	depts.PUT("/:id", departmentHandler.UpdateDepartment)
	depts.DELETE("/:id", departmentHandler.DeleteDepartment)

	// Monitoring configuration (types, categories, app/site classification)
	monitoring := protected.Group("/monitoring")
	monitoring.GET("/types", monitoringHandler.ListTypes)
	monitoring.POST("/types", monitoringHandler.CreateType)
	monitoring.PUT("/types/:id", monitoringHandler.UpdateType)
	monitoring.DELETE("/types/:id", monitoringHandler.DeleteType)
	monitoring.GET("/categories", monitoringHandler.ListCategories)
	monitoring.POST("/categories", monitoringHandler.CreateCategory)
	monitoring.PUT("/categories/:id", monitoringHandler.UpdateCategory)
	monitoring.DELETE("/categories/:id", monitoringHandler.DeleteCategory)
	monitoring.GET("/apps", monitoringHandler.ListApps)
	monitoring.PATCH("/apps/:id", monitoringHandler.UpdateAppClassification)
	monitoring.GET("/apps/:id/icon", monitoringHandler.GetAppIcon)
	monitoring.GET("/websites", monitoringHandler.ListWebsites)
	monitoring.POST("/websites", monitoringHandler.CreateWebsite)
	monitoring.PATCH("/websites/:id", monitoringHandler.UpdateSiteClassification)

	// Security & DLP — admin surface
	if dlpHandler != nil {
		dlp := protected.Group("/dlp")
		dlp.GET("/rules", dlpHandler.ListRules)
		dlp.POST("/rules", dlpHandler.CreateRule)
		dlp.GET("/rules/:id", dlpHandler.GetRule)
		dlp.GET("/rules/:id/history", dlpHandler.ListDlpRuleRevisions)
		dlp.PATCH("/rules/:id", dlpHandler.UpdateRule)
		dlp.DELETE("/rules/:id", dlpHandler.DeleteRule)
		dlp.POST("/rules/publish", dlpHandler.Publish)
		dlp.GET("/lockdown", dlpHandler.GetLockdownDraft)
		dlp.PUT("/lockdown", dlpHandler.UpdateLockdownDraft)
		dlp.GET("/lockdown/hosts", dlpHandler.ListAllowHosts)
		dlp.POST("/lockdown/hosts", dlpHandler.CreateAllowHost)
		dlp.PATCH("/lockdown/hosts/:id", dlpHandler.UpdateAllowHost)
		dlp.DELETE("/lockdown/hosts/:id", dlpHandler.DeleteAllowHost)
		dlp.GET("/lockdown/apps", dlpHandler.ListAllowApps)
		dlp.POST("/lockdown/apps", dlpHandler.CreateAllowApp)
		dlp.PATCH("/lockdown/apps/:id", dlpHandler.UpdateAllowApp)
		dlp.DELETE("/lockdown/apps/:id", dlpHandler.DeleteAllowApp)
		dlp.GET("/alerts", dlpHandler.ListAlerts)
		dlp.GET("/alerts/by-pc", dlpHandler.AlertsByPC) // per system, then per employee
		dlp.GET("/alerts/:id/history", dlpHandler.ListAlertHistory)
		dlp.PATCH("/alerts/:id", dlpHandler.UpdateAlert)
		webBlocker := protected.Group("/web-blocker")
		webBlocker.GET("/rules", dlpHandler.ListWebBlockerRules)
		webBlocker.POST("/domains/expand", dlpHandler.ExpandWebBlockerDomains)
		webBlocker.GET("/rules/:id", dlpHandler.GetWebBlockerRule)
		webBlocker.GET("/rules/:id/history", dlpHandler.ListWebBlockerRevisions)
		webBlocker.POST("/rules", dlpHandler.CreateWebBlockerRule)
		webBlocker.PATCH("/rules/:id", dlpHandler.UpdateWebBlockerRule)
		webBlocker.DELETE("/rules/:id", dlpHandler.DeleteWebBlockerRule)
		protected.GET("/shadow-it/apps", dlpHandler.ListShadowIt)
		protected.PATCH("/shadow-it/apps/:id", dlpHandler.UpdateShadowIt)
		protected.POST("/devices/removal-code", dlpHandler.IssueRemovalCode)
	}

	// 24/7 antivirus guard — fleet engine health (web /antivirus). Detections / tamper
	// events are DLP alerts (types malware / av_tamper) under /dlp/alerts.
	if antivirusHandler != nil {
		protected.GET("/antivirus/status", antivirusHandler.ListStatus)
		// Admin-side remote fix: queue a scan / remediation, view command history.
		protected.POST("/antivirus/commands", antivirusHandler.QueueCommand)
		protected.GET("/antivirus/commands", antivirusHandler.ListCommands)
	}

	// Hardware & Port Control — inventory (read) + device-control rules (CRUD, auto-publish)
	if portHandler != nil {
		protected.GET("/hardware-ports", portHandler.ListPorts)
		dc := protected.Group("/device-control")
		dc.GET("/rules", portHandler.ListRules)
		dc.POST("/rules", portHandler.CreateRule)
		dc.PATCH("/rules/:id", portHandler.UpdateRule)
		dc.DELETE("/rules/:id", portHandler.DeleteRule)
	}

	// RBAC: module catalog + roles with per-submodule permissions
	protected.GET("/modules", rbacHandler.ListModules)

	// Org runtime feature flags (Settings → Tracking). Auto-publishes into DLP clientFlags.
	if runtimeSettingsHandler != nil {
		protected.GET("/settings/runtime", runtimeSettingsHandler.Get)
		protected.PUT("/settings/runtime", runtimeSettingsHandler.Update)
	}

	rolesGroup := protected.Group("/roles")
	rolesGroup.GET("", rbacHandler.ListRoles)
	rolesGroup.POST("", rbacHandler.CreateRole)
	rolesGroup.PUT("/:id", rbacHandler.UpdateRole)
	rolesGroup.DELETE("/:id", rbacHandler.DeleteRole)

	// Shifts: catalog CRUD + dropdown list (the /api/v1/shifts/all endpoint
	// feeds the employee-form and self-service-profile dropdowns).
	shifts := protected.Group("/shifts")
	shifts.GET("", shiftHandler.ListShifts)
	shifts.GET("/all", shiftHandler.ListAllShifts)
	shifts.POST("", shiftHandler.CreateShift)
	shifts.PUT("/:id", shiftHandler.UpdateShift)
	shifts.DELETE("/:id", shiftHandler.DeleteShift)

	// "Give extra time" per employee (minutes before shift start / after shift end).
	extensions := protected.Group("/shift-extensions")
	extensions.GET("", timeAttendanceHandler.ListShiftExtensions)
	extensions.POST("", timeAttendanceHandler.CreateShiftExtension)
	extensions.DELETE("/:id", timeAttendanceHandler.DeleteShiftExtension)

	// Extra shifts per employee per PC, optionally replacing another employee on the same PC.
	assignments := protected.Group("/shift-assignments")
	assignments.GET("", timeAttendanceHandler.ListShiftAssignments)
	assignments.POST("", timeAttendanceHandler.CreateShiftAssignment)
	assignments.DELETE("/:id", timeAttendanceHandler.DeleteShiftAssignment)

	holidays := protected.Group("/holidays")
	holidays.GET("", timeAttendanceHandler.ListHolidays)
	holidays.POST("", timeAttendanceHandler.CreateHoliday)
	holidays.PUT("/:id", timeAttendanceHandler.UpdateHoliday)
	holidays.DELETE("/:id", timeAttendanceHandler.DeleteHoliday)

	if cameraAttendanceHandler != nil {
		protected.GET("/camera-attendance", cameraAttendanceHandler.ListDay)
		protected.GET("/camera-attendance/summary", cameraAttendanceHandler.Summary)
		protected.GET("/camera-attendance/events", cameraAttendanceHandler.ListEvents)
		protected.GET("/camera-attendance/events/:id/snapshot", cameraAttendanceHandler.Snapshot)
	}
	protected.GET("/attendance/today", timeAttendanceHandler.GetToday)
	protected.GET("/attendance/events", timeAttendanceHandler.GetDayEvents)
	protected.GET("/attendance/range", timeAttendanceHandler.GetRange)

	// Live stream — web admin surface.
	// employees + watch-ticket stay under JWTAuth (cookies work on REST).
	// watch WebSocket is public but requires a one-time ticket (browsers often
	// omit httpOnly cookies on cross-port WS handshakes to :8080 from :3000).
	if streamHandler != nil {
		protected.GET("/live-stream/employees", streamHandler.ListEmployees)
		protected.GET("/live-stream/watch-ticket", streamHandler.IssueWatchTicket)
		e.GET("/api/v1/live-stream/watch", streamHandler.Watch)
	}

	if screenshotHandler != nil {
		protected.GET("/screenshots", screenshotHandler.List)
		protected.GET("/screenshots/:id/image", screenshotHandler.Image)
	}

	// ScreenGuard admin (JWT): alerts + presence timeline, roll-up, snapshot image.
	if screenGuardHandler != nil {
		protected.GET("/screen-guard/events", screenGuardHandler.List)
		protected.GET("/screen-guard/summary", screenGuardHandler.Summary)
		protected.GET("/screen-guard/events/:id/snapshot", screenGuardHandler.Snapshot)
		protected.GET("/screen-guard/events/:id/screen", screenGuardHandler.Screen)
		protected.GET("/screen-guard/events/:id/clean", screenGuardHandler.Clean)
		protected.GET("/screen-guard/locks", screenGuardHandler.ListLocks)
		protected.POST("/screen-guard/locks/unlock-all", screenGuardHandler.UnlockAll)
		protected.POST("/screen-guard/locks/:id/unlock", screenGuardHandler.Unlock)
	}
}

// BodyLimit caps request bodies at 20 MB (sync batches). PC Backup packs (restic,
// /api/v1/backup/repo/*) can be ~24 MB and the backup handler enforces its own per-file cap,
// so that path skips this limit.
func BodyLimit() echo.MiddlewareFunc {
	return middleware.BodyLimitWithConfig(middleware.BodyLimitConfig{
		Limit: "20M",
		Skipper: func(c echo.Context) bool {
			return strings.HasPrefix(c.Request().URL.Path, "/api/v1/backup/repo")
		},
	})
}
