using Microsoft.Data.Sqlite;
using SHARD.Core.Pages;
using SHARD.Core.Session;
using SHARD.Core.Shadow;

namespace SHARD.Core.Tests;

/// <summary>
/// WAL frames whose page automatic recovery can't attribute to a table, and assigning them to a
/// table by hand. The fixture writes table <c>a</c>'s rows into the WAL, deletes most of them, and
/// lets table <c>b</c> reuse the freed pages: the old frames of those pages hold <c>a</c>'s deleted
/// rows, but their page numbers now belong to <c>b</c> and their rowids are none of <c>b</c>'s, so
/// automatic recovery skips them.
/// </summary>
public class WalFrameAssignmentTests : IDisposable
{
    private readonly string _dir;

    public WalFrameAssignmentTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"shard_walassign_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void ReusedPages_AreUnmatched_UntilAssignedToTheirTable()
    {
        using var fixture = Open();
        var (session, project) = (fixture.Session, fixture.Project);
        var wal = session.Wal!;

        // Automatic recovery has run, as when the app opens the file
        session.SyncAndRecoverWal(project, wal);
        var recoveredBefore = RecoveredIds(project, "a");

        var unmatched = session.FindUnmatchedWalFrames(project, wal);
        Assert.NotEmpty(unmatched);
        // Each is a table leaf frame holding a's deleted rows (ids above 100), not recovered yet
        var unmatchedIds = new HashSet<long>();
        foreach (int frame in unmatched)
        {
            var leaf = Assert.IsType<TableBTreeLeafPage>(wal.Frames[frame - 1].Page);
            Assert.All(leaf.Cells, c => Assert.InRange(c.RowId.Value, 101, 200));
            unmatchedIds.UnionWith(leaf.Cells.Select(c => c.RowId.Value));
        }
        var missing = unmatchedIds.Except(recoveredBefore).ToList();
        Assert.NotEmpty(missing);

        int inserted = session.AddWalFramesToTable(project, wal, unmatched, "a");
        Assert.True(inserted >= missing.Count);

        var after = RecoveredRows(project, "a");
        // Every deleted row the frames held is now recovered, once, and the assignment adds none of the live rows
        Assert.Superset(unmatchedIds.ToHashSet(), after.Select(r => r.Id).ToHashSet());
        Assert.Equal(after.Count, after.Select(r => r.Id).Distinct().Count());
        Assert.DoesNotContain(after, r => r.Id <= 100 && r.Method == ShadowDatabaseBuilder.RecoveryMethodWalFrameAssigned);
        // Rows only the assignment found are tagged as assigned, with their frame
        foreach (long id in missing)
        {
            var row = Assert.Single(after, r => r.Id == id);
            Assert.Equal(ShadowDatabaseBuilder.RecoveryMethodWalFrameAssigned, row.Method);
            Assert.Contains((int)row.Frame!, unmatched);
            Assert.Equal($"a-{id}", row.Value?.TrimEnd());
        }
        // Rows automatic recovery had already found keep their method
        Assert.All(after.Where(r => recoveredBefore.Contains(r.Id)),
            r => Assert.NotEqual(ShadowDatabaseBuilder.RecoveryMethodWalFrameAssigned, r.Method));

        // The assignment can be read back, e.g. when the project is reopened
        var assigned = EvidenceSession.ReadAssignedWalFrames(project);
        // — every frame assigned, including any whose rows had all come from another frame already
        Assert.Equal(unmatched.ToHashSet(), assigned.Keys.ToHashSet());
        Assert.All(assigned.Values, tables => Assert.Equal(["a"], tables));
        Assert.Equal(["a", "b"], session.TablesForWalFrames(project, wal));

        // Assigning the same frames again adds nothing
        Assert.Equal(0, session.AddWalFramesToTable(project, wal, unmatched, "a"));
        Assert.Equal(after.Count, RecoveredRows(project, "a").Count);
    }

