using System.Buffers.Binary;
using System.Text;
using Microsoft.Data.Sqlite;
using SHARD.Core.Enums;
using SHARD.Core.Journal;
using SHARD.Core.Search;
using SHARD.Core.WAL;

namespace SHARD.Core.Tests;

/// <summary>
/// <see cref="SearchTarget"/> must say where each page image's bytes are in the file it came
/// from, so a search hit can be pointed to in the WAL or journal itself: the file's bytes at
/// <c>DataFileOffset + offset</c> must be the bytes matched on the page.
/// </summary>
public class SearchTargetTests : IDisposable
{
    private readonly string _dir;

    public SearchTargetTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"shard_search_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Wal_EachFramePointsAtItsPageDataInTheWalFile()
    {
        string db = CreateWalDatabase(
            "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT); INSERT INTO t VALUES (1,'in the file');",
            "INSERT INTO t VALUES (2,'first needle'); INSERT INTO t VALUES (3,'second needle');");

        var wal = new WalFile(db + "-wal", TextEncoding.Utf8, 0);
        byte[] walBytes = File.ReadAllBytes(db + "-wal");
        var targets = SearchTarget.ForWal(wal).ToList();

        Assert.Equal(wal.Frames.Count, targets.Count);
        Assert.True(targets.Count >= 2);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            Assert.Equal(SearchSource.Wal, t.Source);
            Assert.Equal(i + 1, t.Index);
            Assert.Equal(wal.Frames[i].Header.PageNumber, t.PageNumber);
            Assert.Same(wal.Frames[i].Page, t.Page);
            Assert.Equal(t.Page.Data, walBytes.AsSpan((int)t.DataFileOffset, t.Page.Data.Length).ToArray());
        }

        // Each needle is found in a frame, at the same bytes in the WAL file
        foreach (string needle in new[] { "first needle", "second needle" })
        {
            byte[] pattern = Encoding.UTF8.GetBytes(needle);
            var hits = targets
                .Select(t => (Target: t, Offset: t.Page.Data.AsSpan().IndexOf(pattern)))
                .Where(h => h.Offset >= 0)
                .ToList();
            Assert.NotEmpty(hits);
            foreach (var (target, offset) in hits)
                Assert.Equal(pattern, walBytes.AsSpan((int)(target.DataFileOffset + offset), pattern.Length).ToArray());
        }
    }

    [Fact]
    public void Journal_RecordsAreNumberedAcrossSegmentsAndPointAtTheirPageData()
    {
        const int pageSize = 512;
        byte[] journalBytes =
        [
            ..Header(pageCount: 2, nonce: 0x11111111),
            ..Record(3, 0x11111111, "needle in record one"),
            ..Record(4, 0x11111111, "record two"),
            ..new byte[(512 - 2 * (pageSize + 8) % 512) % 512], // the next segment starts on a sector boundary
            ..Header(pageCount: 1, nonce: 0x22222222),
            ..Record(5, 0x22222222, "needle in record three"),
        ];
        string path = Path.Combine(_dir, "evidence.db-journal");
        File.WriteAllBytes(path, journalBytes);

        var journal = new RollbackJournalFile(path, TextEncoding.Utf8, 0);
        var targets = SearchTarget.ForJournal(journal).ToList();

        Assert.Equal(2, journal.Segments.Count);
        Assert.Equal([1, 2, 3], targets.Select(t => t.Index));
        Assert.Equal([3u, 4u, 5u], targets.Select(t => t.PageNumber));
        Assert.All(targets, t => Assert.Equal(SearchSource.Journal, t.Source));

        // Header sector, then records of page number + page + checksum; the second header starts a new sector
        long recordSize = 4 + pageSize + 4;
        Assert.Equal(512 + 4, targets[0].DataFileOffset);
        Assert.Equal(512 + recordSize + 4, targets[1].DataFileOffset);
        Assert.Equal(512 + 2 * recordSize + (512 - 2 * recordSize % 512) + 512 + 4, targets[2].DataFileOffset);

        byte[] needle = Encoding.UTF8.GetBytes("needle in record");
        foreach (var t in targets)
        {
            Assert.Equal(t.Page.Data, journalBytes.AsSpan((int)t.DataFileOffset, pageSize).ToArray());
            int offset = t.Page.Data.AsSpan().IndexOf(needle);
            if (offset < 0) continue;
            Assert.Equal(needle, journalBytes.AsSpan((int)(t.DataFileOffset + offset), needle.Length).ToArray());
        }

        static byte[] Header(uint pageCount, uint nonce)
        {
            var bytes = new byte[512];
            byte[] magic = [0xd9, 0xd5, 0x05, 0xf9, 0x20, 0xa1, 0x63, 0xd7];
            magic.CopyTo(bytes, 0);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), pageCount);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12), nonce);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), 10);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), 512);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(24), pageSize);
            return bytes;
        }

        // A record of an empty table leaf page with text at a fixed offset
        static byte[] Record(uint pageNumber, uint nonce, string text)
        {
            var page = new byte[pageSize];
            page[0] = 0x0D;                                   // table leaf page
            BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(5), pageSize);
            Encoding.UTF8.GetBytes(text).CopyTo(page, 300);
            page[112] = 1; page[312] = 1;                     // sampled by the checksum
            var bytes = new byte[pageSize + 8];
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0), pageNumber);
            page.CopyTo(bytes, 4);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(pageSize + 4),
                RollbackJournalPageRecord.ComputeChecksum(page, nonce));
            return bytes;
        }
    }

    [Fact]
    public void DatabasePage_PointsAtItsOffsetInTheDatabaseFile()
    {
        string db = Path.Combine(_dir, "plain.db");
        using (var c = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE t (v TEXT); INSERT INTO t VALUES ('needle');";
            cmd.ExecuteNonQuery();
        }

        byte[] fileBytes = File.ReadAllBytes(db);
        using var database = SqliteForensicDatabase.Open(db);
        for (uint p = 1; p <= database.PageCount; p++)
        {
            var target = SearchTarget.ForDatabasePage(database.ReadPage(p), database.Header.PageSize);
            Assert.Equal(SearchSource.Database, target.Source);
            Assert.Equal(0, target.Index);
            Assert.Equal(target.Page.Data, fileBytes.AsSpan((int)target.DataFileOffset, database.Header.PageSize).ToArray());
        }
    }

    /// <summary>Runs <paramref name="setupSql"/> into the file, then <paramref name="walSql"/> into
    /// the WAL, copying both out while the connection is open so the WAL isn't checkpointed away.</summary>
    private string CreateWalDatabase(string setupSql, string walSql)
    {
        string live = Path.Combine(_dir, $"live_{Guid.NewGuid():N}.db");
        using var c = new SqliteConnection($"Data Source={live};Pooling=False");
        c.Open();
        Exec(c, setupSql);
        Exec(c, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE);");
        Exec(c, walSql);

        string copy = Path.Combine(_dir, $"evidence_{Guid.NewGuid():N}.db");
        CopyShared(live, copy);
        CopyShared(live + "-wal", copy + "-wal");
        return copy;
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
