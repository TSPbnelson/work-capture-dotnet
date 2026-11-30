using System.Net.Http.Json;
using System.Text.Json;
using WorkCapture.Config;
using WorkCapture.Data;

namespace WorkCapture.Sync;

/// <summary>
/// Syncs local data to MSP Portal API
/// </summary>
public class ApiSyncService : IDisposable
{
    private readonly Database _db;
    private readonly SyncSettings _settings;
    private readonly HttpClient _client;

    private CancellationTokenSource? _cts;
    private Task? _syncTask;
    private DateTime? _lastSync;
    private int _syncErrors;
    private int _consecutiveSyncErrors;
    private int _totalSynced;

    // Activity stream + typed text upload. Until the server endpoint is deployed it answers 404;
    // back off an hour then, instead of hitting it every sync interval.
    private DateTime _activityPausedUntil = DateTime.MinValue;
    private long _activityRowsSent, _typedRowsSent;
    // Last screenshot pass, reported with the activity upload (upload_queue).
    private int _lastPassUploaded, _lastPassFailed, _lastPassMissing;
    private DateTime? _lastScreenshotUploadOk;
    private static readonly string AgentVersion =
        (System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)
        ?.InformationalVersion.Split('+')[0] ?? "?";

    public ApiSyncService(Database db, SyncSettings settings)
    {
        _db = db;
        _settings = settings;

        _client = new HttpClient
        {
            // Trailing slash is required — HttpClient BaseAddress with a path segment
            // drops the path when combining with a leading-slash relative URL.
            BaseAddress = new Uri(settings.ApiUrl.TrimEnd('/') + '/'),
            Timeout = TimeSpan.FromSeconds(30)
        };

        if (!string.IsNullOrEmpty(settings.ApiKey))
        {
            _client.DefaultRequestHeaders.Add("Authorization", $"Bearer {settings.ApiKey}");
        }
    }

    /// <summary>
    /// Start the sync service
    /// </summary>
    public void Start()
    {
        if (string.IsNullOrEmpty(_settings.ApiUrl))
        {
            Logger.Warning("No API URL configured - sync disabled");
            return;
        }

        _cts = new CancellationTokenSource();
        _syncTask = Task.Run(() => SyncLoop(_cts.Token));

        Logger.Info($"Sync service started, syncing to {_settings.ApiUrl}");
    }

    /// <summary>
    /// Stop the sync service
    /// </summary>
    public void Stop()
    {
        _cts?.Cancel();

        try
        {
            _syncTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore cancellation exceptions
        }

        Logger.Info("Sync service stopped");
    }

