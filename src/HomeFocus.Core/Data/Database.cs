using Microsoft.Data.Sqlite;

namespace HomeFocus.Core.Data;

/// <summary>Opens the SQLite file and keeps its schema up to date.</summary>
public sealed class Database
{
    public const int SchemaVersion = 9;

    private readonly string _connectionString;

    public Database(string path)
    {
        Path = path;
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true,
        }.ToString();
    }

    public string Path { get; }

    /// <summary>
    /// %LOCALAPPDATA%\HomeFocus\data.db. Local, not Roaming: a roaming profile would copy the history to a
    /// domain file server, and the data must never leave this PC.
    /// </summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeFocus", "data.db");

    /// <summary>Moves a database left in %APPDATA% by version 0.1.0 to <see cref="DefaultPath"/>.</summary>
    public static void MoveLegacyDatabase()
    {
        var legacyDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HomeFocus");
        var legacy = System.IO.Path.Combine(legacyDir, "data.db");
        if (!File.Exists(legacy) || File.Exists(DefaultPath)) return;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(DefaultPath)!);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(legacy + suffix)) File.Move(legacy + suffix, DefaultPath + suffix);
        try { Directory.Delete(legacyDir); } catch (IOException) { /* not empty: leave it */ }
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    public void Initialize()
    {
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        var version = Convert.ToInt32(Scalar(c, "PRAGMA user_version;"));
        if (version < 1) CreateV1(c);
        if (version < 2) MigrateV2(c);
        if (version < 3) MigrateV3(c);
        if (version < 4) MigrateV4(c);
        if (version < 5) MigrateV5(c);
        if (version < 6) MigrateV6(c);
        if (version < 7) MigrateV7(c);
        if (version < 8) MigrateV8(c);
        if (version < 9) MigrateV9(c);
    }

    private static void CreateV1(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        Exec(c, """
            CREATE TABLE devices (
                id          TEXT PRIMARY KEY,
                name        TEXT NOT NULL,
                kind        TEXT NOT NULL,
                created_utc INTEGER NOT NULL
            );
            CREATE TABLE categories (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                name       TEXT NOT NULL,
                color      TEXT NOT NULL,
                is_builtin INTEGER NOT NULL DEFAULT 0,
                sort_order INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE rules (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                pattern     TEXT NOT NULL,
                kind        TEXT NOT NULL DEFAULT 'app',
                category_id INTEGER NOT NULL REFERENCES categories(id) ON DELETE CASCADE,
                is_user     INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE activity_log (
                id           TEXT PRIMARY KEY,
                device_id    TEXT NOT NULL REFERENCES devices(id),
                kind         TEXT NOT NULL,
                app_key      TEXT NOT NULL,
                display_name TEXT NOT NULL,
                url          TEXT NULL,
                category_id  INTEGER NULL REFERENCES categories(id) ON DELETE SET NULL,
                start_utc    INTEGER NOT NULL,
                end_utc      INTEGER NOT NULL,
                duration_ms  INTEGER NOT NULL
            );
            CREATE INDEX ix_activity_start ON activity_log(start_utc);
            CREATE INDEX ix_activity_end ON activity_log(end_utc);
            CREATE TABLE settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """, tx);

        var cats = new (string Key, string Name, string Color, string[] Patterns)[]
        {
            ("work", "Work", "#4477AA", ["devenv.exe", "code.exe", "rider64.exe", "idea64.exe", "winword.exe", "excel.exe",
                "powerpnt.exe", "onenote.exe", "windowsterminal.exe", "wt.exe", "powershell.exe", "pwsh.exe", "cmd.exe",
                "ssms.exe", "notepad++.exe", "figma.exe", "postman.exe", "github*.exe"]),
            ("communication", "Communication", "#66CCEE", ["outlook.exe", "olk.exe", "ms-teams.exe", "teams.exe", "slack.exe", "zoom.exe",
                "thunderbird.exe", "signal.exe", "telegram.exe", "whatsapp*.exe"]),
            ("entertainment", "Entertainment", "#EE7733", ["spotify.exe", "steam.exe", "steamwebhelper.exe", "epicgameslauncher.exe", "vlc.exe",
                "netflix.exe", "battle.net.exe", "leagueclient*.exe", "riotclient*.exe"]),
            ("social", "Social media", "#EE6677", ["discord.exe", "messenger.exe"]),
            ("education", "Learning", "#AA3377", ["anki.exe", "kindle.exe", "obsidian.exe"]),
            ("other", "Other", "#BBBBBB", []),
        };
        for (var i = 0; i < cats.Length; i++)
        {
            Exec(c, "INSERT INTO categories(name, color, is_builtin, sort_order) VALUES ($n, $c, 1, $o);", tx,
                ("$n", cats[i].Name), ("$c", cats[i].Color), ("$o", i));
            var id = (long)Scalar(c, "SELECT last_insert_rowid();", tx)!;
            foreach (var p in cats[i].Patterns)
                Exec(c, "INSERT INTO rules(pattern, kind, category_id, is_user) VALUES ($p, 'app', $c, 0);", tx,
                    ("$p", p), ("$c", id));
        }

        Exec(c, "INSERT INTO devices(id, name, kind, created_utc) VALUES ($id, $n, 'pc', $t);", tx,
            ("$id", Guid.NewGuid().ToString("N")), ("$n", Environment.MachineName),
            ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Exec(c, "PRAGMA user_version = 1;", tx);
        tx.Commit();
    }

    /// <summary>v2: built-in categories get a stable key so their names can be shown in the UI language.</summary>
    private static void MigrateV2(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        Exec(c, "ALTER TABLE categories ADD COLUMN key TEXT NULL;", tx);
        string[] keys = ["work", "communication", "entertainment", "social", "education", "other"];
        for (var i = 0; i < keys.Length; i++)
            Exec(c, "UPDATE categories SET key = $k WHERE is_builtin = 1 AND sort_order = $o;", tx, ("$k", keys[i]), ("$o", i));
        // "Other" may have been pushed down by user categories; it is the last built-in one.
        Exec(c, "UPDATE categories SET key = 'other' WHERE id = (SELECT id FROM categories WHERE is_builtin = 1 ORDER BY sort_order DESC LIMIT 1);", tx);
        Exec(c, "PRAGMA user_version = 2;", tx);
        tx.Commit();
    }

    /// <summary>v3: default rules for websites reported by the browser extension.</summary>
    private static void MigrateV3(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        var web = new (string Key, string[] Domains)[]
        {
            ("work", ["docs.google.com", "drive.google.com", "github.com", "gitlab.com", "stackoverflow.com", "atlassian.net",
                "figma.com", "notion.so", "learn.microsoft.com", "portal.azure.com", "dev.azure.com", "office.com", "sharepoint.com"]),
            ("communication", ["mail.google.com", "outlook.office.com", "outlook.live.com", "teams.microsoft.com", "slack.com",
                "web.whatsapp.com", "web.telegram.org", "meet.google.com", "zoom.us"]),
            ("entertainment", ["youtube.com", "netflix.com", "twitch.tv", "open.spotify.com", "disneyplus.com", "max.com",
                "primevideo.com", "9gag.com", "imdb.com"]),
            ("social", ["facebook.com", "instagram.com", "x.com", "twitter.com", "reddit.com", "tiktok.com", "linkedin.com",
                "messenger.com", "threads.net", "pinterest.com"]),
            ("education", ["wikipedia.org", "coursera.org", "udemy.com", "khanacademy.org", "edx.org", "duolingo.com"]),
        };
        foreach (var (key, domains) in web)
        {
            if (Scalar(c, "SELECT id FROM categories WHERE key = $k;", tx, ("$k", key)) is not long cat) continue;
            foreach (var d in domains)
                Exec(c, "INSERT INTO rules(pattern, kind, category_id, is_user) VALUES ($p, 'web', $c, 0);", tx, ("$p", d), ("$c", cat));
        }
        Exec(c, "PRAGMA user_version = 3;", tx);
        tx.Commit();
    }

    /// <summary>v4: vivid "Electric" category palette; colors picked outside the old palette are kept.</summary>
    private static void MigrateV4(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        // one statement, so a new color that equals another old one is never remapped twice
        Exec(c, "UPDATE categories SET color = CASE upper(color) WHEN '#2F6FEB' THEN '#2563EB' WHEN '#0E8F80' THEN '#06B6D4' WHEN '#E07A2E' THEN '#FF6B00' WHEN '#C9437A' THEN '#FF2D78' WHEN '#7452D1' THEN '#7C3AED' WHEN '#3C9A3C' THEN '#16A34A' WHEN '#C2A21A' THEN '#FFC400' WHEN '#D9534F' THEN '#FF3B30' WHEN '#1F8FB8' THEN '#00A3FF' WHEN '#8A919E' THEN '#64748B' END WHERE upper(color) IN ('#2F6FEB', '#0E8F80', '#E07A2E', '#C9437A', '#7452D1', '#3C9A3C', '#C2A21A', '#D9534F', '#1F8FB8', '#8A919E');", tx);
        Exec(c, "PRAGMA user_version = 4;", tx);
        tx.Commit();
    }

    /// <summary>v5: databases that got the first draft of the v4 palette move to "Electric" as well.</summary>
    private static void MigrateV5(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        // #06B6D4 is left out: it is also the new Communication color, so it must not move again.
        Exec(c, "UPDATE categories SET color = CASE upper(color) WHEN '#3B82F6' THEN '#2563EB' WHEN '#14B8A6' THEN '#06B6D4' WHEN '#F97316' THEN '#FF6B00' WHEN '#EC4899' THEN '#FF2D78' WHEN '#8B5CF6' THEN '#7C3AED' WHEN '#22C55E' THEN '#16A34A' WHEN '#EAB308' THEN '#FFC400' WHEN '#EF4444' THEN '#FF3B30' WHEN '#94A3B8' THEN '#64748B' END WHERE upper(color) IN ('#3B82F6', '#14B8A6', '#F97316', '#EC4899', '#8B5CF6', '#22C55E', '#EAB308', '#EF4444', '#94A3B8');", tx);
        Exec(c, "PRAGMA user_version = 5;", tx);
        tx.Commit();
    }

    /// <summary>v6: the "Candy" palette (lighter, friendlier); colors picked outside the palettes are kept.</summary>
    private static void MigrateV6(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        Exec(c, "UPDATE categories SET color = CASE upper(color) WHEN '#2563EB' THEN '#60A5FA' WHEN '#06B6D4' THEN '#2DD4BF' WHEN '#FF6B00' THEN '#FB923C' WHEN '#FF2D78' THEN '#F472B6' WHEN '#7C3AED' THEN '#A78BFA' WHEN '#16A34A' THEN '#4ADE80' WHEN '#FFC400' THEN '#FACC15' WHEN '#FF3B30' THEN '#F87171' WHEN '#00A3FF' THEN '#38BDF8' WHEN '#64748B' THEN '#CBD5E1' END WHERE upper(color) IN ('#2563EB', '#06B6D4', '#FF6B00', '#FF2D78', '#7C3AED', '#16A34A', '#FFC400', '#FF3B30', '#00A3FF', '#64748B');", tx);
        Exec(c, "PRAGMA user_version = 6;", tx);
        tx.Commit();
    }

    /// <summary>v7: the final category palette (Tableau 10); colors picked outside the palettes are kept.</summary>
    private static void MigrateV7(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        Exec(c, "UPDATE categories SET color = CASE upper(color) WHEN '#60A5FA' THEN '#4E79A7' WHEN '#2DD4BF' THEN '#76B7B2' WHEN '#FB923C' THEN '#F28E2B' WHEN '#F472B6' THEN '#FF9DA7' WHEN '#A78BFA' THEN '#B07AA1' WHEN '#4ADE80' THEN '#59A14F' WHEN '#FACC15' THEN '#EDC948' WHEN '#F87171' THEN '#E15759' WHEN '#38BDF8' THEN '#9C755F' WHEN '#CBD5E1' THEN '#BAB0AC' END WHERE upper(color) IN ('#60A5FA', '#2DD4BF', '#FB923C', '#F472B6', '#A78BFA', '#4ADE80', '#FACC15', '#F87171', '#38BDF8', '#CBD5E1');", tx);
        Exec(c, "PRAGMA user_version = 7;", tx);
        tx.Commit();
    }

    /// <summary>v8: colorblind-safe palette (Paul Tol); colors picked outside the palettes are kept.</summary>
    private static void MigrateV8(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        Exec(c, "UPDATE categories SET color = CASE upper(color) WHEN '#4E79A7' THEN '#4477AA' WHEN '#76B7B2' THEN '#66CCEE' WHEN '#F28E2B' THEN '#EE7733' WHEN '#FF9DA7' THEN '#EE6677' WHEN '#B07AA1' THEN '#AA3377' WHEN '#59A14F' THEN '#CCBB44' WHEN '#EDC948' THEN '#CCBB44' WHEN '#E15759' THEN '#EE6677' WHEN '#9C755F' THEN '#0077BB' WHEN '#BAB0AC' THEN '#BBBBBB' END WHERE upper(color) IN ('#4E79A7', '#76B7B2', '#F28E2B', '#FF9DA7', '#B07AA1', '#59A14F', '#EDC948', '#E15759', '#9C755F', '#BAB0AC');", tx);
        Exec(c, "PRAGMA user_version = 8;", tx);
        tx.Commit();
    }

    /// <summary>
    /// v9: paired phones. Devices get pairing/sync columns (the key columns are filled by the LAN sync, phase 2),
    /// and Android package names get default rules; they never collide with Windows process names.
    /// </summary>
    private static void MigrateV9(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT name FROM pragma_table_info('devices');";
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) have.Add(rd.GetString(0));
        }
        // a database moved back to an older version keeps its columns; adding them again would fail
        foreach (var (col, def) in new[] {
            ("paired_utc", "INTEGER NULL"), ("last_sync_utc", "INTEGER NULL"), ("revoked", "INTEGER NOT NULL DEFAULT 0"),
            ("key_blob", "BLOB NULL"), ("key_prev_blob", "BLOB NULL"), ("key_epoch", "INTEGER NOT NULL DEFAULT 0"),
            ("last_seq", "INTEGER NOT NULL DEFAULT 0") })
            if (!have.Contains(col)) Exec(c, $"ALTER TABLE devices ADD COLUMN {col} {def};", tx);
        Exec(c, "CREATE INDEX IF NOT EXISTS ix_activity_device ON activity_log(device_id, start_utc);", tx);
        var packages = new (string Key, string[] Packages)[]
        {
            ("work", ["com.google.android.apps.docs", "com.google.android.apps.docs.editors.docs", "com.google.android.apps.docs.editors.sheets",
                "com.google.android.apps.docs.editors.slides", "com.microsoft.office.word", "com.microsoft.office.excel",
                "com.microsoft.office.powerpoint", "com.microsoft.office.onenote", "com.microsoft.office.officehubrow", "notion.id",
                "com.github.android", "com.atlassian.android.jira.core", "com.figma.mirror"]),
            ("communication", ["com.whatsapp", "org.telegram.messenger", "org.thoughtcrime.securesms", "com.google.android.gm",
                "com.microsoft.office.outlook", "com.microsoft.teams", "com.slack", "us.zoom.videomeetings",
                "com.google.android.apps.messaging", "com.samsung.android.messaging", "com.viber.voip", "com.google.android.apps.tachyon"]),
            ("entertainment", ["com.google.android.youtube", "com.netflix.mediaclient", "com.spotify.music", "tv.twitch.android.app",
                "com.disney.disneyplus", "com.amazon.avod.thirdpartyclient", "com.google.android.apps.youtube.music"]),
            ("social", ["com.instagram.android", "com.facebook.katana", "com.facebook.orca", "com.twitter.android", "com.reddit.frontpage",
                "com.zhiliaoapp.musically", "com.ss.android.ugc.trill", "com.linkedin.android", "com.instagram.barcelona",
                "com.pinterest", "com.snapchat.android", "com.discord"]),
            ("education", ["com.duolingo", "org.wikipedia", "com.ichi2.anki", "org.coursera.android", "com.udemy.android",
                "org.khanacademy.android", "com.amazon.kindle", "md.obsidian"]),
        };
        foreach (var (key, list) in packages)
        {
            if (Scalar(c, "SELECT id FROM categories WHERE key = $k;", tx, ("$k", key)) is not long cat) continue;
            foreach (var p in list)
                Exec(c, "INSERT INTO rules(pattern, kind, category_id, is_user) SELECT $p, 'app', $c, 0 WHERE NOT EXISTS (SELECT 1 FROM rules WHERE pattern = $p AND kind = 'app');",
                    tx, ("$p", p), ("$c", cat));
        }
        Exec(c, "PRAGMA user_version = 9;", tx);
        tx.Commit();
    }

    internal static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    internal static object? Scalar(SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }
}
