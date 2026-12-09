using HomeFocus.Core.Data;

namespace HomeFocus.Core.Reports;

/// <param name="Phone">The app was used on a paired phone.</param>
public sealed record AppTotal(string AppKey, string DisplayName, long CategoryId, TimeSpan Duration, ActivityKind Kind = ActivityKind.App, bool Phone = false);

public sealed record CategoryTotal(long CategoryId, TimeSpan Duration);

/// <summary>A piece of the day's timeline in local time; CategoryId is null for idle time. Phone segments go on their own lane.</summary>
public sealed record TimelineSegment(DateTime StartLocal, DateTime EndLocal, long? CategoryId, string Label, bool Phone = false);

/// <summary>Which devices a report covers.</summary>
public enum DeviceFilter { All, Pc, Phone }

public sealed record DaySummary(
    DateOnly Day,
    TimeSpan Active,
    TimeSpan Idle,
    IReadOnlyList<CategoryTotal> Categories,
    IReadOnlyList<AppTotal> Apps,
    IReadOnlyList<TimelineSegment> Timeline);

public sealed record DayBar(DateOnly Day, IReadOnlyList<CategoryTotal> Categories)
{
    public TimeSpan Total => TimeSpan.FromTicks(Categories.Sum(c => c.Duration.Ticks));
}

public sealed record RangeSummary(
    DateOnly From,
    DateOnly ToExclusive,
    TimeSpan Active,
    IReadOnlyList<DayBar> Days,
    IReadOnlyList<CategoryTotal> Categories,
    IReadOnlyList<AppTotal> Apps);

