using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;

namespace PerfOverlay;

internal static class DpiBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
    }
}

public partial class App : System.Windows.Application
{
#if ELEVATION_PROMPT_TEST
    private const string MutexName = "Local\\PerfOverlay.ElevationPromptTest.SingleInstance";
#else
    private const string MutexName = "Local\\PerfOverlay.SingleInstance";
#endif
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        var retryCaptureRepair = false;
        var parentPid = 0;
        if (e.Args.Length == 2 && e.Args[0] == "--retry-capture-repair")
            retryCaptureRepair = int.TryParse(e.Args[1], out parentPid);
#if ELEVATION_PROMPT_TEST
        var simulateElevationPrompt = e.Args.Contains("--simulate-elevation-prompt", StringComparer.Ordinal);
#else
        const bool simulateElevationPrompt = false;
#endif
        if (retryCaptureRepair)
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit(30000);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        _instanceMutex = new Mutex(true, MutexName, out _ownsInstanceMutex);
        if (!_ownsInstanceMutex)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
        MainWindow = new MainWindow(retryCaptureRepair, simulateElevationPrompt);
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsInstanceMutex)
        {
            try { _instanceMutex?.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}

internal static class CaptureRepairHelper
{
    public static int RequestElevatedCaptureRepair(int parentProcessId)
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
                return 2;

            var info = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };
            info.ArgumentList.Add("--retry-capture-repair");
            info.ArgumentList.Add(parentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var process = Process.Start(info);
            return process is null ? 2 : 0;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return ex.NativeErrorCode;
        }
    }

    public static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

}
