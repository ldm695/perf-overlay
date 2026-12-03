using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PerfOverlay.Capture;

public sealed record ManualCaptureRepairResult(
    int CleanedResources,
    bool CaptureRestarted,
    string? CaptureError,
    string? InventoryError,
    IReadOnlyList<string>? UnstoppedSessions = null,
    bool RequiresElevation = false);

public sealed class CaptureRecoveryModule : IDisposable
{
    private static readonly Regex OrphanSessionPattern = new(
        "--session_name\\s+\\\"?PerfOverlay-(?<parent>\\d+)-(?<guid>[0-9a-f]{32})\\\"?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OrphanSessionNamePattern = new(
        // Match only the invariant session name; logman localizes the following type/status columns.
        "^\\s*PerfOverlay-(?<parent>\\d+)-(?<guid>[0-9a-f]{32})(?=\\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly PresentMonCaptureService _capture;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Queue<DateTimeOffset> _restarts = new();
    private readonly SemaphoreSlim _monitorGate = new(1, 1);
    private Task? _monitorTask;
    private bool _exhaustionReported;
    private DateTimeOffset _nextRestartAllowedAt;
    private volatile bool _automaticRepairEnabled = true;
    private volatile bool _overlayVisible = true;

    public bool AutomaticRepairEnabled
    {
        get => _automaticRepairEnabled;
        set => _automaticRepairEnabled = value;
    }

    public bool OverlayVisible
    {
        get => _overlayVisible;
        set => _overlayVisible = value;
    }

    public event Action<string>? AutomaticRecoveryOccurred;
    public event Action<string>? RecoveryExhausted;
    public event Action<IReadOnlyList<string>>? StartupCleanupRequiresElevation;

    public CaptureRecoveryModule(PresentMonCaptureService capture) => _capture = capture;

    public void Start()
    {
        var cleanup = AutomaticRepairEnabled
            ? CleanupOrphanedCollectors()
            : new OrphanCleanupResult(0, Array.Empty<string>(), false, true);
        if (cleanup.Cleaned > 0)
        {
            var message = $"Removed {cleanup.Cleaned} orphaned PerfOverlay collector/session resource(s).";
            PresentMonCaptureService.WriteDiagnostic(message);
        }
        if (cleanup.RequiresElevation)
        {
            PresentMonCaptureService.WriteDiagnostic(
                $"Startup cleanup could not stop elevated ETW session(s): {string.Join(", ", cleanup.UnstoppedSessions)}");
            StartupCleanupRequiresElevation?.Invoke(cleanup.UnstoppedSessions);
        }
        if (!cleanup.SessionInventoryAvailable && cleanup.InventoryError is not null)
            PresentMonCaptureService.WriteDiagnostic($"Startup orphan cleanup incomplete: {cleanup.InventoryError}");

        _monitorTask ??= Task.Run(MonitorAsync);
    }

    public async Task<ManualCaptureRepairResult> RunManualRepairAsync(CancellationToken cancellationToken = default)
    {
        await _monitorGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cleanup = await Task.Run(CleanupOrphanedCollectors, cancellationToken).ConfigureAwait(false);
            if (cleanup.Cleaned > 0)
                PresentMonCaptureService.WriteDiagnostic($"Manual repair cleaned {cleanup.Cleaned} orphaned PerfOverlay collector/session resource(s).");
            if (cleanup.UnstoppedSessions.Count > 0)
            {
                var reason = string.Join(", ", cleanup.UnstoppedSessions);
                var error = cleanup.RequiresElevation
                    ? "Windows denied permission to stop one or more orphaned ETW sessions."
                    : "Could not stop one or more orphaned ETW sessions.";
                PresentMonCaptureService.WriteDiagnostic($"Manual orphan cleanup incomplete: {error} Sessions: {reason}");
                return new ManualCaptureRepairResult(
                    cleanup.Cleaned,
                    false,
                    null,
                    cleanup.InventoryError,
                    cleanup.UnstoppedSessions,
                    cleanup.RequiresElevation);
            }

            try
            {
                await Task.Run(_capture.Restart, cancellationToken).ConfigureAwait(false);
                lock (_restarts)
                {
                    _restarts.Clear();
                    _exhaustionReported = false;
                    _nextRestartAllowedAt = DateTimeOffset.UtcNow.AddSeconds(30);
                }
                PresentMonCaptureService.WriteDiagnostic("Manual repair restarted the PerfOverlay PresentMon collector.");
                return new ManualCaptureRepairResult(cleanup.Cleaned, true, null, cleanup.InventoryError);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                PresentMonCaptureService.WriteDiagnostic($"Manual PresentMon repair failed: {ex.Message}");
                return new ManualCaptureRepairResult(cleanup.Cleaned, false, ex.Message, cleanup.InventoryError);
            }
        }
        finally { _monitorGate.Release(); }
    }

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cancellation.Token).ConfigureAwait(false))
                await CheckCaptureHealthAsync(_cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
    }

    private async Task CheckCaptureHealthAsync(CancellationToken cancellationToken)
    {
        if (!AutomaticRepairEnabled)
            return;
        if (!await _monitorGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;

        try
        {
            var targetPid = _capture.TargetProcessId;
            if (targetPid <= 0)
                return;

            var now = DateTimeOffset.UtcNow;
            var lastFrameAt = _capture.LastTargetFrameAt;
            var lastFailure = _capture.LastFailure;
            var collectorRunning = _capture.IsRunning;
            if (collectorRunning && lastFrameAt is null && string.IsNullOrWhiteSpace(lastFailure))
                return;

            if (lastFrameAt is DateTimeOffset recentFrame && now - recentFrame < TimeSpan.FromSeconds(8))
            {
                lock (_restarts)
                {
                    _restarts.Clear();
                    _exhaustionReported = false;
                    _nextRestartAllowedAt = DateTimeOffset.MinValue;
                }
                return;
            }

            var baseline = lastFrameAt ?? Max(_capture.TargetStartedAt, _capture.CaptureStartedAt) ?? now;
            var stallLimit = !collectorRunning ? TimeSpan.FromSeconds(2) :
                !string.IsNullOrWhiteSpace(lastFailure) ? TimeSpan.FromSeconds(3) :
                TimeSpan.FromSeconds(12);
            if (now - baseline < stallLimit)
                return;

            lock (_restarts)
                if (now < _nextRestartAllowedAt)
                    return;

            var cleanup = await Task.Run(CleanupOrphanedCollectors, cancellationToken).ConfigureAwait(false);
            if (cleanup.Cleaned > 0)
                PresentMonCaptureService.WriteDiagnostic(
                    $"Health recovery cleaned {cleanup.Cleaned} orphaned PerfOverlay collector/session resource(s)." );
            if (!cleanup.SessionInventoryAvailable && cleanup.InventoryError is not null)
                PresentMonCaptureService.WriteDiagnostic($"Health recovery could not verify orphan cleanup: {cleanup.InventoryError}");
            if (cleanup.UnstoppedSessions.Count > 0)
            {
                PresentMonCaptureService.WriteDiagnostic(
                    $"Health recovery could not stop orphaned ETW session(s): {string.Join(", ", cleanup.UnstoppedSessions)}; " +
                    (cleanup.RequiresElevation ? "administrator permission is required." : "see the preceding cleanup errors."));
                if (cleanup.UnstoppedSessions.Count > 0)
                    StartupCleanupRequiresElevation?.Invoke(cleanup.UnstoppedSessions);

                lock (_restarts)
                    _nextRestartAllowedAt = DateTimeOffset.UtcNow.AddSeconds(30);
                return;
            }

            if (!OverlayVisible || !CanRestart(now))
                return;

            try
            {
                await Task.Run(_capture.Restart, cancellationToken).ConfigureAwait(false);
                lock (_restarts)
                    _nextRestartAllowedAt = DateTimeOffset.UtcNow.AddSeconds(30);
                AutomaticRecoveryOccurred?.Invoke($"PresentMon capture restarted for foreground PID {targetPid} after frame data stalled.");
                PresentMonCaptureService.WriteDiagnostic($"Automatic capture recovery restarted PresentMon for target PID {targetPid}.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                PresentMonCaptureService.WriteDiagnostic($"Automatic PresentMon recovery failed: {ex.Message}");
            }
        }
        finally
        {
            _monitorGate.Release();
        }
    }

    private bool CanRestart(DateTimeOffset now)
    {
        lock (_restarts)
        {
            while (_restarts.TryPeek(out var oldest) && now - oldest > TimeSpan.FromMinutes(5))
                _restarts.Dequeue();
            if (_restarts.Count >= 3)
            {
                if (!_exhaustionReported)
                {
                    _exhaustionReported = true;
                    RecoveryExhausted?.Invoke("Frame capture is still stalled after three automatic restarts. Check the capture.log for the detected ETW issue.");
                    PresentMonCaptureService.WriteDiagnostic("Automatic capture recovery limit reached (3 restarts in 5 minutes).");
                }
                return false;
            }
            _restarts.Enqueue(now);
            return true;
        }
    }

    private static async Task<string?> QueryEtwSessionsAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = "logman.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                info.ArgumentList.Add("query");
                info.ArgumentList.Add("-ets");
                using var process = Process.Start(info);
                if (process is null)
                    return null;

                var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
                try { await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    return null;
                }
                var output = await stdout.ConfigureAwait(false);
                var error = await stderr.ConfigureAwait(false);
                if (process.ExitCode == 0)
                    return output + Environment.NewLine + error;

                PresentMonCaptureService.WriteDiagnostic(
                    $"ETW session inventory failed on attempt {attempt}/3 (logman exit {process.ExitCode}): {error.Trim()} {output.Trim()}".Trim());
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                PresentMonCaptureService.WriteDiagnostic($"ETW session inventory unavailable on attempt {attempt}/3: {ex.Message}");
            }

            if (attempt < 3)
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static DateTimeOffset? Max(DateTimeOffset? left, DateTimeOffset? right) =>
        left is null ? right : right is null ? left : left.Value > right.Value ? left : right;

    private sealed record OrphanCleanupResult(
        int Cleaned,
        IReadOnlyList<string> UnstoppedSessions,
        bool RequiresElevation,
        bool SessionInventoryAvailable,
        string? InventoryError = null);

    private static OrphanCleanupResult CleanupOrphanedCollectors()
    {
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "tools", "PresentMon.exe"));
        var applicationPath = Environment.ProcessPath;
        var killed = 0;
        var unstoppedSessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiresElevation = false;
        string? inventoryError = null;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\CIMV2", "SELECT ProcessId, ParentProcessId, ExecutablePath, CommandLine FROM Win32_Process");
            using var rows = searcher.Get();
            var processes = rows.Cast<ManagementObject>().ToArray();
            var activeApplicationPids = new HashSet<uint> { (uint)Environment.ProcessId };
            if (!string.IsNullOrWhiteSpace(applicationPath))
            {
                foreach (var row in processes)
                    if (string.Equals(row["ExecutablePath"] as string, applicationPath, StringComparison.OrdinalIgnoreCase))
                        activeApplicationPids.Add(Convert.ToUInt32(row["ProcessId"], System.Globalization.CultureInfo.InvariantCulture));
            }

            foreach (var row in processes)
            {
                var path = row["ExecutablePath"] as string;
                var commandLine = row["CommandLine"] as string;
                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(commandLine) ||
                    !string.Equals(Path.GetFullPath(path), executable, StringComparison.OrdinalIgnoreCase))
                    continue;

                var parentPid = Convert.ToUInt32(row["ParentProcessId"], System.Globalization.CultureInfo.InvariantCulture);
                var match = OrphanSessionPattern.Match(commandLine);
                if (!match.Success || !uint.TryParse(match.Groups["parent"].Value, out var sessionParentPid) || sessionParentPid != parentPid ||
                    activeApplicationPids.Contains(parentPid))
                    continue;

                var sessionName = $"PerfOverlay-{sessionParentPid}-{match.Groups["guid"].Value}";
                var processId = Convert.ToInt32(row["ProcessId"], System.Globalization.CultureInfo.InvariantCulture);
                if (!PresentMonCaptureService.StopTraceSession(sessionName, out var stopError, out var needsElevation))
                {
                    unstoppedSessions.Add(sessionName);
                    requiresElevation |= needsElevation;
                    PresentMonCaptureService.WriteDiagnostic($"Orphan ETW stop failed for {sessionName}: {stopError}");
                }
                try
                {
                    using var orphan = Process.GetProcessById(processId);
                    if (!orphan.HasExited)
                        orphan.Kill(entireProcessTree: true);
                    killed++;
                    PresentMonCaptureService.WriteDiagnostic($"Cleaned orphaned PresentMon PID {processId}, parent PID {parentPid}, session {sessionName}.");
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    PresentMonCaptureService.WriteDiagnostic($"Could not clean orphaned PresentMon PID {processId}: {ex.Message}");
                }
            }

            var sessionOutput = QueryEtwSessionsAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (sessionOutput is not null)
            {
                foreach (var line in sessionOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var match = OrphanSessionNamePattern.Match(line);
                    if (!match.Success || !uint.TryParse(match.Groups["parent"].Value, out var parentPid) ||
                        activeApplicationPids.Contains(parentPid))
                        continue;

                    var sessionName = $"PerfOverlay-{parentPid}-{match.Groups["guid"].Value}";
                    if (!PresentMonCaptureService.StopTraceSession(sessionName, out var stopError, out var needsElevation))
                    {
                        unstoppedSessions.Add(sessionName);
                        requiresElevation |= needsElevation;
                        PresentMonCaptureService.WriteDiagnostic($"Orphan ETW stop failed for {sessionName}: {stopError}");
                        continue;
                    }

                    killed++;
                    PresentMonCaptureService.WriteDiagnostic($"Stopped orphaned PerfOverlay ETW session {sessionName}; parent PID {parentPid} is not running this application.");
                }
            }
            else
            {
                inventoryError = "ETW session inventory failed; stale ETW sessions could not be checked.";
                return new OrphanCleanupResult(killed, unstoppedSessions.ToArray(), requiresElevation, false, inventoryError);
            }

            foreach (var row in processes)
                row.Dispose();
        }
        catch (Exception ex) when (ex is ManagementException or COMException or InvalidOperationException or ArgumentException)
        {
            inventoryError = $"Collector process inventory failed; orphaned resources could not be fully checked. {ex.Message}";
            PresentMonCaptureService.WriteDiagnostic($"Orphaned collector scan failed: {inventoryError}");
            return new OrphanCleanupResult(killed, unstoppedSessions.ToArray(), requiresElevation, false, inventoryError);
        }
        return new OrphanCleanupResult(killed, unstoppedSessions.ToArray(), requiresElevation, true);
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        try { _monitorTask?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _monitorGate.Dispose();
        _cancellation.Dispose();
    }
}