/// <summary>
/// Aggregates activity records into per-day and per-range summaries. Times are clipped to the range.
/// Over all devices, time spent on a phone while the PC was in use is counted once: the PC keeps it,
/// so the category and app totals add up to the active time. The timeline still shows both devices in full.
/// </summary>
/// <param name="phoneIds">Device ids of paired phones; everything else is treated as this PC.</param>
public sealed class ReportService(ActivityStore store, Func<Categorizer> categorizer, Func<ActivityRecord?>? live = null,
    Func<IReadOnlySet<string>>? phoneIds = null)
{
    public DaySummary GetDay(DateOnly day, DeviceFilter devices = DeviceFilter.All)
    {
        var (from, to) = Bounds(day, day.AddDays(1));
        var cat = categorizer();
        var phones = Phones();
        var shown = Select(Load(from, to), phones, devices);

        var timeline = new List<TimelineSegment>();
        foreach (var r in shown)
        {
            var s = Max(r.StartUtc, from);
            var e = Min(r.EndUtc, to);
            if (e <= s) continue;
            long? c = r.Kind == ActivityKind.Idle ? null : r.CategoryOverride ?? cat.Resolve(r.Kind, r.AppKey);
            timeline.Add(new TimelineSegment(s.ToLocalTime(), e.ToLocalTime(), c, r.DisplayName, phones.Contains(r.DeviceId)));
        }

        var records = Counted(shown, phones, devices);
        var apps = AppTotals(records, from, to, cat, null, phones);
        return new DaySummary(day,
            TimeSpan.FromTicks(apps.Sum(a => a.Duration.Ticks)),
            TimeSpan.FromTicks(records.Where(r => r.Kind == ActivityKind.Idle).Sum(r => Clip(r, from, to).Ticks)),
            CategoryTotals(apps), apps, timeline);
    }

    public RangeSummary GetRange(DateOnly fromDay, DateOnly toDayExclusive, long? categoryFilter = null, DeviceFilter devices = DeviceFilter.All)
    {
        var (from, to) = Bounds(fromDay, toDayExclusive);
        var cat = categorizer();
        var phones = Phones();
        var records = Counted(Select(Load(from, to), phones, devices), phones, devices);

        var days = new List<DayBar>();
        for (var d = fromDay; d < toDayExclusive; d = d.AddDays(1))
        {
            var (df, dt) = Bounds(d, d.AddDays(1));
            days.Add(new DayBar(d, CategoryTotals(AppTotals(records, df, dt, cat, categoryFilter, phones))));
        }

        var apps = AppTotals(records, from, to, cat, categoryFilter, phones);
        return new RangeSummary(fromDay, toDayExclusive, TimeSpan.FromTicks(apps.Sum(a => a.Duration.Ticks)),
            days, CategoryTotals(apps), apps);
    }

    /// <summary>App keys used in the range that no rule matches (on any device, overlap included).</summary>
    public List<AppTotal> GetUncategorized(DateOnly fromDay, DateOnly toDayExclusive)
    {
        var (from, to) = Bounds(fromDay, toDayExclusive);
        var cat = categorizer();
        return AppTotals(Load(from, to), from, to, cat, null, Phones())
            .Where(a => cat.TryMatch(a.Kind, a.AppKey) is null)
            .ToList();
    }

    private List<ActivityRecord> Load(DateTime from, DateTime to)
    {
        var list = store.Query(from, to);
        if (live?.Invoke() is { } cur && cur.StartUtc < to && cur.EndUtc > from)
        {
            var i = list.FindIndex(r => r.Id == cur.Id);
            if (i >= 0) list[i] = cur; else list.Add(cur);
        }
        // Subdomains count as their site (also for history recorded before this rule existed).
        var cat = categorizer();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Kind != ActivityKind.Web) continue;
            var site = cat.SiteFor(list[i].AppKey);
            if (site != list[i].AppKey) list[i] = list[i] with { AppKey = site, DisplayName = site };
        }
        return list;
    }

    private IReadOnlySet<string> Phones() => phoneIds?.Invoke() ?? new HashSet<string>();

    private static List<ActivityRecord> Select(List<ActivityRecord> records, IReadOnlySet<string> phones, DeviceFilter devices) =>
        devices switch
        {
            DeviceFilter.Pc => records.Where(r => !phones.Contains(r.DeviceId)).ToList(),
            DeviceFilter.Phone => records.Where(r => phones.Contains(r.DeviceId)).ToList(),
            _ => records,
        };

    /// <summary>The records whose time is counted: over all devices, phone time while the PC was in use is cut out.</summary>
    private static List<ActivityRecord> Counted(List<ActivityRecord> records, IReadOnlySet<string> phones, DeviceFilter devices)
    {
        if (devices != DeviceFilter.All || phones.Count == 0) return records;
        var busy = Merge(records.Where(r => r.Kind != ActivityKind.Idle && !phones.Contains(r.DeviceId)));
        if (busy.Count == 0) return records;
        var result = new List<ActivityRecord>(records.Count);
        foreach (var r in records)
        {
            if (r.Kind == ActivityKind.Idle || !phones.Contains(r.DeviceId)) result.Add(r);
            else result.AddRange(Subtract(r, busy));
        }
        return result;
    }

    /// <summary>Union of the records' intervals: sorted, non-overlapping.</summary>
    internal static List<(DateTime Start, DateTime End)> Merge(IEnumerable<ActivityRecord> records)
    {
        var list = new List<(DateTime Start, DateTime End)>();
        foreach (var r in records.Where(r => r.EndUtc > r.StartUtc).OrderBy(r => r.StartUtc))
        {
            if (list.Count > 0 && r.StartUtc <= list[^1].End)
                list[^1] = (list[^1].Start, Max(list[^1].End, r.EndUtc));
            else
                list.Add((r.StartUtc, r.EndUtc));
        }
        return list;
    }

    /// <summary>The parts of <paramref name="r"/> outside the <paramref name="busy"/> intervals (sorted, non-overlapping).</summary>
    internal static IEnumerable<ActivityRecord> Subtract(ActivityRecord r, List<(DateTime Start, DateTime End)> busy)
    {
        // first interval that ends after the record starts
        int lo = 0, hi = busy.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (busy[mid].End <= r.StartUtc) lo = mid + 1; else hi = mid;
        }
        var s = r.StartUtc;
        for (var i = lo; i < busy.Count && busy[i].Start < r.EndUtc; i++)
        {
            if (busy[i].Start > s) yield return r with { StartUtc = s, EndUtc = busy[i].Start };
            s = Max(s, busy[i].End);
            if (s >= r.EndUtc) yield break;
        }
        if (s < r.EndUtc) yield return r with { StartUtc = s };
    }

    private static List<AppTotal> AppTotals(List<ActivityRecord> records, DateTime from, DateTime to, Categorizer cat, long? filter,
        IReadOnlySet<string> phones)
    {
        var map = new Dictionary<(ActivityKind, string, bool), (string Name, long Cat, long Ticks)>();
        foreach (var r in records)
        {
            if (r.Kind == ActivityKind.Idle) continue;
            var t = Clip(r, from, to).Ticks;
            if (t <= 0) continue;
            var c = r.CategoryOverride ?? cat.Resolve(r.Kind, r.AppKey);
            if (filter is { } f && c != f) continue;
            var k = (r.Kind, r.AppKey.ToLowerInvariant(), phones.Contains(r.DeviceId));
            map[k] = map.TryGetValue(k, out var cur) ? (r.DisplayName, cur.Cat, cur.Ticks + t) : (r.DisplayName, c, t);
        }
        return map.Select(kv => new AppTotal(kv.Key.Item2, kv.Value.Name, kv.Value.Cat, TimeSpan.FromTicks(kv.Value.Ticks), kv.Key.Item1, kv.Key.Item3))
            .OrderByDescending(a => a.Duration).ToList();
    }

    private static List<CategoryTotal> CategoryTotals(IEnumerable<AppTotal> apps) =>
        apps.GroupBy(a => a.CategoryId)
            .Select(g => new CategoryTotal(g.Key, TimeSpan.FromTicks(g.Sum(a => a.Duration.Ticks))))
            .OrderByDescending(c => c.Duration).ToList();

    private static TimeSpan Clip(ActivityRecord r, DateTime from, DateTime to)
    {
        var s = Max(r.StartUtc, from);
        var e = Min(r.EndUtc, to);
        return e > s ? e - s : TimeSpan.Zero;
    }

    /// <summary>Local-midnight bounds of [from, to) in UTC (DST-safe).</summary>
    public static (DateTime FromUtc, DateTime ToUtc) Bounds(DateOnly from, DateOnly toExclusive) => (
        from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime(),
        toExclusive.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime());

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
