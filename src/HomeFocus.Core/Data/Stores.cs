using System.Globalization;
using HomeFocus.Core.Sync;
using Microsoft.Data.Sqlite;

namespace HomeFocus.Core.Data;

public interface IActivitySink
{
    void Upsert(ActivityRecord record);
    void Delete(string id);
}

public sealed class ActivityStore(Database db) : IActivitySink
{
    public void Upsert(ActivityRecord r)
    {
        using var c = db.Open();
        Database.Exec(c, """
            INSERT INTO activity_log(id, device_id, kind, app_key, display_name, category_id, start_utc, end_utc, duration_ms)
            VALUES ($id, $dev, $kind, $key, $name, $cat, $s, $e, $d)
            ON CONFLICT(id) DO UPDATE SET end_utc = $e, duration_ms = $d, display_name = $name;
            """, null,
            ("$id", r.Id), ("$dev", r.DeviceId), ("$kind", KindToText(r.Kind)), ("$key", r.AppKey),
            ("$name", r.DisplayName), ("$cat", r.CategoryOverride), ("$s", ToMs(r.StartUtc)), ("$e", ToMs(r.EndUtc)),
            ("$d", (long)r.Duration.TotalMilliseconds));
    }

    public void Delete(string id)
    {
        using var c = db.Open();
        Database.Exec(c, "DELETE FROM activity_log WHERE id = $id;", null, ("$id", id));
    }

