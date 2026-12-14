using System.Text.Json;
using Microsoft.Data.Sqlite;
using CSweet.TaxFiling.Contracts;

namespace CSweet.TaxFilingService;

internal sealed record Entry(Guid Account, Receipt Receipt, string FederalDigest, string Edition,
    DateTimeOffset? Due = null, Guid? Lease = null, int Attempts = 0);

// The durable work queue is the set of due entries. A tenant's change stream
// and the corresponding state transition share one SQLite transaction.
internal sealed class Ledger
{
    private readonly string connection;
    public Ledger(string path, Guid instance)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connection = new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 5
        }.ToString();
        using var db = Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS identity (singleton INTEGER PRIMARY KEY CHECK(singleton=1), instance TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS entries (
                id TEXT PRIMARY KEY, owner TEXT NOT NULL, request TEXT NOT NULL, slot TEXT NOT NULL,
                active INTEGER NOT NULL, due INTEGER, data TEXT NOT NULL, UNIQUE(owner, request));
            CREATE UNIQUE INDEX IF NOT EXISTS one_active ON entries(owner, slot) WHERE active=1;
            CREATE INDEX IF NOT EXISTS due_index ON entries(due) WHERE due IS NOT NULL;
            CREATE TABLE IF NOT EXISTS changes (cursor INTEGER PRIMARY KEY AUTOINCREMENT, owner TEXT NOT NULL, data TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS owner_changes ON changes(owner,cursor);
            CREATE TABLE IF NOT EXISTS simulator (id TEXT PRIMARY KEY, digest TEXT NOT NULL, result TEXT NOT NULL);
            INSERT OR IGNORE INTO identity VALUES(1,$instance);
            """;
        sql.Parameters.AddWithValue("$instance", instance.ToString("D"));
        sql.ExecuteNonQuery();
        sql.CommandText = "SELECT instance FROM identity";
        if ((string?)sql.ExecuteScalar() != instance.ToString("D"))
            throw new InvalidOperationException("This ledger belongs to a different filing instance.");
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        db.Open();
        return db;
    }
    public T Run<T>(Func<Session, T> action, bool readOnly = false)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: readOnly);
        var result = action(new Session(db, tx));
        tx.Commit();
        return result;
    }

    internal sealed class Session(SqliteConnection db, SqliteTransaction tx)
    {
        private SqliteCommand Query(string sql, params object?[] values)
        {
            var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            for (int i = 0; i < values.Length; i++)
                command.Parameters.AddWithValue("$p" + i, values[i] ?? DBNull.Value);
            return command;
        }
        private Entry? Find(string sql, params object?[] args)
        {
            using var c = Query(sql, args);
            return c.ExecuteScalar() is string json ? JsonSerializer.Deserialize<Entry>(json)! : null;
        }
        public Entry ById(Guid owner, Guid id) =>
            Find("SELECT data FROM entries WHERE owner=$p0 AND id=$p1", owner, id)
                ?? throw new FilingError(404, "not_found");
        public Entry? ByRequest(Guid owner, Guid request) =>
            Find("SELECT data FROM entries WHERE owner=$p0 AND request=$p1", owner, request);
        public Entry? Active(Guid owner, string slot) =>
            Find("SELECT data FROM entries WHERE owner=$p0 AND slot=$p1 AND active=1", owner, slot);
        public Entry? Due(DateTimeOffset now) =>
            Find("SELECT data FROM entries WHERE due <= $p0 ORDER BY due,id LIMIT 1", now.ToUnixTimeMilliseconds());
        public static string Slot(Guid caseId, int year, string form, string code) =>
            FormattableString.Invariant($"{caseId:D}/{year}/{form}/{code}");

        public Receipt Save(Entry entry)
        {
            var r = entry.Receipt;
            var active = r.Phase is not (Phase.Expired or Phase.Cancelled or Phase.SimulatedRejected);
            using var c = Query("""
                INSERT INTO entries VALUES ($p0,$p1,$p2,$p3,$p4,$p5,$p6)
                ON CONFLICT(id) DO UPDATE SET active=excluded.active, due=excluded.due, data=excluded.data;
                INSERT INTO changes(owner,data) VALUES ($p1,$p7);
                """, r.Id, entry.Account, r.RequestId, Slot(r.CaseId, r.Year, r.Form, r.Jurisdiction), active,
                entry.Due?.ToUnixTimeMilliseconds(), JsonSerializer.Serialize(entry), JsonSerializer.Serialize(r));
            c.ExecuteNonQuery();
            return r;
        }

        public ChangePage Changes(Guid owner, long after)
        {
            using var c = Query("SELECT cursor,data FROM changes WHERE owner=$p0 AND cursor>$p1 ORDER BY cursor LIMIT 50", owner, after);
            using var reader = c.ExecuteReader();
            List<Change> items = [];
            while (reader.Read()) items.Add(new Change(reader.GetInt64(0), JsonSerializer.Deserialize<Receipt>(reader.GetString(1))!));
            return new(items.ToArray(), items.Count == 0 ? after : items[^1].Cursor);
        }

        // A separate transaction simulates the receiving agency's durable inbox.
        public void Simulate(Guid id, string digest, string result)
        {
            using var c = Query("INSERT OR IGNORE INTO simulator VALUES($p0,$p1,$p2)", id, digest, result);
            c.ExecuteNonQuery();
        }
        public string? Lookup(Guid id, string digest)
        {
            using var c = Query("SELECT result FROM simulator WHERE id=$p0 AND digest=$p1", id, digest);
            return (string?)c.ExecuteScalar();
        }
    }
}
