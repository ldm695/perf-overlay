using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PerfOverlay.Capture;
using PerfOverlay.Interop;
using PerfOverlay.Metrics;

namespace PerfOverlay;

public partial class MainWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private readonly FrameStatistics _statistics = new();
    private readonly PresentMonCaptureService _capture = new();
    private readonly CaptureRecoveryModule _captureRecovery;
    private readonly HardwareMetricsService _hardware = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<GpuRowControls> _gpuRows = new();
    private readonly List<double> _backgroundLuminances = new(20);
    private HardwareMetrics _hardwareSnapshot = new(null, null, Array.Empty<GpuAdapterMetrics>());
    private IReadOnlyList<GpuAdapterMetrics>? _lastGpuSource;
    private GpuAdapterMetrics[] _orderedGpuSnapshot = Array.Empty<GpuAdapterMetrics>();
    private int? _targetPid;
    private int? _ignoredOverlayPid;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ContextMenuStrip? _trayContextMenu;
    private System.Drawing.Icon? _trayIconImage;
    private ConfigurationWindow? _configuration;
    private GlobalHotKey? _configurationHotKey;
    private GlobalHotKey? _overlayHotKey;
    private OverlaySettings _settings = OverlaySettings.Load();
    private bool? _autoTextUsesWhite;
    private bool _repairPromptOpen;
    private IReadOnlyList<string>? _pendingElevatedCleanupSessions;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private sealed record GpuTextBlocks(TextBlock Label, TextBlock Utilization, TextBlock Vram);
    private sealed record GpuRowControls(
        GpuAdapterKind Kind,
        GpuTextBlocks HorizontalText,
        GpuTextBlocks VerticalText);

    private readonly bool _retryCaptureRepairOnLoad;
    private readonly bool _simulateElevationPrompt;

    public MainWindow(bool retryCaptureRepairOnLoad = false, bool simulateElevationPrompt = false)
    {
        _retryCaptureRepairOnLoad = retryCaptureRepairOnLoad;
        _simulateElevationPrompt = simulateElevationPrompt;
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            if (IsLoaded)
                ApplyPosition();
        };
        _captureRecovery = new CaptureRecoveryModule(_capture);
        _capture.FrameDataReceived += sample => _statistics.AddFrame(sample);
        _capture.CaptureFailed += ShowTrayError;
        _captureRecovery.StartupCleanupRequiresElevation += sessions =>
            Dispatcher.BeginInvoke(new Action(() => _pendingElevatedCleanupSessions = sessions));
        _captureRecovery.AutomaticRecoveryOccurred += message => Dispatcher.BeginInvoke(new Action(() =>
        {
            _statistics.Reset();
            ShowTrayError(message);
        }));
        _captureRecovery.RecoveryExhausted += ShowTrayError;
        _hardware.MetricsUpdated += metrics => Dispatcher.BeginInvoke(new Action(() =>
        {
            _hardwareSnapshot = metrics;
            _configuration?.UpdateGpuAdapters(metrics.Gpus);
        }));
        Loaded += OnLoaded;
        Closed += OnClosed;
        _timer.Tick += OnTick;
        _trayIconImage = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)
            ?? System.Drawing.SystemIcons.Application;
        _trayContextMenu = new System.Windows.Forms.ContextMenuStrip();
        _trayContextMenu.Items.Add("Open Settings", null, (_, _) => Dispatcher.BeginInvoke(new Action(OpenConfiguration)));
        _trayContextMenu.Items.Add("Exit", null, (_, _) => Close());
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "PerfOverlay",
            Icon = _trayIconImage,
            ContextMenuStrip = _trayContextMenu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == System.Windows.Forms.MouseButtons.Left)
                Dispatcher.BeginInvoke(new Action(OpenConfiguration));
        };
    }

    private void OpenConfiguration()
    {
        if (_configuration is null)
        {
            _configuration = new ConfigurationWindow(_settings, _hardwareSnapshot.Gpus);
            _configuration.SettingsApplied += settings =>
            {
                if (!TryApplyHotKeys(settings.ConfigurationHotKey, settings.OverlayHotKey, out var hotKeyError))
                {
                    _configuration.ShowHotKeyError("HOTKEY REGISTRATION FAILED");
                    ShowTrayError(hotKeyError);
                    return;
                }

                _settings = settings with { OverlayVisible = _settings.OverlayVisible };
                _settings.Save();
                ApplyLayout();
                ApplyMetricVisibility();
                UpdateLayout();
                ApplyPosition();
                ApplyTextColor();
            };
            _configuration.ExitRequested += Close;
            _configuration.ManualCaptureRepairRequested += RunManualCaptureRepair;
            _configuration.OverlayVisibilityChanged += SetOverlayVisible;
            _configuration.AutomaticRepairChanged += SetAutomaticRepairEnabled;
            _configuration.Closed += (_, _) => _configuration = null;
        }
        _configuration.Show();
        _configuration.Activate();
        if (_pendingElevatedCleanupSessions is { Count: > 0 } pendingSessions)
        {
            _pendingElevatedCleanupSessions = null;
            Dispatcher.BeginInvoke(new Action(() => PromptElevatedCaptureRepair(pendingSessions)), DispatcherPriority.Background);
        }
    }

    private async void RunManualCaptureRepair()
    {
        if (_repairPromptOpen)
            return;

        try
        {
            var result = await _captureRecovery.RunManualRepairAsync();
            if (result.UnstoppedSessions is { Count: > 0 })
            {
                _configuration?.SetCaptureRepairStatus("");
                PromptElevatedCaptureRepair(result.UnstoppedSessions ?? Array.Empty<string>());
                return;
            }

            if (result.InventoryError is not null)
            {
                _configuration?.SetCaptureRepairStatus(
                    result.CaptureRestarted
                        ? $"CAPTURE RESTARTED. CLEANED {result.CleanedResources} DETECTED RESOURCE(S); CLEANUP INCOMPLETE."
                        : $"CLEANUP INCOMPLETE. CLEANED {result.CleanedResources} DETECTED RESOURCE(S).");
                var details = $"{result.InventoryError}\n\nThe cleaned count includes only resources found before inventory failed; it does not confirm that no stale sessions remain.";
                if (result.CaptureRestarted)
                    details += "\n\nPresentMon capture restarted successfully.";
                if (result.CaptureError is not null)
                    details += $"\n\nPresentMon capture restart failed: {result.CaptureError}";
                ShowInAppNotice("CLEANUP CHECK INCOMPLETE", details);
                return;
            }

            if (result.CaptureError is not null || !result.CaptureRestarted)
            {
                _configuration?.SetCaptureRepairStatus("");
                var error = result.CaptureError ?? "PresentMon capture was not restarted.";
                ShowInAppNotice("CAPTURE REPAIR FAILED", $"Capture repair failed: {error}");
                return;
            }

            _configuration?.SetCaptureRepairStatus(
                $"REPAIR COMPLETE. CLEANED {result.CleanedResources} STALE RESOURCE(S); CAPTURE RESTARTED.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            _configuration?.SetCaptureRepairStatus("");
            ShowInAppNotice("CAPTURE REPAIR FAILED", ex.Message);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() | WsExTransparent | WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
        try
        {
            _configurationHotKey = new GlobalHotKey(hwnd, _settings.ConfigurationHotKey, 0x2F10);
            _configurationHotKey.ToggleRequested += ConfigurationHotKeyRequested;
        }
        catch (System.ComponentModel.Win32Exception ex) { ShowTrayError(ex.Message); }
        catch (InvalidOperationException ex) { ShowTrayError(ex.Message); }
        catch (ArgumentException ex) { ShowTrayError(ex.Message); }
        try
        {
            _overlayHotKey = new GlobalHotKey(hwnd, _settings.OverlayHotKey, 0x2F11);
            _overlayHotKey.ToggleRequested += OverlayHotKeyRequested;
        }
        catch (System.ComponentModel.Win32Exception ex) { ShowTrayError(ex.Message); }
        catch (InvalidOperationException ex) { ShowTrayError(ex.Message); }
        catch (ArgumentException ex) { ShowTrayError(ex.Message); }
        ApplyLayout();
        ApplyMetricVisibility();
        UpdateLayout();
        ApplyPosition();
        ApplyTextColor();
        if (!_settings.OverlayVisible)
            Hide();
        _captureRecovery.OverlayVisible = _settings.OverlayVisible;
        _captureRecovery.AutomaticRepairEnabled = _settings.AutomaticRepairEnabled;
        _captureRecovery.Start();
        _hardware.Start();
        try { _capture.Start(); }
        catch (Exception ex) { ShowTrayError(ex.Message); }
        _timer.Start();
        if (_retryCaptureRepairOnLoad)
            Dispatcher.BeginInvoke(new Action(RunManualCaptureRepair), DispatcherPriority.ApplicationIdle);
        if (_simulateElevationPrompt)
            _pendingElevatedCleanupSessions = ["PerfOverlay-TEST-ETW-SESSION"];
    }

    private void PromptElevatedCaptureRepair(IReadOnlyList<string> sessions)
    {
        if (_repairPromptOpen)
            return;

        _repairPromptOpen = true;
        if (CaptureRepairHelper.IsAdministrator())
        {
            var elevatedMessage = "PerfOverlay is already running as administrator, but Windows still refused to stop an orphaned ETW session. " +
                                  "Restart Windows or inspect capture.log for details. Sessions: " + string.Join(", ", sessions);
            _configuration?.SetCaptureRepairStatus("");
            ShowInAppNotice("CAPTURE REPAIR FAILED", elevatedMessage);
            _repairPromptOpen = false;
            return;
        }

        var message = "PerfOverlay could not stop an orphaned ETW session. Retry the cleanup after restarting as administrator?\n\n" +
                      string.Join("\n", sessions);
        var dialog = new ConfirmationWindow("ADMINISTRATOR REQUIRED", message)
        {
            Width = 440,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        var confirmed = ShowRecoveryDialog(dialog) == true;
        _repairPromptOpen = false;
        if (!confirmed)
        {
            _configuration?.SetCaptureRepairStatus(
                "ETW CLEANUP NOT COMPLETED. ADMINISTRATOR PERMISSION WAS DECLINED.",
                isError: true);
            return;
        }

        var error = CaptureRepairHelper.RequestElevatedCaptureRepair(Environment.ProcessId);
        if (error == 0)
        {
            _configuration?.Close();
            Close();
            return;
        }

        var detail = error == 1223 ? "Administrator permission was cancelled." : $"Windows error {error}.";
        _configuration?.SetCaptureRepairStatus("");
        ShowInAppNotice("ADMINISTRATOR RESTART FAILED", $"Could not restart PerfOverlay as administrator. {detail}");
    }

    private void ShowInAppNotice(string title, string message)
    {
        var notice = new ConfirmationWindow(title, message, noticeOnly: true)
        {
            Width = 380,
            Height = 180,
        };
        ShowRecoveryDialog(notice);
    }

    private bool? ShowRecoveryDialog(ConfirmationWindow dialog)
    {
        var configuration = _configuration is { IsVisible: true } visibleConfiguration
            ? visibleConfiguration
            : null;
        if (configuration is not null)
        {
            configuration.SetModalShadeVisible(true);
            dialog.Owner = configuration;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.Owner = this;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        try { return dialog.ShowDialog(); }
        finally { configuration?.SetModalShadeVisible(false); }
    }

    private bool TryApplyHotKeys(string configurationShortcut, string overlayShortcut, out string errorMessage)
    {
        try
        {
            if (_configurationHotKey is null)
            {
                _configurationHotKey = new GlobalHotKey(new WindowInteropHelper(this).Handle, configurationShortcut, 0x2F10);
                _configurationHotKey.ToggleRequested += ConfigurationHotKeyRequested;
            }
            else if (!_configurationHotKey.TrySetShortcut(configurationShortcut, out errorMessage))
                return false;

            if (_overlayHotKey is null)
            {
                _overlayHotKey = new GlobalHotKey(new WindowInteropHelper(this).Handle, overlayShortcut, 0x2F11);
                _overlayHotKey.ToggleRequested += OverlayHotKeyRequested;
            }
            else if (!_overlayHotKey.TrySetShortcut(overlayShortcut, out errorMessage))
            {
                _configurationHotKey.TrySetShortcut(_settings.ConfigurationHotKey, out _);
                return false;
            }

            errorMessage = "";
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            _configurationHotKey?.TrySetShortcut(_settings.ConfigurationHotKey, out _);
            _overlayHotKey?.TrySetShortcut(_settings.OverlayHotKey, out _);
            errorMessage = ex.Message;
            return false;
        }
    }

    private void ConfigurationHotKeyRequested(object? sender, EventArgs e)
    {
        if (_configuration is { IsVisible: true })
            _configuration.Hide();
        else
            OpenConfiguration();
    }

    private void OverlayHotKeyRequested(object? sender, EventArgs e) => ToggleOverlay();

    private void ShowTrayError(string message)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                _trayIcon?.ShowBalloonTip(5000, "PerfOverlay", message, System.Windows.Forms.ToolTipIcon.Error);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }));
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var hwnd = GetForegroundWindow();
        GetWindowThreadProcessId(hwnd, out var foregroundPid);
        var pid = (int)foregroundPid;
        if (pid > 0 && pid != Environment.ProcessId && IsNvidiaOverlayProcess(pid))
        {
            _ignoredOverlayPid = pid;
            if (_targetPid is int targetPid && !IsCaptureTargetAlive(targetPid))
                StopTargetCapture();
        }
        else if (pid <= 0 || pid == Environment.ProcessId)
        {
            _ignoredOverlayPid = null;
            if (_targetPid is not null) StopTargetCapture();
        }
        else if (_targetPid != pid)
        {
            _ignoredOverlayPid = null;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited && process.MainWindowHandle != IntPtr.Zero) StartTargetCapture(pid);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (UnauthorizedAccessException) { }
        }
        else
        {
            _ignoredOverlayPid = null;
        }

        SetMetrics(_statistics.GetSnapshot(), _hardwareSnapshot);
        if (_settings.TextColorMode == OverlayTextColorMode.Auto)
            UpdateAutomaticTextColor();
    }

    private void StartTargetCapture(int pid)
    {
        _statistics.Reset();
        _targetPid = pid;
        _capture.SetTargetProcessId(pid);
    }

    private void StopTargetCapture()
    {
        _capture.SetTargetProcessId(null);
        _targetPid = null;
        _statistics.Reset();
    }

    private static bool IsNvidiaOverlayProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return string.Equals(process.ProcessName, "NVIDIA Overlay", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsCaptureTargetAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void SetMetrics(FrameMetrics metrics, HardwareMetrics hardware)
    {
        SetTextIfChanged(FpsText, metrics.CurrentFps is double fps ? fps.ToString("0") : "N/A");
        SetTextIfChanged(BaseFpsText, metrics.BaseFps is double baseFps ? baseFps.ToString("0") : "N/A");
        SetTextIfChanged(LowText, metrics.OnePercentLowFps is double low ? low.ToString("0") : "N/A");
        SetTextIfChanged(CpuText, hardware.CpuUtilizationPercent is double cpu ? $"{cpu:0}%" : "N/A");
        SetTextIfChanged(MemoryText, hardware.MemoryUtilizationPercent is double memory ? $"{memory:0}%" : "N/A");
        SetTextIfChanged(LatencyText, metrics.AverageLatencyMs is double latency ? $"{latency:0.0} MS" : "N/A");
        SetTextIfChanged(VerticalFpsText, FpsText.Text);
        SetTextIfChanged(VerticalLowInlineText, LowText.Text);
        SetTextIfChanged(VerticalBaseFpsInlineText, BaseFpsText.Text);
        UpdateGpuRows(hardware.Gpus);
        SetTextIfChanged(VerticalCpuText, CpuText.Text);
        SetTextIfChanged(VerticalMemoryText, MemoryText.Text);
        SetTextIfChanged(VerticalLatencyText, LatencyText.Text);
        ApplyMetricVisibility();
    }

    private void UpdateGpuRows(IReadOnlyList<GpuAdapterMetrics> gpus, bool forceRebuild = false)
    {
        gpus ??= Array.Empty<GpuAdapterMetrics>();
        if (forceRebuild || !ReferenceEquals(gpus, _lastGpuSource))
        {
            _lastGpuSource = gpus;
            _orderedGpuSnapshot = gpus.OrderBy(gpu => gpu.Kind).ToArray();
            if (Array.TrueForAll(_orderedGpuSnapshot, gpu => gpu.Kind != GpuAdapterKind.Integrated))
            {
                var withIntegrated = new GpuAdapterMetrics[_orderedGpuSnapshot.Length + 1];
                withIntegrated[0] = new GpuAdapterMetrics(string.Empty, GpuAdapterKind.Integrated, null, null);
                Array.Copy(_orderedGpuSnapshot, 0, withIntegrated, 1, _orderedGpuSnapshot.Length);
                _orderedGpuSnapshot = withIntegrated;
            }
        }

        var rebuildRows = forceRebuild || _gpuRows.Count != _orderedGpuSnapshot.Length;
        if (!rebuildRows)
        {
            for (var i = 0; i < _gpuRows.Count; i++)
            {
                if (_gpuRows[i].Kind != _orderedGpuSnapshot[i].Kind)
                {
                    rebuildRows = true;
                    break;
                }
            }
        }

        if (rebuildRows)
            RebuildGpuRows();

        for (var i = 0; i < _gpuRows.Count; i++)
        {
            var gpu = _orderedGpuSnapshot[i];
            var row = _gpuRows[i];
            var label = gpu.Kind switch { GpuAdapterKind.Integrated => "iGPU", GpuAdapterKind.External => "eGPU", _ => "dGPU" };
            var utilization = gpu.UtilizationPercent is double usage ? $"{usage:0}%" : "N/A";
            var vram = gpu.VramPercent is double memory ? $"{memory:0}%" : "N/A";
            SetGpuText(row.HorizontalText, label, utilization, vram);
            SetGpuText(row.VerticalText, label, utilization, vram);
        }
    }

    private void RebuildGpuRows()
    {
        GpuMetricsPanel.Children.Clear();
        VerticalGpuMetricsPanel.Children.Clear();
        _gpuRows.Clear();

        for (var i = 0; i < _orderedGpuSnapshot.Length; i++)
        {
            var horizontal = CreateGpuMetricRow(out var horizontalText);
            var vertical = CreateGpuMetricRow(out var verticalText);
            var separator = i > 0 ? CreateGpuTextBlock(",", false, new Thickness(2, 0, 2, 0)) : null;
            if (separator is not null)
                GpuMetricsPanel.Children.Add(separator);
            GpuMetricsPanel.Children.Add(horizontal);
            VerticalGpuMetricsPanel.Children.Add(vertical);
            _gpuRows.Add(new GpuRowControls(_orderedGpuSnapshot[i].Kind, horizontalText, verticalText));
        }
    }

    private StackPanel CreateGpuMetricRow(out GpuTextBlocks textBlocks)
    {
        var labelsOnRight = _settings.Vertical && IsRightAlignedPreset();
        var row = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = labelsOnRight
                ? System.Windows.HorizontalAlignment.Right
                : System.Windows.HorizontalAlignment.Stretch
        };
        var labelBlock = CreateGpuTextBlock(string.Empty, false);
        var utilizationBlock = CreateGpuTextBlock(string.Empty, true);
        var memoryBlock = CreateGpuTextBlock(string.Empty, true);
        utilizationBlock.Margin = new Thickness(0, 0, 8, 0);
        labelBlock.Margin = labelsOnRight
            ? new Thickness(8, 0, 0, 0)
            : new Thickness(0, 0, 8, 0);
        if (labelsOnRight)
        {
            row.Children.Add(utilizationBlock);
            row.Children.Add(memoryBlock);
            row.Children.Add(labelBlock);
        }
        else
        {
            row.Children.Add(labelBlock);
            row.Children.Add(utilizationBlock);
            row.Children.Add(memoryBlock);
        }
        textBlocks = new GpuTextBlocks(labelBlock, utilizationBlock, memoryBlock);
        return row;
    }

    private static void SetGpuText(GpuTextBlocks textBlocks, string label, string utilization, string vram)
    {
        SetTextIfChanged(textBlocks.Label, label);
        SetTextIfChanged(textBlocks.Utilization, utilization);
        SetTextIfChanged(textBlocks.Vram, vram);
    }

    private static void SetTextIfChanged(TextBlock textBlock, string text)
    {
        if (!string.Equals(textBlock.Text, text, StringComparison.Ordinal))
            textBlock.Text = text;
    }

    private TextBlock CreateGpuTextBlock(string text, bool bold, Thickness? margin = null)
    {
        var color = _settings.TextColorMode switch
        {
            OverlayTextColorMode.White => Colors.White,
            OverlayTextColorMode.Black => Colors.Black,
            _ => _autoTextUsesWhite == true ? Colors.White : Colors.Black
        };
        return new TextBlock
        {
            Text = text,
            FontSize = 16,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            Foreground = new SolidColorBrush(color),
            Margin = margin ?? new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private void ApplyLayout()
    {
        HorizontalLayout.Visibility = _settings.Vertical ? Visibility.Collapsed : Visibility.Visible;
        VerticalLayout.Visibility = _settings.Vertical ? Visibility.Visible : Visibility.Collapsed;
        var labelsOnRight = _settings.Vertical && IsRightAlignedPreset();
        VerticalLayout.HorizontalAlignment = labelsOnRight
            ? System.Windows.HorizontalAlignment.Right
            : System.Windows.HorizontalAlignment.Center;
        VerticalFpsRow.HorizontalAlignment = labelsOnRight
            ? System.Windows.HorizontalAlignment.Right
            : System.Windows.HorizontalAlignment.Stretch;
        VerticalCpuRow.HorizontalAlignment = VerticalFpsRow.HorizontalAlignment;
        VerticalMemoryRow.HorizontalAlignment = VerticalFpsRow.HorizontalAlignment;
        VerticalLatencyRow.HorizontalAlignment = VerticalFpsRow.HorizontalAlignment;
        SetLabelPosition(VerticalFpsRow, VerticalFpsLabel, labelsOnRight);
        SetLabelPosition(VerticalCpuRow, VerticalCpuLabel, labelsOnRight);
        SetLabelPosition(VerticalMemoryRow, VerticalMemoryLabel, labelsOnRight);
        SetLabelPosition(VerticalLatencyRow, VerticalLatencyLabel, labelsOnRight);
        UpdateGpuRows(_hardwareSnapshot.Gpus, forceRebuild: true);
    }

    private void ApplyMetricVisibility()
    {
        var showAnyFps = _settings.ShowFps || _settings.ShowBaseFps || _settings.ShowOnePercentLow;
        SetVisibilityIfChanged(FpsGroup, showAnyFps);
        SetVisibilityIfChanged(FpsText, _settings.ShowFps);
        var showBaseFps = _settings.ShowBaseFps && BaseFpsText.Text != "N/A";
        SetVisibilityIfChanged(BaseFpsText, showBaseFps);
        SetVisibilityIfChanged(LowText, _settings.ShowOnePercentLow);
        SetVisibilityIfChanged(VerticalFpsRow, showAnyFps);
        SetVisibilityIfChanged(VerticalFpsLabel, _settings.ShowFps);
        SetVisibilityIfChanged(VerticalFpsText, _settings.ShowFps);
        SetVisibilityIfChanged(VerticalBaseFpsInlineText, showBaseFps);
        SetVisibilityIfChanged(VerticalLowInlineText, _settings.ShowOnePercentLow);

        SetVisibilityIfChanged(GpuMetricsPanel, _settings.ShowGpu);
        SetVisibilityIfChanged(VerticalGpuMetricsPanel, _settings.ShowGpu);
        SetVisibilityIfChanged(HorizontalCpuGroup, _settings.ShowCpu);
        SetVisibilityIfChanged(VerticalCpuRow, _settings.ShowCpu);
        SetVisibilityIfChanged(HorizontalMemoryGroup, _settings.ShowMemory);
        SetVisibilityIfChanged(VerticalMemoryRow, _settings.ShowMemory);
        SetVisibilityIfChanged(HorizontalLatencyGroup, _settings.ShowLatency);
        SetVisibilityIfChanged(VerticalLatencyRow, _settings.ShowLatency);

        var showGpu = _settings.ShowGpu;
        var showCpu = _settings.ShowCpu;
        var showMemory = _settings.ShowMemory;
        var showLatency = _settings.ShowLatency;
        SetVisibilityIfChanged(HorizontalFpsSeparator, showAnyFps && (showGpu || showCpu || showMemory || showLatency));
        SetVisibilityIfChanged(HorizontalGpuSeparator, showGpu && (showCpu || showMemory || showLatency));
        SetVisibilityIfChanged(HorizontalCpuSeparator, showCpu && (showMemory || showLatency));
        SetVisibilityIfChanged(HorizontalMemorySeparator, showMemory && showLatency);
    }

    private static void SetVisibilityIfChanged(UIElement element, bool isVisible)
    {
        var visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != visibility)
            element.Visibility = visibility;
    }

    private bool IsRightAlignedPreset() => _settings.PositionPreset.EndsWith("Right", StringComparison.Ordinal);

    private static void SetLabelPosition(StackPanel row, TextBlock label, bool onRight)
    {
        label.Margin = onRight
            ? new Thickness(8, 0, 0, 0)
            : new Thickness(0, 0, 8, 0);
        row.Children.Remove(label);
        if (onRight)
            row.Children.Add(label);
        else
            row.Children.Insert(0, label);
    }

    private void ApplyTextColor()
    {
        if (_settings.TextColorMode == OverlayTextColorMode.White)
        {
            SetOverlayTextColor(Colors.White);
            return;
        }

        if (_settings.TextColorMode == OverlayTextColorMode.Black)
        {
            SetOverlayTextColor(Colors.Black);
            return;
        }

        UpdateAutomaticTextColor();
    }

    private void UpdateAutomaticTextColor()
    {
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return;

        _backgroundLuminances.Clear();
        try
        {
            var width = ActualWidth;
            var height = ActualHeight;
            for (var i = 1; i <= 7; i++)
            {
                var x = width * i / 8;
                AddBackgroundLuminance(dc, x, 2, _backgroundLuminances);
                AddBackgroundLuminance(dc, x, height - 2, _backgroundLuminances);
            }

            for (var i = 1; i <= 3; i++)
            {
                var y = height * i / 4;
                AddBackgroundLuminance(dc, 2, y, _backgroundLuminances);
                AddBackgroundLuminance(dc, width - 2, y, _backgroundLuminances);
            }
        }
        catch (InvalidOperationException)
        {
            return;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }

        if (_backgroundLuminances.Count == 0)
            return;

        _backgroundLuminances.Sort();
        var middle = _backgroundLuminances.Count / 2;
        var medianLuminance = _backgroundLuminances.Count % 2 == 0
            ? (_backgroundLuminances[middle - 1] + _backgroundLuminances[middle]) / 2
            : _backgroundLuminances[middle];

        var useWhite = _autoTextUsesWhite switch
        {
            true => medianLuminance < 0.55,
            false => medianLuminance < 0.45,
            null => medianLuminance < 0.5
        };

        if (_autoTextUsesWhite != useWhite)
        {
            _autoTextUsesWhite = useWhite;
            SetOverlayTextColor(useWhite ? Colors.White : Colors.Black);
        }
    }

    private void AddBackgroundLuminance(IntPtr dc, double x, double y, ICollection<double> luminances)
    {
        var point = PointToScreen(new System.Windows.Point(x, y));
        var colorRef = GetPixel(dc, (int)Math.Round(point.X), (int)Math.Round(point.Y));
        if (colorRef == 0xFFFFFFFF)
            return;

        var red = colorRef & 0xFF;
        var green = (colorRef >> 8) & 0xFF;
        var blue = (colorRef >> 16) & 0xFF;
        luminances.Add((0.2126 * red + 0.7152 * green + 0.0722 * blue) / 255.0);
    }

    private void SetOverlayTextColor(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        ApplyTextColorToVisualTree(MetricsPanel, brush);
    }

    private static void ApplyTextColorToVisualTree(DependencyObject parent, System.Windows.Media.Brush brush)
    {
        if (parent is TextBlock textBlock)
            textBlock.Foreground = brush;

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            ApplyTextColorToVisualTree(VisualTreeHelper.GetChild(parent, i), brush);
    }

    private void ToggleOverlay()
    {
        SetOverlayVisible(Visibility != Visibility.Visible);
    }

    private void SetOverlayVisible(bool show)
    {
        _settings = _settings with { OverlayVisible = show };
        _settings.Save();
        _captureRecovery.OverlayVisible = show;
        _configuration?.SetOverlayVisibility(show);
        if (!show)
            Hide();
        else
        {
            Show();
            Topmost = true;
        }
    }

    private void SetAutomaticRepairEnabled(bool enabled)
    {
        _settings = _settings with { AutomaticRepairEnabled = enabled };
        _settings.Save();
        _captureRecovery.AutomaticRepairEnabled = enabled;
    }

    private void ApplyPosition()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var screen = screens.FirstOrDefault(x => x.DeviceName == _settings.MonitorDeviceName)
            ?? screens.FirstOrDefault(x => x.Primary)
            ?? screens.FirstOrDefault();
        if (screen is null) return;

        var bounds = screen.Bounds;
        var scale = GetMonitorScale(bounds);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var overlayWidth = ActualWidth * scale;
        var overlayHeight = ActualHeight * scale;
        if (GetWindowRect(hwnd, out var currentRect) && currentRect.Right > currentRect.Left && currentRect.Bottom > currentRect.Top)
        {
            overlayWidth = currentRect.Right - currentRect.Left;
            overlayHeight = currentRect.Bottom - currentRect.Top;
        }
        var preset = _settings.PositionPreset;
        var x = preset.EndsWith("Left", StringComparison.Ordinal)
            ? bounds.Left + _settings.OffsetX
            : preset.EndsWith("Right", StringComparison.Ordinal)
                ? bounds.Right - overlayWidth - _settings.OffsetX
                : bounds.Left + (bounds.Width - overlayWidth) / 2 + _settings.OffsetX;
        var y = preset.StartsWith("Bottom", StringComparison.Ordinal)
            ? bounds.Bottom - overlayHeight - _settings.OffsetY
            : preset.StartsWith("Middle", StringComparison.Ordinal)
                ? bounds.Top + (bounds.Height - overlayHeight) / 2 + _settings.OffsetY
                : bounds.Top + _settings.OffsetY;
        SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(x), (int)Math.Round(y), 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private static double GetMonitorScale(System.Drawing.Rectangle bounds)
    {
        try
        {
            var monitor = MonitorFromPoint(new NativePoint(bounds.Left + Math.Max(1, bounds.Width / 2), bounds.Top + Math.Max(1, bounds.Height / 2)), 2);
            if (GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                return dpiX / 96d;
        }
        catch { }
        return 1d;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _captureRecovery.Dispose();
        StopTargetCapture();
        _capture.Stop();
        _capture.Dispose();
        _hardware.Dispose();
        _configurationHotKey?.Dispose();
        _overlayHotKey?.Dispose();
        if (_trayIcon is not null)
        {
            var trayIcon = _trayIcon;
            _trayIcon = null;
            trayIcon.Visible = false;
            trayIcon.Dispose();
        }
        _trayContextMenu?.Dispose();
        _trayContextMenu = null;
        _trayIconImage?.Dispose();
        _trayIconImage = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; public NativePoint(int x, int y) { X = x; Y = y; } }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