    /// <summary>Records that overlap [fromUtc, toUtc).</summary>
    public List<ActivityRecord> Query(DateTime fromUtc, DateTime toUtc)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, device_id, kind, app_key, display_name, category_id, start_utc, end_utc
            FROM activity_log WHERE start_utc < $to AND end_utc > $from ORDER BY start_utc;
            """;
        cmd.Parameters.AddWithValue("$from", ToMs(fromUtc));
        cmd.Parameters.AddWithValue("$to", ToMs(toUtc));
        using var rd = cmd.ExecuteReader();
        var list = new List<ActivityRecord>();
        while (rd.Read())
            list.Add(new ActivityRecord(rd.GetString(0), rd.GetString(1), TextToKind(rd.GetString(2)), rd.GetString(3),
                rd.GetString(4), rd.IsDBNull(5) ? null : rd.GetInt64(5), FromMs(rd.GetInt64(6)), FromMs(rd.GetInt64(7))));
        return list;
    }

    /// <summary>
    /// Stores a batch received from another device in one transaction. Every record is attributed to
    /// <paramref name="deviceId"/>; a record may only be updated by the device that created it.
    /// Returns how many records were inserted or updated.
    /// </summary>
    public int ImportBatch(string deviceId, IReadOnlyList<ActivityRecord> records)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO activity_log(id, device_id, kind, app_key, display_name, category_id, start_utc, end_utc, duration_ms)
            VALUES ($id, $dev, $kind, $key, $name, NULL, $s, $e, $d)
            ON CONFLICT(id) DO UPDATE SET end_utc = $e, duration_ms = $d, display_name = $name
                WHERE activity_log.device_id = $dev;
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pE = cmd.Parameters.Add("$e", SqliteType.Integer);
        var pD = cmd.Parameters.Add("$d", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        var count = 0;
        foreach (var r in records)
        {
            pId.Value = r.Id;
            pKind.Value = KindToText(r.Kind);
            pKey.Value = r.AppKey;
            pName.Value = r.DisplayName;
            pS.Value = ToMs(r.StartUtc);
            pE.Value = ToMs(r.EndUtc);
            pD.Value = (long)r.Duration.TotalMilliseconds;
            count += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    public void DeleteAll()
    {
        using var c = db.Open();
        Database.Exec(c, "DELETE FROM activity_log;");
        Database.Exec(c, "VACUUM;");
    }

    public static long ToMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    public static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
    internal static string KindToText(ActivityKind k) => k switch { ActivityKind.Idle => "idle", ActivityKind.Web => "web", _ => "app" };
    internal static ActivityKind TextToKind(string s) => s switch { "idle" => ActivityKind.Idle, "web" => ActivityKind.Web, _ => ActivityKind.App };
}

public sealed class CategoryStore(Database db)
{
    public List<Category> GetAll()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, color, is_builtin, sort_order, key FROM categories ORDER BY sort_order, id;";
        using var rd = cmd.ExecuteReader();
        var list = new List<Category>();
        while (rd.Read())
            list.Add(new Category(rd.GetInt64(0), rd.GetString(1), rd.GetString(2), rd.GetInt64(3) != 0, (int)rd.GetInt64(4),
                rd.IsDBNull(5) ? null : rd.GetString(5)));
        return list;
    }

    public long Add(string name, string color)
    {
        using var c = db.Open();
        var order = Convert.ToInt32(Database.Scalar(c, "SELECT COALESCE(MAX(sort_order), 0) FROM categories;"));
        // keep the "Other" fallback last: new categories go before the highest built-in order
        Database.Exec(c, "UPDATE categories SET sort_order = sort_order + 1 WHERE sort_order = $o;", null, ("$o", order));
        Database.Exec(c, "INSERT INTO categories(name, color, is_builtin, sort_order) VALUES ($n, $c, 0, $o);", null,
            ("$n", name), ("$c", color), ("$o", order));
        return (long)Database.Scalar(c, "SELECT last_insert_rowid();")!;
    }

    public void Update(long id, string name, string color)
    {
        using var c = db.Open();
        Database.Exec(c, "UPDATE categories SET name = $n, color = $c WHERE id = $id;", null, ("$n", name), ("$c", color), ("$id", id));
    }

    /// <summary>Deletes a user category; its rules are moved to <paramref name="fallbackId"/>.</summary>
    public void Delete(long id, long fallbackId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Database.Exec(c, "UPDATE rules SET category_id = $f WHERE category_id = $id;", tx, ("$f", fallbackId), ("$id", id));
        Database.Exec(c, "DELETE FROM categories WHERE id = $id AND is_builtin = 0;", tx, ("$id", id));
        tx.Commit();
    }
}

public sealed class RuleStore(Database db)
{
    public List<Rule> GetAll()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, pattern, category_id, is_user, kind FROM rules ORDER BY kind, pattern;";
        using var rd = cmd.ExecuteReader();
        var list = new List<Rule>();
        while (rd.Read())
            // is_user: 0 = built-in, 1 = yours, 2 = suggested by the AI categorizer
            list.Add(new Rule(rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2), rd.GetInt64(3) == 1, ActivityStore.TextToKind(rd.GetString(4)),
                rd.GetInt64(3) == 2));
        return list;
    }

    /// <summary>Adds a user rule, or re-points an existing rule with the same pattern.</summary>
    public void Set(string pattern, long categoryId, ActivityKind kind = ActivityKind.App)
    {
        pattern = pattern.Trim().ToLowerInvariant();
        var k = kind == ActivityKind.Web ? "web" : "app";
        using var c = db.Open();
        var existing = Database.Scalar(c, "SELECT id FROM rules WHERE pattern = $p AND kind = $k;", null, ("$p", pattern), ("$k", k));
        if (existing is long id)
            Database.Exec(c, "UPDATE rules SET category_id = $c, is_user = 1 WHERE id = $id;", null, ("$c", categoryId), ("$id", id));
        else
            Database.Exec(c, "INSERT INTO rules(pattern, kind, category_id, is_user) VALUES ($p, $k, $c, 1);", null,
                ("$p", pattern), ("$k", k), ("$c", categoryId));
    }

    /// <summary>Adds an AI-suggested rule unless a rule for the same pattern already exists.</summary>
    public void SetAi(string pattern, long categoryId, ActivityKind kind)
    {
        pattern = pattern.Trim().ToLowerInvariant();
        var k = kind == ActivityKind.Web ? "web" : "app";
        using var c = db.Open();
        if (Database.Scalar(c, "SELECT id FROM rules WHERE pattern = $p AND kind = $k;", null, ("$p", pattern), ("$k", k)) is long) return;
        Database.Exec(c, "INSERT INTO rules(pattern, kind, category_id, is_user) VALUES ($p, $k, $c, 2);", null,
            ("$p", pattern), ("$k", k), ("$c", categoryId));
    }

    public void Delete(long id)
    {
        using var c = db.Open();
        Database.Exec(c, "DELETE FROM rules WHERE id = $id;", null, ("$id", id));
    }
}

public enum DeviceKind { Pc, Android }

/// <summary>A device whose activity is in the log: this PC, or a paired phone.</summary>
public sealed record Device(string Id, string Name, DeviceKind Kind, DateTime CreatedUtc, DateTime? PairedUtc, DateTime? LastSyncUtc, bool Revoked);

/// <summary>A phone's keys: the current one and, right after a key exchange, the previous one.</summary>
public sealed record PhoneKeys(byte[] Current, byte[]? Previous, ulong LastSeq);

public sealed class DeviceStore(Database db)
{
    public List<Device> GetAll()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, kind, created_utc, paired_utc, last_sync_utc, revoked FROM devices ORDER BY created_utc;";
        using var rd = cmd.ExecuteReader();
        var list = new List<Device>();
        while (rd.Read())
            list.Add(new Device(rd.GetString(0), rd.GetString(1), TextToKind(rd.GetString(2)), ActivityStore.FromMs(rd.GetInt64(3)),
                rd.IsDBNull(4) ? null : ActivityStore.FromMs(rd.GetInt64(4)), rd.IsDBNull(5) ? null : ActivityStore.FromMs(rd.GetInt64(5)),
                rd.GetInt64(6) != 0));
        return list;
    }

    /// <summary>Ids of every phone that ever synced, revoked ones included: their history stays in the reports.</summary>
    public HashSet<string> PhoneIds() =>
        GetAll().Where(d => d.Kind != DeviceKind.Pc).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>Adds a paired phone, or renames and re-activates one paired before.</summary>
    public void AddPhone(string id, string name)
    {
        var now = ActivityStore.ToMs(DateTime.UtcNow);
        using var c = db.Open();
        Database.Exec(c, """
            INSERT INTO devices(id, name, kind, created_utc, paired_utc) VALUES ($id, $n, 'android', $t, $t)
            ON CONFLICT(id) DO UPDATE SET name = $n, paired_utc = $t, revoked = 0 WHERE devices.kind = 'android';
            """, null, ("$id", id), ("$n", name), ("$t", now));
    }

    /// <summary>Unpairs a phone: its keys are wiped, its history stays.</summary>
    public void Revoke(string id)
    {
        using var c = db.Open();
        Database.Exec(c, "UPDATE devices SET revoked = 1, key_blob = NULL, key_prev_blob = NULL WHERE id = $id AND kind <> 'pc';", null, ("$id", id));
    }

    public void TouchSync(string id, DateTime utc)
    {
        using var c = db.Open();
        Database.Exec(c, "UPDATE devices SET last_sync_utc = $t WHERE id = $id;", null, ("$t", ActivityStore.ToMs(utc)), ("$id", id));
    }

    /// <summary>
    /// Stores a phone that just paired, with its key (encrypted with DPAPI). A phone paired before starts over:
    /// new key, sequence numbers from zero. False when the id belongs to this PC.
    /// </summary>
    public bool Pair(string id, string name, byte[] key)
    {
        var now = ActivityStore.ToMs(DateTime.UtcNow);
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        if (Database.Scalar(c, "SELECT kind FROM devices WHERE id = $id;", tx, ("$id", id)) is string kind && kind != "android") return false;
        Database.Exec(c, """
            INSERT INTO devices(id, name, kind, created_utc, paired_utc, key_blob) VALUES ($id, $n, 'android', $t, $t, $k)
            ON CONFLICT(id) DO UPDATE SET name = $n, paired_utc = $t, revoked = 0, key_blob = $k, key_prev_blob = NULL,
                key_epoch = 0, last_seq = 0;
            """, tx, ("$id", id), ("$n", name), ("$t", now), ("$k", SecretProtector.Protect(key)));
        tx.Commit();
        return true;
    }

    /// <summary>The keys of a paired, not revoked phone; null otherwise.</summary>
    public PhoneKeys? GetKeys(string id)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT key_blob, key_prev_blob, last_seq FROM devices WHERE id = $id AND kind = 'android' AND revoked = 0 AND key_blob IS NOT NULL;";
        cmd.Parameters.AddWithValue("$id", id);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read()) return null;
        try
        {
            return new PhoneKeys(SecretProtector.Unprotect((byte[])rd[0]), rd.IsDBNull(1) ? null : SecretProtector.Unprotect((byte[])rd[1]),
                (ulong)rd.GetInt64(2));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null; // protected for another Windows user: the phone has to pair again
        }
    }

    /// <summary>Accepts a sequence number only if it is higher than every one before (replay protection; atomic).</summary>
    public bool TryAdvanceSeq(string id, ulong seq)
    {
        if (seq == 0 || seq > long.MaxValue) return false;
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET last_seq = $s WHERE id = $id AND kind = 'android' AND revoked = 0 AND last_seq < $s;";
        cmd.Parameters.AddWithValue("$s", (long)seq);
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Switches a phone to a new key. When the exchange was made with the current key, that key is kept as the
    /// previous one until the phone uses the new key (the response may have been lost); an exchange made with
    /// the previous key keeps the previous key as it is.
    /// </summary>
    public void Rekey(string id, byte[] newKey, bool currentBecomesPrevious)
    {
        using var c = db.Open();
        Database.Exec(c, currentBecomesPrevious
                ? "UPDATE devices SET key_prev_blob = key_blob, key_blob = $k, key_epoch = key_epoch + 1 WHERE id = $id AND kind = 'android';"
                : "UPDATE devices SET key_blob = $k, key_epoch = key_epoch + 1 WHERE id = $id AND kind = 'android';",
            null, ("$k", SecretProtector.Protect(newKey)), ("$id", id));
    }

    /// <summary>The phone used its current key: the previous one is no longer needed.</summary>
    public void DropPrevious(string id)
    {
        using var c = db.Open();
        Database.Exec(c, "UPDATE devices SET key_prev_blob = NULL WHERE id = $id AND key_prev_blob IS NOT NULL;", null, ("$id", id));
    }

    internal static DeviceKind TextToKind(string s) => s == "android" ? DeviceKind.Android : DeviceKind.Pc;
}

public sealed class SettingsStore(Database db)
{
    public string? Get(string key)
    {
        using var c = db.Open();
        return Database.Scalar(c, "SELECT value FROM settings WHERE key = $k;", null, ("$k", key)) as string;
    }

    public void Set(string key, string value)
    {
        using var c = db.Open();
        Database.Exec(c, "INSERT INTO settings(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v;", null,
            ("$k", key), ("$v", value));
    }

    public int GetInt(string key, int fallback) =>
        int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public bool GetBool(string key, bool fallback) => Get(key) switch { "1" => true, "0" => false, _ => fallback };
    public void SetBool(string key, bool value) => Set(key, value ? "1" : "0");
    public void SetInt(string key, int value) => Set(key, value.ToString(CultureInfo.InvariantCulture));

    public string DeviceId()
    {
        using var c = db.Open();
        return (string)Database.Scalar(c, "SELECT id FROM devices WHERE kind = 'pc' ORDER BY created_utc LIMIT 1;")!;
    }
}
