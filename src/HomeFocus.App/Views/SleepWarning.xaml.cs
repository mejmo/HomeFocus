using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using HomeFocus.App.Localization;
using HomeFocus.App.Services;

namespace HomeFocus.App.Views;

/// <summary>Always-on-top notice in the corner of the screen with a countdown to sleep.</summary>
public partial class SleepWarning : Window
{
    private readonly DateTime _deadline;
    private readonly Action _sleepNow, _snooze, _skip;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _closingQuietly;

    public SleepWarning(DateTime deadline, Action sleepNow, Action snooze, Action skip)
    {
        InitializeComponent();
        _deadline = deadline;
        _skip = skip;
        SnoozeButton.Content = Loc.F("sleep.snooze", (int)SleepScheduler.SnoozeBy.TotalMinutes);
        _sleepNow = sleepNow;
        _snooze = snooze;
        _timer.Tick += (_, _) => UpdateText();
        _timer.Start();
        UpdateText();
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        Loaded += (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - ActualWidth;
            Top = wa.Bottom - ActualHeight;
        };
    }

    private void UpdateText()
    {
        var left = _deadline - DateTime.Now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        CountdownText.Text = Loc.F("sleep.warnText", (int)Math.Ceiling(left.TotalSeconds));
    }

    /// <summary>Closes without counting as "skip" (the scheduler already decided).</summary>
    public void CloseQuietly()
    {
        _closingQuietly = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _timer.Stop();
        // Closed some other way (Alt+F4, Esc): treat it as "not tonight" rather than sleeping unseen.
        if (!_closingQuietly) Dispatcher.BeginInvoke(_skip);
        base.OnClosing(e);
    }

    private void Now_Click(object sender, RoutedEventArgs e) => _sleepNow();
    private void Snooze_Click(object sender, RoutedEventArgs e) => _snooze();
    private void Skip_Click(object sender, RoutedEventArgs e) => _skip();
}
