using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Runtime.InteropServices;
using System.Management;
using PerfOverlay.Metrics;
using PerfOverlay.Interop;
using System.Windows.Media;

namespace PerfOverlay;

public sealed record MonitorOption(string DeviceName, string DisplayName);

public partial class ConfigurationWindow : Window
{
    private readonly IReadOnlyList<GpuAdapterMetrics>? _gpus;
    private readonly bool _isAuxiliary;
    private readonly AuxiliaryPage? _auxiliaryPage;
    private ConfigurationWindow? _activeAuxiliaryWindow;
    public event Action<OverlaySettings>? SettingsApplied;
    public event Action<OverlaySettings>? AuxiliarySettingsSaved;
    public event Action? ExitRequested;
    public event Action? ManualCaptureRepairRequested;
    public event Action<bool>? OverlayVisibilityChanged;
    public event Action<bool>? AutomaticRepairChanged;

    public void SetCaptureRepairStatus(string text, bool isRunning = false, bool isError = false)
    {
        RepairCaptureStatus.Text = text;
        RepairCaptureStatus.Foreground = new SolidColorBrush(
            isError
                ? System.Windows.Media.Color.FromRgb(160, 40, 38)
                : System.Windows.Media.Color.FromRgb(23, 33, 36));
        RepairCaptureButton.IsEnabled = !isRunning;
        RepairCaptureButton.Content = isRunning ? "CHECKING FPS CAPTURE..." : "REPAIR FPS CAPTURE";
    }

    public void SetModalShadeVisible(bool visible) =>
        ModalShade.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    public void SetOverlayVisibility(bool visible)
    {
        OverlayVisibilityToggle.IsChecked = visible;
        OverlayVisibilityState.Text = visible ? "ON" : "OFF";
    }

    public ConfigurationWindow(OverlaySettings settings, IReadOnlyList<GpuAdapterMetrics>? gpus = null)
        : this(settings, gpus, null)
    {
    }

