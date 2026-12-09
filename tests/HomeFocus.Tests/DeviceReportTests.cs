using HomeFocus.Core;
using HomeFocus.Core.Data;
using HomeFocus.Core.Reports;

namespace HomeFocus.Tests;

/// <summary>Paired phones: device store, batch import and reports over several devices.</summary>
public sealed class DeviceReportTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"homefocus-test-{Guid.NewGuid():N}.db");
    private readonly Database _db;
    private readonly ActivityStore _store;
    private readonly DeviceStore _devices;
    private readonly string _pc;
    private const string Phone = "phone0000000000000000000000000001";
    private readonly long _work, _social, _other;

    public DeviceReportTests()
    {
        _db = new Database(_path);
        _db.Initialize();
        _store = new ActivityStore(_db);
        _devices = new DeviceStore(_db);
        _pc = new SettingsStore(_db).DeviceId();
        _devices.AddPhone(Phone, "Pixel");
        var cats = new CategoryStore(_db).GetAll();
        _work = cats.Single(c => c.Key == "work").Id;
        _social = cats.Single(c => c.Key == "social").Id;
        _other = cats.Single(c => c.Key == "other").Id;
    }

    private ReportService Service() =>
        new(_store, () => new Categorizer(new RuleStore(_db).GetAll(), _other), null, () => _devices.PhoneIds());

    private static readonly DateOnly Day = new(2026, 12, 9);
    private static DateTime Local(int h, int m = 0) => Day.ToDateTime(new TimeOnly(h, m), DateTimeKind.Local).ToUniversalTime();

    private void Pc(string app, DateTime s, DateTime e, ActivityKind kind = ActivityKind.App) =>
        _store.Upsert(new ActivityRecord(Guid.NewGuid().ToString("N"), _pc, kind, app, app, null, s, e));

    private static ActivityRecord Rec(string app, DateTime s, DateTime e, string? id = null) =>
        new(id ?? Guid.NewGuid().ToString("N"), "ignored", ActivityKind.App, app, app, null, s, e);

    private void OnPhone(string app, DateTime s, DateTime e) => _store.ImportBatch(Phone, [Rec(app, s, e)]);

    [Fact]
    public void Migration_adds_package_rules_and_device_columns()
    {
        var cat = new Categorizer(new RuleStore(_db).GetAll(), _other);
        Assert.Equal(_social, cat.Resolve("com.instagram.android"));
        Assert.Equal(_work, cat.Resolve("com.microsoft.office.word"));

        var all = _devices.GetAll();
        Assert.Equal(DeviceKind.Pc, all.Single(d => d.Id == _pc).Kind);
        var phone = all.Single(d => d.Id == Phone);
        Assert.Equal(DeviceKind.Android, phone.Kind);
        Assert.Equal("Pixel", phone.Name);
        Assert.NotNull(phone.PairedUtc);
        Assert.Null(phone.LastSyncUtc);
    }

    [Fact]
    public void Import_is_idempotent_and_may_extend_its_own_records()
    {
        var id = Guid.NewGuid().ToString("N");
        Assert.Equal(1, _store.ImportBatch(Phone, [Rec("com.whatsapp", Local(9), Local(9, 10), id)]));
        _store.ImportBatch(Phone, [Rec("com.whatsapp", Local(9), Local(9, 10), id)]);
        _store.ImportBatch(Phone, [Rec("com.whatsapp", Local(9), Local(9, 20), id)]);

        var rows = _store.Query(Local(0), Local(23));
        var r = Assert.Single(rows);
        Assert.Equal(Phone, r.DeviceId);
        Assert.Equal(Local(9, 20), r.EndUtc);
    }

    [Fact]
    public void Import_never_overwrites_another_devices_record()
    {
        var id = Guid.NewGuid().ToString("N");
        _store.Upsert(new ActivityRecord(id, _pc, ActivityKind.App, "devenv.exe", "devenv.exe", null, Local(9), Local(10)));

        Assert.Equal(0, _store.ImportBatch(Phone, [Rec("com.evil", Local(9), Local(12), id)]));

        var r = Assert.Single(_store.Query(Local(0), Local(23)));
        Assert.Equal(_pc, r.DeviceId);
        Assert.Equal("devenv.exe", r.AppKey);
        Assert.Equal(Local(10), r.EndUtc);
    }

    [Fact]
    public void Overlap_is_counted_once_and_the_pc_keeps_it()
    {
        Pc("devenv.exe", Local(10), Local(11));
        OnPhone("com.instagram.android", Local(10, 30), Local(11, 30));

        var all = Service().GetDay(Day);
        Assert.Equal(TimeSpan.FromMinutes(90), all.Active);
        Assert.Equal(TimeSpan.FromHours(1), all.Categories.Single(c => c.CategoryId == _work).Duration);
        Assert.Equal(TimeSpan.FromMinutes(30), all.Categories.Single(c => c.CategoryId == _social).Duration);
        Assert.Equal(all.Active, TimeSpan.FromTicks(all.Categories.Sum(c => c.Duration.Ticks)));
        var insta = all.Apps.Single(a => a.AppKey == "com.instagram.android");
        Assert.True(insta.Phone);
        Assert.False(all.Apps.Single(a => a.AppKey == "devenv.exe").Phone);

        // the timeline shows both devices in full, the phone on its own lane
        var phoneSeg = Assert.Single(all.Timeline, t => t.Phone);
        Assert.Equal(TimeSpan.FromHours(1), phoneSeg.EndLocal - phoneSeg.StartLocal);
        Assert.Single(all.Timeline, t => !t.Phone);
    }

    [Fact]
    public void Device_filter_shows_each_device_in_full()
    {
        Pc("devenv.exe", Local(10), Local(11));
        Pc("idle", Local(11), Local(11, 15), ActivityKind.Idle);
        OnPhone("com.instagram.android", Local(10, 30), Local(11, 30));

        var s = Service();
        var pc = s.GetDay(Day, DeviceFilter.Pc);
        Assert.Equal(TimeSpan.FromHours(1), pc.Active);
        Assert.Equal(TimeSpan.FromMinutes(15), pc.Idle);
        Assert.DoesNotContain(pc.Timeline, t => t.Phone);

        var phone = s.GetDay(Day, DeviceFilter.Phone);
        Assert.Equal(TimeSpan.FromHours(1), phone.Active);
        Assert.Equal(TimeSpan.Zero, phone.Idle);
        Assert.All(phone.Timeline, t => Assert.True(t.Phone));

        var week = s.GetRange(Day, Day.AddDays(1), null, DeviceFilter.Phone);
        Assert.Equal(TimeSpan.FromHours(1), week.Active);
    }

    [Fact]
    public void Phone_time_while_the_pc_is_idle_counts()
    {
        Pc("idle", Local(12), Local(13), ActivityKind.Idle);
        OnPhone("com.instagram.android", Local(12), Local(12, 45));

        var d = Service().GetDay(Day);
        Assert.Equal(TimeSpan.FromMinutes(45), d.Active);
    }

    [Fact]
    public void Phone_record_split_by_several_pc_stretches()
    {
        Pc("devenv.exe", Local(9), Local(9, 10));
        Pc("code.exe", Local(9, 20), Local(9, 30));
        Pc("code.exe", Local(9, 25), Local(9, 40)); // overlapping PC records merge
        Pc("devenv.exe", Local(10, 30), Local(11));
        OnPhone("com.instagram.android", Local(9, 5), Local(10));

        var d = Service().GetDay(Day);
        // phone 9:05–10:00 minus 9:05–9:10 and 9:20–9:40 → 30 min
        Assert.Equal(TimeSpan.FromMinutes(30), d.Apps.Single(a => a.Phone).Duration);
    }

    [Fact]
    public void Range_bars_add_up_to_active_time_with_overlap()
    {
        Pc("devenv.exe", Local(10), Local(11));
        OnPhone("com.instagram.android", Local(10, 30), Local(11, 30));

        var r = Service().GetRange(Day, Day.AddDays(7));
        Assert.Equal(TimeSpan.FromMinutes(90), r.Active);
        Assert.Equal(TimeSpan.FromMinutes(90), r.Days[0].Total);
    }

    [Fact]
    public void Revoked_phone_keeps_its_history()
    {
        OnPhone("com.instagram.android", Local(10), Local(11));
        _devices.Revoke(Phone);
        _devices.Revoke(_pc); // the PC itself can't be revoked

        Assert.True(_devices.GetAll().Single(d => d.Id == Phone).Revoked);
        Assert.False(_devices.GetAll().Single(d => d.Id == _pc).Revoked);
        Assert.Contains(Phone, _devices.PhoneIds());
        Assert.True(Service().GetDay(Day).Apps.Single().Phone);

        _devices.AddPhone(Phone, "Pixel 9");
        Assert.False(_devices.GetAll().Single(d => d.Id == Phone).Revoked);
    }

    [Fact]
    public void Re_pairing_cannot_turn_the_pc_into_a_phone()
    {
        _devices.AddPhone(_pc, "Fake");
        var pc = _devices.GetAll().Single(d => d.Id == _pc);
        Assert.Equal(DeviceKind.Pc, pc.Kind);
        Assert.NotEqual("Fake", pc.Name);
    }

    [Fact]
    public void Touch_sync_records_the_time()
    {
        var t = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        _devices.TouchSync(Phone, t);
        Assert.Equal(t, _devices.GetAll().Single(d => d.Id == Phone).LastSyncUtc);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_path + suffix); } catch (IOException) { }
    }
}
