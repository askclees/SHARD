using Microsoft.Data.Sqlite;
using SHARD.Core.Shadow;

namespace SHARD.Core.Tests;

/// <summary>
/// Query tab scoping: the user's query runs unchanged against a table's live rows, its recovered
/// rows, or both, so filters and computed columns apply to every row in scope.
/// </summary>
public class ScopedQueryTests : IDisposable
{
    private readonly SqliteConnection _c = new("Data Source=:memory:");

    public ScopedQueryTests()
    {
        _c.Open();
        Exec("""
            CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT, ts INTEGER, _page_number INTEGER);
            CREATE TABLE _shard_recovered_t (id INTEGER, v TEXT, ts INTEGER, _page_number INTEGER, _recovery_method TEXT);
            CREATE TABLE u (id INTEGER PRIMARY KEY, t_id INTEGER, note TEXT);
            CREATE TABLE _shard_recovered_u (id INTEGER, t_id INTEGER, note TEXT, _recovery_method TEXT);
            CREATE TABLE plain (id INTEGER PRIMARY KEY, w TEXT);
            INSERT INTO t VALUES (1, 'apple', 0, 2), (2, 'banana', 86400, 2);
            INSERT INTO _shard_recovered_t VALUES (3, 'pineapple', 172800, 3, 'deleted_cell'), (4, 'cherry', 0, 3, 'carving');
            INSERT INTO u VALUES (10, 1, 'live note');
            INSERT INTO _shard_recovered_u VALUES (11, 3, 'recovered note', 'deleted_cell');
            INSERT INTO plain VALUES (1, 'x');
            """);
    }

    public void Dispose() => _c.Dispose();

    [Fact]
    public void LiveAndRecovered_FiltersBothLiveAndRecoveredRows()
    {
        var rows = Run("""select * from "t" where v like '%app%'""", QueryScope.LiveAndRecovered);
        Assert.Equal(["apple", "pineapple"], rows.Select(r => r["v"]));
        Assert.Equal([0L, 1L], rows.Select(r => r[ScopedQuery.IsRecoveredColumn]));
        // Columns only the recovered table has are NULL for live rows
        Assert.Equal([null, "deleted_cell"], rows.Select(r => r["_recovery_method"]));
    }

    [Fact]
    public void LiveAndRecovered_KeepsComputedColumnsAndOrdering()
    {
        var rows = Run("SELECT x.v, datetime(x.ts, 'unixepoch') AS sent FROM t AS x WHERE x.ts > 0 ORDER BY sent DESC",
            QueryScope.LiveAndRecovered);
        Assert.Equal(["pineapple", "banana"], rows.Select(r => r["v"]));
        Assert.Equal(["1970-01-03 00:00:00", "1970-01-02 00:00:00"], rows.Select(r => r["sent"]));
    }

    [Fact]
    public void LiveAndRecovered_AggregatesOverBoth()
    {
        Assert.Equal(4L, Run("SELECT count(*) AS n FROM t", QueryScope.LiveAndRecovered).Single()["n"]);
        Assert.Equal(2L, Run("SELECT count(*) AS n FROM t", QueryScope.Live).Single()["n"]);
    }

    [Fact]
    public void LiveAndRecovered_ScopesEveryJoinedTable()
    {
        var rows = Run("SELECT t.v, u.note FROM t JOIN u ON u.t_id = t.id ORDER BY u.id", QueryScope.LiveAndRecovered);
        Assert.Equal(["apple", "pineapple"], rows.Select(r => r["v"]));
        Assert.Equal(["live note", "recovered note"], rows.Select(r => r["note"]));
    }

    [Fact]
    public void Recovered_RunsTheQueryOnRecoveredRowsOnly()
    {
        var rows = Run("SELECT v, datetime(ts, 'unixepoch') AS sent FROM [t] WHERE v LIKE '%e%' ORDER BY v", QueryScope.Recovered);
        Assert.Equal(["cherry", "pineapple"], rows.Select(r => r["v"]));
        Assert.Equal("1970-01-03 00:00:00", rows[1]["sent"]);
    }

    [Fact]
    public void JoinsTheQuerysOwnWithClause_AfterLeadingComments()
    {
        const string sql = """
            -- apples
            /* and pineapples */
            WITH hits AS (SELECT v FROM t WHERE v LIKE '%apple%') SELECT v FROM hits ORDER BY v;
            """;
        Assert.Equal(["apple", "pineapple"], Run(sql, QueryScope.LiveAndRecovered).Select(r => r["v"]));
    }

    [Fact]
    public void LeavesTablesWithoutRecoveredRowsAndOtherStatementsAlone()
    {
        Assert.Equal("SELECT * FROM plain", Build("SELECT * FROM plain", QueryScope.LiveAndRecovered));
        Assert.Equal("PRAGMA table_info(t)", Build("PRAGMA table_info(t)", QueryScope.LiveAndRecovered));
        Assert.Equal("SELECT * FROM t", Build("SELECT * FROM t", QueryScope.Live));
        // "t" in a column name or string isn't a reference to the table
        Assert.Empty(ScopedQuery.ReferencedTables("SELECT t_id, 'from t' FROM u2", ["t"]));
    }

    [Fact]
    public void MatchesRowStateStyleWrapping()
    {
        // The Query tab wraps scoped SQL as SELECT * FROM (...) WHERE condition
        string scoped = Build("SELECT * FROM t", QueryScope.LiveAndRecovered);
        var rows = Query($"SELECT * FROM ({scoped}) WHERE {ScopedQuery.IsRecoveredColumn} = 1");
        Assert.Equal(["pineapple", "cherry"], rows.Select(r => r["v"]));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string Build(string sql, QueryScope scope) =>
        ScopedQuery.Build(sql, scope, ScopedQuery.ReferencedTables(sql, ["t", "u", "plain"]), Columns);

    private List<Dictionary<string, object?>> Run(string sql, QueryScope scope) => Query(Build(sql, scope));

    private List<Dictionary<string, object?>> Query(string sql)
    {
        using var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (r.Read())
            rows.Add(Enumerable.Range(0, r.FieldCount).ToDictionary(r.GetName, i => r.IsDBNull(i) ? null : r.GetValue(i)));
        return rows;
    }

    private IReadOnlyList<string> Columns(string table)
    {
        using var cmd = _c.CreateCommand();
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{table.Replace("'", "''")}')";
        using var r = cmd.ExecuteReader();
        var cols = new List<string>();
        while (r.Read()) cols.Add(r.GetString(0));
        return cols;
    }

    private void Exec(string sql)
    {
        using var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
