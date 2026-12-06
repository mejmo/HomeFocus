using System.Runtime.InteropServices;
using System.Windows.Threading;
using HomeFocus.App.Views;
using HomeFocus.Core.Power;
using Forms = System.Windows.Forms;

namespace HomeFocus.App.Services;

/// <summary>Puts the computer to sleep at the time set in Settings, with a warning one minute before.</summary>
public sealed class SleepScheduler : IDisposable
{
    public static readonly TimeSpan SnoozeBy = TimeSpan.FromMinutes(10);

    private readonly SleepSchedule _schedule = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private SleepWarning? _warning;

    public SleepScheduler()
    {
        Reload();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    /// <summary>Reads the settings again (called after they change); a warning on screen is withdrawn.</summary>
    public void Reload()
    {
        var s = AppServices.Instance.Settings;
        _schedule.Enabled = s.GetBool(SettingKeys.SleepEnabled, false);
        _schedule.Time = TimeSpan.FromMinutes(s.GetInt(SettingKeys.SleepMinute, 23 * 60));
        CloseWarning();
    }

    private void Tick()
    {
        switch (_schedule.Tick(DateTime.Now))
        {
            case SleepAction.Warn:
                CloseWarning();
                _warning = new SleepWarning(_schedule.Deadline!.Value, SleepNow, Snooze, Skip);
                _warning.Show();
                break;
            case SleepAction.Sleep:
                CloseWarning();
                Suspend();
                break;
        }
    }

    private void SleepNow()
    {
        _schedule.SleepNow();
        CloseWarning();
        Suspend();
    }

    private void Snooze()
    {
        _schedule.Snooze(DateTime.Now, SnoozeBy);
        CloseWarning();
    }

    private void Skip()
    {
        _schedule.Skip();
        CloseWarning();
    }

    private void CloseWarning()
    {
        _warning?.CloseQuietly();
        _warning = null;
    }

    private static void Suspend()
    {
        // Classic S3 sleep. On Modern Standby PCs this is refused; turning the display off then enters standby.
        if (!Forms.Application.SetSuspendState(Forms.PowerState.Suspend, force: false, disableWakeEvent: false))
            // Posted, not sent: a broadcast SendMessage waits for every window, including hung ones.
            PostMessage(HwndBroadcast, WmSysCommand, ScMonitorPower, MonitorOff);
    }

    private static readonly IntPtr HwndBroadcast = 0xFFFF;
    private const int WmSysCommand = 0x0112;
    private static readonly IntPtr ScMonitorPower = 0xF170, MonitorOff = 2;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    public void Dispose()
    {
        _timer.Stop();
        CloseWarning();
    }
}
