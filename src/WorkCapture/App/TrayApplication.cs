using System.Drawing;
using WorkCapture.Capture;
using WorkCapture.Config;
using WorkCapture.Data;
using WorkCapture.Detection;
using WorkCapture.Sync;
using WorkCapture.Updater;
using WorkCapture.Vision;

namespace WorkCapture.App;

/// <summary>
/// Main application with system tray icon
/// </summary>
public class TrayApplication : IDisposable
{
    private readonly Settings _settings;

    // Components
    private readonly Database _db;
    private readonly ScreenCapture _screenCapture;
    private readonly WindowInfoExtractor _windowExtractor;
    private readonly ActivityMonitor _activityMonitor;
    private readonly ClientDetector _clientDetector;
    private readonly PrivacyFilter _privacyFilter;
    private readonly ChangeDetector _changeDetector;
    private readonly ApiSyncService _syncService;
    private readonly AppFilterConfig _appFilter;
    private readonly KeystrokeRecorder? _keystrokeRecorder;   // null unless keystrokes.enabled
    private readonly ActivityRecorder _activityRecorder;      // 5 s activity stream (always on)
    private readonly MeetingRecorder? _meetingRecorder;       // meetings mode (BRAD-PC) only

    // Screen text (title, URL, UI Automation text, OCR) is scrubbed of credentials, tokens, card
    // numbers etc. BEFORE it reaches SQLite, the sidecar, the vision call or the upload. General
    // mode only: no password-shape rule, so hostnames and model numbers survive as client evidence.
    private static readonly WorkCapture.Privacy.Redaction.SecretRedactor ScreenRedactor = new();
    private int _screenRedactions;

    // Vision components
    private readonly VisionAnalysisClient? _visionClient;
    private readonly StepSummaryAccumulator _stepAccumulator;
    private int _visionAnalysisCount;

    // Updater
    private readonly AppUpdater _updater;

    // Tray
    private NotifyIcon? _trayIcon;
    private ContextMenuStrip? _contextMenu;
    private readonly Dictionary<Color, Icon> _iconCache = new();

    // State
    private bool _running;
    private bool _paused;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private int _captureCount;
    private int _skipCount;
    // Worker session self-watch (active-session fix): exit if our OWN session stays Disconnected,
    // so the broker can relaunch a worker in whatever session the user moves to.
    private System.Windows.Forms.Timer? _sessionWatch;
    private DateTime? _disconnectedSince;
    // Frames the app filter refused. Surfaced in [Status] so a silent drop is impossible.
    private int _appFilteredCount;
    private int _idleSkipCount;       // ticks skipped because the user was idle
    private int _metadataOnlyCount;   // privacy/sensitive frames recorded without a screenshot
    private DateTime _lastStatsLog = DateTime.MinValue;

    public TrayApplication(Settings settings)
    {
        _settings = settings;

        // Initialize components
        _db = new Database(settings.Storage.DatabasePath);

        _screenCapture = new ScreenCapture(
            settings.Storage.ScreenshotDir,
            settings.Capture.ScreenshotFormat,
            settings.Capture.ScreenshotQuality,
            settings.Capture.MaxScreenshotWidth);

        _windowExtractor = new WindowInfoExtractor();

        _activityMonitor = new ActivityMonitor(settings.Capture.KeyboardActivityWindowMs);

        var clientRules = ClientRulesConfig.Load();
        _clientDetector = new ClientDetector(clientRules, settings.Sync.ApiUrl);

        var privacyRules = PrivacyRulesConfig.Load();
        _privacyFilter = new PrivacyFilter(privacyRules);

        _changeDetector = new ChangeDetector(
            settings.Capture.ChangeDetectionThreshold,
            minIntervalSeconds: 2,
            maxIntervalSeconds: 3600);  // 1-hour safety backup capture on static screens

        _syncService = new ApiSyncService(_db, settings.Sync);

        _appFilter = AppFilterConfig.Load();

        _activityRecorder = new ActivityRecorder(_db, () => _activityMonitor.IdleSeconds);
        _activityRecorder.Attach(_activityMonitor.Hook);

        if (settings.MeetingsMode)
        {
            _meetingRecorder = new MeetingRecorder(_db);
            Logger.Info("MEETINGS MODE: calls only. No screenshots, no keystrokes, no activity stream.");
        }
        else if (settings.Keystrokes.Enabled)
        {
            _keystrokeRecorder = new KeystrokeRecorder(_db);
            _keystrokeRecorder.Attach(_activityMonitor.Hook);
            Logger.Info("Keystroke text capture ENABLED (redacted; remote sessions counts only)");
        }

        // Initialize updater with GitHub token
        _updater = new AppUpdater(settings.Update.GitHubToken);

        // Initialize vision components
        _stepAccumulator = new StepSummaryAccumulator();
        if (settings.Vision.Enabled)
        {
            _visionClient = new VisionAnalysisClient(settings.Vision);
            Logger.Info($"Vision analysis enabled, service: {settings.Vision.ServiceUrl}");
        }
        else
        {
            Logger.Info("Vision analysis disabled");
        }

        // Load last hash for continuity
        var lastHash = _db.GetLastImageHash();
        if (lastHash != null)
        {
            _changeDetector.SetLastHash(lastHash);
        }
    }

