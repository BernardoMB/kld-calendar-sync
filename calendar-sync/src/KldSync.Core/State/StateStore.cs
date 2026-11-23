using Microsoft.Data.Sqlite;

namespace KldSync.Core.State;

public sealed record CycleRecord(
    DateTime StartedUtc, DateTime FinishedUtc, string Result, int Created, int Updated, int Deleted, int Unchanged,
    int SourceEvents, string? Message, string? ListHash, long Tokens, double CostUsd);

/// <summary>SQLite state: mappings(key, googleEventId, hash, lastSeen), cycles history and a small key/value table.
/// Google tags are the source of truth; this DB can be deleted and rebuilds itself on the next cycle.</summary>
public sealed class StateStore
{
    private readonly string _cs;

    public StateStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS mappings(key TEXT PRIMARY KEY, googleEventId TEXT NOT NULL, hash TEXT NOT NULL, lastSeen TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS cycles(id INTEGER PRIMARY KEY AUTOINCREMENT, startedUtc TEXT, finishedUtc TEXT, result TEXT,
                created INT, updated INT, deleted INT, unchanged INT, sourceEvents INT, message TEXT, listHash TEXT, tokens INT, costUsd REAL);
            CREATE TABLE IF NOT EXISTS kv(key TEXT PRIMARY KEY, value TEXT);
            """);
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public string? Get(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM kv WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string? value)
    {
        using var c = Open();
        Exec(c, "INSERT INTO kv(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value));
    }

    public void ReplaceMappings(IEnumerable<(string Key, string GoogleId, string Hash)> rows, DateTime nowUtc)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "DELETE FROM mappings");
        foreach (var (k, g, h) in rows)
            Exec(c, "INSERT OR REPLACE INTO mappings(key,googleEventId,hash,lastSeen) VALUES($k,$g,$h,$t)", ("$k", k), ("$g", g), ("$h", h), ("$t", nowUtc.ToString("O")));
        tx.Commit();
    }

    public Dictionary<string, (string GoogleId, string Hash)> GetMappings()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT key, googleEventId, hash FROM mappings";
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        while (r.Read()) d[r.GetString(0)] = (r.GetString(1), r.GetString(2));
        return d;
    }

    public void AddCycle(CycleRecord x)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO cycles(startedUtc,finishedUtc,result,created,updated,deleted,unchanged,sourceEvents,message,listHash,tokens,costUsd)
            VALUES($s,$f,$r,$c,$u,$d,$n,$e,$m,$h,$t,$cost)
            """,
            ("$s", x.StartedUtc.ToString("O")), ("$f", x.FinishedUtc.ToString("O")), ("$r", x.Result), ("$c", x.Created), ("$u", x.Updated),
            ("$d", x.Deleted), ("$n", x.Unchanged), ("$e", x.SourceEvents), ("$m", x.Message), ("$h", x.ListHash), ("$t", x.Tokens), ("$cost", x.CostUsd));
        Exec(c, "DELETE FROM cycles WHERE id NOT IN (SELECT id FROM cycles ORDER BY id DESC LIMIT 2000)");
    }

    public List<CycleRecord> RecentCycles(int n)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT startedUtc,finishedUtc,result,created,updated,deleted,unchanged,sourceEvents,message,listHash,tokens,costUsd FROM cycles ORDER BY id DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", n);
        using var r = cmd.ExecuteReader();
        var list = new List<CycleRecord>();
        while (r.Read())
            list.Add(new CycleRecord(DateTime.Parse(r.GetString(0), null, System.Globalization.DateTimeStyles.RoundtripKind),
                DateTime.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind), r.GetString(2),
                r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : r.GetString(9), r.GetInt64(10), r.GetDouble(11)));
        return list;
    }
}