    private ConfigurationWindow(OverlaySettings settings, IReadOnlyList<GpuAdapterMetrics>? gpus, AuxiliaryPage? auxiliaryPage)
    {
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24);
        _gpus = gpus;
        _isAuxiliary = auxiliaryPage.HasValue;
        _auxiliaryPage = auxiliaryPage;
        var monitors = System.Windows.Forms.Screen.AllScreens
            .Select(screen => new MonitorOption(
                screen.DeviceName,
                $"{GetFriendlyMonitorName(screen.DeviceName)}  {screen.Bounds.Width}X{screen.Bounds.Height}{(screen.Primary ? "  PRIMARY" : "")}"))
            .ToArray();
        MonitorSelector.ItemsSource = monitors;
        MonitorSelector.SelectedItem = monitors.FirstOrDefault(x => x.DeviceName == settings.MonitorDeviceName)
            ?? monitors.FirstOrDefault(x => System.Windows.Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == x.DeviceName)?.Primary == true)
            ?? monitors.FirstOrDefault();
        LoadSettings(settings);
        UpdateGpuAdapters(gpus);

        if (auxiliaryPage is { } page)
        {
            MainPage.Visibility = Visibility.Collapsed;
            HotkeysPage.Visibility = page == AuxiliaryPage.Hotkeys ? Visibility.Visible : Visibility.Collapsed;
            DataPage.Visibility = page == AuxiliaryPage.Data ? Visibility.Visible : Visibility.Collapsed;
            Width = 480;
            Height = double.NaN;
            MinHeight = page == AuxiliaryPage.Hotkeys ? 320 : 420;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowHeaderTitle.Text = page == AuxiliaryPage.Hotkeys ? "SHORTCUT SETTINGS" : "OVERLAY DATA";
            FooterLeftButton.Visibility = Visibility.Collapsed;
            System.Windows.Controls.Grid.SetColumn(FooterApplyButton, 0);
            System.Windows.Controls.Grid.SetColumnSpan(FooterApplyButton, 2);
            FooterApplyButton.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            FooterApplyButton.Content = "SAVE";
            FooterApplyButton.Width = 144;
        }
    }

    private enum AuxiliaryPage { Hotkeys, Data }

    private void LoadSettings(OverlaySettings settings)
    {
        MonitorSelector.SelectedItem = MonitorSelector.ItemsSource is IEnumerable<MonitorOption> monitors
            ? monitors.FirstOrDefault(x => x.DeviceName == settings.MonitorDeviceName)
            : null;
        OffsetXBox.Text = settings.OffsetX.ToString();
        OffsetYBox.Text = settings.OffsetY.ToString();
        foreach (var button in PositionPresetGrid.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>())
            button.IsChecked = string.Equals(button.Tag as string, settings.PositionPreset, StringComparison.Ordinal);
        LayoutSelector.SelectedIndex = settings.Vertical ? 1 : 0;
        TextColorSelector.SelectedItem = TextColorSelector.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, settings.TextColorMode.ToString(), StringComparison.OrdinalIgnoreCase))
            ?? TextColorSelector.Items[0];
        ConfigurationHotKeyBox.Text = settings.ConfigurationHotKey;
        OverlayHotKeyBox.Text = settings.OverlayHotKey;
        ShowFpsToggle.IsChecked = settings.ShowFps;
        ShowBaseFpsToggle.IsChecked = settings.ShowBaseFps;
        ShowLowToggle.IsChecked = settings.ShowOnePercentLow;
        ShowGpuToggle.IsChecked = settings.ShowGpu;
        ShowCpuToggle.IsChecked = settings.ShowCpu;
        ShowMemoryToggle.IsChecked = settings.ShowMemory;
        ShowLatencyToggle.IsChecked = settings.ShowLatency;
        OverlayVisibilityToggle.IsChecked = settings.OverlayVisible;
        AutomaticRepairToggle.IsChecked = settings.AutomaticRepairEnabled;
        OverlayVisibilityState.Text = settings.OverlayVisible ? "ON" : "OFF";
    }

    public void UpdateGpuAdapters(IReadOnlyList<GpuAdapterMetrics>? gpus)
    {
        var ordered = (gpus ?? Array.Empty<GpuAdapterMetrics>()).OrderBy(gpu => gpu.Kind).ToList();
        if (ordered.All(gpu => gpu.Kind != GpuAdapterKind.Integrated))
            ordered.Insert(0, new GpuAdapterMetrics(string.Empty, GpuAdapterKind.Integrated, null, null));

        GpuInfoPanel.Children.Clear();
        foreach (var gpu in ordered)
        {
            var label = gpu.Kind switch
            {
                GpuAdapterKind.Integrated => "iGPU",
                GpuAdapterKind.External => "eGPU",
                _ => "dGPU"
            };
            GpuInfoPanel.Children.Add(new TextBlock
            {
                Text = $"{label}: {(string.IsNullOrWhiteSpace(gpu.Name) ? "N/A" : gpu.Name)}",
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 2)
            });
        }
    }

    public void ShowHotKeyError(string message)
    {
        if (_isAuxiliary)
        {
            ConfigurationHotKeyHint.Text = message.ToUpperInvariant();
            OverlayHotKeyHint.Text = message.ToUpperInvariant();
            return;
        }

        OpenAuxiliaryPage(AuxiliaryPage.Hotkeys, message);
    }

    private void CaptureHotKey(System.Windows.Input.KeyEventArgs e, System.Windows.Controls.TextBox box, TextBlock hint)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!GlobalHotKey.TryFormatShortcut(Keyboard.Modifiers, key, out var shortcut))
        {
            hint.Text = "ADD CTRL, ALT, SHIFT OR WIN";
            return;
        }

        box.Text = shortcut;
        hint.Text = "PRESS APPLY TO SAVE";
    }

    private void ConfigurationHotKeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        CaptureHotKey(e, ConfigurationHotKeyBox, ConfigurationHotKeyHint);

    private void OverlayHotKeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        CaptureHotKey(e, OverlayHotKeyBox, OverlayHotKeyHint);

    private void OpenHotkeysPage_Click(object sender, RoutedEventArgs e) => OpenAuxiliaryPage(AuxiliaryPage.Hotkeys);
    private void OpenDataPage_Click(object sender, RoutedEventArgs e) => OpenAuxiliaryPage(AuxiliaryPage.Data);

    private void OpenAuxiliaryPage(AuxiliaryPage page, string? message = null)
    {
        if (_activeAuxiliaryWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            if (message is not null)
                existing.ShowHotKeyError(message);
            return;
        }

        var child = new ConfigurationWindow(CollectSettings(), _gpus, page)
        {
            Owner = this,
            ShowInTaskbar = false
        };
        _activeAuxiliaryWindow = child;
        child.AuxiliarySettingsSaved += settings => LoadSettings(settings);
        child.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeAuxiliaryWindow, child))
                _activeAuxiliaryWindow = null;
            IsEnabled = true;
            Activate();
        };

        var centerOnScreen = PointToScreen(new System.Windows.Point(ActualWidth / 2, ActualHeight / 2));
        var workArea = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point((int)Math.Round(centerOnScreen.X), (int)Math.Round(centerOnScreen.Y))).WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX;
        var scaleY = dpi.DpiScaleY;
        var childWidthPx = child.Width * scaleX;
        var childHeightPx = child.Height * scaleY;
        var leftOfMainPx = centerOnScreen.X - (ActualWidth / 2 + child.Width + 8) * scaleX;
        var rightOfMainPx = centerOnScreen.X + (ActualWidth / 2 + 8) * scaleX;
        var openOnRight = rightOfMainPx + childWidthPx <= workArea.Right || leftOfMainPx < workArea.Left;
        var finalLeftPx = openOnRight
            ? Math.Min(rightOfMainPx, workArea.Right - childWidthPx)
            : Math.Max(leftOfMainPx, workArea.Left);
        var finalTopPx = Math.Clamp(centerOnScreen.Y - ActualHeight * scaleY / 2,
            workArea.Top, Math.Max(workArea.Top, workArea.Bottom - childHeightPx));
        var centerLeftDip = Left + ActualWidth / 2;
        var centerTopDip = Top + ActualHeight / 2;
        var finalLeft = centerLeftDip + (finalLeftPx - centerOnScreen.X) / scaleX;
        var finalTop = centerTopDip + (finalTopPx - centerOnScreen.Y) / scaleY;
        var startLeft = openOnRight ? finalLeft + 24 : finalLeft - 24;
        child.Left = startLeft;
        child.Top = finalTop;
        child.Opacity = 0;
        child.Show();
        child.BeginAnimation(LeftProperty, new DoubleAnimation(startLeft, finalLeft, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        child.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        IsEnabled = false;
        if (message is not null)
            child.ShowHotKeyError(message);
    }

    private void RepairCapture_Click(object sender, RoutedEventArgs e)
    {
        SetCaptureRepairStatus("CHECKING CAPTURE AND CLEANING STALE SESSIONS...", true);
        ManualCaptureRepairRequested?.Invoke();
    }

    private void OverlayVisibilityToggle_Changed(object sender, RoutedEventArgs e)
    {
        var visible = OverlayVisibilityToggle.IsChecked == true;
        OverlayVisibilityState.Text = visible ? "ON" : "OFF";
        OverlayVisibilityChanged?.Invoke(visible);
    }

    private void AutomaticRepairToggle_Changed(object sender, RoutedEventArgs e) =>
        AutomaticRepairChanged?.Invoke(AutomaticRepairToggle.IsChecked == true);

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (MonitorSelector.SelectedItem is not MonitorOption monitor ||
            !int.TryParse(OffsetXBox.Text, out var x) || !int.TryParse(OffsetYBox.Text, out var y))
        {
            System.Windows.MessageBox.Show(this, "Select a display and enter whole-number X/Y coordinates.", "Invalid settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var textColorMode = TextColorSelector.SelectedItem is ComboBoxItem colorItem &&
            Enum.TryParse<OverlayTextColorMode>(colorItem.Tag as string, true, out var parsedColorMode)
                ? parsedColorMode
                : OverlayTextColorMode.Auto;

        var settings = new OverlaySettings
        {
            MonitorDeviceName = monitor.DeviceName,
            OffsetX = x,
            OffsetY = y,
            PositionPreset = PositionPresetGrid.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>()
                .FirstOrDefault(button => button.IsChecked == true)?.Tag as string ?? "TopCenter",
            Vertical = LayoutSelector.SelectedIndex == 1,
            TextColorMode = textColorMode,
            ConfigurationHotKey = ConfigurationHotKeyBox.Text,
            OverlayHotKey = OverlayHotKeyBox.Text,
            ShowFps = ShowFpsToggle.IsChecked == true,
            ShowBaseFps = ShowBaseFpsToggle.IsChecked == true,
            ShowOnePercentLow = ShowLowToggle.IsChecked == true,
            ShowGpu = ShowGpuToggle.IsChecked == true,
            ShowCpu = ShowCpuToggle.IsChecked == true,
            ShowMemory = ShowMemoryToggle.IsChecked == true,
            ShowLatency = ShowLatencyToggle.IsChecked == true
        };

        if (_isAuxiliary)
        {
            AuxiliarySettingsSaved?.Invoke(settings);
            Close();
        }
        else
        {
            SettingsApplied?.Invoke(settings);
        }
    }

    private OverlaySettings CollectSettings()
    {
        var monitor = MonitorSelector.SelectedItem as MonitorOption;
        var textColorMode = TextColorSelector.SelectedItem is ComboBoxItem colorItem &&
            Enum.TryParse<OverlayTextColorMode>(colorItem.Tag as string, true, out var parsedColorMode)
                ? parsedColorMode
                : OverlayTextColorMode.Auto;
        return new OverlaySettings
        {
            MonitorDeviceName = monitor?.DeviceName ?? string.Empty,
            OffsetX = int.TryParse(OffsetXBox.Text, out var x) ? x : 0,
            OffsetY = int.TryParse(OffsetYBox.Text, out var y) ? y : 0,
            PositionPreset = PositionPresetGrid.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>()
                .FirstOrDefault(button => button.IsChecked == true)?.Tag as string ?? "TopCenter",
            Vertical = LayoutSelector.SelectedIndex == 1,
            TextColorMode = textColorMode,
            ConfigurationHotKey = ConfigurationHotKeyBox.Text,
            OverlayHotKey = OverlayHotKeyBox.Text,
            ShowFps = ShowFpsToggle.IsChecked == true,
            ShowBaseFps = ShowBaseFpsToggle.IsChecked == true,
            ShowOnePercentLow = ShowLowToggle.IsChecked == true,
            ShowGpu = ShowGpuToggle.IsChecked == true,
            ShowCpu = ShowCpuToggle.IsChecked == true,
            ShowMemory = ShowMemoryToggle.IsChecked == true,
            ShowLatency = ShowLatencyToggle.IsChecked == true
        };
    }

    private void FooterLeft_Click(object sender, RoutedEventArgs e)
    {
        if (_isAuxiliary)
        {
            Close();
            return;
        }

        Exit_Click(sender, e);
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = new ConfirmationWindow("CONFIRM EXIT", "EXIT PerfOverlay?") { Owner = this };
        if (confirmation.ShowDialog() == true)
            ExitRequested?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        Close();
    }

    private void PositionPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string preset })
        {
            foreach (var button in PositionPresetGrid.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>())
                button.IsChecked = ReferenceEquals(button, sender);
            OffsetXBox.Text = "0";
            OffsetYBox.Text = preset.StartsWith("Middle", StringComparison.Ordinal) ? "0" : "24";
        }
    }

    private static string GetFriendlyMonitorName(string deviceName)
    {
        for (uint i = 0; i < 32; i++)
        {
            var adapter = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, i, ref adapter, 0) || !string.Equals(adapter.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                continue;

            var monitor = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, 0))
                return adapter.DeviceString;

            var hardwareId = monitor.DeviceId?.Split('\\').Skip(1).FirstOrDefault() ?? "";
            var friendlyName = GetWmiFriendlyName(hardwareId);
            if (!string.IsNullOrWhiteSpace(friendlyName))
                return $"{friendlyName} ({hardwareId})";

            return string.IsNullOrWhiteSpace(monitor.DeviceString) ? adapter.DeviceString : monitor.DeviceString;
        }
        return deviceName;
    }

    private static string? GetWmiFriendlyName(string hardwareId)
    {
        if (string.IsNullOrWhiteSpace(hardwareId)) return null;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\wmi", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID WHERE Active = TRUE");
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var instanceName = item["InstanceName"]?.ToString();
                    if (instanceName?.Contains(hardwareId, StringComparison.OrdinalIgnoreCase) != true) continue;
                    if (item["UserFriendlyName"] is not ushort[] chars) continue;
                    var name = new string(chars.Where(value => value != 0).Select(value => (char)value).ToArray()).Trim();
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
        }
        catch { }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? device, uint deviceNumber, ref DisplayDevice displayDevice, uint flags);

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}





