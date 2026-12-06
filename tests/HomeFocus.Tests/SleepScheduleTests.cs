using HomeFocus.Core.Power;

namespace HomeFocus.Tests;

public class SleepScheduleTests
{
    private static readonly DateTime Day = new(2026, 12, 6);

    private static SleepSchedule At(int h, int m) => new() { Enabled = true, Time = new TimeSpan(h, m, 0) };

    [Fact]
    public void Warns_one_minute_before_then_sleeps()
    {
        var s = At(23, 0);
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(22).AddMinutes(58)));
        Assert.Equal(SleepAction.Warn, s.Tick(Day.AddHours(22).AddMinutes(59)));
        Assert.Equal(Day.AddHours(23), s.Deadline);
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(22).AddMinutes(59).AddSeconds(30)));
        Assert.Equal(SleepAction.Sleep, s.Tick(Day.AddHours(23)));
        Assert.Null(s.Deadline);
    }

    [Fact]
    public void Does_not_fire_again_after_waking()
    {
        var s = At(23, 0);
        s.Tick(Day.AddHours(22).AddMinutes(59));
        s.Tick(Day.AddHours(23));
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(23).AddMinutes(1)));
    }

    [Fact]
    public void Disabled_does_nothing()
    {
        var s = At(23, 0);
        s.Enabled = false;
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(22).AddMinutes(59)));
    }

    [Fact]
    public void Missed_target_is_not_caught_up()
    {
        var s = At(23, 0);
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(23).AddMinutes(10)));
    }

    [Fact]
    public void Late_start_inside_window_still_gives_a_full_minute()
    {
        var s = At(23, 0);
        var now = Day.AddHours(23).AddMinutes(2);
        Assert.Equal(SleepAction.Warn, s.Tick(now));
        Assert.Equal(now.AddMinutes(1), s.Deadline);
    }

    [Fact]
    public void Skip_drops_tonight_only()
    {
        var s = At(23, 0);
        s.Tick(Day.AddHours(22).AddMinutes(59));
        s.Skip();
        Assert.Null(s.Deadline);
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(23)));
        Assert.Equal(SleepAction.Warn, s.Tick(Day.AddDays(1).AddHours(22).AddMinutes(59)));
    }

    [Fact]
    public void Snooze_warns_again_before_the_new_time()
    {
        var s = At(23, 0);
        var warned = Day.AddHours(22).AddMinutes(59);
        s.Tick(warned);
        s.Snooze(warned, TimeSpan.FromMinutes(10));
        Assert.Equal(SleepAction.None, s.Tick(Day.AddHours(23)));
        Assert.Equal(SleepAction.Warn, s.Tick(warned.AddMinutes(9)));
        Assert.Equal(SleepAction.Sleep, s.Tick(warned.AddMinutes(10)));
        Assert.Equal(SleepAction.None, s.Tick(warned.AddMinutes(11)));
    }

    [Fact]
    public void Target_just_after_midnight_is_warned_before_midnight()
    {
        var s = At(0, 0);
        Assert.Equal(SleepAction.Warn, s.Tick(Day.AddHours(23).AddMinutes(59)));
        Assert.Equal(Day.AddDays(1), s.Deadline);
    }
}
