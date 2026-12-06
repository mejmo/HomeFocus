namespace HomeFocus.Core.Power;

public enum SleepAction { None, Warn, Sleep }

/// <summary>
/// Decides when to warn and when to put the computer to sleep at a set time of day.
/// Pure logic: the caller ticks it with the current local time and acts on the result.
/// </summary>
public sealed class SleepSchedule
{
    /// <summary>How long before the set time the warning appears.</summary>
    public static readonly TimeSpan Warning = TimeSpan.FromMinutes(1);

    /// <summary>A target missed by more than this (computer off or asleep) is skipped, not caught up.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    private bool _enabled;
    private TimeSpan _time;
    private DateTime? _handled;  // the daily target already slept, skipped or snoozed
    private DateTime? _current;  // the daily target being warned about (or snoozed)
    private DateTime? _snooze;   // one-off target after "later"

    public bool Enabled { get => _enabled; set { _enabled = value; Reset(); } }

    /// <summary>Time of day to sleep at.</summary>
    public TimeSpan Time { get => _time; set { _time = value; Reset(); } }

    /// <summary>When the computer goes to sleep, while a warning is up; otherwise null.</summary>
    public DateTime? Deadline { get; private set; }

    public SleepAction Tick(DateTime now)
    {
        if (!_enabled) return SleepAction.None;
        if (Deadline is { } d) return now >= d ? Fire() : SleepAction.None;

        if (_snooze is { } s)
        {
            if (now >= s + Grace) _snooze = null; // missed (e.g. slept by hand meanwhile)
            else if (now >= s - Warning) return Warn(s, now);
            return SleepAction.None;
        }

        // Today's and tomorrow's target, so a time just after midnight is warned about before midnight.
        foreach (var target in new[] { now.Date + _time, now.Date.AddDays(1) + _time })
        {
            if (target == _handled) continue;
            if (now >= target - Warning && now < target + Grace)
            {
                _current = target;
                return Warn(target, now);
            }
        }
        return SleepAction.None;
    }

    /// <summary>Sleep right away instead of waiting for the countdown.</summary>
    public void SleepNow() => Fire();

    /// <summary>Not tonight: the current target is dropped, the next one is tomorrow.</summary>
    public void Skip()
    {
        _handled = _current ?? _handled;
        _snooze = null;
        Deadline = null;
    }

    /// <summary>Ask again later; the warning comes back one minute before the new time.</summary>
    public void Snooze(DateTime now, TimeSpan by)
    {
        _handled = _current ?? _handled;
        _snooze = now + by;
        Deadline = null;
    }

    private SleepAction Warn(DateTime target, DateTime now)
    {
        // Always a full minute of warning, also when the window opens late (app started late, time just set).
        var full = now + Warning;
        Deadline = target > full ? target : full;
        return SleepAction.Warn;
    }

    private SleepAction Fire()
    {
        _handled = _current ?? _handled;
        _snooze = null;
        Deadline = null;
        return SleepAction.Sleep;
    }

    private void Reset()
    {
        _snooze = null;
        _current = null;
        Deadline = null;
    }
}