    private async Task SyncLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var syncOk = await DoSync();
                if (syncOk)
                    _consecutiveSyncErrors = 0;
                else
                    _consecutiveSyncErrors++;
            }
            catch (Exception ex)
            {
                Logger.Error($"Sync error: {ex.Message}");
                _syncErrors++;
                _consecutiveSyncErrors++;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_settings.SyncIntervalSeconds), token);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> DoSync()
    {
        // Process pending queue items
        await ProcessSyncQueue();

        // Sync today's sessions
        var today = DateTime.Today;
        var sessions = AggregateSessions(today);

        int attempted = sessions.Count;
        int succeeded = 0;

        foreach (var session in sessions)
        {
            if (await SyncSession(session))
                succeeded++;
        }

        // Upload screenshots if enabled
        if (_settings.SyncScreenshots)
        {
            await UploadTodaysScreenshots();
        }

        await UploadActivityStream();

        _lastSync = DateTime.Now;

        // Healthy if nothing to sync, or at least one session synced successfully
        return attempted == 0 || succeeded > 0;
    }

    private async Task ProcessSyncQueue()
    {
        // Reset failed items that haven't hit the retry limit back to pending
        var requeued = _db.RequeueFailedItems(maxRetries: 5);
        if (requeued > 0)
            Logger.Info($"Requeued {requeued} failed sync items for retry");

        var items = _db.GetPendingSyncItems(20);

        foreach (var item in items)
        {
            try
            {
                await SyncQueueItem(item);
                _db.MarkSyncComplete(item.Id);
                _totalSynced++;
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to sync queue item {item.Id}: {ex.Message}");
                _db.MarkSyncFailed(item.Id, ex.Message);
            }
        }
    }

    private async Task SyncQueueItem(SyncQueueItem item)
    {
        var endpoint = item.EventType switch
        {
            "session" => "work-capture/sessions",
            "entry" => "work-capture/entries",
            _ => throw new ArgumentException($"Unknown event type: {item.EventType}")
        };

        var content = JsonContent.Create(
            JsonSerializer.Deserialize<object>(item.Payload));

        var response = await _client.PostAsync(endpoint, content);
        response.EnsureSuccessStatusCode();
    }

    private async Task<bool> SyncSession(SessionData session)
    {
        try
        {
            var payload = new
            {
                client_code = session.ClientCode,
                date = session.Date.ToString("yyyy-MM-dd"),
                start_time = session.StartTime.ToString("O"),
                end_time = session.EndTime.ToString("O"),
                duration_minutes = session.DurationMinutes,
                capture_count = session.CaptureCount,
                source = "work_capture_tool",
                machine_name = Environment.MachineName,
                // Vision analysis data
                vision_client_code = session.VisionClientCode,
                vision_confidence = session.VisionConfidence,
                vision_description = session.VisionDescription
            };

            var response = await _client.PostAsJsonAsync("work-capture/sessions", payload);

            if (response.IsSuccessStatusCode)
            {
                _totalSynced++;
                Logger.Debug($"Synced session: {session.ClientCode} {session.Date}");
                return true;
            }
            else
            {
                var error = await response.Content.ReadAsStringAsync();
                Logger.Warning($"Session sync failed: {response.StatusCode} - {error}");

                // Queue for retry
                _db.AddToSyncQueue("session", JsonSerializer.Serialize(payload));
                return false;
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Session sync error: {ex.Message}");

            // Queue for retry
            _db.AddToSyncQueue("session", JsonSerializer.Serialize(new
            {
                client_code = session.ClientCode,
                date = session.Date.ToString("yyyy-MM-dd"),
                start_time = session.StartTime.ToString("O"),
                end_time = session.EndTime.ToString("O"),
                duration_minutes = session.DurationMinutes,
                capture_count = session.CaptureCount,
                source = "work_capture_tool",
                machine_name = Environment.MachineName,
                vision_client_code = session.VisionClientCode,
                vision_confidence = session.VisionConfidence,
                vision_description = session.VisionDescription
            }));
            return false;
        }
    }

    private List<SessionData> AggregateSessions(DateTime date)
    {
        var events = _db.GetEventsForDate(date);
        if (!events.Any())
            return new List<SessionData>();

        var sessions = new List<SessionData>();
        SessionData? current = null;
        var gapThreshold = TimeSpan.FromMinutes(15);

        foreach (var evt in events.OrderBy(e => e.Timestamp))
        {
            var client = evt.ClientCode ?? "GENERAL";

            bool startNew = current == null ||
                            current.ClientCode != client ||
                            (evt.Timestamp - current.EndTime) > gapThreshold;

            if (startNew)
            {
                if (current != null)
                {
                    current.DurationMinutes = (int)(current.EndTime - current.StartTime).TotalMinutes;
                    sessions.Add(current);
                }

                current = new SessionData
                {
                    ClientCode = client,
                    Date = date,
                    StartTime = evt.Timestamp,
                    EndTime = evt.Timestamp,
                    CaptureCount = 1
                };
            }
            else
            {
                current!.EndTime = evt.Timestamp;
                current.CaptureCount++;
            }

            // Keep the highest-confidence vision result for the session
            if (!string.IsNullOrEmpty(evt.VisionClientCode) &&
                evt.VisionConfidence > (current!.VisionConfidence))
            {
                current.VisionClientCode = evt.VisionClientCode;
                current.VisionConfidence = evt.VisionConfidence;
                current.VisionDescription = evt.VisionDescription;
            }
        }

        if (current != null)
        {
            current.DurationMinutes = (int)(current.EndTime - current.StartTime).TotalMinutes;
            sessions.Add(current);
        }

        return sessions;
    }

    /// <summary>
    /// Upload unuploaded screenshots from EVERY retained day, oldest first, up to 500 per pass.
    /// (Name kept from when it only did today: that stranded any backlog left at midnight.)
    /// </summary>
    private async Task UploadTodaysScreenshots()
    {
        // Today first, so live billing never waits behind a backlog; then the backlog, oldest first.
        var unuploadedPaths = _db.GetUnuploadedScreenshots(date: DateTime.Today, limit: 500);
        if (unuploadedPaths.Count < 500)
            unuploadedPaths = unuploadedPaths
                .Concat(_db.GetUnuploadedScreenshots(date: null, limit: 500 - unuploadedPaths.Count))
                .Distinct().ToList();

        _lastPassUploaded = _lastPassFailed = _lastPassMissing = 0;
        if (!unuploadedPaths.Any())
        {
            Logger.Debug("No screenshots to upload");
            return;
        }

        Logger.Info($"Uploading {unuploadedPaths.Count} screenshots (oldest first, all retained days)");

        int uploaded = 0;
        int failed = 0;
        int missing = 0;

        foreach (var path in unuploadedPaths)
        {
            try
            {
                if (!File.Exists(path))
                {
                    _db.MarkScreenshotMissing(path);   // leaves the queue for good
                    missing++;
                    continue;
                }

                await UploadScreenshot(path);
                uploaded++;
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to upload {Path.GetFileName(path)}: {ex.Message}");
                failed++;
            }
        }

        (_lastPassUploaded, _lastPassFailed, _lastPassMissing) = (uploaded, failed, missing);
        if (uploaded > 0) _lastScreenshotUploadOk = DateTime.Now;
        if (uploaded > 0 || failed > 0 || missing > 0)
        {
            Logger.Info($"Screenshot upload: {uploaded} uploaded, {failed} failed, {missing} missing on disk (marked, won't retry)");
        }
    }

    /// <summary>
    /// Upload a single screenshot to the server
    /// </summary>
    private async Task UploadScreenshot(string screenshotPath)
    {
        // Check if already uploaded
        if (_db.IsScreenshotUploaded(screenshotPath))
        {
            Logger.Debug($"Screenshot already uploaded: {Path.GetFileName(screenshotPath)}");
            return;
        }

        var fileInfo = new FileInfo(screenshotPath);
        if (!fileInfo.Exists)
        {
            Logger.Warning($"Screenshot file not found: {screenshotPath}");
            return;
        }

        // Extract date, client, and window title from file path or database
        var timestamp = File.GetCreationTime(screenshotPath);
        var (clientCode, windowTitle) = ExtractMetadataFromPath(screenshotPath);

        using var content = new MultipartFormDataContent();
        using var fileStream = File.OpenRead(screenshotPath);
        using var streamContent = new StreamContent(fileStream);

        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/webp");

        content.Add(streamContent, "file", Path.GetFileName(screenshotPath));
        content.Add(new StringContent(clientCode ?? "GENERAL"), "client_code");
        content.Add(new StringContent(timestamp.ToString("O")), "timestamp");
        if (!string.IsNullOrEmpty(windowTitle))
            content.Add(new StringContent(windowTitle), "window_title");

        // Attach the capture-time text signals (URL / UI text / machine) from the sidecar so
        // the server-side deterministic matcher can identify the client. Best-effort.
        try
        {
            var sidecarPath = screenshotPath + ".json";
            if (File.Exists(sidecarPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(sidecarPath));
                var root = doc.RootElement;
                foreach (var field in new[] { "url", "ui_text", "ocr_text", "machine_name" })
                {
                    if (root.TryGetProperty(field, out var v) &&
                        v.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var s = v.GetString();
                        if (!string.IsNullOrEmpty(s))
                            content.Add(new StringContent(s), field);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Debug($"Sidecar read failed for {Path.GetFileName(screenshotPath)}: {ex.Message}");
        }

        var response = await _client.PostAsync("work-capture/screenshots/upload", content);

        if (response.IsSuccessStatusCode)
        {
            _db.MarkScreenshotUploaded(screenshotPath, fileInfo.Length, clientCode);
            Logger.Debug($"Uploaded: {Path.GetFileName(screenshotPath)}");
        }
        else
        {
            var error = await response.Content.ReadAsStringAsync();
            throw new Exception($"Upload failed: {response.StatusCode} - {error}");
        }
    }

    /// <summary>
    /// Extract client code and window title from database for a screenshot path
    /// </summary>
    private (string? clientCode, string? windowTitle) ExtractMetadataFromPath(string screenshotPath)
    {
        // Any date, not just today: backlog frames need their metadata too.
        return _db.GetScreenshotMetadata(screenshotPath);
    }

    /// <summary>
    /// POST unsynced activity buckets and typed text to work-capture/activity, oldest first,
    /// in batches. Rows are marked synced only after a 2xx, so nothing is lost on failure.
    /// </summary>
    private async Task UploadActivityStream()
    {
        if (DateTime.Now < _activityPausedUntil) return;

        for (int batch = 0; batch < 20; batch++)
        {
            var (bucketIds, buckets) = _db.GetUnsyncedRows("activity_buckets", 1000);
            var (typedIds, typed) = _db.GetUnsyncedRows("typed_text", 500);
            var (callIds, calls) = _db.GetUnsyncedRows("meeting_calls", 200);
            // Nothing to send: still post once per sync as a check-in (queue health only), so a
            // quiet machine (meetings mode between calls) is visibly alive on the server.
            bool heartbeatOnly = buckets.Count == 0 && typed.Count == 0 && calls.Count == 0;
            if (heartbeatOnly && batch > 0) return;

            object? queue = null;
            try
            {
                var (pendingToday, pendingTotal, oldest) = _db.GetUploadQueueStats();
                queue = new
                {
                    pending_today = pendingToday,
                    pending_total = pendingTotal,
                    oldest_pending = oldest,
                    last_pass_uploaded = _lastPassUploaded,
                    last_pass_failed = _lastPassFailed,
                    last_pass_missing = _lastPassMissing,
                    last_upload_ok_at = _lastScreenshotUploadOk?.ToString("O"),
                };
            }
            catch (Exception ex) { Logger.Debug($"Queue stats failed: {ex.Message}"); }

            var payload = new
            {
                machine_name = Environment.MachineName,
                agent_version = AgentVersion,
                buckets,
                typed,
                calls,
                upload_queue = queue,
            };

            HttpResponseMessage response;
            try
            {
                response = await _client.PostAsJsonAsync("work-capture/activity", payload);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Activity upload failed: {ex.Message}");
                return;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _activityPausedUntil = DateTime.Now.AddHours(1);
                Logger.Info("Activity endpoint not deployed yet (404); data kept locally, retry in 1 h");
                return;
            }
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                Logger.Warning($"Activity upload failed: {(int)response.StatusCode} {error}");
                return;
            }

            _db.MarkRowsSynced("activity_buckets", bucketIds);
            _db.MarkRowsSynced("typed_text", typedIds);
            _db.MarkRowsSynced("meeting_calls", callIds);
            _activityRowsSent += bucketIds.Count;
            _typedRowsSent += typedIds.Count;
            if (heartbeatOnly) return;
            Logger.Info($"Activity upload: {bucketIds.Count} buckets, {typedIds.Count} typed rows, " +
                        $"{callIds.Count} calls (total {_activityRowsSent}/{_typedRowsSent})");
        }
    }

    /// <summary>
    /// Trigger immediate sync
    /// </summary>
    public async Task SyncNow()
    {
        try
        {
            await DoSync();
        }
        catch (Exception ex)
        {
            Logger.Error($"Manual sync failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Get sync service status
    /// </summary>
    public SyncStatus GetStatus()
    {
        return new SyncStatus
        {
            Running = _syncTask?.Status == TaskStatus.Running,
            ApiUrl = _settings.ApiUrl,
            HasApiKey = !string.IsNullOrEmpty(_settings.ApiKey),
            LastSync = _lastSync,
            SyncErrors = _syncErrors,
            TotalSynced = _totalSynced,
            PendingQueue = _db.GetPendingSyncItems(5000).Count,
            ConsecutiveSyncErrors = _consecutiveSyncErrors
        };
    }

    public void Dispose()
    {
        Stop();
        _client.Dispose();
        _cts?.Dispose();
    }
}

/// <summary>
/// Session data for sync
/// </summary>
public class SessionData
{
    public string ClientCode { get; set; } = "";
    public DateTime Date { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public int DurationMinutes { get; set; }
    public int CaptureCount { get; set; }

    // Vision analysis data
    public string? VisionClientCode { get; set; }
    public double VisionConfidence { get; set; }
    public string? VisionDescription { get; set; }
}

/// <summary>
/// Sync service status
/// </summary>
public class SyncStatus
{
    public bool Running { get; set; }
    public string ApiUrl { get; set; } = "";
    public bool HasApiKey { get; set; }
    public DateTime? LastSync { get; set; }
    public int SyncErrors { get; set; }
    public int TotalSynced { get; set; }
    public int PendingQueue { get; set; }
    public int ConsecutiveSyncErrors { get; set; }
}
