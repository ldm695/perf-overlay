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
    private HardwareMetrics _hardwareSnapshot = new(null, null, Array.Empty<GpuAdapterMetrics>());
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
    private readonly Dictionary<string, bool> _perItemTextUsesWhite = new(StringComparer.Ordinal);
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

            if (result.Error is null)
            {
                _configuration?.SetCaptureRepairStatus(
                    $"REPAIR COMPLETE. CLEANED {result.CleanedCollectors} STALE COLLECTOR(S); CAPTURE RESTARTED.");
            }
            else
            {
                _configuration?.SetCaptureRepairStatus("");
                ShowInAppNotice("CAPTURE REPAIR FAILED", $"Capture repair failed: {result.Error}");
            }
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
        Dispatcher.BeginInvoke(new Action(() =>
            _trayIcon?.ShowBalloonTip(5000, "PerfOverlay", message, System.Windows.Forms.ToolTipIcon.Error)));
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
        }
        else
        {
            _ignoredOverlayPid = null;
        }

        SetMetrics(_statistics.GetSnapshot(), _hardwareSnapshot);
        if (_settings.TextColorMode == OverlayTextColorMode.Auto)
            UpdateAutomaticTextColor();
        else if (_settings.TextColorMode == OverlayTextColorMode.PerItemAuto)
            UpdatePerItemAutomaticTextColors();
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
    }

    private void SetMetrics(FrameMetrics metrics, HardwareMetrics hardware)
    {
        FpsText.Text = metrics.CurrentFps is double fps ? fps.ToString("0") : "N/A";
        BaseFpsText.Text = metrics.BaseFps is double baseFps ? baseFps.ToString("0") : "N/A";
        BaseFpsText.Visibility = !_settings.ShowBaseFps || metrics.BaseFps is null ? Visibility.Collapsed : Visibility.Visible;
        LowText.Text = metrics.OnePercentLowFps is double low ? low.ToString("0") : "N/A";
        CpuText.Text = hardware.CpuUtilizationPercent is double cpu ? $"{cpu:0}%" : "N/A";
        MemoryText.Text = hardware.MemoryUtilizationPercent is double memory ? $"{memory:0}%" : "N/A";
        LatencyText.Text = metrics.AverageLatencyMs is double latency ? $"{latency:0.0} MS" : "N/A";
        VerticalFpsText.Text = FpsText.Text;
        VerticalLowInlineText.Text = LowText.Text;
        VerticalBaseFpsInlineText.Text = BaseFpsText.Text;
        VerticalBaseFpsInlineText.Visibility = BaseFpsText.Visibility;
        UpdateGpuRows(hardware.Gpus);
        VerticalCpuText.Text = CpuText.Text;
        VerticalMemoryText.Text = MemoryText.Text;
        VerticalLatencyText.Text = LatencyText.Text;
        VerticalBaseFpsInlineText.Visibility = BaseFpsText.Visibility;
        ApplyMetricVisibility();

        if (IsLoaded && IsVisible)
        {
            UpdateLayout();
            ApplyPosition();
        }
    }

    private void UpdateGpuRows(IReadOnlyList<GpuAdapterMetrics> gpus)
    {
        GpuMetricsPanel.Children.Clear();
        VerticalGpuMetricsPanel.Children.Clear();
        var ordered = (gpus ?? Array.Empty<GpuAdapterMetrics>()).OrderBy(gpu => gpu.Kind).ToList();
        if (ordered.All(gpu => gpu.Kind != GpuAdapterKind.Integrated))
            ordered.Insert(0, new GpuAdapterMetrics(string.Empty, GpuAdapterKind.Integrated, null, null));

        for (var i = 0; i < ordered.Count; i++)
        {
            var gpu = ordered[i];
            var type = gpu.Kind switch { GpuAdapterKind.Integrated => "iGPU", GpuAdapterKind.External => "eGPU", _ => "dGPU" };
            var utilization = gpu.UtilizationPercent is double usage ? $"{usage:0}%" : "N/A";
            var vram = gpu.VramPercent is double memory ? $"{memory:0}%" : "N/A";
            var key = GetGpuColorKey(gpu, i);
            if (i > 0)
            {
                var separatorKey = $"gpu-separator:{GetGpuColorKey(ordered[i - 1], i - 1)}:{key}";
                var separator = CreateGpuTextBlock(",", false, new Thickness(2, 0, 2, 0));
                separator.Tag = separatorKey;
                GpuMetricsPanel.Children.Add(separator);
            }
            GpuMetricsPanel.Children.Add(CreateGpuMetricRow(type, utilization, vram, key));
            VerticalGpuMetricsPanel.Children.Add(CreateGpuMetricRow(type, utilization, vram, key));
        }
    }

    private static string GetGpuColorKey(GpuAdapterMetrics gpu, int index) =>
        $"gpu:{gpu.Kind}:{gpu.Name}:{index}";

    private StackPanel CreateGpuMetricRow(string label, string utilization, string memory, string colorKey)
    {
        var labelsOnRight = _settings.Vertical && IsRightAlignedPreset();
        var row = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = colorKey,
            HorizontalAlignment = labelsOnRight
                ? System.Windows.HorizontalAlignment.Right
                : System.Windows.HorizontalAlignment.Stretch
        };
        var labelBlock = CreateGpuTextBlock(label, false, new Thickness(0, 0, 8, 0));
        var utilizationBlock = CreateGpuTextBlock(utilization, true, new Thickness(0, 0, 8, 0));
        var memoryBlock = CreateGpuTextBlock(memory, true);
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
        return row;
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
    }

    private void ApplyMetricVisibility()
    {
        var showAnyFps = _settings.ShowFps || _settings.ShowBaseFps || _settings.ShowOnePercentLow;
        FpsGroup.Visibility = showAnyFps ? Visibility.Visible : Visibility.Collapsed;
        FpsText.Visibility = _settings.ShowFps ? Visibility.Visible : Visibility.Collapsed;
        BaseFpsText.Visibility = _settings.ShowBaseFps && BaseFpsText.Text != "N/A" ? Visibility.Visible : Visibility.Collapsed;
        LowText.Visibility = _settings.ShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
        VerticalFpsRow.Visibility = showAnyFps ? Visibility.Visible : Visibility.Collapsed;
        VerticalFpsLabel.Visibility = _settings.ShowFps ? Visibility.Visible : Visibility.Collapsed;
        VerticalFpsText.Visibility = _settings.ShowFps ? Visibility.Visible : Visibility.Collapsed;
        VerticalBaseFpsInlineText.Visibility = _settings.ShowBaseFps && BaseFpsText.Text != "N/A" ? Visibility.Visible : Visibility.Collapsed;
        VerticalLowInlineText.Visibility = _settings.ShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;

        GpuMetricsPanel.Visibility = _settings.ShowGpu ? Visibility.Visible : Visibility.Collapsed;
        VerticalGpuMetricsPanel.Visibility = _settings.ShowGpu ? Visibility.Visible : Visibility.Collapsed;
        HorizontalCpuGroup.Visibility = _settings.ShowCpu ? Visibility.Visible : Visibility.Collapsed;
        VerticalCpuRow.Visibility = _settings.ShowCpu ? Visibility.Visible : Visibility.Collapsed;
        HorizontalMemoryGroup.Visibility = _settings.ShowMemory ? Visibility.Visible : Visibility.Collapsed;
        VerticalMemoryRow.Visibility = _settings.ShowMemory ? Visibility.Visible : Visibility.Collapsed;
        HorizontalLatencyGroup.Visibility = _settings.ShowLatency ? Visibility.Visible : Visibility.Collapsed;
        VerticalLatencyRow.Visibility = _settings.ShowLatency ? Visibility.Visible : Visibility.Collapsed;

        var groups = new[] { showAnyFps, _settings.ShowGpu, _settings.ShowCpu, _settings.ShowMemory, _settings.ShowLatency };
        var separators = new[] { HorizontalFpsSeparator, HorizontalGpuSeparator, HorizontalCpuSeparator, HorizontalMemorySeparator };
        for (var i = 0; i < separators.Length; i++)
            separators[i].Visibility = groups[i] && groups.Skip(i + 1).Any(visible => visible)
                ? Visibility.Visible
                : Visibility.Collapsed;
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

        if (_settings.TextColorMode == OverlayTextColorMode.Auto)
            UpdateAutomaticTextColor(forceApply: true);
        else
            UpdatePerItemAutomaticTextColors();
    }

    private void UpdateAutomaticTextColor(bool forceApply = false)
    {
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return;

        var luminances = new List<double>(20);
        try
        {
            var width = ActualWidth;
            var height = ActualHeight;
            for (var i = 1; i <= 7; i++)
            {
                var x = width * i / 8;
                AddBackgroundLuminance(dc, x, 2, luminances);
                AddBackgroundLuminance(dc, x, height - 2, luminances);
            }

            for (var i = 1; i <= 3; i++)
            {
                var y = height * i / 4;
                AddBackgroundLuminance(dc, 2, y, luminances);
                AddBackgroundLuminance(dc, width - 2, y, luminances);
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

        if (luminances.Count == 0)
            return;

        luminances.Sort();
        var middle = luminances.Count / 2;
        var medianLuminance = luminances.Count % 2 == 0
            ? (luminances[middle - 1] + luminances[middle]) / 2
            : luminances[middle];

        var useWhite = _autoTextUsesWhite switch
        {
            true => medianLuminance < 0.55,
            false => medianLuminance < 0.45,
            null => medianLuminance < 0.5
        };

        if (forceApply || _autoTextUsesWhite != useWhite)
        {
            _autoTextUsesWhite = useWhite;
            SetOverlayTextColor(useWhite ? Colors.White : Colors.Black);
        }
    }

    private void UpdatePerItemAutomaticTextColors()
    {
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return;

        try
        {
            foreach (var target in GetPerItemColorTargets())
            {
                var luminances = GetElementBackgroundLuminances(dc, target.Element);
                if (luminances.Count == 0)
                {
                    if (_perItemTextUsesWhite.TryGetValue(target.Key, out var previous))
                        ApplyColorTarget(target, previous);
                    continue;
                }

                luminances.Sort();
                var middle = luminances.Count / 2;
                var medianLuminance = luminances.Count % 2 == 0
                    ? (luminances[middle - 1] + luminances[middle]) / 2
                    : luminances[middle];
                var useWhite = ChooseAutomaticTextColor(medianLuminance,
                    _perItemTextUsesWhite.TryGetValue(target.Key, out var prior) ? prior : null);
                _perItemTextUsesWhite[target.Key] = useWhite;
                ApplyColorTarget(target, useWhite);
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }
    }

    private IEnumerable<(string Key, FrameworkElement Element, bool PreserveAlpha)> GetPerItemColorTargets()
    {
        var fpsElement = _settings.Vertical ? VerticalFpsRow : FpsGroup;
        if (fpsElement.IsVisible)
            yield return ("fps", fpsElement, false);

        var gpuPanel = _settings.Vertical ? VerticalGpuMetricsPanel : GpuMetricsPanel;
        if (gpuPanel.IsVisible)
        {
            foreach (var child in gpuPanel.Children)
            {
                if (child is StackPanel row && row.Tag is string rowKey && row.IsVisible)
                    yield return (rowKey, row, false);
                else if (child is TextBlock comma && comma.Tag is string separatorKey && comma.IsVisible)
                    yield return (separatorKey, comma, false);
            }
        }

        var cpuElement = _settings.Vertical ? VerticalCpuRow : HorizontalCpuGroup;
        if (cpuElement.IsVisible)
            yield return ("cpu", cpuElement, false);

        var memoryElement = _settings.Vertical ? VerticalMemoryRow : HorizontalMemoryGroup;
        if (memoryElement.IsVisible)
            yield return ("memory", memoryElement, false);

        var latencyElement = _settings.Vertical ? VerticalLatencyRow : HorizontalLatencyGroup;
        if (latencyElement.IsVisible)
            yield return ("latency", latencyElement, false);

        if (!_settings.Vertical)
        {
            var separators = new[]
            {
                HorizontalFpsSeparator,
                HorizontalGpuSeparator,
                HorizontalCpuSeparator,
                HorizontalMemorySeparator
            };
            for (var i = 0; i < separators.Length; i++)
            {
                if (separators[i].IsVisible)
                    yield return ($"category-separator:{i}", separators[i], true);
            }
        }
    }

    private List<double> GetElementBackgroundLuminances(IntPtr dc, FrameworkElement element)
    {
        var luminances = new List<double>(12);
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return luminances;

        try
        {
            var width = element.ActualWidth;
            var height = element.ActualHeight;
            var topLeft = element.PointToScreen(new System.Windows.Point(0, 0));
            var bottomRight = element.PointToScreen(new System.Windows.Point(width, height));
            var left = topLeft.X;
            var top = topLeft.Y;
            var right = bottomRight.X;
            var bottom = bottomRight.Y;
            var offset = 2.0;

            for (var i = 1; i <= 3; i++)
            {
                var x = left + (right - left) * i / 4;
                var y = top + (bottom - top) * i / 4;
                AddScreenBackgroundLuminance(dc, x, top - offset, luminances);
                AddScreenBackgroundLuminance(dc, x, bottom + offset, luminances);
                AddScreenBackgroundLuminance(dc, left - offset, y, luminances);
                AddScreenBackgroundLuminance(dc, right + offset, y, luminances);
            }
        }
        catch (InvalidOperationException) { }

        return luminances;
    }

    private static bool ChooseAutomaticTextColor(double luminance, bool? previous) => previous switch
    {
        true => luminance < 0.55,
        false => luminance < 0.45,
        null => luminance < 0.5
    };

    private void ApplyColorTarget((string Key, FrameworkElement Element, bool PreserveAlpha) target, bool useWhite)
    {
        var color = useWhite ? Colors.White : Colors.Black;
        if (target.PreserveAlpha)
            color.A = 0x55;

        ApplyTextColorToVisualTree(target.Element, new SolidColorBrush(color));
    }

    private void AddScreenBackgroundLuminance(IntPtr dc, double x, double y, ICollection<double> luminances)
    {
        var colorRef = GetPixel(dc, (int)Math.Round(x), (int)Math.Round(y));
        if (colorRef == 0xFFFFFFFF)
            return;

        var red = colorRef & 0xFF;
        var green = (colorRef >> 8) & 0xFF;
        var blue = (colorRef >> 16) & 0xFF;
        luminances.Add((0.2126 * red + 0.7152 * green + 0.0722 * blue) / 255.0);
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
        if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
        _trayContextMenu?.Dispose();
        _trayIconImage?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; public NativePoint(int x, int y) { X = x; Y = y; } }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
