using Microsoft.Data.Sqlite;
using SHARD.Core.Recovery;
using SHARD.Core.Shadow;

namespace SHARD.Core.Tests;

public class ShadowDatabaseBuilderTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "TestData", name);

    private static List<string> GetColumnNames(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(reader.GetOrdinal("name")));
        return names;
    }

    private static List<string> GetTableNames(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public void Create_TagsIndexPages()
    {
        string evidencePath = Path.Combine(Path.GetTempPath(), $"shard_evidence_{Guid.NewGuid():N}.db");
        string shadowPath   = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            // Build a small database with an explicit index so we can verify the index
            // root page ends up tagged with the index name in _shard_pages.
            using (var setup = new SqliteConnection($"Data Source={evidencePath}"))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT);
                    INSERT INTO people (name) VALUES ('Alice'), ('Bob'), ('Charlie');
                    CREATE INDEX idx_people_name ON people (name);
                    """;
                cmd.ExecuteNonQuery();
            }

            // Read the index root page from the evidence file's sqlite_master.
            long indexRootPage;
            using (var verify = new SqliteConnection($"Data Source={evidencePath};Mode=ReadOnly"))
            {
                verify.Open();
                using var cmd = verify.CreateCommand();
                cmd.CommandText = "SELECT rootpage FROM sqlite_master WHERE type='index' AND name='idx_people_name'";
                indexRootPage = (long)cmd.ExecuteScalar()!;
            }

            using var db = SqliteForensicDatabase.Open(evidencePath);
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();
            using var pageCmd = shadow.CreateCommand();
            pageCmd.CommandText = "SELECT table_name FROM \"_shard_pages\" WHERE page_number = @p";
            pageCmd.Parameters.AddWithValue("@p", indexRootPage);
            Assert.Equal("idx_people_name", (string)pageCmd.ExecuteScalar()!);
        }
        finally
        {
            if (File.Exists(evidencePath)) File.Delete(evidencePath);
            if (File.Exists(shadowPath))   File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_TagsInternalSqliteTables()
    {
        string evidencePath = Path.Combine(Path.GetTempPath(), $"shard_evidence_{Guid.NewGuid():N}.db");
        string shadowPath   = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            // AUTOINCREMENT causes SQLite to create sqlite_sequence automatically.
            using (var setup = new SqliteConnection($"Data Source={evidencePath}"))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT);
                    INSERT INTO items (name) VALUES ('alpha'), ('beta');
                    """;
                cmd.ExecuteNonQuery();
            }

            long seqRootPage;
            using (var verify = new SqliteConnection($"Data Source={evidencePath};Mode=ReadOnly"))
            {
                verify.Open();
                using var cmd = verify.CreateCommand();
                cmd.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = 'sqlite_sequence'";
                seqRootPage = (long)cmd.ExecuteScalar()!;
            }

            using var db = SqliteForensicDatabase.Open(evidencePath);
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();
            using var pageCmd = shadow.CreateCommand();
            pageCmd.CommandText = "SELECT table_name FROM \"_shard_pages\" WHERE page_number = @p";
            pageCmd.Parameters.AddWithValue("@p", seqRootPage);
            Assert.Equal("sqlite_sequence", (string)pageCmd.ExecuteScalar()!);
        }
        finally
        {
            if (File.Exists(evidencePath)) File.Delete(evidencePath);
            if (File.Exists(shadowPath))   File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_MirrorsWideTableColumns()
    {
        string shadowPath = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(FixturePath("single_leaf_with_overflow.db"));
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();

            var tables = GetTableNames(shadow);
            Assert.Contains("wide_table", tables);
            Assert.Contains("small_table", tables);

            var columns = GetColumnNames(shadow, "wide_table");
            Assert.Equal(28, columns.Count); // 25 source columns + 3 provenance columns
            Assert.Equal("column_with_a_fairly_long_name_00", columns[0]);
            Assert.Equal("column_with_a_fairly_long_name_24", columns[24]);
            Assert.Contains("_page_number", columns);
            Assert.Contains("_cell_offset", columns);
            Assert.Contains("_overflow_page", columns);
        }
        finally
        {
            if (File.Exists(shadowPath)) File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_SkipsInternalSqliteTables()
    {
        string shadowPath = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(FixturePath("interior_no_overflow.db"));
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();

            var tables = GetTableNames(shadow);
            Assert.Equal(83, tables.Count); // 40 source tables + 40 _shard_recovered_* tables + _shard_overflow_pages + _shard_pages + _shard_info
            Assert.Contains("_shard_overflow_pages", tables);
            Assert.Contains("_shard_pages", tables);
            Assert.Contains("_shard_info", tables);
            Assert.DoesNotContain(tables, t => t.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (File.Exists(shadowPath)) File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_TagsSqliteMasterAndInteriorPages()
    {
        string shadowPath = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(FixturePath("interior_no_overflow.db"));
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();

            // No page should be left untagged just because it belongs to sqlite_master
            // (whose mirrored table is intentionally skipped) or because it's an interior page.
            using var untaggedCommand = shadow.CreateCommand();
            untaggedCommand.CommandText = "SELECT COUNT(*) FROM \"_shard_pages\" WHERE table_name IS NULL AND page_type NOT IN ('Unknown', 'FreelistTrunk', 'FreelistLeaf')";
            long untaggedCount = (long)untaggedCommand.ExecuteScalar()!;
            Assert.Equal(0, untaggedCount);

            using var masterCommand = shadow.CreateCommand();
            masterCommand.CommandText = "SELECT page_type FROM \"_shard_pages\" WHERE page_number = 1";
            Assert.Equal("BTreeInteriorTable", (string)masterCommand.ExecuteScalar()!);

            using var masterTableCommand = shadow.CreateCommand();
            masterTableCommand.CommandText = "SELECT table_name FROM \"_shard_pages\" WHERE page_number = 1";
            Assert.Equal("sqlite_master", (string)masterTableCommand.ExecuteScalar()!);
        }
        finally
        {
            if (File.Exists(shadowPath)) File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_CopiesRowDataWithProvenance()
    {
        string shadowPath = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(FixturePath("table_with_rows.db"));
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();

            using var command = shadow.CreateCommand();
            command.CommandText = "SELECT id, name, note, _page_number, _cell_offset, _overflow_page FROM people ORDER BY id";
            using var reader = command.ExecuteReader();

            Assert.True(reader.Read());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal("Alice", reader.GetString(1));
            Assert.Equal("short note", reader.GetString(2));
            Assert.True(reader.GetInt64(3) > 0);   // _page_number
            Assert.True(reader.GetInt64(5) == 0);  // _overflow_page: row 1 doesn't overflow

            Assert.True(reader.Read());
            Assert.Equal(2L, reader.GetInt64(0));
            Assert.Equal("Bob", reader.GetString(1));
            Assert.Equal(1000, reader.GetString(2).Length); // note re-assembled from overflow chain
            long overflowPage = reader.GetInt64(5);
            Assert.True(overflowPage > 0); // row 2's long note overflows

            Assert.False(reader.Read());

            using var overflowCommand = shadow.CreateCommand();
            overflowCommand.CommandText = "SELECT page_number, next_page_number, sequence FROM \"_shard_overflow_pages\" WHERE table_name = 'people' AND row_id = 2 ORDER BY sequence";
            using var overflowReader = overflowCommand.ExecuteReader();

            int expectedSequence = 1;
            long previousPage = overflowPage;
            while (overflowReader.Read())
            {
                Assert.Equal(previousPage, overflowReader.GetInt64(0));
                Assert.Equal(expectedSequence, overflowReader.GetInt64(2));
                previousPage = overflowReader.GetInt64(1);
                expectedSequence++;
            }
            Assert.Equal(0, previousPage); // chain terminates with next_page_number = 0
            Assert.True(expectedSequence > 1); // at least one fragment was recorded
        }
        finally
        {
            if (File.Exists(shadowPath)) File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_PersistsPageClassifications()
    {
        string shadowPath = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(FixturePath("table_with_rows.db"));
            ShadowDatabaseBuilder.Create(shadowPath, db);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();

            using var countCommand = shadow.CreateCommand();
            countCommand.CommandText = "SELECT COUNT(*) FROM \"_shard_pages\"";
            long pageRowCount = (long)countCommand.ExecuteScalar()!;
            Assert.Equal(db.PageCount, (uint)pageRowCount);

            using var overflowPageCommand = shadow.CreateCommand();
            overflowPageCommand.CommandText = "SELECT page_number FROM \"_shard_overflow_pages\" WHERE table_name = 'people' AND row_id = 2 ORDER BY sequence LIMIT 1";
            long overflowPage = (long)overflowPageCommand.ExecuteScalar()!;

            using var typeCommand = shadow.CreateCommand();
            typeCommand.CommandText = "SELECT page_type, table_name FROM \"_shard_pages\" WHERE page_number = @page";
            typeCommand.Parameters.AddWithValue("@page", overflowPage);
            using var typeReader = typeCommand.ExecuteReader();
            Assert.True(typeReader.Read());
            Assert.Equal("Overflow", typeReader.GetString(0));
            Assert.Equal("people", typeReader.GetString(1)); // overflow page is still attributed to its owning table

            using var leafPageCommand = shadow.CreateCommand();
            leafPageCommand.CommandText = "SELECT _page_number FROM people WHERE id = 1";
            long leafPage = (long)leafPageCommand.ExecuteScalar()!;

            using var leafTypeCommand = shadow.CreateCommand();
            leafTypeCommand.CommandText = "SELECT page_type, table_name FROM \"_shard_pages\" WHERE page_number = @page";
            leafTypeCommand.Parameters.AddWithValue("@page", leafPage);
            using var leafTypeReader = leafTypeCommand.ExecuteReader();
            Assert.True(leafTypeReader.Read());
            Assert.Equal("BTreeLeafTable", leafTypeReader.GetString(0));
            Assert.Equal("people", leafTypeReader.GetString(1));
        }
        finally
        {
            if (File.Exists(shadowPath)) File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_FillsSchemaDefault_ForRowsPredatingAlterTableAddColumn()
    {
        // Reproduces the WhatsApp msgstore.db "NOT NULL constraint failed" bug: a row written
        // before a later "ALTER TABLE ... ADD COLUMN ... NOT NULL DEFAULT ..." migration has no
        // physical value for that column, and must fall back to the schema's DEFAULT rather than
        // NULL when mirrored into the shadow database's live table.
        string evidencePath = Path.Combine(Path.GetTempPath(), $"shard_evidence_{Guid.NewGuid():N}.db");
        string shadowPath   = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using (var setup = new SqliteConnection($"Data Source={evidencePath}"))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE message_group (id INTEGER PRIMARY KEY, name TEXT);
                    INSERT INTO message_group (name) VALUES ('OldGroup');
                    ALTER TABLE message_group ADD COLUMN group_type INTEGER NOT NULL DEFAULT 0;
                    INSERT INTO message_group (name, group_type) VALUES ('NewGroup', 2);
                    """;
                cmd.ExecuteNonQuery();
            }

            using var db = SqliteForensicDatabase.Open(evidencePath);
            var warnings = ShadowDatabaseBuilder.Create(shadowPath, db);
            Assert.Empty(warnings);

            using var shadow = new SqliteConnection($"Data Source={shadowPath}");
            shadow.Open();

            using var oldRowCommand = shadow.CreateCommand();
            oldRowCommand.CommandText = "SELECT group_type FROM message_group WHERE name = 'OldGroup'";
            Assert.Equal(0L, (long)oldRowCommand.ExecuteScalar()!);

            using var newRowCommand = shadow.CreateCommand();
            newRowCommand.CommandText = "SELECT group_type FROM message_group WHERE name = 'NewGroup'";
            Assert.Equal(2L, (long)newRowCommand.ExecuteScalar()!);
        }
        finally
        {
            if (File.Exists(evidencePath)) File.Delete(evidencePath);
            if (File.Exists(shadowPath))   File.Delete(shadowPath);
        }
    }

    /// <summary>Builds an evidence db where a plain DELETE (insert then delete, no checkpoint
    /// tricks) is empirically known to populate only <c>_shard_</c>'s "freeblock" recovery
    /// method — verified by hand before writing this test — so RecoveryFlags.FreeblockCarving
    /// is the one flag with a reliable, simple fixture. The other two in-tree flags
    /// (DeletedCells, InTreeCarving) share the exact same code shape (see InsertDeletedRows) so
    /// this is exercised here as proof the per-flag gating is wired correctly and doesn't leak
    /// across flags, not because the other two flags are untested in principle.</summary>
    private static string BuildEvidenceWithFreeblockDeletedRows()
    {
        string evidencePath = Path.Combine(Path.GetTempPath(), $"shard_evidence_{Guid.NewGuid():N}.db");
        using var setup = new SqliteConnection($"Data Source={evidencePath}");
        setup.Open();
        using var cmd = setup.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT);
            INSERT INTO people (name) VALUES ('Alice'), ('Bob'), ('Charlie'), ('Dave'), ('Eve');
            DELETE FROM people WHERE name IN ('Bob', 'Dave');
            """;
        cmd.ExecuteNonQuery();
        return evidencePath;
    }

    private static int CountRecoveredRows(string shadowPath, string table)
    {
        using var shadow = new SqliteConnection($"Data Source={shadowPath}");
        shadow.Open();
        using var cmd = shadow.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{ShadowDatabaseBuilder.RecoveredTablePrefix}{table}\"";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    [Theory]
    [InlineData(true,  true,  true,  2)] // all on (default) — both deleted rows recovered via freeblock
    [InlineData(false, true,  true,  2)] // DeletedCells off — no effect; this fixture never triggers that category
    [InlineData(true,  false, true,  2)] // InTreeCarving off — no effect; this fixture never triggers that category
    [InlineData(true,  true,  false, 0)] // FreeblockCarving off — the only flag that actually gates this fixture's rows
    public void Create_FreeblockCarvingFlag_GatesIndependently(
        bool deletedCells, bool inTreeCarving, bool freeblockCarving, int expectedRecoveredCount)
    {
        string evidencePath = BuildEvidenceWithFreeblockDeletedRows();
        string shadowPath   = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(evidencePath);
            var flags = new RecoveryFlags(DeletedCells: deletedCells, InTreeCarving: inTreeCarving, FreeblockCarving: freeblockCarving);
            ShadowDatabaseBuilder.Create(shadowPath, db, flags);

            Assert.Equal(expectedRecoveredCount, CountRecoveredRows(shadowPath, "people"));
        }
        finally
        {
            if (File.Exists(evidencePath)) File.Delete(evidencePath);
            if (File.Exists(shadowPath))   File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_OmittingFlagsArgument_MatchesAllFlagsOnDefault()
    {
        // The pre-refactor call shape — Create(path, db) with no flags argument at all — must
        // keep recovering exactly what it always did, since RecoveryFlags default to true.
        string evidencePath = BuildEvidenceWithFreeblockDeletedRows();
        string shadowPath   = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using var db = SqliteForensicDatabase.Open(evidencePath);
            ShadowDatabaseBuilder.Create(shadowPath, db); // no flags argument

            Assert.Equal(2, CountRecoveredRows(shadowPath, "people"));
        }
        finally
        {
            if (File.Exists(evidencePath)) File.Delete(evidencePath);
            if (File.Exists(shadowPath))   File.Delete(shadowPath);
        }
    }

    [Fact]
    public void Create_SkipsLeftoverCopiesOfLiveRows()
    {
        // Deleting rows makes SQLite rebalance the tree, moving live cells off some pages; the bytes
        // it moved stay behind in those pages' free space and parse as deleted cells. They're copies
        // of rows that still exist, not deleted records, so recovery must not report them.
        string evidencePath = Path.Combine(Path.GetTempPath(), $"shard_evidence_{Guid.NewGuid():N}.db");
        string shadowPath   = Path.Combine(Path.GetTempPath(), $"shard_shadow_{Guid.NewGuid():N}.db");
        try
        {
            using (var setup = new SqliteConnection($"Data Source={evidencePath};Pooling=False"))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = """
                    PRAGMA page_size = 1024;
                    CREATE TABLE a (id INTEGER PRIMARY KEY, v TEXT);
                    WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 200)
                    INSERT INTO a SELECT i, 'a-' || i || printf('%.*c', 60, ' ') FROM n;
                    DELETE FROM a WHERE id > 100;
                    """;
                cmd.ExecuteNonQuery();
            }

            using (var db = SqliteForensicDatabase.Open(evidencePath))
            {
                // The fixture does leave such copies: deleted cells with the rowid of a live row
                var live = db.ReadTableRows(2).Select(r => r.RowId).ToHashSet();
                var leftovers = db.GetTreePageNumbers(2)
                    .Select(db.ReadPage).OfType<SHARD.Core.Pages.TableBTreeLeafPage>()
                    .SelectMany(p => p.DeletedCells).Where(c => live.Contains(c.RowId.Value)).ToList();
                Assert.NotEmpty(leftovers);
                // which is how the page view labels them
                var index = LiveRowIndex.FromRows(db.GetTableSchema("a")!, db.ReadTableRows(2));
                Assert.All(leftovers, c => Assert.Equal(c.RowId.Value, index.CopyOf(c)));
                var deleted = db.GetTreePageNumbers(2)
                    .Select(db.ReadPage).OfType<SHARD.Core.Pages.TableBTreeLeafPage>()
                    .SelectMany(p => p.DeletedCells).Where(c => c.RowId.Value > 100);
                Assert.All(deleted, c => Assert.Null(index.CopyOf(c)));

                ShadowDatabaseBuilder.Create(shadowPath, db);
            }

            using var shadow = new SqliteConnection($"Data Source={shadowPath};Pooling=False");
            shadow.Open();
            using var query = shadow.CreateCommand();
            query.CommandText = $"""
                SELECT count(*) FROM "{ShadowDatabaseBuilder.RecoveredTablePrefix}a" r JOIN a USING (id) WHERE r.v IS a.v
                """;
            Assert.Equal(0L, (long)query.ExecuteScalar()!);
            // Only the deleted rows are recovered
            query.CommandText = $"""SELECT min(id) FROM "{ShadowDatabaseBuilder.RecoveredTablePrefix}a" WHERE id > 0""";
            Assert.True((long)query.ExecuteScalar()! > 100);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(evidencePath)) File.Delete(evidencePath);
            if (File.Exists(shadowPath))   File.Delete(shadowPath);
        }
    }
}
