using System.Windows;
using System.Windows.Threading;
using HomeFocus.App.Localization;
using HomeFocus.App.Services;
using HomeFocus.App.ViewModels;
using HomeFocus.App.Views;
using HomeFocus.Core.Data;

namespace HomeFocus.App;

public partial class App : Application
{
    private const string MutexName = @"Local\HomeFocus.SingleInstance";
    private const string ShowEventName = @"Local\HomeFocus.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private AppServices? _services;
    private TrayIcon? _tray;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Loc.Init();

        _mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Already running: ask that instance to show its window.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        try
        {
            var dbPath = Database.DefaultPath;
#if DEBUG
            dbPath = Environment.GetEnvironmentVariable("HOMEFOCUS_DB") ?? dbPath; // dev/test override only
#endif
            if (dbPath == Database.DefaultPath) Database.MoveLegacyDatabase();
            _services = new AppServices(dbPath);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(Loc.T("error.startTitle"), Loc.F("error.db", ex.Message), null, Loc.T("common.close"));
            Shutdown(1);
            return;
        }

        ThemeManager.Apply(_services.Settings.Get(SettingKeys.Theme) ?? "system");
        FirstRun();
        _services.Tracking.Start();
        _services.StartBridge(browser => Dispatcher.InvokeAsync(() => ApproveBrowser(browser)).Task);
        if (_services.Settings.GetBool(SettingKeys.PhoneSync, false)) _services.StartPhoneSync();
        _services.StartAi();
        _services.StartSleep();
        _services.StartUpdates();

        var vm = new MainViewModel();
        _window = new MainWindow(vm);
        MainWindow = _window;
        vm.Start();
        _tray = new TrayIcon(ShowMain, Quit);

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var waiter = new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(ShowMain);
        }) { IsBackground = true, Name = "HomeFocus show listener" };
        waiter.Start();

        if (!e.Args.Contains(AutoStart.MinimizedArg)) ShowMain();
    }

    private void FirstRun()
    {
        var s = _services!.Settings;
        // Debug builds never touch the Run key: not even a refresh, which would point it at bin\Debug.
        if (s.GetBool(SettingKeys.FirstRunDone, false))
        {
#if !DEBUG
            AutoStart.Refresh();
#endif
            return;
        }
#if !DEBUG
        // Autostart is on by default for installed builds.
        AutoStart.Set(true);
#endif
        s.SetBool(SettingKeys.FirstRunDone, true);
    }

    /// <summary>Asked once per browser profile when its HomeFocus extension connects for the first time.</summary>
    private static bool ApproveBrowser(string browser)
    {
        var name = browser switch { "edge" => "Microsoft Edge", "brave" => "Brave", "opera" => "Opera", "vivaldi" => "Vivaldi", _ => "Google Chrome" };
        return MessageDialog.Show(Loc.F("bridge.approveTitle", name), Loc.F("bridge.approveText", name),
            Loc.T("bridge.allow"), Loc.T("bridge.deny"), topmost: true);
    }

    private void ShowMain() => _window?.ShowAndActivate();

    private void Quit()
    {
        if (_window is not null)
        {
            _window.AllowClose = true;
            _window.Close();
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _services?.Dispose(); // closes the open activity segment
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine(e.Exception);
        e.Handled = true;
        MessageDialog.Show(Loc.T("error.generic"), e.Exception.Message, null, Loc.T("common.close"));
    }
}