    [Fact]
    public void AssigningToAnUnknownTable_Throws()
    {
        using var fixture = Open();
        var unmatched = fixture.Session.FindUnmatchedWalFrames(fixture.Project, fixture.Session.Wal!);
        Assert.Throws<ArgumentException>(() =>
            fixture.Session.AddWalFramesToTable(fixture.Project, fixture.Session.Wal!, unmatched, "no_such_table"));
    }

    [Fact]
    public void FramesThatAreNotTableLeaves_AreIgnored()
    {
        using var fixture = Open();
        var wal = fixture.Session.Wal!;
        var notLeaves = wal.Frames
            .Select((f, i) => (f, Number: i + 1))
            .Where(x => x.f.Page is not TableBTreeLeafPage)
            .Select(x => x.Number)
            .ToList();
        Assert.NotEmpty(notLeaves);
        Assert.DoesNotContain(fixture.Session.FindUnmatchedWalFrames(fixture.Project, wal), notLeaves.Contains);
        Assert.Equal(0, fixture.Session.AddWalFramesToTable(fixture.Project, wal, notLeaves, "a"));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private sealed record Fixture(EvidenceSession Session, ShadowProject Project) : IDisposable
    {
        public void Dispose()
        {
            Project.Dispose();
            Session.Dispose();
        }
    }

    /// <summary>Opens the fixture and builds a project from it the way the app does.</summary>
    private Fixture Open()
    {
        string db = CreateReusedPageDatabase();
        var session = EvidenceSession.Open(db);
        Assert.NotNull(session.Wal);
        var (project, _) = ShadowProject.CreateTemporary(db, session.ShadowSource());
        return new Fixture(session, project);
    }

    private string CreateReusedPageDatabase()
    {
        string live = Path.Combine(_dir, $"live_{Guid.NewGuid():N}.db");
        using var c = new SqliteConnection($"Data Source={live};Pooling=False");
        c.Open();
        Exec(c, "PRAGMA page_size = 1024; CREATE TABLE a (id INTEGER PRIMARY KEY, v TEXT); " +
                "CREATE TABLE b (id INTEGER PRIMARY KEY, v TEXT);");
        Exec(c, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE);");
        // a's rows span many leaf pages, all written to the WAL
        Exec(c, "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 200) " +
                "INSERT INTO a SELECT i, 'a-' || i || printf('%.*c', 60, ' ') FROM n;");
        Exec(c, "DELETE FROM a WHERE id > 100;");
        // b takes the freed pages, with rowids a never had
        Exec(c, "WITH RECURSIVE n(i) AS (SELECT 10001 UNION ALL SELECT i + 1 FROM n WHERE i < 10150) " +
                "INSERT INTO b SELECT i, 'b-' || i || printf('%.*c', 60, ' ') FROM n;");

        string copy = Path.Combine(_dir, $"evidence_{Guid.NewGuid():N}.db");
        CopyShared(live, copy);
        CopyShared(live + "-wal", copy + "-wal");
        return copy;
    }

    private static HashSet<long> RecoveredIds(ShadowProject project, string table) =>
        RecoveredRows(project, table).Select(r => r.Id).ToHashSet();

    private static List<(long Id, string? Value, string Method, long? Frame)> RecoveredRows(ShadowProject project, string table)
    {
        using var c = new SqliteConnection($"Data Source={project.ShadowDatabasePath};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT id, v, {ShadowDatabaseBuilder.RecoveryMethodColumn}, {ShadowDatabaseBuilder.WalFrameColumn} " +
                          $"FROM {ShadowDatabaseBuilder.RecoveredTablePrefix}{table} WHERE id > 0"; // carved fragments without a rowid aren't compared
        using var r = cmd.ExecuteReader();
        var rows = new List<(long, string?, string, long?)>();
        while (r.Read())
            rows.Add((r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3)));
        return rows;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void CopyShared(string from, string to)
    {
        using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = File.Create(to);
        src.CopyTo(dst);
    }
}
