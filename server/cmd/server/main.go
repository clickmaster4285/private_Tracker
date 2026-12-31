package main

import (
	"context"
	"errors"
	"log"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"syscall"
	"time"

	"github.com/alpha-ai-tracker/server/internal/clientip"
	"github.com/alpha-ai-tracker/server/internal/cache"
	"github.com/alpha-ai-tracker/server/internal/cctvstream"
	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/database"
	"github.com/alpha-ai-tracker/server/internal/handlers"
	"github.com/alpha-ai-tracker/server/internal/jobs"
	"github.com/alpha-ai-tracker/server/internal/queue"
	goredis "github.com/alpha-ai-tracker/server/internal/redis"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/router"
	"github.com/alpha-ai-tracker/server/internal/scale"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/alpha-ai-tracker/server/internal/stream"
	"github.com/alpha-ai-tracker/server/internal/ws"
	"github.com/labstack/echo/v4"
	goredisv9 "github.com/redis/go-redis/v9"

	appMiddleware "github.com/alpha-ai-tracker/server/internal/middleware"
)

func main() {
	log.SetFlags(log.LstdFlags | log.Lshortfile)
	log.Println("[server] Alpha AI Tracker — Starting...")

	// ────────────────
	// Load Config
	// ────────────────
	cfg, err := config.Load()
	if err != nil {
		log.Fatalf("[server] failed to load config: %v", err)
	}
	log.Printf("[server] configured for http://%s", cfg.ServerAddr())

	// ────────────────
	// Database
	// ────────────────
	pool, err := database.NewPool(cfg.Database)
	if err != nil {
		log.Fatalf("[server] database connection failed: %v", err)
	}
	defer pool.Close()

	// Run migrations
	migrationsDir := findMigrationsDir()
	if err := database.RunMigrations(pool, migrationsDir); err != nil {
		log.Fatalf("[server] migration failed: %v", err)
	}

	// ────────────────
	// Redis
	// ────────────────
	redisAddr := cfg.Redis.Host + ":" + itoa(cfg.Redis.Port)
	redisClient, err := goredis.NewClient(redisAddr, cfg.Redis.Password, cfg.Redis.DB)
	if err != nil {
		log.Printf("[server] WARNING: Redis connection failed: %v — employee secrets will not work", err)
		redisClient = nil
	}
	if redisClient != nil {
		defer redisClient.Close()
		log.Printf("[server] connected to Redis at %s", redisAddr)
	}

	// ────────────────
	// Dependencies (DI)
	// ────────────────
	userRepo := repository.NewUserRepo(pool)
	employeeRepo := repository.NewEmployeeRepo(pool)
	deviceRepo := repository.NewDeviceRepo(pool)
	departmentRepo := repository.NewDepartmentRepo(pool)
	newSchemaRepo := repository.NewNewSchemaRepo(pool)
	monitoringRepo := repository.NewMonitoringRepo(pool)
	dlpRepo := repository.NewDlpRepo(pool)
	rbacRepo := repository.NewRBACRepo(pool)
	refreshTokenRepo := repository.NewRefreshTokenRepo(pool)
	shiftRepo := repository.NewShiftRepo(pool)
	timeAttendanceRepo := repository.NewTimeAttendanceRepo(pool)
	authService := services.NewAuthService(userRepo, rbacRepo, refreshTokenRepo, cfg.JWT, cfg.Admin)
	userService := services.NewUserService(userRepo, rbacRepo, employeeRepo)
	// Web-dashboard sessions (migration 097): Settings → Active Sessions + instant logout.
	var sessionRedis *goredisv9.Client
	if redisClient != nil {
		sessionRedis = redisClient.Underlying()
	}
	webSessionService := services.NewWebSessionService(repository.NewWebSessionRepo(pool), sessionRedis)
	authService.SetSessions(webSessionService)
	// Suspending or deleting a user logs every browser of that user out at once.
	userService.SetSessionRevoker(func(ctx context.Context, userID, reason string) {
		if n, err := webSessionService.RevokeAllForUser(ctx, userID, "", "", reason); err != nil {
			log.Printf("[sessions] revoke user %s (%s): %v", userID, reason, err)
		} else if n > 0 {
			log.Printf("[sessions] user %s %s: %d session(s) logged out", userID, reason, n)
		}
	})
	employeeService := services.NewEmployeeService(employeeRepo, shiftRepo, redisClient)
	departmentService := services.NewDepartmentService(departmentRepo, employeeRepo)
	geofenceRepo := repository.NewGeofenceRepo(pool)
	geofenceService := services.NewGeofenceService(geofenceRepo)
	newSchemaService := services.NewNewSchemaService(newSchemaRepo, employeeRepo, geofenceService)
	monitoringService := services.NewMonitoringService(monitoringRepo)
	runtimeSettingsRepo := repository.NewRuntimeSettingsRepo(pool)
	dlpService := services.NewDlpService(dlpRepo, cfg.DlpRemovalCodeTTLMin).
		WithPlatformAllow(services.CompilePlatformAllowHosts(cfg)).
		WithDeviceRepo(deviceRepo).
		WithRuntimeSettings(runtimeSettingsRepo)
	runtimeSettingsService := services.NewRuntimeSettingsService(
		runtimeSettingsRepo, dlpService,
		cfg.LiveStream.Enabled, cfg.CameraAttendance.GateEnabled,
	)
	portRepo := repository.NewPortRepo(pool)
	antivirusService := services.NewAntivirusService(repository.NewAntivirusRepo(pool))
	portService := services.NewPortService(portRepo, dlpService)
	rbacService := services.NewRBACService(rbacRepo)
	shiftService := services.NewShiftService(shiftRepo, cfg.DefaultShiftTimezone)
	timeAttendanceService := services.NewTimeAttendanceService(timeAttendanceRepo)

	// Cast Redis client to interface
	var redisInterface services.RedisClientInterface
	if redisClient != nil {
		redisInterface = redisClient
	}

	authHandler := handlers.NewAuthHandler(authService, userService, employeeRepo, deviceRepo, redisInterface, cfg.JWT)
	userHandler := handlers.NewUserHandler(userService)
	employeeHandler := handlers.NewEmployeeHandler(employeeService)
	departmentHandler := handlers.NewDepartmentHandler(departmentService)
	newSchemaHandler := handlers.NewNewSchemaHandler(newSchemaService, authService)
	monitoringHandler := handlers.NewMonitoringHandler(monitoringService)
	dlpHandler := handlers.NewDlpHandler(dlpService, employeeRepo)
	portHandler := handlers.NewPortHandler(portService)
	antivirusHandler := handlers.NewAntivirusHandler(antivirusService)
	rbacHandler := handlers.NewRBACHandler(rbacService)
	shiftHandler := handlers.NewShiftHandler(shiftService)
	timeAttendanceHandler := handlers.NewTimeAttendanceHandler(timeAttendanceService)
	timeAttendanceHandler.SetTimezone(cfg.DefaultShiftTimezone)
	geofenceHandler := handlers.NewGeofenceHandler(geofenceService)

	iceServers := make([]stream.ICEServerConfig, 0, 2)
	if len(cfg.LiveStream.STUNURLs) > 0 {
		iceServers = append(iceServers, stream.ICEServerConfig{URLs: cfg.LiveStream.STUNURLs})
	}
	if len(cfg.LiveStream.TURNURLs) > 0 {
		iceServers = append(iceServers, stream.ICEServerConfig{
			URLs:       cfg.LiveStream.TURNURLs,
			Username:   cfg.LiveStream.TURNUser,
			Credential: cfg.LiveStream.TURNPass,
		})
	}
	instanceID := scale.ResolveInstanceID(cfg.Server.InstanceID)
	log.Printf("[server] instance id=%s publicURL=%q", instanceID, cfg.Server.InstancePublicURL)

	streamHub := stream.NewHub(stream.Config{
		Enabled:                cfg.LiveStream.Enabled,
		MaxStreams:             cfg.LiveStream.MaxStreams,
		MaxWatchersPerEmployee: cfg.LiveStream.MaxWatchersPerEmployee,
		IdleSec:                cfg.LiveStream.IdleSec,
		MaxBitrateKbps:         cfg.LiveStream.MaxBitrateKbps,
		ICEServers:             iceServers,
		InstanceID:             instanceID,
		InstancePublicURL:      cfg.Server.InstancePublicURL,
	})
	defer streamHub.Close()
	runtimeSettingsService.SetLiveStreamEnabler(streamHub)
	if err := runtimeSettingsService.LoadCache(context.Background()); err != nil {
		log.Printf("[server] WARNING: runtime settings load failed: %v — using env defaults", err)
	}

	presenceHub := ws.NewHub(ws.Config{
		Enabled:        cfg.PresenceWS.Enabled,
		MaxConnections: cfg.PresenceWS.MaxConnections,
		InstanceID:     instanceID,
	})
	defer presenceHub.Close()
	// Push "policy_changed" over the presence socket on every DLP publish so PCs pull now
	// instead of waiting for ALPHA_DLP_POLICY_POLL_SEC (was: rules looked "restart-only").
	dlpService.SetPolicyNotifier(presenceHub.BroadcastPolicyChanged)
	// Shift edits / reassignments: same push, so trackers re-pull the shift right away and the
	// face lock / end-of-shift sign-out use the new hours (not the 5-minute schedule timer).
	shiftService.SetChangeNotifier(presenceHub.BroadcastPolicyChanged)
	employeeService.SetShiftChangeNotifier(presenceHub.BroadcastPolicyChanged)
	employeeService.SetShiftPCCheck(func(ctx context.Context, employeeID string, shiftID int) (string, error) {
		return repository.MainShiftPCConflict(ctx, pool, employeeID, shiftID, "")
	})
	timeAttendanceService.SetChangeNotifier(presenceHub.BroadcastPolicyChanged)

	// Phase 2: when Redis is up, share presence + watch tickets + publisher routing.
	if redisClient != nil {
		presenceHub.SetBackend(redisClient)
		streamHub.SetCluster(redisClient)
		log.Println("[server] live-stream cluster: Redis presence + tickets + publisher registry enabled")
	} else {
		log.Println("[server] live-stream cluster: Redis unavailable — single-instance local hubs only")
	}

	wsHandler := handlers.NewWsHandler(presenceHub, deviceRepo, cfg.CORS.AllowedOrigins)
	if cfg.PresenceWS.Enabled {
		log.Printf("[server] presence ws enabled (maxConnections=%d)", cfg.PresenceWS.MaxConnections)
	} else {
		log.Println("[server] presence ws disabled")
	}

	if len(cfg.LiveStream.TURNURLs) == 0 {
		log.Println("[server] WARNING: WEBRTC_TURN_URLS is empty — remote clients behind CGNAT/firewall will fail ICE. Provision coturn (or equivalent) on/near this VPS domain before calling live-stream production. TURN doubles media bandwidth on the relayed path.")
	} else {
		log.Printf("[server] webrtc TURN configured (%d url(s))", len(cfg.LiveStream.TURNURLs))
	}

	streamHandler := handlers.NewStreamHandler(
		streamHub, presenceHub, employeeRepo, timeAttendanceRepo, deviceRepo, cfg.CORS.AllowedOrigins,
	)
	if cfg.LiveStream.Enabled {
		log.Printf("[server] live-stream webrtc sfu enabled (maxStreams=%d bitrate=%dkbps)", cfg.LiveStream.MaxStreams, cfg.LiveStream.MaxBitrateKbps)
	} else {
		log.Println("[server] live-stream hub disabled")
	}

	dashboardRepo := repository.NewDashboardRepo(pool)
	dashboardService := services.NewDashboardService(
		dashboardRepo, employeeRepo, timeAttendanceRepo, timeAttendanceService, streamHub, presenceHub,
	)
	if redisClient != nil && cfg.Scale.DashboardCacheTTLSec > 0 {
		dashboardService.WithCache(
			cache.New(redisClient.Underlying()),
			time.Duration(cfg.Scale.DashboardCacheTTLSec)*time.Second,
		)
		log.Printf("[server] dashboard summary Redis cache ttl=%ds", cfg.Scale.DashboardCacheTTLSec)
	}
	dashboardHandler := handlers.NewDashboardHandler(dashboardService)

	logInsightsRepo := repository.NewLogInsightsRepo(pool)
	logInsightsService := services.NewLogInsightsService(logInsightsRepo)
	logInsightsHandler := handlers.NewLogInsightsHandler(logInsightsService)

	logGraphicalRepo := repository.NewLogGraphicalRepo(pool)
	logGraphicalService := services.NewLogGraphicalService(logGraphicalRepo)
	logGraphicalHandler := handlers.NewLogGraphicalHandler(logGraphicalService)

	releaseService := services.NewLocalReleaseService(cfg.Releases.Dir)
	releaseHandler := handlers.NewReleaseHandler(
		releaseService,
		cfg.Releases.MaxConcurrentDownloads,
		cfg.Releases.DownloadRetryAfterSec,
	)
	if st, err := os.Stat(releaseService.Dir()); err == nil && st.IsDir() {
		log.Printf("[server] releases served from %s (/api/v1/releases, /api/v1/downloads maxConcurrent=%d)",
			releaseService.Dir(), cfg.Releases.MaxConcurrentDownloads)
	} else {
		log.Printf("[server] WARNING: releases dir %s not found — /api/v1/releases returns an empty list until installers are added", releaseService.Dir())
	}

	screenshotRepo := repository.NewScreenshotRepo(pool)
	screenshotService := services.NewScreenshotService(
		screenshotRepo, cfg.Screenshots.Dir, cfg.Screenshots.MaxUploadBytes,
	)
	if err := os.MkdirAll(screenshotService.RootDir(), 0o755); err != nil {
		log.Printf("[server] WARNING: could not create screenshots dir %s: %v", screenshotService.RootDir(), err)
	} else {
		log.Printf("[server] screenshots store %s (max upload %d bytes; no retention purge)",
			screenshotService.RootDir(), screenshotService.MaxBytes())
	}
	screenshotHandler := handlers.NewScreenshotHandler(screenshotService)

	screenGuardService := services.NewScreenGuardService(
		repository.NewScreenGuardRepo(pool), cfg.ScreenGuard.MediaDir, cfg.ScreenGuard.ModelsDir, cfg.ScreenGuard.MaxSnapshotBytes,
	)
	if err := os.MkdirAll(screenGuardService.MediaDir(), 0o755); err != nil {
		log.Printf("[server] WARNING: could not create screen guard dir %s: %v", screenGuardService.MediaDir(), err)
	}
	if models := screenGuardService.Models(); len(models) < len(services.ScreenGuardModelNames) {
		log.Printf("[server] WARNING: screen guard models incomplete in %s (%d found) — PCs cannot start ScreenGuard until they are there", cfg.ScreenGuard.ModelsDir, len(models))
	} else {
		log.Printf("[server] screen guard: %d models in %s, snapshots in %s", len(models), cfg.ScreenGuard.ModelsDir, screenGuardService.MediaDir())
	}
	screenGuardHandler := handlers.NewScreenGuardHandler(screenGuardService)

	cctvService, err := services.NewCCTVService(repository.NewCCTVRepo(pool), services.CCTVConfig{
		CredentialKey:    cfg.CCTV.CredentialKey,
		ProbeTimeout:     time.Duration(cfg.CCTV.ProbeTimeoutSec) * time.Second,
		ProbeConcurrency: cfg.CCTV.ProbeConcurrency,
		HealthInterval:   time.Duration(cfg.CCTV.HealthIntervalSec) * time.Second,
	})
	if err != nil {
		log.Fatalf("[server] cctv: %v", err)
	}
	cctvHandler := handlers.NewCCTVHandler(cctvService)

	cctvLive := cctvstream.NewManager(cctvstream.Config{
		MaxRelays:         cfg.CCTV.LiveMaxCameras,
		MaxViewers:        cfg.CCTV.LiveMaxViewers,
		ProbeTimeout:      time.Duration(cfg.CCTV.ProbeTimeoutSec) * time.Second,
		FFmpegPath:        cctvstream.ResolveFFmpeg(cfg.CCTV.FFmpegPath),
		TranscodeMaxWidth: cfg.CCTV.TranscodeMaxWidth,
		TranscodeKbps:     cfg.CCTV.TranscodeKbps,
		TranscodeEncoder:  cfg.CCTV.TranscodeEncoder,
	}, cctvService.LiveTarget, streamHub.SFU().NewPeerConnection)
	cctvService.SetLiveDrop(cctvLive.Drop)
	defer cctvLive.Shutdown()
	accessChecker := services.NewAccessChecker(userRepo, rbacRepo)
	runtimeSettingsHandler := handlers.NewRuntimeSettingsHandler(runtimeSettingsService, accessChecker)
	webSessionHandler := handlers.NewWebSessionHandler(webSessionService, accessChecker)

	// Stronger console sign-in (migration 129): second factor, allowed PCs, automatic
	// sign-out, lock after wrong attempts, sign-in log.
	twoFactorKey := cfg.LoginSecurity.TwoFactorKey
	if twoFactorKey == "" {
		twoFactorKey = cfg.JWT.Secret
	}
	loginSecurityService, err := services.NewLoginSecurityService(repository.NewLoginSecurityRepo(pool), services.LoginSecurityOptions{
		Key: twoFactorKey, Issuer: cfg.LoginSecurity.Issuer, SkewSteps: cfg.LoginSecurity.SkewSteps,
		TrustedProxies: cfg.LoginSecurity.TrustedProxies, ConsoleOnlyOff: cfg.LoginSecurity.ConsoleOnlyOff,
	})
	if err != nil {
		log.Fatalf("login security: %v", err)
	}
	authService.SetSecurity(loginSecurityService)
	webSessionService.SetLimits(loginSecurityService.SessionLimits)
	loginSecurityService.StartPrune(context.Background())
	if cfg.LoginSecurity.ConsoleOnlyOff {
		log.Printf("[login-security] WARNING: LOGIN_CONSOLE_ONLY_OFF=true — the allowed-PC list is ignored. Remove it from .env once the list is repaired.")
	}
	if email := cfg.LoginSecurity.ResetEmail; email != "" {
		had, rerr := loginSecurityService.ResetByEmail(context.Background(), email)
		switch {
		case rerr != nil:
			log.Printf("[login-security] LOGIN_2FA_RESET_EMAIL=%s: %v", email, rerr)
		case had:
			log.Printf("[login-security] WARNING: second factor of %s REMOVED (LOGIN_2FA_RESET_EMAIL). Remove that line from .env now.", email)
		default:
			log.Printf("[login-security] LOGIN_2FA_RESET_EMAIL=%s: that account has no second factor. Remove the line from .env.", email)
		}
	}
	loginSecurityHandler := handlers.NewLoginSecurityHandler(authService, loginSecurityService, webSessionService, accessChecker, cfg.JWT)
	controlRoomService := services.NewControlRoomService(accessChecker, cfg.CCTV.ControlRoomMaxViewer, 30*time.Second)
	controlRoomHandler := handlers.NewControlRoomHandler(controlRoomService, accessChecker, cctvLive, streamHub.ICEServers)

	faceRepo := repository.NewFaceRepo(pool)
	faceService := services.NewFaceService(
		faceRepo, employeeRepo, cfg.Face.Dir, cfg.Face.MaxUploadBytes, cfg.Face.MaxFilesPerJob,
	)
	faceService.SetWorkerPush(cfg.Face.WorkerURL, cfg.Face.WorkerAPIKey)
	if err := faceService.SetEmbeddingKeySecret(cfg.Face.EmbeddingKeySecret); err != nil {
		log.Fatalf("[server] face embedding key: %v", err)
	}
	if err := os.MkdirAll(faceService.RootDir(), 0o750); err != nil {
		log.Printf("[server] WARNING: could not create face media dir %s: %v", faceService.RootDir(), err)
	} else {
		log.Printf("[server] face media store %s (max %d bytes/file, max %d files/job)",
			faceService.RootDir(), faceService.MaxBytes(), faceService.MaxFiles())
	}
	faceHandler := handlers.NewFaceHandler(
		faceService,
		cfg.Face.WorkerAPIKey,
		cfg.Face.ModelsDir,
		cfg.Face.BuffaloDetPackagePath,
		cfg.Face.BuffaloRecPackagePath,
	)
	if cfg.Face.WorkerAPIKey == "" {
		log.Printf("[server] FACE_WORKER_API_KEY empty — /api/v1/internal/face-worker/* rejects until set")
	} else if cfg.Face.WorkerURL != "" {
		log.Printf("[server] face_worker push → %s/v1/process", cfg.Face.WorkerURL)
	}

	cameraAttendanceService := services.NewCameraAttendanceService(
		repository.NewCameraAttendanceRepo(pool), timeAttendanceRepo, employeeRepo,
		cctvService, faceService, cfg.CameraAttendance,
	)
	// A detection pokes only that employee's PC so its camera gate opens within seconds.
	cameraAttendanceService.SetNotifier(presenceHub.NotifyEmployee)
	cameraAttendanceService.SetGateEnabledFunc(runtimeSettingsService.CameraGateEnabled)
	if err := os.MkdirAll(cameraAttendanceService.MediaDir(), 0o755); err != nil {
		log.Printf("[server] WARNING: could not create camera attendance dir %s: %v", cameraAttendanceService.MediaDir(), err)
	}
	cameraAttendanceHandler := handlers.NewCameraAttendanceHandler(cameraAttendanceService, accessChecker, cfg.CameraAttendance.WorkerAPIKey)
	if cfg.CameraAttendance.WorkerAPIKey == "" {
		log.Printf("[server] CAMERA_WORKER_API_KEY empty — camera_worker cannot connect (camera attendance off)")
	}
	log.Printf("[server] camera attendance: gate=%v threshold=%.2f media=%s",
		cfg.CameraAttendance.GateEnabled, cfg.CameraAttendance.MatchThreshold, cameraAttendanceService.MediaDir())

	// ────────────────
	// Seed RBAC catalog (modules, submodules, system role) — idempotent
	// ────────────────
	ctx := context.Background()
	if err := rbacService.SeedCatalog(ctx); err != nil {
		log.Fatalf("[server] failed to seed RBAC catalog: %v", err)
	}

	// ────────────────
	// Auto-initialize Company Admin
	// ────────────────
	if err := authService.EnsureCompanyAdmin(ctx); err != nil {
		log.Fatalf("[server] failed to ensure company admin: %v", err)
	}

	shiftTzUpdated, err := shiftService.ApplyDefaultTimezone(ctx)
	if err != nil {
		log.Fatalf("[server] failed to apply default shift timezone: %v", err)
	}
	if shiftTzUpdated > 0 {
		log.Printf("[server] applied DEFAULT_SHIFT_TIMEZONE to %d shift(s) still on UTC", shiftTzUpdated)
	}

	// ────────────────
	// Background jobs (Asynq when Redis+enabled; else in-process tickers)
	// ────────────────
	sweepCtx, sweepCancel := context.WithCancel(context.Background())
	// Face enrolment jobs created while face_worker was stopped: re-send them once it is back.
	faceService.StartStuckJobSweep(sweepCtx, time.Minute)
	defer sweepCancel()

	useAsynq := cfg.Scale.AsynqEnabled && redisClient != nil
	if useAsynq && cfg.Scale.AsynqEmbed {
		opt := queue.RedisOpt(redisAddr, cfg.Redis.Password, cfg.Redis.DB)
		deps := queue.NewJobDeps(pool, cfg.LinkStaleDays)
		sessionEvery := time.Duration(cfg.Scale.SessionSweepSec) * time.Second
		if sessionEvery <= 0 {
			sessionEvery = time.Minute
		}
		if _, err := queue.SchedulePeriodic(sweepCtx, opt, sessionEvery, time.Hour, time.Hour); err != nil {
			log.Printf("[server] WARNING: asynq scheduler failed (%v) — falling back to in-process tickers", err)
			useAsynq = false
		} else {
			go func() {
				if err := queue.RunWorker(sweepCtx, opt, cfg.Scale.AsynqConcurrency, deps); err != nil {
					log.Printf("[server] asynq worker stopped: %v", err)
				}
			}()
			log.Printf("[server] asynq embedded worker+scheduler (concurrency=%d) — set ASYNQ_EMBED=false and run cmd/worker for split deploy",
				cfg.Scale.AsynqConcurrency)
		}
	} else if useAsynq && !cfg.Scale.AsynqEmbed {
		log.Println("[server] ASYNQ_ENABLED=true ASYNQ_EMBED=false — start `go run ./cmd/worker` for background jobs")
	}

	if !useAsynq {
		stalenessSweep := jobs.NewStalenessSweep(pool, cfg.LinkStaleDays)
		stalenessSweep.Start(sweepCtx)
		log.Printf("[server] staleness sweep started (stale window: %d days)", cfg.LinkStaleDays)

		retentionWorker := jobs.NewRetentionWorker(pool)
		go retentionWorker.Start(sweepCtx)

		sessionLifecycleSweep := jobs.NewSessionLifecycleSweep(pool)
		go sessionLifecycleSweep.Start(sweepCtx)
	}

	cctvService.StartHealthSweep(sweepCtx)

	// CIIS → Alpha employee pull (separate system, separate database, API only).
	var ciisSync *jobs.CIISEmployeeSync
	switch {
	case !cfg.CIISSync.Enabled:
		log.Println("[server] CIIS employee sync off (CIIS_SYNC_ENABLED=false)")
	case cfg.CIISSync.BaseURL == "" || cfg.CIISSync.APIKey == "":
		log.Println("[server] WARNING: CIIS_SYNC_ENABLED=true but CIIS_API_URL or CIIS_API_KEY is empty — CIIS sync not started")
	default:
		ciisSync = jobs.NewCIISEmployeeSync(pool, cfg.CIISSync, faceService)
		ciisSync.Start(sweepCtx)
		log.Printf("[server] CIIS employee sync started (%s every %s)", cfg.CIISSync.BaseURL, cfg.CIISSync.Interval)
	}

	log.Printf("[server] scale: syncMaxConcurrent=%d loginRPS=%.1f syncRPS=%.1f liveMaxStreams=%d dbPool=%d",
		cfg.Scale.SyncMaxConcurrent, cfg.Scale.LoginRPS, cfg.Scale.SyncRPS,
		cfg.LiveStream.MaxStreams, cfg.Database.MaxOpenConns)

	// ────────────────
	// Setup Echo
	// ────────────────
	e := echo.New()
	e.HideBanner = true
	e.HidePort = true

	// Admin audit trail (migration 132): every console change / export lands in audit_log.
	auditRepo := repository.NewAuditRepo(pool)
	auditIPs, err := clientip.New(cfg.LoginSecurity.TrustedProxies)
	if err != nil {
		log.Printf("[audit] TRUSTED_PROXIES: %v (using direct peer addresses only)", err)
		auditIPs, _ = clientip.New("")
	}
	e.Use(appMiddleware.AuditTrail(auditRepo, auditIPs))

	router.Setup(e, cfg, authService, deviceRepo, userRepo, authHandler, userHandler, employeeHandler, departmentHandler, newSchemaHandler, monitoringHandler, rbacHandler, shiftHandler, timeAttendanceHandler, geofenceHandler, streamHandler, wsHandler, dashboardHandler, logInsightsHandler, logGraphicalHandler, dlpHandler, portHandler, releaseHandler, screenshotHandler, faceHandler, antivirusHandler, screenGuardHandler, cctvHandler, controlRoomHandler, cameraAttendanceHandler, runtimeSettingsHandler, webSessionHandler, loginSecurityHandler)
	// CIIS sync status for the web Employees page (signed-in web users only).
	e.GET("/api/v1/integration/ciis/status", jobs.StatusHandler(pool, ciisSync != nil), appMiddleware.JWTAuth(authService))
	if ciisSync != nil {
		// Live push to open web pages the moment a sync changes employees (SSE, signed-in users).
		e.GET("/api/v1/integration/ciis/events", ciisSync.EventsHandler, appMiddleware.JWTAuth(authService))
		// CIIS pings this after a staff change so the sync runs at once (shared-key auth).
		e.POST("/api/v1/integration/ciis/employees-changed", echo.WrapHandler(http.HandlerFunc(ciisSync.NotifyHandler)))
	}

	// PC-first registration + Windows account provisioning (migration 090).
	// DlpService: register (install key) → sync / login-code (machine token). Web: list / assign.
	machineHandler := handlers.NewMachineHandler(pool, redisClient, os.Getenv("MACHINE_INSTALL_KEY"))
	machineHandler.SetFaceService(faceService)
	// The DLP service pulls policies with the PC's own token (machine_dlp.go), so a shared PC
	// keeps receiving them whoever is (or nobody is) signed in.
	machineHandler.SetDlpService(dlpService)
	// DLP publish also wakes every PC's machine long-poll: the PC sees the new policyVersion in
	// its sync and pulls at once — even when nobody is signed in (no tracker socket to push to).
	dlpService.SetPolicyNotifier(func() int {
		n := presenceHub.BroadcastPolicyChanged()
		machineHandler.NotifyAll()
		return n
	})
	if os.Getenv("MACHINE_INSTALL_KEY") == "" {
		log.Println("[server] PC registration off (MACHINE_INSTALL_KEY not set)")
	}
	e.POST("/api/v1/machines/register", machineHandler.Register)
	machineSelf := e.Group("/api/v1/machines/self", machineHandler.MachineAuth)
	machineSelf.POST("/sync", machineHandler.Sync)
	machineSelf.POST("/login-code", machineHandler.LoginCode)
	machineSelf.POST("/wait", machineHandler.Wait) // long-poll: answered at once on a change
	// Face Gate: templates of this PC's employees + the face models (no employee login on the gate).
	machineSelf.GET("/gate-faces", machineHandler.GateFaces)
	// Face Gate one-time password (F2 on the gate screen): checked here, works once (migration 122).
	machineSelf.POST("/gate-otp/verify", machineHandler.VerifyGateOtp)
	// A PC with no network was unlocked with a phone code; reported when the network is back (migration 135).
	machineSelf.POST("/offline-unlock-used", machineHandler.OfflineUnlockUsed)
	// Face Gate shift check: shifts of every employee assigned to this PC, same answer as
	// /schedules/me, so the gate knows the shift of someone who never signed in here before.
	machineHandler.SetShiftService(timeAttendanceService)
	machineSelf.GET("/shifts", machineHandler.MachineShifts)
	machineSelf.POST("/heartbeat", machineHandler.Heartbeat) // every 15 s: "this PC is alive"
	machineSelf.POST("/goodbye", machineHandler.Goodbye)     // last message before a clean stop
	machineSelf.GET("/dlp/policy", machineHandler.DlpPolicy)
	machineSelf.POST("/dlp/policy/ack", machineHandler.DlpPolicyAck)
	machineSelf.POST("/uninstalled", machineHandler.LocalUninstalled)  // admin removed it via Control Panel
	machineSelf.POST("/diagnostics", machineHandler.UploadDiagnostics) // migration 122: collect_diagnostics report
	machineSelf.POST("/alerts", machineHandler.SecurityAlert)          // camera off, phone at the screen, …
	machineSelf.GET("/face-models/packages/:packageId", faceHandler.DownloadModelPackage)
	// HEAD = same headers (X-Content-SHA256, size) without the body: the PC checks its cached
	// face-gate model against the server's hash and re-downloads only a broken copy.
	machineSelf.HEAD("/face-models/packages/:packageId", faceHandler.DownloadModelPackage)
	// Vision host (tracker service, no employee signed in yet): the ScreenGuard models with the PC's
	// own token, so phone / person detection is loaded at boot (same files as the device route).
	machineSelf.GET("/screen-guard/models", screenGuardHandler.ListModels)
	machineSelf.GET("/screen-guard/models/:name", screenGuardHandler.DownloadModel)
	machineSelf.HEAD("/screen-guard/models/:name", screenGuardHandler.DownloadModel)
	// Live alert feed: every new alert → web pop-up, bell, flashing page (migration 100 trigger).
	alertFeed := handlers.NewAlertFeedHandler(pool, accessChecker)
	alertFeed.Start(sweepCtx)
	alertsAdmin := e.Group("/api/v1/alerts", appMiddleware.JWTAuth(authService))
	alertsAdmin.GET("/feed-ticket", alertFeed.Ticket)
	alertsAdmin.GET("/unread-count", alertFeed.UnreadCount)
	alertsAdmin.POST("/seen", alertFeed.MarkSeen)
	e.GET("/api/v1/alerts/feed", alertFeed.Feed) // WebSocket, one-time ticket from feed-ticket
	// User Logs: everything one employee did (sign-ins, apps, web pages, files, alerts, face
	// checks) merged into one newest-first list (RBAC "logs").
	userLogHandler := handlers.NewUserLogHandler(pool, accessChecker)
	userLogs := e.Group("/api/v1/user-logs", appMiddleware.JWTAuth(authService))
	userLogs.GET("", userLogHandler.List)
	userLogs.GET("/pcs", userLogHandler.PCs) // PC Journey picker
	// Audit Log page: admin actions + sign-ins (RBAC "audit-log").
	auditHandler := handlers.NewAuditHandler(auditRepo, accessChecker)
	auditAdmin := e.Group("/api/v1/audit-log", appMiddleware.JWTAuth(authService))
	auditAdmin.GET("", auditHandler.List)
	auditAdmin.GET("/export", auditHandler.Export)
	machinesAdmin := e.Group("/api/v1/machines", appMiddleware.JWTAuth(authService))
	machinesAdmin.GET("", machineHandler.List)
	machinesAdmin.DELETE("/:id", machineHandler.Delete)
	machinesAdmin.POST("/bulk-assign", machineHandler.BulkAssign)
	machinesAdmin.POST("/stop-siren-all", machineHandler.StopSirenAll) // many PC↔employee pairs at once (test setup)
	machinesAdmin.POST("/:id/assignments", machineHandler.Assign)
	machinesAdmin.DELETE("/:id/assignments/:employeeId", machineHandler.Unassign)
	machinesAdmin.GET("/events-ticket", machineHandler.EventsTicket)
	// Real-time WebSocket for the web PCs page (one-time ticket from events-ticket).
	e.GET("/api/v1/machines/events", machineHandler.Events)
	machinesAdmin.PUT("/:id/admin", machineHandler.SetAdmin)
	machinesAdmin.PUT("/:id/face-gate", machineHandler.SetFaceGate)
	machinesAdmin.PUT("/:id/settings", machineHandler.SetSettings)
	machinesAdmin.POST("/:id/admin-password", machineHandler.SetPassword)
	machineHandler.SetAccessChecker(accessChecker)
	machinesAdmin.POST("/:id/uninstall", machineHandler.Uninstall)
	machinesAdmin.POST("/:id/stop-siren", machineHandler.StopSiren) // "Remove tracker" (company admin)
	// "Remove / Re-add restrictions" for one employee on one PC (company admin; migration 103).
	machinesAdmin.PUT("/:id/assignments/:employeeId/tracking", machineHandler.SetTracking)
	// One-time sign-in password for one employee on one PC (company admin; migration 122).
	machinesAdmin.POST("/:id/assignments/:employeeId/gate-otp", machineHandler.IssueGateOtp)
	// Answer code for a locked PC that has no network (company admin; migration 135).
	machinesAdmin.POST("/:id/offline-unlock-code", machineHandler.IssueOfflineUnlockCode)
	// Background loop: a removal with an end time comes back on by itself (one SQL statement / 60 s).
	machineHandler.StartTrackingStopSweep(sweepCtx, time.Minute)
	// Background loop: PC last_seen_at went quiet → open machine_disconnected on All Alerts.
	machineHandler.StartDisconnectAlertSweep(sweepCtx, 10*time.Second)

	// One desktop wallpaper for every PC (Settings → Runtime Policies; migration 104). The web
	// uploads it (RBAC settings/tracking); PCs get {active, sha256, …} in /machines/self/sync and
	// download the picture with their machine token. Every change wakes all PC long-polls.
	wallpaperService := services.NewWallpaperService(repository.NewWallpaperRepo(pool), cfg.Wallpaper.MediaDir, cfg.Wallpaper.MaxUploadBytes)
	if err := os.MkdirAll(wallpaperService.MediaDir(), 0o755); err != nil {
		log.Printf("[server] WARNING: wallpaper dir %s: %v", wallpaperService.MediaDir(), err)
	}
	wallpaperService.SetNotifier(machineHandler.NotifyAll)
	machineHandler.SetWallpaperService(wallpaperService)
	wallpaperHandler := handlers.NewWallpaperHandler(wallpaperService, accessChecker,
		cfg.Wallpaper.DownloadMaxConcurrent, cfg.Wallpaper.DownloadRetryAfterSec)
	wallpaperAdmin := e.Group("/api/v1/settings/wallpaper", appMiddleware.JWTAuth(authService))
	wallpaperAdmin.GET("", wallpaperHandler.Get)
	wallpaperAdmin.POST("", wallpaperHandler.Upload)
	wallpaperAdmin.PATCH("", wallpaperHandler.SetStyle)
	wallpaperAdmin.DELETE("", wallpaperHandler.Remove)
	wallpaperAdmin.GET("/image", wallpaperHandler.Image)
	machineSelf.GET("/wallpaper/:sha", wallpaperHandler.MachineDownload)

	// PC Backup (migration 108): restic REST backend per PC (Basic machine uuid / machine token),
	// schedule + browse / download / restore from the web (RBAC "backups"), daily server-side prune.
	backupHandler, err := handlers.NewBackupHandler(pool, machineHandler, accessChecker, handlers.BackupOptions{
		Dir: cfg.Backup.Dir, ResticPath: cfg.Backup.ResticPath, CredentialKey: cfg.Backup.CredentialKey,
		MaxConcurrent: cfg.Backup.MaxConcurrent, RetryAfterSec: cfg.Backup.RetryAfterSec,
		PruneHourUTC: cfg.Backup.PruneHourUTC,
	})
	if err != nil {
		log.Fatalf("[server] backup: %v", err)
	}
	e.Any("/api/v1/backup/repo", backupHandler.Repo) // exempt from the global 20M body limit (router.go)
	e.Any("/api/v1/backup/repo/*", backupHandler.Repo)
	machineSelf.GET("/backup/config", backupHandler.MachineConfig)
	machineSelf.POST("/backup/report", backupHandler.MachineReport)
	machineSelf.POST("/backup/drives", backupHandler.MachineDrives)
	e.Any("/api/v1/backup/import/:grant/*", backupHandler.Import) // read-only restore from another PC's backup
	backupsAdmin := e.Group("/api/v1/backups", appMiddleware.JWTAuth(authService))
	backupsAdmin.GET("/settings", backupHandler.GetSettings)
	backupsAdmin.PUT("/settings", backupHandler.PutSettings)
	backupsAdmin.GET("", backupHandler.List)
	backupsAdmin.GET("/:id/snapshots", backupHandler.Snapshots)
	backupsAdmin.GET("/:id/snapshots/:snap/ls", backupHandler.Browse)
	backupsAdmin.GET("/:id/snapshots/:snap/download", backupHandler.Download)
	backupsAdmin.POST("/:id/backup-now", backupHandler.BackupNow)
	backupsAdmin.POST("/:id/restore", backupHandler.Restore)
	backupsAdmin.PUT("/:id/drives", backupHandler.SetDrives)
	backupHandler.StartPrune(sweepCtx)

	// Offline Windows + Defender updates (migration 127): Microsoft's update files copied into
	// OS_UPDATES_DIR are downloaded and installed by every PC (machine token); web page /os-updates.
	osUpdateService := services.NewOSUpdateService(cfg.OSUpdates.Dir)
	if err := osUpdateService.EnsureDirs(); err != nil {
		log.Printf("[server] WARNING: updates dir %s: %v", osUpdateService.Dir(), err)
	} else {
		log.Printf("[server] Windows / Defender updates served from %s (defender\\mpam-fe.exe, windows\\*.msu)", osUpdateService.Dir())
	}
	osUpdateHandler := handlers.NewOSUpdateHandler(pool, osUpdateService, accessChecker,
		cfg.OSUpdates.DownloadMaxConcurrent, cfg.OSUpdates.DownloadRetryAfterSec, cfg.OSUpdates.CheckEveryMin)
	machineSelf.GET("/os-updates/manifest", osUpdateHandler.MachineManifest)
	machineSelf.GET("/os-updates/file/:id", osUpdateHandler.MachineFile)
	machineSelf.POST("/os-updates/report", osUpdateHandler.MachineReport)
	osUpdatesAdmin := e.Group("/api/v1/os-updates", appMiddleware.JWTAuth(authService))
	osUpdatesAdmin.GET("", osUpdateHandler.List)
	osUpdatesAdmin.GET("/:id/installs", osUpdateHandler.Installs)

	// OS Deployment (migration 112): network boot (PXE) + unattended Windows install on new PCs.
	// Public /pxe/* routes are used by iPXE / WinPE / the new Windows (per-install token in the
	// URL); /os-deploy/* is the admin page (RBAC "os-deployment").
	osDeployHandler, err := handlers.NewOSDeployHandler(pool, cfg.OSDeploy, cfg.Backup.CredentialKey, accessChecker, releaseService)
	if err != nil {
		log.Fatalf("[server] os deploy: %v", err)
	}
	osDeployHandler.SetNotifyPC(machineHandler.Notify)
	e.GET("/api/v1/pxe/boot.ipxe", osDeployHandler.BootScript)
	e.GET("/api/v1/pxe/f/:token/:name", osDeployHandler.File)
	e.GET("/api/v1/pxe/r/:token", osDeployHandler.Report)
	e.GET("/api/v1/pxe/tracker/:token", osDeployHandler.Tracker)
	// /api/v1/pxe/driver/:token/:name is no longer served: drivers are added with DISM during setup.
	// First-start scripts from before that change then skip each vendor installer instead of hanging.
	e.GET("/api/v1/pxe/pe", osDeployHandler.PE)
	osDeployAdmin := e.Group("/api/v1/os-deploy", appMiddleware.JWTAuth(authService))
	osDeployAdmin.GET("/overview", osDeployHandler.Overview)
	osDeployAdmin.PUT("/settings", osDeployHandler.PutSettings)
	osDeployAdmin.GET("/pcs", osDeployHandler.ListPCs)
	osDeployAdmin.POST("/pcs/install", osDeployHandler.Install)
	osDeployAdmin.POST("/pcs/import", osDeployHandler.ImportPCs)
	osDeployAdmin.POST("/pcs/ignore", osDeployHandler.Ignore)
	osDeployAdmin.POST("/pcs/unignore", osDeployHandler.Unignore)
	osDeployAdmin.POST("/pcs/wake", osDeployHandler.Wake)
	osDeployAdmin.POST("/pcs/release-static-ip", osDeployHandler.ReleaseStaticIP)
	osDeployAdmin.PATCH("/pcs/:id", osDeployHandler.UpdatePC)
	osDeployAdmin.DELETE("/pcs/:id", osDeployHandler.DeletePC)
	osDeployAdmin.GET("/keys", osDeployHandler.ListKeys)
	osDeployAdmin.POST("/keys/import", osDeployHandler.ImportKeys)
	osDeployAdmin.DELETE("/keys/:id", osDeployHandler.DeleteKey)
	machineSelf.GET("/driver-plan", osDeployHandler.MachineDriverPlan) // tracker 0.0.50+: install drivers on running PCs
	machineSelf.POST("/driver-report", osDeployHandler.MachineDriverReport)
	osDeployHandler.Start(sweepCtx)
	// Rename / change the IP of a PC from the PCs page (reuses OS Deployment's apply_identity push).
	machinesAdmin.PATCH("/:id/identity", osDeployHandler.RenameMachine)
	machinesAdmin.POST("/:id/swap-ip", osDeployHandler.SwapIP) // exchange two PCs' IPs

	// Network Deploy: scan a subnet for online PCs, show what we know about each, and push the
	// tracker to one PC (remote install with that PC's admin account) or hand back a command.
	netDeployHandler := handlers.NewNetDeployHandler(
		pool, releaseService, accessChecker,
		cfg.Server.InstancePublicURL, cfg.Server.Port, osDeployHandler,
	)
	netDeployAdmin := e.Group("/api/v1/net-deploy", appMiddleware.JWTAuth(authService))
	netDeployAdmin.POST("/scan", netDeployHandler.Scan)
	netDeployAdmin.GET("/install-command", netDeployHandler.InstallCommand)
	netDeployAdmin.POST("/install", netDeployHandler.Install)
	netDeployAdmin.GET("/installs", netDeployHandler.Installs)

	// Per-PC client certificates (device identity). Issues/revokes certs signed by the server's
	// own Alpha Device CA. Every PC call is signed with the PC's key and checked in MachineAuth
	// (device_cert_verify.go); DEVICE_CERT_MODE=enforce once /device-certs/rollout shows all PCs ok.
	deviceCertHandler, err := handlers.NewDeviceCertHandler(pool, cfg.Backup.CredentialKey, accessChecker)
	if err != nil {
		log.Fatalf("device cert handler: %v", err)
	}
	machineSelf.POST("/enroll-cert", deviceCertHandler.Enroll) // tracker enrols, gets its cert
	machineSelf.GET("/device-ca", deviceCertHandler.DeviceCA)  // tracker fetches the CA cert
	machineSelf.GET("/device-cert", deviceCertHandler.SelfStatus) // tracker: must I enrol?
	machineHandler.SetDeviceCertGate(deviceCertHandler)          // signature check on every PC call (DEVICE_CERT_MODE)
	log.Printf("[server] per-PC certificate check: DEVICE_CERT_MODE=%s", handlers.DeviceCertMode())
	machinesAdmin.GET("/:id/cert", deviceCertHandler.MachineCert)
	machinesAdmin.POST("/:id/revoke-cert", deviceCertHandler.RevokeCert)

	// Two-person approval for Remote Tracker Removal (POST /:id/uninstall now opens a request).
	machinesAdmin.GET("/removal-requests", machineHandler.RemovalRequests)
	machinesAdmin.POST("/removal-requests/:reqId/approve", machineHandler.ApproveRemoval)
	machinesAdmin.POST("/removal-requests/:reqId/reject", machineHandler.RejectRemoval)
	machinesAdmin.POST("/removal-requests/:reqId/cancel", machineHandler.CancelRemoval)
	e.GET("/api/v1/device-ca/cert", deviceCertHandler.CADownload, appMiddleware.JWTAuth(authService))
	e.GET("/api/v1/device-certs/rollout", deviceCertHandler.Rollout, appMiddleware.JWTAuth(authService))

	// Per-employee / per-PC DLP rule sets (migration 091). Nothing blocked by default;
	// the effective set is laid over each device's policy pull.
	ruleSetHandler := handlers.NewRuleSetHandler(pool, dlpService)
	dlpService.SetRuleSetOverlay(ruleSetHandler.Overlay)
	ruleSets := e.Group("/api/v1/dlp", appMiddleware.JWTAuth(authService))
	ruleSets.GET("/rule-sets", ruleSetHandler.List)
	ruleSets.POST("/rule-sets", ruleSetHandler.Create)
	ruleSets.PUT("/rule-sets/:id", ruleSetHandler.Update)
	ruleSets.DELETE("/rule-sets/:id", ruleSetHandler.Delete)
	ruleSets.GET("/rule-set-assignments", ruleSetHandler.Assignments)
	ruleSets.PUT("/rule-set-assignments/employee/:employeeId", ruleSetHandler.AssignEmployee)
	ruleSets.PUT("/rule-set-assignments/machine/:id", ruleSetHandler.AssignMachine)

	// ────────────────
	// Graceful Shutdown
	// ────────────────
	go func() {
		addr := cfg.ServerAddr()
		log.Printf("[server] listening on http://%s", addr)
		if err := e.Start(addr); err != nil && !errors.Is(err, http.ErrServerClosed) {
			// Port taken (e.g. an older API still running) or bad address: exit loudly instead of
			// idling forever while the old process keeps serving stale code.
			log.Fatalf("[server] cannot listen on %s: %v — is another alpha-ai-server already running? stop it and start again", addr, err)
		}
	}()

	quit := make(chan os.Signal, 1)
	signal.Notify(quit, syscall.SIGINT, syscall.SIGTERM)
	<-quit

	log.Println("[server] shutting down gracefully...")
	shutdownCtx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	if err := e.Shutdown(shutdownCtx); err != nil {
		log.Fatalf("[server] forced shutdown: %v", err)
	}
	log.Println("[server] stopped")
}

// findMigrationsDir locates the migrations directory relative to the binary.
func findMigrationsDir() string {
	candidates := []string{
		"migrations",
		"../../migrations",
		"../migrations",
		filepath.Join("server", "migrations"),
	}

	if exe, err := os.Executable(); err == nil {
		candidates = append(candidates, filepath.Join(filepath.Dir(exe), "migrations"))
		candidates = append(candidates, filepath.Join(filepath.Dir(exe), "..", "..", "migrations"))
	}

	for _, dir := range candidates {
		absDir, err := filepath.Abs(dir)
		if err != nil {
			continue
		}
		if info, err := os.Stat(absDir); err == nil && info.IsDir() {
			return absDir
		}
	}

	log.Println("[server] WARNING: migrations directory not found, using 'migrations'")
	return "migrations"
}

func itoa(i int) string {
	if i == 0 {
		return "0"
	}
	var buf [20]byte
	pos := len(buf)
	neg := i < 0
	if neg {
		i = -i
	}
	for i > 0 {
		pos--
		buf[pos] = byte('0' + i%10)
		i /= 10
	}
	if neg {
		pos--
		buf[pos] = '-'
	}
	return string(buf[pos:])
}