    /// <summary>
    /// Run the application
    /// </summary>
    public void Run()
    {
        // Create tray icon
        CreateTrayIcon();

        // Start capture
        Start();

        // Worker self-watch: if our own session goes Disconnected we are capturing a dead desktop.
        // Exit so this session's worker goes away; the "WorkCapture Worker" scheduled task starts a
        // fresh worker in whatever session the user reconnects to (its reconnect trigger).
        StartSessionSelfWatch();

        // Run message loop (required for tray icon)
        Application.Run();
    }

    private void StartSessionSelfWatch()
    {
        _sessionWatch = new System.Windows.Forms.Timer { Interval = 15000 };
        _sessionWatch.Tick += (_, _) =>
        {
            if (WorkCapture.Detection.SessionInfo.IsCurrentSessionConnected())
            {
                _disconnectedSince = null;
                return;
            }
            _disconnectedSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _disconnectedSince.Value >= TimeSpan.FromSeconds(30))
            {
                Logger.Info("Worker session Disconnected >=30s; exiting so the Worker task can relaunch in the active session.");
                Application.Exit();
            }
        };
        _sessionWatch.Start();
    }

    private void CreateTrayIcon()
    {
        // Create context menu
        var version = typeof(TrayApplication).Assembly.GetName().Version?.ToString(3) ?? "?";
        _contextMenu = new ContextMenuStrip();
        _contextMenu.Items.Add($"WorkCapture v{version}").Enabled = false;
        _contextMenu.Items.Add("Status: Running").Enabled = false;
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add("Pause", null, OnPauseClick);
        _contextMenu.Items.Add("Resume", null, OnResumeClick);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add("Force Capture", null, OnForceCaptureClick);
        _contextMenu.Items.Add("Sync Now", null, OnSyncNowClick);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add("Show Stats", null, OnShowStatsClick);
        _contextMenu.Items.Add("Screenshots", null, OnScreenshotsClick);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add("Settings...", null, OnSettingsClick);
        _contextMenu.Items.Add("Update App", null, OnUpdateClick);
        var startupItem = new ToolStripMenuItem("Start with Windows", null, OnStartupToggleClick);
        startupItem.Checked = AppUpdater.IsRegisteredForStartup();
        _contextMenu.Items.Add(startupItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add("Quit", null, OnQuitClick);

        // Create tray icon
        _trayIcon = new NotifyIcon
        {
            Icon = GetIcon(Color.LimeGreen),
            Text = "Work Capture - Running",
            Visible = true,
            ContextMenuStrip = _contextMenu
        };

        _trayIcon.DoubleClick += OnShowStatsClick;
    }

    /// <summary>
    /// Get a tray icon of the given color, building it once and caching it thereafter.
    ///
    /// Icons are cached (NOT recreated per call) because Bitmap.GetHicon() allocates a native
    /// GDI icon handle that Icon.FromHandle() does NOT take ownership of and does NOT free on
    /// Dispose. The previous code recreated the icon on every 60s status refresh, leaking one
    /// GDI handle per minute (~1,440/day). Windows caps a process at 10,000 GDI handles, so the
    /// agent hit the ceiling in ~a week — after which EVERY GDI+ call in the process failed with
    /// "A generic error occurred in GDI+" (screen capture AND tray-menu paint alike), locking up
    /// capture until a restart. Caching bounds handle use to one per distinct color for the whole
    /// process lifetime, so the leak can no longer grow.
    /// </summary>
    private Icon GetIcon(Color color)
    {
        if (_iconCache.TryGetValue(color, out var cached))
            return cached;

        using var bitmap = new Bitmap(16, 16);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(color);
        graphics.FillEllipse(brush, 1, 1, 14, 14);

        var icon = Icon.FromHandle(bitmap.GetHicon());
        _iconCache[color] = icon;
        return icon;
    }

    private void UpdateTrayIcon(Color color, string status)
    {
        if (_trayIcon != null)
        {
            // Cached icon — do NOT dispose the previous one; it's shared and reused.
            _trayIcon.Icon = GetIcon(color);
            _trayIcon.Text = $"Work Capture - {status}";
        }

        if (_contextMenu?.Items.Count > 1)
        {
            _contextMenu.Items[1].Text = $"Status: {status}";
        }
    }

    private void Start()
    {
        if (_running) return;

        _running = true;
        _paused = false;

        if (_meetingRecorder != null)
        {
            // Meetings mode: the call recorder and the upload. Nothing that watches the screen
            // or the keyboard runs on Brad's desk machine.
            _meetingRecorder.Start();
            _syncService.Start();
            _ = AutoUpdateCheckAsync();
            UpdateTrayIcon(Color.LimeGreen, "Meetings mode");
            Logger.Info("Meetings mode started");
            return;
        }

        // Start activity monitoring
        _activityMonitor.Start();
        _activityRecorder.Start();
        _keystrokeRecorder?.Start();

        // Start sync service
        _syncService.Start();

        // Start capture loop
        _cts = new CancellationTokenSource();
        _captureTask = Task.Run(() => CaptureLoop(_cts.Token));

        // Auto-update check 90s after startup (silent install, no prompt)
        _ = AutoUpdateCheckAsync();

        UpdateTrayIcon(Color.LimeGreen, "Running");
        Logger.Info("Capture started");
    }

    private void Stop()
    {
        _running = false;

        // Stop capture
        _cts?.Cancel();
        _captureTask?.Wait(TimeSpan.FromSeconds(5));

        // Stop activity monitoring (recorder first, so it flushes open lines)
        _meetingRecorder?.Stop();
        _keystrokeRecorder?.Stop();
        _activityRecorder.Stop();
        _activityMonitor.Stop();

        // Stop sync
        _syncService.Stop();

        // Cleanup
        RunCleanup();

        UpdateTrayIcon(Color.Gray, "Stopped");
        Logger.Info("Capture stopped");
    }

    private async Task CaptureLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var loopStart = DateTime.UtcNow;

                if (!_paused)
                {
                    DoCaptureCheck();
                }

                // Calculate remaining time to maintain precise interval
                var intervalSeconds = _settings.Capture.CaptureIntervalSeconds;
                var elapsed = (DateTime.UtcNow - loopStart).TotalSeconds;
                var remaining = intervalSeconds - elapsed;

                // Only delay if we have time remaining, otherwise continue immediately
                if (remaining > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(remaining), token);
                }
                else
                {
                    Logger.Debug($"Capture took {elapsed:F1}s (longer than {intervalSeconds}s interval), continuing immediately");
                }
            }
            catch (TaskCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Error($"Capture loop error: {ex.Message}");
                await Task.Delay(5000, token);
            }
        }
    }

    private void DoCaptureCheck()
    {
        // Periodic diagnostic log (every 60s) - helps diagnose idle/skip issues
        if ((DateTime.Now - _lastStatsLog).TotalSeconds >= 60)
        {
            Logger.Info($"[Status] idle={_activityMonitor.IdleSeconds:F0}s idleLimit={_settings.Capture.IdleTimeoutSeconds}s captures={_captureCount} skips={_skipCount} app_filtered={_appFilteredCount} idle_skips={_idleSkipCount} metadata_only={_metadataOnlyCount} screen_redactions={_screenRedactions}"
                        + $" | activity: {_activityRecorder.StatusText()}"
                        + (_keystrokeRecorder != null ? $" | typed: {_keystrokeRecorder.StatusText()}" : ""));
            _lastStatsLog = DateTime.Now;

            // Update tray color based on sync health
            var syncStatus = _syncService.GetStatus();
            if (syncStatus.ConsecutiveSyncErrors >= 5)
                UpdateTrayIcon(Color.Red, $"Sync Failed ({syncStatus.ConsecutiveSyncErrors} errors)");
            else if (syncStatus.ConsecutiveSyncErrors >= 2)
                UpdateTrayIcon(Color.Orange, "Sync Degraded");
            else if (!_paused)
                UpdateTrayIcon(Color.LimeGreen, "Running");
        }

        // Skip capture if user is idle
        var idleTimeout = _settings.Capture.IdleTimeoutSeconds;
        if (idleTimeout > 0 && _activityMonitor.IdleSeconds > idleTimeout)
        {
            Logger.Debug($"Idle ({_activityMonitor.IdleSeconds:F0}s), skipping capture");
            _idleSkipCount++;
            return;
        }

        // Get window info
        var windowInfo = _windowExtractor.GetActiveWindowInfo();
        ScrubScreenText(windowInfo);

        // Check app filter - only capture allowed apps
        if (!_appFilter.IsAllowed(windowInfo.ProcessName))
        {
            // ⛔ COUNT IT. This used to `return` with the comment "Don't count as skip, just
            // ignore", so 1,228 frames vanished on 2026-08-18 while the status line reported
            // skips=1 all day. A drop nobody counts is a drop nobody finds: Brad discovered it
            // only because a client was missing from Work Review a day later. Anything this
            // agent chooses not to capture must be visible in the counter and in the sync.
            _appFilteredCount++;
            _skipCount++;
            Logger.Info($"Skip: app_filtered | proc='{windowInfo.ProcessName}' "
                        + $"(app_filtered total={_appFilteredCount})");
            return;
        }

        // Privacy denylist (password managers, banking, etc.) + heuristic sensitive content
        // are recorded as METADATA-ONLY: the time is logged (so the work stays billable) but
        // NO screenshot is taken (so credentials/sensitive pixels never land on disk). [Decision B]
        var (excluded, reason) = _privacyFilter.ShouldExclude(
            windowInfo.ProcessName,
            windowInfo.Title,
            windowInfo.Url);

        // Get activity state for metadata (NOT used as capture trigger)
        var keyboardActive = _activityMonitor.IsKeyboardActive;
        var mouseActive = _activityMonitor.IsMouseActive;

        // Handle denylisted / sensitive content - metadata only, no screenshot needed
        if (excluded || _privacyFilter.IsSensitiveContent(windowInfo.Title, windowInfo.Url))
        {
            // For metadata-only captures, check window change or max interval
            var (shouldCaptureMeta, metaReason) = _changeDetector.ShouldCapture(
                windowInfo.Title,
                windowInfo.ProcessName);

            if (!shouldCaptureMeta)
            {
                Logger.Info($"Skip: metadata [{metaReason}] | proc={windowInfo.ProcessName}");
                _skipCount++;
                return;
            }

            var clientMatchMeta = _clientDetector.Detect(
                windowTitle: windowInfo.Title,
                hostname: windowInfo.Hostname,
                url: windowInfo.Url,
                defaultClientCode: _settings.Capture.DefaultClientCode,
                machineDefaultClientCode: _settings.Capture.MachineDefaultClientCode);

            var metaEvt = new CaptureEvent
            {
                Timestamp = DateTime.Now,
                WindowTitle = windowInfo.Title,
                ProcessName = windowInfo.ProcessName,
                Url = windowInfo.Url,
                Hostname = windowInfo.Hostname,
                ClientCode = clientMatchMeta?.ClientCode,
                ClientConfidence = clientMatchMeta?.Confidence ?? 0,
                CaptureType = "metadata_only",
                CaptureReason = excluded ? $"privacy:{reason}" : metaReason,
                KeyboardActive = keyboardActive,
                MouseActive = mouseActive
            };

            _db.InsertCaptureEvent(metaEvt);
            _changeDetector.RecordCapture(windowInfo.Title, windowInfo.ProcessName, null);
            _captureCount++;
            _metadataOnlyCount++;

            Logger.Debug($"Captured: metadata_only | {windowInfo.ProcessName} | " +
                         $"Client: {clientMatchMeta?.ClientCode ?? "Unknown"} | Reason: {metaReason}");
            return;
        }

        // Capture screenshot to memory to get perceptual hash for change detection
        var memCapture = _screenCapture.CaptureToMemory();
        if (memCapture == null)
        {
            Logger.Info("Skip: CaptureToMemory returned null");
            _skipCount++;
            return;
        }

        // Check if we should save this capture (using hash for content change detection)
        var (shouldCapture, captureReason) = _changeDetector.ShouldCapture(
            windowInfo.Title,
            windowInfo.ProcessName,
            currentHash: memCapture.Hash);

        // v1.9.0 input-activity model: we only reach here if the user is active (the idle gate
        // above returned early once idle > IdleTimeoutSeconds). Save on the fixed interval for
        // ACCURATE TIME — not only when the screen changes. A static-but-active screen (reading a
        // vCenter page, an iDRAC log) still gets a frame every interval, so that working time is
        // measured instead of counting as zero. Only the minimum-interval rate limit still skips;
        // near-identical frames are deduped later at analysis so vision cost stays bounded.
        if (captureReason == "min_interval")
        {
            var hashForLog = memCapture.Hash;
            memCapture.Dispose();
            Logger.Info($"Skip: [{captureReason}] | proc={windowInfo.ProcessName} | hash={hashForLog}");
            _skipCount++;
            return;
        }

        // Enrich with UI Automation signals (browser URL + foreground UI text) now that we've
        // committed to saving this frame. Kept off the hot path — skipped/deduped frames and
        // sensitive metadata-only captures never pay the (cross-process, slow) UIA cost.
        _windowExtractor.EnrichForeground(windowInfo);

        // OCR every saved frame. Frames are already perceptual-hash deduped (not every tick),
        // so cost is bounded. The client's identity very often lives ONLY in pixels — web/RMM
        // page content (e.g. a SuperOps client page, where the URL is generic and UIA only sees
        // the browser chrome) and remote-session screens (Splashtop/RDP/ISL) that UIA can't read.
        // The server-side matcher prefers stronger signals (URL/hostname/domain) over OCR'd
        // names, so always OCR'ing only adds coverage, never degrades accuracy. On-device,
        // codec-free, on the live frame before SaveFromMemory disposes it.
        windowInfo.OcrText = OcrExtractor.Recognize(memCapture.Image);
        ScrubScreenText(windowInfo);

        // Save the screenshot to disk
        string? screenshotPath = null;
        string? imageHash = null;
        string captureType;

        var saveResult = _screenCapture.SaveFromMemory(memCapture);
        if (saveResult != null)
        {
            screenshotPath = saveResult.Value.Path;
            imageHash = saveResult.Value.Hash;
            captureType = "full";
        }
        else
        {
            captureType = "failed";
        }

        // Detect client
        var clientMatch = _clientDetector.Detect(
            windowTitle: windowInfo.Title,
            hostname: windowInfo.Hostname,
            url: windowInfo.Url,
            defaultClientCode: _settings.Capture.DefaultClientCode,
            machineDefaultClientCode: _settings.Capture.MachineDefaultClientCode);

        // Record in database
        var evt = new CaptureEvent
        {
            Timestamp = DateTime.Now,
            WindowTitle = windowInfo.Title,
            ProcessName = windowInfo.ProcessName,
            Url = windowInfo.Url,
            Hostname = windowInfo.Hostname,
            ClientCode = clientMatch?.ClientCode,
            ClientConfidence = clientMatch?.Confidence ?? 0,
            CaptureType = captureType,
            CaptureReason = captureReason,
            ScreenshotPath = screenshotPath,
            ImageHash = imageHash,
            KeyboardActive = keyboardActive,
            MouseActive = mouseActive
        };

        _db.InsertCaptureEvent(evt);

        // Write the text-signal sidecar next to the screenshot so the upload (later, from
        // disk) and the server-side matcher can read the captured URL / UI text.
        if (screenshotPath != null)
            WriteSignalSidecar(screenshotPath, windowInfo, clientMatch?.ClientCode);

        // Update change detector with actual saved hash
        _changeDetector.RecordCapture(windowInfo.Title, windowInfo.ProcessName, imageHash);

        _captureCount++;

        // Vision analysis (async, don't block capture loop)
        if (_visionClient != null && screenshotPath != null && captureType == "full")
        {
            _visionAnalysisCount++;

            // Check if we should analyze this capture
            bool shouldAnalyze = _visionAnalysisCount % _settings.Vision.AnalyzeEveryNth == 0;

            if (shouldAnalyze)
            {
                if (_settings.Vision.AsyncAnalysis)
                {
                    // Fire and forget - don't block capture loop
                    _ = AnalyzeScreenshotAsync(evt.Id, screenshotPath, windowInfo);
                }
                else
                {
                    // Synchronous analysis (blocks capture loop)
                    AnalyzeScreenshotAsync(evt.Id, screenshotPath, windowInfo).Wait();
                }
            }
        }

        Logger.Info($"Captured: {captureType} | {windowInfo.ProcessName} | " +
                    $"Client: {clientMatch?.ClientCode ?? "Unknown"} | Reason: {captureReason}");
    }

    /// <summary>
    /// Mask secrets in every screen-text field in place. Idempotent, so calling it again after
    /// enrichment only touches the newly filled fields. Fails closed per field.
    /// </summary>
    private void ScrubScreenText(WindowInfo info)
    {
        info.Title = Scrub(info.Title) ?? "";
        info.Url = Scrub(info.Url);
        info.UiText = Scrub(info.UiText);
        info.OcrText = Scrub(info.OcrText);

        string? Scrub(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var r = ScreenRedactor.Redact(text, WorkCapture.Privacy.Redaction.RedactionMode.General);
            if (r.WasRedacted) Interlocked.Add(ref _screenRedactions, r.Kinds.Count);
            return r.Text;
        }
    }

    /// <summary>
    /// Write a JSON sidecar ({screenshot}.json) holding the captured text signals, so the
    /// later disk-based upload and the server-side deterministic matcher can use them.
    /// Best-effort: never throws into the capture loop.
    /// </summary>
    private static void WriteSignalSidecar(string screenshotPath, WindowInfo info, string? clientCode)
    {
        try
        {
            var payload = new
            {
                window_title = info.Title,
                process = info.ProcessName,
                url = info.Url,
                ui_text = info.UiText,
                ocr_text = info.OcrText,
                hostname = info.Hostname,
                client_code = clientCode,
                machine_name = Environment.MachineName,
                captured_at = DateTime.Now.ToString("O"),
            };
            File.WriteAllText(screenshotPath + ".json",
                System.Text.Json.JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            Logger.Debug($"Sidecar write failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Analyze screenshot using vision service
    /// </summary>
    private async Task AnalyzeScreenshotAsync(long eventId, string screenshotPath, WindowInfo windowInfo)
    {
        if (_visionClient == null) return;

        try
        {
            var result = await _visionClient.AnalyzeAsync(
                screenshotPath,
                windowTitle: windowInfo.Title,
                processName: windowInfo.ProcessName,
                hostname: windowInfo.Hostname,
                url: windowInfo.Url);

            if (result.Success)
            {
                // Update event with vision data
                _db.UpdateEventVisionData(
                    eventId,
                    result.ClientCode,
                    result.Confidence,
                    result.WorkDescription,
                    result.Model);

                // Accumulate step summary
                _stepAccumulator.AddStep(
                    result.ClientCode,
                    result.StepSummary,
                    result.ActivityType,
                    DateTime.Now);

                Logger.Debug($"Vision: {result.ClientCode} ({result.Confidence:F2}) - {result.StepSummary}");
            }
            else
            {
                Logger.Debug($"Vision analysis failed: {result.Error}");
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Vision analysis error: {ex.Message}");
        }
    }

    private void ForceCapture()
    {
        if (_paused) return;

        var windowInfo = _windowExtractor.GetActiveWindowInfo();
        ScrubScreenText(windowInfo);
        var clientMatch = _clientDetector.Detect(
            windowTitle: windowInfo.Title,
            hostname: windowInfo.Hostname,
            defaultClientCode: _settings.Capture.DefaultClientCode,
            machineDefaultClientCode: _settings.Capture.MachineDefaultClientCode);

        var result = _screenCapture.Capture();

        var evt = new CaptureEvent
        {
            Timestamp = DateTime.Now,
            WindowTitle = windowInfo.Title,
            ProcessName = windowInfo.ProcessName,
            Hostname = windowInfo.Hostname,
            ClientCode = clientMatch?.ClientCode,
            ClientConfidence = clientMatch?.Confidence ?? 0,
            CaptureType = result != null ? "full" : "failed",
            CaptureReason = "forced",
            ScreenshotPath = result?.Path,
            ImageHash = result?.Hash,
            KeyboardActive = _activityMonitor.IsKeyboardActive,
            MouseActive = _activityMonitor.IsMouseActive
        };

        _db.InsertCaptureEvent(evt);
        _captureCount++;

        Logger.Info("Forced capture completed");
    }

    private void RunCleanup()
    {
        _db.CleanupOldData(_settings.Capture.RetentionDays);
        ScreenshotCleanup.CleanupOldScreenshots(
            _settings.Storage.ScreenshotDir,
            _settings.Capture.RetentionDays);
    }

    /// <summary>
    /// Silently check for and install updates 90 seconds after startup.
    /// No user prompt — if an update is available it installs automatically.
    /// </summary>
    private async Task AutoUpdateCheckAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(90));

        try
        {
            Logger.Info("Auto-update: checking for new version...");
            var (release, error) = await _updater.CheckForUpdate();

            if (release == null)
            {
                Logger.Warning($"Auto-update check failed: {error}");
                return;
            }

            if (!release.UpdateAvailable)
            {
                Logger.Info($"Auto-update: already on latest version v{release.CurrentVersion}");
                return;
            }

            Logger.Info($"Auto-update: v{release.LatestVersion} available, installing silently...");

            if (_trayIcon != null)
            {
                _trayIcon.BalloonTipTitle = "Work Capture";
                _trayIcon.BalloonTipText = $"Auto-installing update v{release.LatestVersion}...";
                _trayIcon.ShowBalloonTip(5000);
            }

            var success = await _updater.DownloadAndInstall(release, msg =>
            {
                Logger.Info($"Auto-update: {msg}");
            });

            if (success)
            {
                Logger.Info("Auto-update: download complete, restarting...");
                Stop();
                if (_trayIcon != null)
                    _trayIcon.Visible = false;
                Application.Exit();
            }
            else
            {
                Logger.Warning("Auto-update: install failed");
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Auto-update check failed: {ex.Message}");
        }
    }

    #region Event Handlers

    private void OnPauseClick(object? sender, EventArgs e)
    {
        _paused = true;
        _keystrokeRecorder?.SetPaused(true);
        if (_meetingRecorder != null) _meetingRecorder.Stop(); else _activityRecorder.Stop();
        UpdateTrayIcon(Color.Yellow, "Paused");
        Logger.Info("Capture paused");
    }

    private void OnResumeClick(object? sender, EventArgs e)
    {
        _paused = false;
        _keystrokeRecorder?.SetPaused(false);
        // Meetings mode must never start the activity recorder on BRAD-PC.
        if (_meetingRecorder != null) _meetingRecorder.Start(); else _activityRecorder.Start();
        UpdateTrayIcon(Color.LimeGreen, "Running");
        Logger.Info("Capture resumed");
    }

    private void OnForceCaptureClick(object? sender, EventArgs e)
    {
        ForceCapture();
    }

    private async void OnSyncNowClick(object? sender, EventArgs e)
    {
        await _syncService.SyncNow();
        Logger.Info("Manual sync triggered");
    }

    private void OnScreenshotsClick(object? sender, EventArgs e)
    {
        var path = _settings.Storage.ScreenshotDir;
        if (Directory.Exists(path))
        {
            System.Diagnostics.Process.Start("explorer.exe", path);
        }
        else
        {
            MessageBox.Show($"Screenshots folder not found:\n{path}", "Work Capture",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnShowStatsClick(object? sender, EventArgs e)
    {
        var dbStats = _db.GetStats();
        var syncStatus = _syncService.GetStatus();

        var message =
            $"Captures: {_captureCount}\n" +
            $"Skipped: {_skipCount}\n" +
            $"Today's events: {dbStats.TodayEvents}\n" +
            $"Unsynced: {dbStats.UnsyncedEvents}\n" +
            $"Sync pending: {syncStatus.PendingQueue}\n" +
            $"Interval: {_settings.Capture.CaptureIntervalSeconds}s (fixed)\n";

        // Add sync health
        if (syncStatus.ConsecutiveSyncErrors > 0)
        {
            message += $"Sync errors (consecutive): {syncStatus.ConsecutiveSyncErrors}\n";
        }

        // Add vision stats if available
        if (_visionClient != null)
        {
            var visionStats = _visionClient.GetStats();
            message += $"\nVision analysis:\n" +
                       $"  Requests: {visionStats.TotalRequests}\n" +
                       $"  Success rate: {visionStats.SuccessRatePercent:F0}%\n" +
                       $"  Avg time: {visionStats.AverageTimeMs}ms\n";
            if (visionStats.CircuitOpen)
                message += $"  Circuit OPEN until: {visionStats.CircuitOpenUntil:HH:mm:ss}\n";
        }

        message += $"\nClients today:\n" +
            string.Join("\n", dbStats.TodayByClient.Select(kv => $"  {kv.Key}: {kv.Value}"));

        MessageBox.Show(message, "Work Capture Stats", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OnSettingsClick(object? sender, EventArgs e)
    {
        using var form = new SettingsForm(_settings, _updater);
        form.ShowDialog();
    }

    private async void OnUpdateClick(object? sender, EventArgs e)
    {
        _trayIcon!.BalloonTipTitle = "Work Capture";
        _trayIcon.BalloonTipText = "Checking for updates...";
        _trayIcon.ShowBalloonTip(2000);

        var (release, error) = await _updater.CheckForUpdate();

        if (release == null)
        {
            MessageBox.Show($"Update check failed:\n\n{error ?? "Unknown error"}",
                "Update Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!release.UpdateAvailable)
        {
            MessageBox.Show($"You're on the latest version (v{release.CurrentVersion}).",
                "Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var result = MessageBox.Show(
            $"Update available!\n\nCurrent: v{release.CurrentVersion}\nLatest: v{release.LatestVersion}\n\nDownload and install?",
            "Update Available", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

        if (result != DialogResult.Yes) return;

        var success = await _updater.DownloadAndInstall(release, msg =>
        {
            _trayIcon.BalloonTipText = msg;
            _trayIcon.ShowBalloonTip(3000);
        });

        if (success)
        {
            // Exit so the update script can replace files and relaunch
            Stop();
            _trayIcon.Visible = false;
            Application.Exit();
        }
    }

    private void OnStartupToggleClick(object? sender, EventArgs e)
    {
        if (sender is ToolStripMenuItem item)
        {
            if (item.Checked)
            {
                AppUpdater.UnregisterStartup();
                item.Checked = false;
                Logger.Info("Removed from Windows startup");
            }
            else
            {
                AppUpdater.RegisterStartup();
                item.Checked = true;
                Logger.Info("Added to Windows startup");
            }
        }
    }

    private void OnQuitClick(object? sender, EventArgs e)
    {
        Stop();
        _trayIcon!.Visible = false;
        Application.Exit();
    }

    #endregion

    public void Dispose()
    {
        Stop();
        _sessionWatch?.Dispose();
        _trayIcon?.Dispose();
        _contextMenu?.Dispose();
        foreach (var icon in _iconCache.Values)
            icon.Dispose();
        _iconCache.Clear();
        _screenCapture.Dispose();
        _meetingRecorder?.Dispose();
        _keystrokeRecorder?.Dispose();
        _activityRecorder.Dispose();
        _activityMonitor.Dispose();
        _clientDetector.Dispose();
        _syncService.Dispose();
        _visionClient?.Dispose();
        _updater.Dispose();
        _db.Dispose();
        _cts?.Dispose();
    }
}
