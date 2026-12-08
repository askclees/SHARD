using Microsoft.Data.Sqlite;
using SHARD.Core.Enums;
using SHARD.Core.Integrity;
using SHARD.Core.Journal;
using SHARD.Core.Pages;
using SHARD.Core.Records;
using SHARD.Core.Recovery;
using SHARD.Core.Schema;
using SHARD.Core.WAL;

namespace SHARD.Core.Shadow;

/// <summary>
/// Builds a "shadow" SQLite database that mirrors an evidence file's table
/// structure and row data, reconstructed from parsed <see cref="TableSchema"/>
/// and decoded <see cref="TableRow"/>s rather than re-executing the evidence
/// file's original SQL or reading it with a SQLite library. Each row carries
/// forensic provenance (page number, cell offset, first overflow page), and
/// overflow chains are recorded in a side table so fragments can be displayed.
/// </summary>
public static class ShadowDatabaseBuilder
{
    internal const string PageNumberColumn    = "_page_number";
    internal const string CellOffsetColumn   = "_cell_offset";
    private const string OverflowPageColumn = "_overflow_page";
    public  const string RecoveryMethodColumn = "_recovery_method";
    /// <summary>Recovered tables only: the 1-based WAL frame a recovered record was read from, or
    /// NULL when it came from the database file (or a rollback journal).</summary>
    public  const string WalFrameColumn       = "_wal_frame";
    /// <summary>Recovered tables only: the 1-based rollback-journal record (counted across the whole
    /// file, as the Journal tab numbers them) a recovered record was read from, or NULL when it
    /// came from the database file (or a WAL).</summary>
    public  const string JournalRecordColumn  = "_journal_record";

    public const string RecoveryMethodDeletedCell        = "deleted_cell";
    public const string RecoveryMethodCarving            = "carving";
    public const string RecoveryMethodFreeblock          = "freeblock";
    public const string RecoveryMethodManual             = "manual";
    public const string RecoveryMethodWalFrame           = "wal_frame";
    public const string RecoveryMethodWalPreviousVersion = "wal_previous_version";
    /// <summary>A record from a WAL frame the analyst assigned to its table (see
    /// <see cref="InsertAssignedWalFrameRows"/>) because SHARD couldn't tell which table the frame's
    /// page belonged to. Covers all of the frame's records, including its deleted data, except older
    /// versions of live rows (<see cref="RecoveryMethodWalPreviousVersionAssigned"/>).</summary>
    public const string RecoveryMethodWalFrameAssigned           = "wal_frame_assigned";
    /// <summary>An earlier version of a live row, from a WAL frame the analyst assigned to its table.</summary>
    public const string RecoveryMethodWalPreviousVersionAssigned = "wal_previous_version_assigned";
    /// <summary>A record live in the database file whose page a committed WAL transaction rewrote
    /// without it: deleted by the WAL, though not yet checkpointed into the file.</summary>
    public const string RecoveryMethodDbFileDeletedInWal     = "db_file_deleted_in_wal";
    /// <summary>The database file's version of a record a committed WAL transaction has since changed.</summary>
    public const string RecoveryMethodDbFilePreviousVersion  = "db_file_previous_version";
    /// <summary>A record live in the database file on a page a hot rollback journal restores without
    /// it: written by a transaction that never committed, so SQLite discards it on rollback.</summary>
    public const string RecoveryMethodDbFileUncommitted        = "db_file_uncommitted";
    /// <summary>The database file's uncommitted version of a record a hot rollback journal restores
    /// to its earlier, committed values.</summary>
    public const string RecoveryMethodDbFileUncommittedVersion = "db_file_uncommitted_version";
    /// <summary>A record found in a rollback-journal page image that no longer exists in the database.</summary>
    public const string RecoveryMethodJournalPage            = "journal_page";
    /// <summary>A rollback-journal page image's version of a record whose live payload has since changed.</summary>
    public const string RecoveryMethodJournalPreviousVersion = "journal_previous_version";
    /// <summary>Attributed to a live table purely by content-matching an unattributed page's bytes against its <see cref="RecordStructure"/> — see <see cref="OrphanPageCarver"/>.</summary>
    public const string RecoveryMethodOrphanCarving       = "orphan_carving";

    /// <summary>Prefix for tables SHARD itself creates in the shadow database (as opposed to mirrored evidence tables), so consumers can filter them out of table listings.</summary>
    public const string InternalTablePrefix  = "_shard_";
    public const string RecoveredTablePrefix = InternalTablePrefix + "recovered_";
    /// <summary>Prefix for shadow tables that hold records read from a dropped table's still-valid root page.</summary>
    public const string DeletedTablePrefix   = InternalTablePrefix + "deleted_";
    private const string OverflowTableName = InternalTablePrefix + "overflow_pages";
    private const string PagesTableName    = InternalTablePrefix + "pages";
    /// <summary>Hashes of the evidence files this shadow database was built from, one row per file.</summary>
    public  const string EvidenceTableName = InternalTablePrefix + "evidence";
    /// <summary>Key/value facts about how this shadow database was built.</summary>
    public  const string InfoTableName     = InternalTablePrefix + "info";
    /// <summary>One row per WAL frame the analyst assigned to a table (see
    /// <see cref="InsertAssignedWalFrameRows"/>): the decision itself, kept even when the frame
    /// added no new records because they were already recovered from another frame.</summary>
    public  const string WalFrameAssignmentsTableName = InternalTablePrefix + "wal_frame_assignments";

    /// <summary><see cref="InfoTableName"/> key: what the live tables were built from — one of
    /// <see cref="LiveSourceDatabaseFile"/>, <see cref="LiveSourceCommittedWal"/> or
    /// <see cref="LiveSourceRolledBackJournal"/>.</summary>
    public const string InfoKeyLiveTablesSource = "live_tables_source";
    public const string LiveSourceDatabaseFile  = "database_file";
    public const string LiveSourceCommittedWal  = "database_file_with_committed_wal";
    public const string LiveSourceRolledBackJournal = "database_file_with_journal_rolled_back";

    /// <summary>
    /// Builds the shadow database. Returns a list of warning strings for any user tables that
    /// were silently skipped (e.g. unparseable SQL, empty schema). Empty list means all tables
    /// were processed. <paramref name="reportProgress"/>, if given, is called with coarse-grained
    /// stage text (e.g. per-table during the row-insert pass) — useful for showing the user a
    /// large evidence file's shadow build hasn't hung. <paramref name="flags"/> controls which
    /// in-tree recovery types run per table (null means <see cref="RecoveryFlags.Default"/> —
    /// everything on); live rows are always inserted regardless. <paramref name="evidenceHashes"/>,
    /// if given, is written to <see cref="EvidenceTableName"/> so the output carries a record of
    /// exactly which files it was built from.
    /// <paramref name="layoutDatabase"/>, if given, is where the page layout (<c>_shard_pages</c>:
    /// each page's type and owning table) is taken from instead of <paramref name="database"/>.
    /// Used when <paramref name="database"/> is the committed state with a WAL applied: rows and
    /// schema come from that, while the page layout still describes the database file itself,
    /// which is what page-level views browse.
    /// </summary>
    public static IReadOnlyList<string> Create(
        string shadowDbPath, SqliteForensicDatabase database,
        RecoveryFlags? flags = null, Action<string>? reportProgress = null,
        IReadOnlyList<EvidenceFileHash>? evidenceHashes = null,
        SqliteForensicDatabase? layoutDatabase = null)
    {
        var layout = layoutDatabase ?? database;
        flags ??= RecoveryFlags.Default;
        var warnings = new List<string>();

        using var connection = new SqliteConnection($"Data Source={shadowDbPath}");
        connection.Open();

        CreateOverflowTable(connection);
        CreatePagesTable(connection);
        reportProgress?.Invoke("Building shadow database — indexing pages…");
        PopulatePagesBaseline(connection, layout);
        TagLayoutPages(connection, layout);

        var masterRows = database.ReadSqliteMaster().ToList();
        int totalTables = masterRows.Count(r =>
            r.ObjectType == SqliteMasterObjectType.Table && r.Sql is not null && r.RootPage is not null &&
            !r.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) &&
            !r.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase));
        int tableIndex = 0;

        foreach (var row in masterRows)
        {
            if (row.ObjectType != SqliteMasterObjectType.Table) continue;
            if (row.Sql is null || row.RootPage is null)
            {
                warnings.Add($"Skipped table '{row.Name}': missing SQL or root page in sqlite_master.");
                continue;
            }
            if (row.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) continue;
            if (row.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase)) continue;

            tableIndex++;
            reportProgress?.Invoke($"Building shadow database — table {tableIndex}/{totalTables}: {row.Name}");

            var tableSchema = CreateTableParser.ExtractTableSchema(row.Sql);
            if (tableSchema is null)
            {
                warnings.Add($"Skipped table '{row.Name}': CREATE TABLE SQL could not be parsed.\nSQL: {row.Sql}");
                continue;
            }
            if (tableSchema.Columns.Count == 0)
            {
                warnings.Add($"Skipped table '{row.Name}': no columns were parsed from the schema.\nSQL: {row.Sql}");
                continue;
            }

            string createTableSql = BuildCreateTableSql(tableSchema);
            try
            {
                using (var createCommand = connection.CreateCommand())
                {
                    createCommand.CommandText = createTableSql;
                    createCommand.ExecuteNonQuery();
                }

                using (var createRecoveredCommand = connection.CreateCommand())
                {
                    createRecoveredCommand.CommandText = BuildCreateRecoveredTableSql(tableSchema);
                    createRecoveredCommand.ExecuteNonQuery();
                }

                var liveRows = database.ReadTableRows(row.RootPage.Value).ToList();
                InsertRows(connection, tableSchema, liveRows);
                InsertDeletedRows(connection, tableSchema, row.RootPage.Value, database, flags, liveRows);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Failed to build shadow table '{tableSchema.TableName}'.\n" +
                    $"Original CREATE TABLE SQL:\n{row.Sql}\n\n" +
                    $"Generated SQL:\n{createTableSql}\n\n" +
                    $"Error: {ex.Message}", ex);
            }
        }

        TagFreelistPages(connection, layout);

        WriteInfo(connection, InfoKeyLiveTablesSource,
            database.IncludesWal ? LiveSourceCommittedWal
            : database.IncludesJournal ? LiveSourceRolledBackJournal
            : LiveSourceDatabaseFile);

        if (evidenceHashes is not null)
            WriteEvidenceHashes(connection, evidenceHashes);

        return warnings;
    }

    /// <summary>Sets <paramref name="key"/> in <see cref="InfoTableName"/>, creating the table if needed.</summary>
    public static void WriteInfo(SqliteConnection connection, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {QuoteIdentifier(InfoTableName)} (key TEXT PRIMARY KEY, value TEXT);
            INSERT OR REPLACE INTO {QuoteIdentifier(InfoTableName)} (key, value) VALUES (@key, @value);
            """;
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>The value of <paramref name="key"/> in <see cref="InfoTableName"/>, or null if it
    /// (or the table — a shadow built before it existed) isn't there.</summary>
    public static string? ReadInfo(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT value FROM {QuoteIdentifier(InfoTableName)} WHERE key = @key";
        command.Parameters.AddWithValue("@key", key);
        try { return command.ExecuteScalar() as string; }
        catch (SqliteException) { return null; }
    }

    /// <summary>
    /// Tags every page of <paramref name="layout"/>'s B-trees with its owning object: sqlite_master,
    /// then each table (including sqlite_* internal tables), then each index.
    /// </summary>
    private static void TagLayoutPages(SqliteConnection connection, SqliteForensicDatabase layout)
    {
        TagTablePages(connection, "sqlite_master", layout.GetTreePageNumbers(1));
        var masterRows = layout.ReadSqliteMaster().ToList();
        foreach (var type in new[] { SqliteMasterObjectType.Table, SqliteMasterObjectType.Index })
        {
            foreach (var row in masterRows)
            {
                if (row.ObjectType != type || row.RootPage is null || row.Name is null) continue;
                if (type == SqliteMasterObjectType.Table && row.Sql is not null &&
                    row.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase)) continue;
                TagTablePages(connection, row.Name, layout.GetTreePageNumbers(row.RootPage.Value));
            }
        }
    }

    /// <summary>
    /// Replaces the contents of <see cref="EvidenceTableName"/> with <paramref name="hashes"/>.
    /// Written once when the shadow database is built: it records the files as they were then,
    /// so re-verification results are reported elsewhere rather than overwriting it.
    /// </summary>
    public static void WriteEvidenceHashes(SqliteConnection connection, IReadOnlyList<EvidenceFileHash> hashes)
    {
        using var transaction = connection.BeginTransaction();
        using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = $"""
                CREATE TABLE IF NOT EXISTS {QuoteIdentifier(EvidenceTableName)} (
                  role TEXT NOT NULL,
                  path TEXT NOT NULL,
                  size_bytes INTEGER NOT NULL,
                  last_write_utc TEXT NOT NULL,
                  md5 TEXT NOT NULL,
                  sha1 TEXT NOT NULL,
                  sha256 TEXT NOT NULL,
                  hashed_utc TEXT NOT NULL
                );
                DELETE FROM {QuoteIdentifier(EvidenceTableName)};
                """;
            create.ExecuteNonQuery();
        }

        foreach (var h in hashes)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = $"""
                INSERT INTO {QuoteIdentifier(EvidenceTableName)}
                  (role, path, size_bytes, last_write_utc, md5, sha1, sha256, hashed_utc)
                VALUES (@role, @path, @size, @lastWrite, @md5, @sha1, @sha256, @hashed)
                """;
            insert.Parameters.AddWithValue("@role", h.Role);
            insert.Parameters.AddWithValue("@path", h.Path);
            insert.Parameters.AddWithValue("@size", h.Length);
            insert.Parameters.AddWithValue("@lastWrite", h.LastWriteUtc.ToString("O"));
            insert.Parameters.AddWithValue("@md5", h.Md5);
            insert.Parameters.AddWithValue("@sha1", h.Sha1);
            insert.Parameters.AddWithValue("@sha256", h.Sha256);
            insert.Parameters.AddWithValue("@hashed", h.HashedUtc.ToString("O"));
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public static string BuildCreateTableSql(TableSchema schema)
    {
        var columnSql = schema.Columns.Select(c =>
        {
            var parts = new List<string> { QuoteIdentifier(c.Name) };
            if (!string.IsNullOrEmpty(c.DeclaredType)) parts.Add(c.DeclaredType);
            if (c.IsRowIdAlias) parts.Add("PRIMARY KEY");
            if (c.IsNotNull) parts.Add("NOT NULL");
            if (c.IsUnique) parts.Add("UNIQUE");
            if (c.DefaultValueSql is not null) parts.Add($"DEFAULT {c.DefaultValueSql}");
            return string.Join(' ', parts);
        }).ToList();

        // Provenance columns must come before any table constraint — SQLite's grammar
        // doesn't allow a column-def to follow a table-constraint in the same list.
        columnSql.Add($"{QuoteIdentifier(PageNumberColumn)} INTEGER NOT NULL");
        columnSql.Add($"{QuoteIdentifier(CellOffsetColumn)} INTEGER NOT NULL");
        columnSql.Add($"{QuoteIdentifier(OverflowPageColumn)} INTEGER NOT NULL DEFAULT 0");

        var compositeKey = schema.Columns.Where(c => c.IsPrimaryKey && !c.IsRowIdAlias).Select(c => c.Name).ToList();
        if (compositeKey.Count > 0)
            columnSql.Add($"PRIMARY KEY ({string.Join(", ", compositeKey.Select(QuoteIdentifier))})");

        return $"CREATE TABLE {QuoteIdentifier(schema.TableName)} (\n  {string.Join(",\n  ", columnSql)}\n)";
    }

    /// <summary>
    /// Same columns as <see cref="BuildCreateTableSql"/> but without any constraints
    /// (no PRIMARY KEY, UNIQUE, NOT NULL), so recovered records with unknown or
    /// duplicate keys can always be inserted.
    /// </summary>
    public static string BuildCreateRecoveredTableSql(TableSchema schema)
    {
        var columnSql = schema.Columns.Select(c =>
        {
            var parts = new List<string> { QuoteIdentifier(c.Name) };
            if (!string.IsNullOrEmpty(c.DeclaredType)) parts.Add(c.DeclaredType);
            return string.Join(' ', parts);
        }).ToList();

        columnSql.Add($"{QuoteIdentifier(PageNumberColumn)}     INTEGER NOT NULL");
        columnSql.Add($"{QuoteIdentifier(CellOffsetColumn)}    INTEGER NOT NULL");
        columnSql.Add($"{QuoteIdentifier(OverflowPageColumn)}  INTEGER NOT NULL DEFAULT 0");
        columnSql.Add($"{QuoteIdentifier(RecoveryMethodColumn)} TEXT NOT NULL");
        columnSql.Add($"{QuoteIdentifier(WalFrameColumn)}       INTEGER");
        columnSql.Add($"{QuoteIdentifier(JournalRecordColumn)}  INTEGER");

        string tableName = RecoveredTablePrefix + schema.TableName;
        return $"CREATE TABLE {QuoteIdentifier(tableName)} (\n  {string.Join(",\n  ", columnSql)}\n)";
    }

    /// <summary>
    /// Inserts a B-tree leaf cell from a WAL frame into the live shadow table using
    /// <c>INSERT OR IGNORE</c>, so records already present from the baseline database
    /// are not duplicated.
    /// </summary>
    public static void InsertWalRecord(
        SqliteConnection connection,
        TableSchema schema,
        BTreeLeafCell cell,
        uint pageNumber,
        int cellOffset)
    {
        var columnNames  = schema.Columns.Select(c => QuoteIdentifier(c.Name)).ToList();
        var placeholders = schema.Columns.Select((_, i) => $"@p{i}").ToList();
        columnNames.Add(QuoteIdentifier(PageNumberColumn));   placeholders.Add("@p_page");
        columnNames.Add(QuoteIdentifier(CellOffsetColumn));   placeholders.Add("@p_offset");
        columnNames.Add(QuoteIdentifier(OverflowPageColumn)); placeholders.Add("@p_overflow");

        string sql = $"INSERT OR IGNORE INTO {QuoteIdentifier(schema.TableName)} " +
                     $"({string.Join(", ", columnNames)}) VALUES ({string.Join(", ", placeholders)})";

        using var command = connection.CreateCommand();
        command.CommandText = sql;

        var defaultCache = new Dictionary<string, object?>();
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            var column = schema.Columns[i];
            object value = column.IsRowIdAlias
                ? cell.RowId.Value
                : i < cell.FieldValues.Count
                    ? (object?)cell.FieldValues[i]?.Value ?? DBNull.Value
                    : EvaluateColumnDefault(connection, null, column, defaultCache) ?? DBNull.Value;
            command.Parameters.AddWithValue($"@p{i}", value);
        }

        command.Parameters.AddWithValue("@p_page",    (long)pageNumber);
        command.Parameters.AddWithValue("@p_offset",  cellOffset);
        command.Parameters.AddWithValue("@p_overflow", (long)cell.OverflowPage);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Inserts a recovered (deleted) B-tree leaf cell into the
    /// <c>_shard_recovered_{tableName}</c> table of the already-open shadow connection.
    /// Creates the table first if it does not yet exist (e.g. for sqlite_* tables that
    /// are skipped during initial shadow DB construction).
    /// </summary>
    public static void InsertRecoveredRecord(
        SqliteConnection connection,
        TableSchema schema,
        BTreeLeafCell cell,
        uint pageNumber,
        int cellOffset,
        string recoveryMethod = RecoveryMethodManual)
    {
        EnsureRecoveredTableExists(connection, schema);
        string recoveredTable = RecoveredTablePrefix + schema.TableName;

        var columnNames  = schema.Columns.Select(c => QuoteIdentifier(c.Name)).ToList();
        var placeholders = schema.Columns.Select((_, i) => $"@p{i}").ToList();
        columnNames.Add(QuoteIdentifier(PageNumberColumn));     placeholders.Add("@p_page");
        columnNames.Add(QuoteIdentifier(CellOffsetColumn));     placeholders.Add("@p_offset");
        columnNames.Add(QuoteIdentifier(OverflowPageColumn));   placeholders.Add("@p_overflow");
        columnNames.Add(QuoteIdentifier(RecoveryMethodColumn)); placeholders.Add("@p_method");

        string sql = $"INSERT INTO {QuoteIdentifier(recoveredTable)} " +
                     $"({string.Join(", ", columnNames)}) VALUES ({string.Join(", ", placeholders)})";

        using var command = connection.CreateCommand();
        command.CommandText = sql;

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            object value = schema.Columns[i].IsRowIdAlias
                ? cell.RowId.Value
                : (object?)(i < cell.FieldValues.Count ? cell.FieldValues[i]?.Value : null) ?? DBNull.Value;
            command.Parameters.AddWithValue($"@p{i}", value);
        }

        command.Parameters.AddWithValue("@p_page",    (long)pageNumber);
        command.Parameters.AddWithValue("@p_offset",  cellOffset);
        command.Parameters.AddWithValue("@p_overflow", (long)cell.OverflowPage);
        command.Parameters.AddWithValue("@p_method",  recoveryMethod);
        command.ExecuteNonQuery();
    }

    private static void CreateOverflowTable(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {QuoteIdentifier(OverflowTableName)} (
                table_name TEXT NOT NULL,
                row_id INTEGER NOT NULL,
                sequence INTEGER NOT NULL,
                page_number INTEGER NOT NULL,
                next_page_number INTEGER NOT NULL,
                payload_length INTEGER NOT NULL,
                PRIMARY KEY (table_name, row_id, sequence)
            )
            """;
        command.ExecuteNonQuery();
    }

    private static void CreatePagesTable(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {QuoteIdentifier(PagesTableName)} (
                page_number INTEGER PRIMARY KEY,
                page_type TEXT NOT NULL,
                table_name TEXT
            )
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>Records which table's B-tree a set of pages belongs to (root, interior, and leaf pages).</summary>
    public static void TagTablePages(SqliteConnection connection, string tableName, IEnumerable<uint> pageNumbers)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE {QuoteIdentifier(PagesTableName)} SET table_name = @table WHERE page_number = @page
            """;
        var tableParam = command.CreateParameter();
        tableParam.ParameterName = "@table";
        tableParam.Value = tableName;
        command.Parameters.Add(tableParam);
        var pageParam = command.CreateParameter();
        pageParam.ParameterName = "@page";
        command.Parameters.Add(pageParam);

        foreach (uint pageNumber in pageNumbers)
        {
            pageParam.Value = pageNumber;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void PopulatePagesBaseline(SqliteConnection connection, SqliteForensicDatabase database)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO {QuoteIdentifier(PagesTableName)} (page_number, page_type)
            VALUES (@page, @type)
            """;
        var pageParam = command.CreateParameter();
        pageParam.ParameterName = "@page";
        command.Parameters.Add(pageParam);
        var typeParam = command.CreateParameter();
        typeParam.ParameterName = "@type";
        command.Parameters.Add(typeParam);

        foreach (var page in database.ReadAllPages())
        {
            pageParam.Value = page.PageNumber;
            typeParam.Value = page.PageType.ToString();
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void TagFreelistPages(SqliteConnection connection, SqliteForensicDatabase database)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE {QuoteIdentifier(PagesTableName)} SET page_type = @type WHERE page_number = @page
            """;
        var pageParam = command.CreateParameter();
        pageParam.ParameterName = "@page";
        command.Parameters.Add(pageParam);
        var typeParam = command.CreateParameter();
        typeParam.ParameterName = "@type";
        command.Parameters.Add(typeParam);

        foreach (var trunk in database.ReadFreelistChain())
        {
            pageParam.Value = trunk.PageNumber;
            typeParam.Value = nameof(PageType.FreelistTrunk);
            command.ExecuteNonQuery();

            foreach (uint leafPageNumber in trunk.LeafPageNumbers)
            {
                pageParam.Value = leafPageNumber;
                typeParam.Value = nameof(PageType.FreelistLeaf);
                command.ExecuteNonQuery();
            }
        }

        transaction.Commit();
    }

    private static void InsertRows(SqliteConnection connection, TableSchema schema, IEnumerable<TableRow> rows)
    {
        using var transaction = connection.BeginTransaction();

        string insertSql = BuildInsertSql(schema);
        string overflowSql = $"""
            INSERT INTO {QuoteIdentifier(OverflowTableName)}
                (table_name, row_id, sequence, page_number, next_page_number, payload_length)
            VALUES (@table, @row_id, @sequence, @page, @next, @length)
            """;
        string pageTypeUpdateSql = $"""
            UPDATE {QuoteIdentifier(PagesTableName)} SET page_type = @type, table_name = @table WHERE page_number = @page
            """;

        var defaultCache = new Dictionary<string, object?>();
        foreach (var row in rows)
        {
            using var insertCommand = connection.CreateCommand();
            insertCommand.Transaction = transaction;
            insertCommand.CommandText = insertSql;

            for (int i = 0; i < schema.Columns.Count; i++)
            {
                var column = schema.Columns[i];
                object value = column.IsRowIdAlias
                    ? row.RowId
                    : i < row.FieldValues.Count
                        ? (object?)row.FieldValues[i]?.Value ?? DBNull.Value
                        : EvaluateColumnDefault(connection, transaction, column, defaultCache) ?? DBNull.Value;
                insertCommand.Parameters.AddWithValue($"@p{i}", value);
            }

            insertCommand.Parameters.AddWithValue("@p_page", row.PageNumber);
            insertCommand.Parameters.AddWithValue("@p_offset", row.CellOffset);
            insertCommand.Parameters.AddWithValue("@p_overflow",
                row.OverflowFragments.Count > 0 ? row.OverflowFragments[0].PageNumber : 0);

            insertCommand.ExecuteNonQuery();

            foreach (var fragment in row.OverflowFragments)
            {
                using var overflowCommand = connection.CreateCommand();
                overflowCommand.Transaction = transaction;
                overflowCommand.CommandText = overflowSql;
                overflowCommand.Parameters.AddWithValue("@table", schema.TableName);
                overflowCommand.Parameters.AddWithValue("@row_id", row.RowId);
                overflowCommand.Parameters.AddWithValue("@sequence", fragment.Sequence);
                overflowCommand.Parameters.AddWithValue("@page", fragment.PageNumber);
                overflowCommand.Parameters.AddWithValue("@next", fragment.NextPageNumber);
                overflowCommand.Parameters.AddWithValue("@length", fragment.PayloadLength);
                overflowCommand.ExecuteNonQuery();

                using var pageTypeCommand = connection.CreateCommand();
                pageTypeCommand.Transaction = transaction;
                pageTypeCommand.CommandText = pageTypeUpdateSql;
                pageTypeCommand.Parameters.AddWithValue("@type", nameof(PageType.Overflow));
                pageTypeCommand.Parameters.AddWithValue("@table", schema.TableName);
                pageTypeCommand.Parameters.AddWithValue("@page", fragment.PageNumber);
                pageTypeCommand.ExecuteNonQuery();
            }
        }

        transaction.Commit();
    }

    /// <summary>
    /// Recovers the deleted data on the table's own leaf pages, skipping copies of live rows
    /// (see <see cref="LiveRowIndex"/>).
    /// </summary>
    private static void InsertDeletedRows(
        SqliteConnection connection, TableSchema schema, uint rootPage, SqliteForensicDatabase database, RecoveryFlags flags,
        IReadOnlyCollection<TableRow> liveRows)
    {
        using var transaction = connection.BeginTransaction();
        string sql = BuildRecoveredInsertSql(schema);

        var live = LiveRowIndex.FromRows(schema, liveRows);
        void Insert(BTreeLeafCell cell, uint pageNum, string method, int? walFrame, int? journalRecord)
        {
            if (live.CopyOf(cell) is not null) return;
            InsertRecoveredCellInTransaction(connection, transaction, sql, schema, cell, pageNum, method, walFrame, journalRecord);
        }

        bool needsRecordStructure = flags.InTreeCarving || flags.FreeblockCarving;
        var recordStructure = needsRecordStructure ? RecordStructure.FromSchema(schema) : null;

        foreach (uint pageNum in database.GetTreePageNumbers(rootPage))
        {
            if (database.ReadPage(pageNum) is not TableBTreeLeafPage tlp) continue;
            int? walFrame = database.WalFrameNumberFor(pageNum);           // the page's committed WAL image, if any
            int? journalRecord = database.JournalRecordNumberFor(pageNum); // or the image a hot journal restores

            if (flags.DeletedCells)
                foreach (var cell in tlp.DeletedCells)
                    Insert(cell, pageNum, RecoveryMethodDeletedCell, walFrame, journalRecord);

            if (flags.InTreeCarving)
            {
                tlp.CarveDeletedCells(recordStructure!);
                foreach (var cell in tlp.CarvedCells)
                    Insert(cell, pageNum, RecoveryMethodCarving, walFrame, journalRecord);
            }

            if (flags.FreeblockCarving)
            {
                tlp.CarveFreeblockCells(recordStructure!);
                foreach (var cell in tlp.FreeblockCells)
                    Insert(cell, pageNum, RecoveryMethodFreeblock, walFrame, journalRecord);
            }
        }

        transaction.Commit();
    }

    /// <summary>INSERT into a table's recovered table, with parameters @p0..@pN for its columns
    /// followed by @p_page, @p_offset, @p_overflow, @p_method, @p_wal_frame and @p_journal_record.</summary>
    private static string BuildRecoveredInsertSql(TableSchema schema)
    {
        var cols = schema.Columns.Select(c => QuoteIdentifier(c.Name)).ToList();
        var phs  = schema.Columns.Select((_, i) => $"@p{i}").ToList();
        cols.Add(QuoteIdentifier(PageNumberColumn));     phs.Add("@p_page");
        cols.Add(QuoteIdentifier(CellOffsetColumn));     phs.Add("@p_offset");
        cols.Add(QuoteIdentifier(OverflowPageColumn));   phs.Add("@p_overflow");
        cols.Add(QuoteIdentifier(RecoveryMethodColumn)); phs.Add("@p_method");
        cols.Add(QuoteIdentifier(WalFrameColumn));       phs.Add("@p_wal_frame");
        cols.Add(QuoteIdentifier(JournalRecordColumn));  phs.Add("@p_journal_record");
        return $"INSERT INTO {QuoteIdentifier(RecoveredTablePrefix + schema.TableName)} " +
               $"({string.Join(", ", cols)}) VALUES ({string.Join(", ", phs)})";
    }

    /// <summary>Inserts <paramref name="cell"/> into the recovered table and returns its shadow rowid.</summary>
    private static long InsertRecoveredCellInTransaction(
        SqliteConnection connection, SqliteTransaction transaction,
        string sql, TableSchema schema, BTreeLeafCell cell, uint pageNum, string recoveryMethod, int? walFrame = null,
        int? journalRecord = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            object value = schema.Columns[i].IsRowIdAlias
                ? cell.RowId.Value
                : (object?)(i < cell.FieldValues.Count ? cell.FieldValues[i]?.Value : null) ?? DBNull.Value;
            command.Parameters.AddWithValue($"@p{i}", value);
        }

        command.Parameters.AddWithValue("@p_page",    (long)pageNum);
        command.Parameters.AddWithValue("@p_offset",  cell.PageOffset);
        command.Parameters.AddWithValue("@p_overflow", (long)cell.OverflowPage);
        command.Parameters.AddWithValue("@p_method",  recoveryMethod);
        command.Parameters.AddWithValue("@p_wal_frame", walFrame is { } f ? f : DBNull.Value);
        command.Parameters.AddWithValue("@p_journal_record", journalRecord is { } j ? j : DBNull.Value);
        command.ExecuteNonQuery();

        using var last = connection.CreateCommand();
        last.Transaction = transaction;
        last.CommandText = "SELECT last_insert_rowid()";
        return (long)last.ExecuteScalar()!;
    }

    /// <summary>
    /// Resolves the value to use for a column whose record physically has no entry for it —
    /// i.e. a row written before a later <c>ALTER TABLE ... ADD COLUMN</c> migration, per SQLite's
    /// schema-evolution semantics. Evaluates the column's DEFAULT expression via SQLite itself
    /// (so literals, keywords like CURRENT_TIMESTAMP, and expressions all resolve correctly),
    /// caching the result per column name for the lifetime of one table's insert pass. Returns
    /// null if the column has no DEFAULT, in which case the caller falls back to DBNull.Value —
    /// matching SQLite's own behavior for a defaultless column.
    /// </summary>
    private static object? EvaluateColumnDefault(
        SqliteConnection connection, SqliteTransaction? transaction, ColumnDefinition column, Dictionary<string, object?> cache)
    {
        if (column.DefaultValueSql is not { } defaultSql) return null;
        if (cache.TryGetValue(column.Name, out var cached)) return cached;

        object? result;
        using (var command = connection.CreateCommand())
        {
            if (transaction is not null) command.Transaction = transaction;
            command.CommandText = $"SELECT {defaultSql}";
            try { result = command.ExecuteScalar(); }
            catch { result = null; }
        }

        cache[column.Name] = result;
        return result;
    }

    private static string BuildInsertSql(TableSchema schema)
    {
        var columnNames = schema.Columns.Select(c => QuoteIdentifier(c.Name)).ToList();
        columnNames.Add(QuoteIdentifier(PageNumberColumn));
        columnNames.Add(QuoteIdentifier(CellOffsetColumn));
        columnNames.Add(QuoteIdentifier(OverflowPageColumn));

        var placeholders = schema.Columns.Select((_, i) => $"@p{i}").ToList();
        placeholders.Add("@p_page");
        placeholders.Add("@p_offset");
        placeholders.Add("@p_overflow");

        return $"INSERT INTO {QuoteIdentifier(schema.TableName)} ({string.Join(", ", columnNames)}) VALUES ({string.Join(", ", placeholders)})";
    }

    /// <summary>
    /// Tags the given page numbers in <c>_shard_pages</c> with <c>"{tableName} (deleted)"</c>
    /// so they appear correctly labelled in the Pages list.
    /// </summary>
    public static void TagDeletedTablePages(SqliteConnection connection, string tableName, IEnumerable<uint> pageNumbers)
    {
        TagTablePages(connection, $"{tableName} (deleted)", pageNumbers);
    }

    /// <summary>
    /// Tags the given page numbers in <c>_shard_pages</c> with <c>"{tableName} (carved)"</c>.
    /// Distinct from <see cref="TagDeletedTablePages"/>'s "(deleted)" suffix: this label means the
    /// page's table attribution was inferred purely by matching record-shaped byte content against a
    /// live table's <see cref="RecordStructure"/> (see <see cref="OrphanPageCarver"/>) — not confirmed
    /// by any b-tree pointer, deleted-cell-pointer, or sqlite_master evidence.
    /// </summary>
    public static void TagCarvedTablePages(SqliteConnection connection, string tableName, IEnumerable<uint> pageNumbers)
    {
        TagTablePages(connection, $"{tableName} (carved)", pageNumbers);
    }

    /// <summary>
    /// Persists the results of an <see cref="OrphanPageCarver.Carve"/> run into
    /// <c>_shard_recovered_{tableName}</c>, tagged <see cref="RecoveryMethodOrphanCarving"/>, and
    /// labels each carved page in <c>_shard_pages</c> via <see cref="TagCarvedTablePages"/> (joining
    /// table names if a single page's carved cells matched more than one table). Never called
    /// automatically from <see cref="Create"/> — this is an explicit, on-demand step.
    /// </summary>
    public static void PersistCarvedOrphanRecords(SqliteConnection connection, IReadOnlyList<CarvedOrphanRecord> results)
    {
        if (results.Count == 0) return;

        using (var transaction = connection.BeginTransaction())
        {
            var insertSqlByTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var schema in results.Select(r => r.Schema).DistinctBy(s => s.TableName, StringComparer.OrdinalIgnoreCase))
            {
                EnsureRecoveredTableExists(connection, schema);
                var columnNames  = schema.Columns.Select(c => QuoteIdentifier(c.Name)).ToList();
                var placeholders = schema.Columns.Select((_, i) => $"@p{i}").ToList();
                columnNames.Add(QuoteIdentifier(PageNumberColumn));     placeholders.Add("@p_page");
                columnNames.Add(QuoteIdentifier(CellOffsetColumn));     placeholders.Add("@p_offset");
                columnNames.Add(QuoteIdentifier(OverflowPageColumn));   placeholders.Add("@p_overflow");
                columnNames.Add(QuoteIdentifier(RecoveryMethodColumn)); placeholders.Add("@p_method");
                string recoveredTable = RecoveredTablePrefix + schema.TableName;
                insertSqlByTable[schema.TableName] =
                    $"INSERT INTO {QuoteIdentifier(recoveredTable)} ({string.Join(", ", columnNames)}) VALUES ({string.Join(", ", placeholders)})";
            }

            foreach (var result in results)
                InsertRecoveredCellInTransaction(
                    connection, transaction, insertSqlByTable[result.Schema.TableName],
                    result.Schema, result.Cell, result.PageNumber, RecoveryMethodOrphanCarving);

            transaction.Commit();
        }

        foreach (var pageGroup in results.GroupBy(r => r.PageNumber))
        {
            string label = string.Join(", ", pageGroup.Select(r => r.Schema.TableName).Distinct(StringComparer.OrdinalIgnoreCase));
            TagCarvedTablePages(connection, label, new[] { pageGroup.Key });
        }
    }

    /// <summary>
    /// Creates a <c>_shard_deleted_{tableName}</c> table in the shadow database and
    /// populates it with rows read directly from a dropped table's still-valid root page.
    /// Uses <c>CREATE TABLE IF NOT EXISTS</c> so it is safe to call more than once.
    /// </summary>
    public static void CreateAndPopulateDeletedTable(
        SqliteConnection connection, TableSchema schema, IEnumerable<TableRow> rows)
    {
        EnsureDeletedTableExists(connection, schema);

        string shadowTable   = DeletedTablePrefix + schema.TableName;
        string insertSql     = BuildDeletedTableInsertSql(schema, shadowTable);

        using var transaction = connection.BeginTransaction();
        foreach (var row in rows)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = insertSql;

            for (int i = 0; i < schema.Columns.Count; i++)
            {
                var col = schema.Columns[i];
                object value = col.IsRowIdAlias
                    ? row.RowId
                    : (object?)(i < row.FieldValues.Count ? row.FieldValues[i]?.Value : null) ?? DBNull.Value;
                cmd.Parameters.AddWithValue($"@p{i}", value);
            }

            cmd.Parameters.AddWithValue("@p_page",    (long)row.PageNumber);
            cmd.Parameters.AddWithValue("@p_offset",  (long)row.CellOffset);
            cmd.Parameters.AddWithValue("@p_overflow",
                (long)(row.OverflowFragments.Count > 0 ? row.OverflowFragments[0].PageNumber : 0));
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// Creates (if absent) and populates <c>_shard_deleted_{tableName}</c> with B-tree leaf
    /// cells carved directly from a freed page's raw bytes, where no live cell list exists.
    /// </summary>
    public static void AppendCarvedCellsToDeletedTable(
        SqliteConnection connection, TableSchema schema,
        IEnumerable<BTreeLeafCell> cells, uint pageNumber)
    {
        EnsureDeletedTableExists(connection, schema);

        string shadowTable = DeletedTablePrefix + schema.TableName;
        string insertSql   = BuildDeletedTableInsertSql(schema, shadowTable);

        using var transaction = connection.BeginTransaction();
        foreach (var cell in cells)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = insertSql;

            for (int i = 0; i < schema.Columns.Count; i++)
            {
                var col = schema.Columns[i];
                object value = col.IsRowIdAlias
                    ? cell.RowId.Value
                    : (object?)(i < cell.FieldValues.Count ? cell.FieldValues[i]?.Value : null) ?? DBNull.Value;
                cmd.Parameters.AddWithValue($"@p{i}", value);
            }

            cmd.Parameters.AddWithValue("@p_page",    (long)pageNumber);
            cmd.Parameters.AddWithValue("@p_offset",  cell.PageOffset);
            cmd.Parameters.AddWithValue("@p_overflow", 0L);
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void EnsureDeletedTableExists(SqliteConnection connection, TableSchema schema)
    {
        string shadowTable = DeletedTablePrefix + schema.TableName;

        var columnSql = schema.Columns.Select(c =>
        {
            var parts = new List<string> { QuoteIdentifier(c.Name) };
            if (!string.IsNullOrEmpty(c.DeclaredType)) parts.Add(c.DeclaredType);
            return string.Join(' ', parts);
        }).ToList();
        columnSql.Add($"{QuoteIdentifier(PageNumberColumn)}    INTEGER NOT NULL");
        columnSql.Add($"{QuoteIdentifier(CellOffsetColumn)}   INTEGER NOT NULL");
        columnSql.Add($"{QuoteIdentifier(OverflowPageColumn)} INTEGER NOT NULL DEFAULT 0");

        using var create = connection.CreateCommand();
        create.CommandText = $"CREATE TABLE IF NOT EXISTS {QuoteIdentifier(shadowTable)} (\n  {string.Join(",\n  ", columnSql)}\n)";
        create.ExecuteNonQuery();
    }

    private static string BuildDeletedTableInsertSql(TableSchema schema, string shadowTable)
    {
        var colNames     = schema.Columns.Select(c => QuoteIdentifier(c.Name)).ToList();
        var placeholders = schema.Columns.Select((_, i) => $"@p{i}").ToList();
        colNames.Add(QuoteIdentifier(PageNumberColumn));    placeholders.Add("@p_page");
        colNames.Add(QuoteIdentifier(CellOffsetColumn));   placeholders.Add("@p_offset");
        colNames.Add(QuoteIdentifier(OverflowPageColumn)); placeholders.Add("@p_overflow");
        return $"INSERT INTO {QuoteIdentifier(shadowTable)} ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", placeholders)})";
    }

    /// <summary>
    /// Creates the <c>_shard_recovered_{tableName}</c> table if it does not already exist.
    /// Used to lazily create recovered tables for sqlite_* tables that are skipped during
    /// initial shadow DB construction.
    /// </summary>
    private static void EnsureRecoveredTableExists(SqliteConnection connection, TableSchema schema)
    {
        string sql = BuildCreateRecoveredTableSql(schema)
            .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // A recovered table from a shadow built before the provenance columns existed
        string table = RecoveredTablePrefix + schema.TableName;
        foreach (string column in new[] { WalFrameColumn, JournalRecordColumn })
        {
            using (var info = connection.CreateCommand())
            {
                info.CommandText = $"SELECT 1 FROM pragma_table_info({QuoteLiteral(table)}) WHERE name = {QuoteLiteral(column)}";
                if (info.ExecuteScalar() is not null) continue;
            }
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE {QuoteIdentifier(table)} ADD COLUMN {QuoteIdentifier(column)} INTEGER";
            alter.ExecuteNonQuery();
        }
    }

    internal static string QuoteLiteral(string value) => $"'{value.Replace("'", "''")}'";

    /// <summary>
    /// Walks every WAL frame oldest-to-newest and inserts into the shadow database any deleted or
    /// superseded records that do not already appear in the live or recovered tables, each tagged
    /// with its frame number. That includes committed frames a later committed frame replaced — a
    /// row inserted and deleted within the WAL survives only there — as well as frames SQLite
    /// ignores (old generation, uncommitted, bad checksum, or after the point it stops reading).
    /// Live cells that are still live are skipped. With <paramref name="flags"/> (default: all on),
    /// each frame's deleted cells, unallocated space and freeblocks are searched too.
    /// Returns the number of records inserted.
    /// </summary>
    public static int InsertWalDeletedRows(
        SqliteConnection connection,
        SqliteForensicDatabase database,
        WalFile wal,
        RecoveryFlags? flags = null)
    {
        // Rows on each page's latest committed frame are live as far as SQLite is concerned, even
        // though they aren't in the database file yet — without this, an ignored frame that also
        // carries such a row (every page image carries all of its rows) would report it as deleted.
        return InsertHistoricalPageRows(connection, database, WalLeafImages(wal),
            RecoveryMethodWalFrame, RecoveryMethodWalPreviousVersion, WalCommittedPages(wal),
            flags ?? RecoveryFlags.Default);
    }

    /// <summary>
    /// The 1-based numbers of the WAL frames holding a table leaf page that
    /// <see cref="InsertWalDeletedRows"/> can't attribute to a table, so none of their records are
    /// recovered: typically a page number no table's B-tree uses in <paramref name="database"/>
    /// (e.g. the page was freed, or reused by another table) whose rowids don't identify one table.
    /// Pages of sqlite_master itself aren't included, nor is anything when the database has no
    /// user tables to assign frames to. Such frames can be assigned to a table by hand with <see cref="InsertAssignedWalFrameRows"/>.
    /// Reads <paramref name="connection"/>'s shadow database but doesn't change it.
    /// </summary>
    public static IReadOnlyList<int> FindUnmatchedWalFrames(
        SqliteConnection connection,
        SqliteForensicDatabase database,
        WalFile wal,
        RecoveryFlags? flags = null)
    {
        var images = WalLeafImages(wal).ToList();
        if (images.Count == 0) return [];

        var context = HistoryContext.Build(connection, database, WalCommittedPages(wal),
            flags ?? RecoveryFlags.Default, createRecoveredTables: false);
        if (context is null) return [];

        // sqlite_master's own pages hold the schema, not user records, and recovery doesn't attribute them
        return images
            .Where(i => i.PageNumber != 1 &&
                        !string.Equals(context.PageTableMap.GetValueOrDefault(i.PageNumber), "sqlite_master", StringComparison.OrdinalIgnoreCase))
            .Where(i => context.Match(i) is null)
            .Select(i => i.WalFrame!.Value)
            .ToList();
    }

    /// <summary>
    /// Recovers the records of the given WAL frames (1-based) into <paramref name="tableName"/>'s
    /// recovered table, as the analyst has decided the frames' pages belong to that table. Used for
    /// frames <see cref="FindUnmatchedWalFrames"/> reports, which automatic recovery skips. Records
    /// are de-duplicated exactly as automatic recovery does them — a row that's live, or already
    /// recovered, isn't added again — and tagged <see cref="RecoveryMethodWalFrameAssigned"/> (or
    /// <see cref="RecoveryMethodWalPreviousVersionAssigned"/> for an older version of a live row),
    /// so the manual attribution stays visible. Frames that don't hold a table leaf page are
    /// ignored.
    /// </summary>
    /// <remarks>Each frame's records are first checked against the table (<see cref="RecordFit"/>):
    /// a frame whose records don't fit isn't added, and is returned in
    /// <see cref="WalFrameAssignmentResult.Rejected"/> with the reason. Values of an unexpected
    /// type don't stop a frame; they're counted in <see cref="WalFrameAssignmentResult.TypeMismatches"/>.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tableName"/> isn't a user table of
    /// <paramref name="database"/> with a parseable schema.</exception>
    public static WalFrameAssignmentResult InsertAssignedWalFrameRows(
        SqliteConnection connection,
        SqliteForensicDatabase database,
        WalFile wal,
        IEnumerable<int> frameNumbers,
        string tableName,
        RecoveryFlags? flags = null)
    {
        var wanted = frameNumbers.ToHashSet();
        var images = WalLeafImages(wal).Where(i => wanted.Contains(i.WalFrame!.Value)).ToList();

        var context = HistoryContext.Build(connection, database, WalCommittedPages(wal),
            flags ?? RecoveryFlags.Default, createRecoveredTables: true);
        if (context is null || !context.AllSchemas.TryGetValue(tableName, out var table))
            throw new ArgumentException($"'{tableName}' isn't a table whose records can be recovered", nameof(tableName));

        // Only frames whose records could be the table's
        var structure = RecordStructure.FromSchema(table.Schema);
        var rejected = new List<(int Frame, string Reason)>();
        int typeMismatches = 0;
        images = images.Where(image =>
        {
            string? reason = RecordFit.CheckPage((TableBTreeLeafPage)image.Page, table.Schema, structure, out int mismatches);
            if (reason is not null)
            {
                rejected.Add((image.WalFrame!.Value, reason));
                return false;
            }
            typeMismatches += mismatches;
            return true;
        }).ToList();
        if (images.Count == 0) return new WalFrameAssignmentResult(0, rejected, typeMismatches);

        context.LoadPreviouslyAdded(RecoveryMethodWalFrameAssigned, RecoveryMethodWalPreviousVersionAssigned);
        using (var create = connection.CreateCommand())
        {
            create.CommandText = $"""
                CREATE TABLE IF NOT EXISTS {QuoteIdentifier(WalFrameAssignmentsTableName)}
                    (wal_frame INTEGER NOT NULL, table_name TEXT NOT NULL, assigned_utc TEXT NOT NULL, records_added INTEGER NOT NULL)
                """;
            create.ExecuteNonQuery();
        }

        int inserted = 0;
        string assignedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        using var transaction = connection.BeginTransaction();
        foreach (var image in images)
        {
            int added = context.InsertRows(transaction, image, table.Schema,
                RecoveryMethodWalFrameAssigned, RecoveryMethodWalPreviousVersionAssigned, assigned: true);
            inserted += added;

            using var record = connection.CreateCommand();
            record.Transaction = transaction;
            record.CommandText = $"INSERT INTO {QuoteIdentifier(WalFrameAssignmentsTableName)} VALUES (@f, @t, @u, @n)";
            record.Parameters.AddWithValue("@f", image.WalFrame!.Value);
            record.Parameters.AddWithValue("@t", table.Schema.TableName);
            record.Parameters.AddWithValue("@u", assignedUtc);
            record.Parameters.AddWithValue("@n", added);
            record.ExecuteNonQuery();
        }
        transaction.Commit();
        return new WalFrameAssignmentResult(inserted, rejected, typeMismatches);
    }

    /// <summary>What <see cref="InsertAssignedWalFrameRows"/> did: records inserted, frames not
    /// added because their records don't fit the table (with why), and how many of the added
    /// frames' record values are of a type the table's columns wouldn't hold.</summary>
    public sealed record WalFrameAssignmentResult(
        int Inserted, IReadOnlyList<(int Frame, string Reason)> Rejected, int TypeMismatches);

    /// <summary>
    /// The user tables earlier page images can be recovered into — every table with a parseable
    /// schema except sqlite_* and virtual tables — ordered by name. These are the tables
    /// <see cref="InsertAssignedWalFrameRows"/> accepts.
    /// </summary>
    public static IReadOnlyList<TableSchema> RecoverableTables(SqliteForensicDatabase database) =>
        ReadRecoverableSchemas(database)
            .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .Select(e => e.Value.Schema)
            .ToList();

    private static Dictionary<string, (TableSchema Schema, uint RootPage)> ReadRecoverableSchemas(SqliteForensicDatabase database)
    {
        var allSchemas = new Dictionary<string, (TableSchema Schema, uint RootPage)>(StringComparer.OrdinalIgnoreCase);
        foreach (var masterRow in database.ReadSqliteMaster())
        {
            if (masterRow.ObjectType != SqliteMasterObjectType.Table) continue;
            if (masterRow.Name is null || masterRow.Sql is null || masterRow.RootPage is null) continue;
            if (masterRow.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) continue;
            if (masterRow.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase)) continue;
            var schema = CreateTableParser.ExtractTableSchema(masterRow.Sql);
            if (schema is null || schema.Columns.Count == 0) continue;
            allSchemas[masterRow.Name] = (schema, masterRow.RootPage.Value);
        }
        return allSchemas;
    }

    /// <summary>
    /// The WAL frames (1-based) the analyst assigned to a table with
    /// <see cref="InsertAssignedWalFrameRows"/>, and the table(s) each was assigned to, read from
    /// the shadow database — so a reopened project still shows them.
    /// </summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<string>> ReadAssignedWalFrames(SqliteConnection connection)
    {
        var result = new Dictionary<int, List<string>>();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT DISTINCT wal_frame, table_name FROM {QuoteIdentifier(WalFrameAssignmentsTableName)} ORDER BY wal_frame, table_name";
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                int frame = (int)reader.GetInt64(0);
                if (!result.TryGetValue(frame, out var names)) result[frame] = names = [];
                names.Add(reader.GetString(1));
            }
        }
        catch (SqliteException) { /* no frames assigned yet */ }
        return result.ToDictionary(e => e.Key, e => (IReadOnlyList<string>)e.Value);
    }

    /// <summary>Every WAL frame holding a table leaf page, oldest first, as a page image tagged
    /// with its 1-based frame number.</summary>
    private static IEnumerable<PageImage> WalLeafImages(WalFile wal) =>
        wal.Frames
            .Select((f, i) => new PageImage(f.Header.PageNumber, f.Page, i + 1, null))
            .Where(i => i.Page is TableBTreeLeafPage);

    /// <summary>Each page's latest committed frame: its rows are live as far as SQLite is concerned.</summary>
    private static IEnumerable<(uint PageNumber, SqlitePage Page)> WalCommittedPages(WalFile wal) =>
        wal.CommittedFrames
            .GroupBy(f => f.Header.PageNumber)
            .Select(g => g.Last())
            .Select(f => (f.Header.PageNumber, f.Page));

    /// <summary>
    /// Recovers records from the database file's own version of every page the WAL's committed
    /// frames — or the records a hot rollback journal restores — replace. <paramref name="committed"/> is the database as SQLite sees it (the file with
    /// the WAL applied; see <see cref="SqliteForensicDatabase.OpenCommittedState"/>), and is what
    /// the shadow's live tables were built from, so a row live in the file but no longer live
    /// there — deleted by a committed WAL transaction not yet checkpointed — would otherwise be
    /// lost. Such rows are inserted as <see cref="RecoveryMethodDbFileDeletedInWal"/>, and the
    /// file's version of a row the WAL changed as <see cref="RecoveryMethodDbFilePreviousVersion"/>.
    /// Rows are compared per table by rowid, so a row that merely moved to another page isn't
    /// reported. With <paramref name="flags"/> (default: all on), those file pages' deleted cells,
    /// unallocated space and freeblocks are searched too — in-tree recovery only reads the
    /// committed version of each page.
    /// <para>When <paramref name="committed"/> is the rolled-back state of a hot journal
    /// (<see cref="SqliteForensicDatabase.OpenRolledBackState"/>) the direction is reversed: the
    /// file holds the uncommitted transaction's writes, so a row live in the file but not after
    /// rollback is inserted as <see cref="RecoveryMethodDbFileUncommitted"/>, and the file's
    /// version of a row the rollback restores as <see cref="RecoveryMethodDbFileUncommittedVersion"/>.</para>
    /// Returns the number of records inserted.
    /// </summary>
    public static int InsertSupersededFilePageRows(
        SqliteConnection connection,
        SqliteForensicDatabase committed,
        SqliteForensicDatabase file,
        RecoveryFlags? flags = null)
    {
        var pageImages = committed.OverlayPageNumbers
            .Where(p => p >= 1 && p <= file.PageCount)
            .OrderBy(p => p)
            .Select(p => new PageImage(p, file.ReadPage(p), null, null))
            .ToList();
        bool journal = committed.IncludesJournal;
        return InsertHistoricalPageRows(connection, committed, pageImages,
            journal ? RecoveryMethodDbFileUncommitted : RecoveryMethodDbFileDeletedInWal,
            journal ? RecoveryMethodDbFileUncommittedVersion : RecoveryMethodDbFilePreviousVersion,
            deletedDataFlags: flags ?? RecoveryFlags.Default);
    }

    /// <summary>
    /// Inserts records from a rollback journal's page images that are no longer in the database
    /// (<see cref="RecoveryMethodJournalPage"/>) or whose live payload has since changed
    /// (<see cref="RecoveryMethodJournalPreviousVersion"/>). Each journal record holds a page's
    /// content from before the journalled transaction modified it, so it can hold rows that
    /// transaction deleted or updated. Every record is used, not only those SQLite would play back:
    /// a stale record (checksum from an earlier transaction's nonce) or one after playback stopped
    /// is still a genuine earlier image of that page, and schema correlation rejects anything that
    /// doesn't fit. Each record is tagged with its 1-based number in the file
    /// (<see cref="JournalRecordColumn"/>). <paramref name="database"/> is what the live tables were
    /// built from: for a hot journal, ideally its rolled-back state
    /// (<see cref="SqliteForensicDatabase.OpenRolledBackState"/>), whose live rows already include
    /// those of the records SQLite would restore. With <paramref name="flags"/> (default: all on),
    /// each image's deleted cells, unallocated space and freeblocks are searched too.
    /// Returns the number of records inserted.
    /// </summary>
    public static int InsertJournalDeletedRows(
        SqliteConnection connection,
        SqliteForensicDatabase database,
        RollbackJournalFile journal,
        RecoveryFlags? flags = null)
    {
        var pageImages = journal.Segments
            .SelectMany(s => s.PageRecords)
            .Select((r, i) => (Record: r, Number: i + 1))
            .Where(x => x.Record.Status != JournalRecordStatus.InvalidPageNumber)
            .Select(x => new PageImage(x.Record.PageNumber, x.Record.Page, null, x.Number));
        return InsertHistoricalPageRows(connection, database, pageImages,
            RecoveryMethodJournalPage, RecoveryMethodJournalPreviousVersion,
            deletedDataFlags: flags ?? RecoveryFlags.Default);
    }

    /// <summary>One image of a database page to mine: from the database file, a WAL frame
    /// (<paramref name="WalFrame"/>, 1-based) or a rollback-journal record
    /// (<paramref name="JournalRecord"/>, 1-based); both null for the file.</summary>
    private readonly record struct PageImage(uint PageNumber, SqlitePage Page, int? WalFrame, int? JournalRecord);

    /// <summary>
    /// Shared by WAL and rollback-journal recovery: walks earlier images of database pages
    /// oldest-to-newest, correlates each table-leaf image to a table, and inserts records that are
    /// no longer live (<paramref name="deletedMethod"/>) or whose live payload differs
    /// (<paramref name="previousVersionMethod"/>). Skips records already in the recovered table
    /// under either method, so running it again over the same source (e.g. re-opening a saved
    /// project) doesn't duplicate rows.
    /// <para>
    /// When <paramref name="deletedDataFlags"/> is given, each image's deleted data is searched as
    /// well — deleted cells, carved unallocated space and freeblocks, gated by the same flags as
    /// in-tree recovery — and inserted under those techniques' own methods. Such records often have
    /// no usable rowid (a freeblock overwrites it), so they're de-duplicated by value: a copy of a
    /// live row, of a record already recovered, or of one seen in an earlier image is skipped, as
    /// is a record with no non-NULL values at all.
    /// </para>
    /// </summary>
    private static int InsertHistoricalPageRows(
        SqliteConnection connection,
        SqliteForensicDatabase database,
        IEnumerable<PageImage> pageImages,
        string deletedMethod,
        string previousVersionMethod,
        IEnumerable<(uint PageNumber, SqlitePage Page)>? alsoLivePages = null,
        RecoveryFlags? deletedDataFlags = null)
    {
        var leafImages = pageImages
            .Where(p => p.Page is TableBTreeLeafPage)
            .ToList();
        if (leafImages.Count == 0) return 0;

        var context = HistoryContext.Build(connection, database, alsoLivePages, deletedDataFlags, createRecoveredTables: true);
        if (context is null) return 0;

        context.LoadPreviouslyAdded(deletedMethod, previousVersionMethod);
        int inserted = 0;
        using var transaction = connection.BeginTransaction();
        foreach (var image in leafImages)
        {
            var schema = context.Match(image);
            if (schema is null) continue;
            inserted += context.InsertRows(transaction, image, schema, deletedMethod, previousVersionMethod, assigned: false);
        }
        transaction.Commit();
        return inserted;
    }

    /// <summary>
    /// What recovering rows from earlier page images needs to know, read once per pass: the
    /// tables and their schemas, their live and already-recovered rows, and the keys used to
    /// avoid recovering the same record twice. <see cref="Match"/> decides which table an image
    /// belongs to; <see cref="InsertRows"/> inserts an image's rows into that table's recovered
    /// table and keeps the keys up to date, so later images in the same pass are de-duplicated
    /// against it.
    /// </summary>
    private sealed class HistoryContext
    {
        public required SqliteConnection Connection { get; init; }
        public required SqliteForensicDatabase Database { get; init; }
        public required RecoveryFlags? DeletedDataFlags { get; init; }
        public required Dictionary<uint, string> PageTableMap { get; init; }
        public required Dictionary<string, (TableSchema Schema, uint RootPage)> AllSchemas { get; init; }
        public required HashSet<uint> FreelistPages { get; init; }
        public required Dictionary<string, HashSet<long>> LiveRowIds { get; init; }
        public required Dictionary<string, Dictionary<long, List<SqliteValue?>>> LivePayloads { get; init; }
        public required Dictionary<string, HashSet<long>> RecoveredRowIds { get; init; }
        public required Dictionary<string, LiveRowIndex> LiveRows { get; init; }
        public required Dictionary<string, HashSet<string>> RecoveredValueKeys { get; init; }
        public required Dictionary<string, Dictionary<string, List<long>>> PartialCopies { get; init; }
        public required Dictionary<string, HashSet<(long RowId, string Key)>> RecoveredVersions { get; init; }
        public required Dictionary<string, RecordStructure> RecordStructures { get; init; }
        public required Dictionary<string, string> InsertSql { get; init; }

        // Rowids a source (identified by its pair of methods) has already inserted, per table
        private readonly Dictionary<(string Table, string Deleted, string Previous), HashSet<long>> _previouslyAdded = new();

        /// <summary>Null when the database has no user tables whose schema can be parsed.</summary>
        public static HistoryContext? Build(
            SqliteConnection connection,
            SqliteForensicDatabase database,
            IEnumerable<(uint PageNumber, SqlitePage Page)>? alsoLivePages,
            RecoveryFlags? deletedDataFlags,
            bool createRecoveredTables)
        {
            var pageTableMap = database.BuildPageTableMap();
            var allSchemas = ReadRecoverableSchemas(database);
            if (allSchemas.Count == 0) return null;

            // Pre-compute freelist page numbers for correlation
            var freelistPages = new HashSet<uint>();
            try
            {
                foreach (var trunk in database.ReadFreelistChain())
                {
                    freelistPages.Add(trunk.PageNumber);
                    foreach (uint leaf in trunk.LeafPageNumbers)
                        freelistPages.Add(leaf);
                }
            }
            catch { }

            // Build per-table: live rowid sets and current field-value snapshots
            var liveRowIds   = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var livePayloads = new Dictionary<string, Dictionary<long, List<SqliteValue?>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tableName, (schema, rootPage)) in allSchemas)
            {
                var ids      = new HashSet<long>();
                var payloads = new Dictionary<long, List<SqliteValue?>>();
                foreach (var row in database.ReadTableRows(rootPage))
                {
                    ids.Add(row.RowId);
                    payloads[row.RowId] = row.FieldValues;
                }
                liveRowIds[tableName]   = ids;
                livePayloads[tableName] = payloads;
            }

            // Newer live versions of pages the database file is behind on (a WAL's committed frames):
            // their rows count as live too, with their values taking precedence as the newer version.
            foreach (var (pageNum, page) in alsoLivePages ?? [])
            {
                if (page is not TableBTreeLeafPage livePage) continue;
                if (!pageTableMap.TryGetValue(pageNum, out var tableName)) continue;
                if (!liveRowIds.TryGetValue(tableName, out var ids)) continue;
                foreach (var cell in livePage.Cells)
                {
                    ids.Add(cell.RowId.Value);
                    livePayloads[tableName][cell.RowId.Value] = cell.FieldValues;
                }
            }

            // Build per-table: already-recovered rowid sets from the shadow DB
            var recoveredRowIds = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tableName, (schema, _)) in allSchemas)
                recoveredRowIds[tableName] = GetRecoveredRowIdsFromShadow(connection, schema);

            // Ensure recovered tables exist for every schema before opening a transaction
            if (createRecoveredTables)
                foreach (var (_, (schema, _)) in allSchemas)
                    EnsureRecoveredTableExists(connection, schema);

            // Value-based de-duplication for deleted data (see remarks): values of live rows, and of
            // every record already recovered, per table.
            // Rowid-less recovered copies (keyed by values) are kept as their shadow rowids, so a complete
            // copy of the same record found later replaces them rather than sitting beside them.
            var liveRowIndexes     = new Dictionary<string, LiveRowIndex>(StringComparer.OrdinalIgnoreCase);
            var recoveredValueKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var partialCopies      = new Dictionary<string, Dictionary<string, List<long>>>(StringComparer.OrdinalIgnoreCase);
            var recoveredVersions  = new Dictionary<string, HashSet<(long RowId, string Key)>>(StringComparer.OrdinalIgnoreCase);
            var recordStructures   = new Dictionary<string, RecordStructure>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tableName, (schema, _)) in allSchemas)
            {
                liveRowIndexes[tableName] = new LiveRowIndex(schema, livePayloads[tableName]);
                (recoveredValueKeys[tableName], partialCopies[tableName], recoveredVersions[tableName]) = GetRecoveredValueKeysFromShadow(connection, schema);
                if (deletedDataFlags is not null)
                    recordStructures[tableName] = RecordStructure.FromSchema(schema);
            }

            return new HistoryContext
            {
                Connection         = connection,
                Database           = database,
                DeletedDataFlags   = deletedDataFlags,
                PageTableMap       = pageTableMap,
                AllSchemas         = allSchemas,
                FreelistPages      = freelistPages,
                LiveRowIds         = liveRowIds,
                LivePayloads       = livePayloads,
                RecoveredRowIds    = recoveredRowIds,
                LiveRows           = liveRowIndexes,
                RecoveredValueKeys = recoveredValueKeys,
                PartialCopies      = partialCopies,
                RecoveredVersions  = recoveredVersions,
                RecordStructures   = recordStructures,
                InsertSql          = allSchemas.ToDictionary(
                    e => e.Key, e => BuildRecoveredInsertSql(e.Value.Schema), StringComparer.OrdinalIgnoreCase),
            };
        }

        /// <summary>The table automatic recovery attributes a table-leaf image to, or null if it
        /// can't tell (see <see cref="CorrelatePageImageToSchema"/>).</summary>
        public TableSchema? Match(PageImage image)
        {
            var imagePage = (TableBTreeLeafPage)image.Page;
            var schema = CorrelatePageImageToSchema(
                imagePage, image.PageNumber, Database, PageTableMap, AllSchemas,
                LiveRowIds, RecoveredRowIds, FreelistPages);
            // An image with no live cells can't be matched by rowid; for deleted data, fall back to
            // the table that owns the page now.
            if (schema is null && DeletedDataFlags is not null && imagePage.Cells.Count == 0 &&
                PageTableMap.TryGetValue(image.PageNumber, out var ownerName) && AllSchemas.TryGetValue(ownerName, out var owner))
                schema = owner.Schema;
            return schema;
        }

        /// <summary>
        /// Inserts <paramref name="image"/>'s records that aren't live or already recovered into
        /// <paramref name="schema"/>'s recovered table: its cells as <paramref name="deletedMethod"/>
        /// or <paramref name="previousVersionMethod"/>, then (with <see cref="DeletedDataFlags"/>)
        /// its deleted data under each technique's own method — or, when the table was
        /// <paramref name="assigned"/> by the analyst rather than matched, under
        /// <paramref name="deletedMethod"/> too, since that attribution is what the method records.
        /// Returns the number inserted.
        /// </summary>
        public int InsertRows(SqliteTransaction transaction, PageImage image, TableSchema schema,
            string deletedMethod, string previousVersionMethod, bool assigned)
        {
            var (pageNum, page, walFrame, journalRecord) = image;
            var imagePage = (TableBTreeLeafPage)page;
            var connection = Connection;
            string tableName = schema.TableName;
            var knownLive      = LiveRowIds.GetValueOrDefault(tableName)      ?? [];
            var knownRecovered = RecoveredRowIds.GetValueOrDefault(tableName) ?? [];
            var knownPayloads  = LivePayloads.GetValueOrDefault(tableName)    ?? [];

            // Rowids this source has already inserted (oldest version wins)
            var addedSet = PreviouslyAdded(schema, deletedMethod, previousVersionMethod);

            string insertSql = InsertSql[tableName];
            int inserted = 0;

            foreach (var cell in imagePage.Cells)
            {
                long rowId = cell.RowId.Value;
                if (addedSet.Contains(rowId)) continue;

                if (!knownLive.Contains(rowId) && !knownRecovered.Contains(rowId))
                {
                    // Stage 2: record deleted before the current DB version
                    ReplacePartialCopies(connection, transaction, schema, PartialCopies[tableName], ValueKey(schema, cell.FieldValues));
                    InsertRecoveredCellInTransaction(connection, transaction, insertSql, schema, cell, pageNum, deletedMethod, walFrame, journalRecord);
                    addedSet.Add(rowId);
                    RecoveredValueKeys[tableName].Add(ValueKey(schema, cell.FieldValues));
                    inserted++;
                }
                else if (knownLive.Contains(rowId) && knownPayloads.TryGetValue(rowId, out var livePayload))
                {
                    // Stage 3: record still exists but payload has changed — keep the older version,
                    // unless another pass already recovered this same version (e.g. from the file
                    // as well as from a WAL frame that still held it)
                    if (FieldsDiffer(cell.FieldValues, livePayload) &&
                        !RecoveredVersions[tableName].Contains((rowId, ValueKey(schema, cell.FieldValues))))
                    {
                        ReplacePartialCopies(connection, transaction, schema, PartialCopies[tableName], ValueKey(schema, cell.FieldValues));
                        InsertRecoveredCellInTransaction(connection, transaction, insertSql, schema, cell, pageNum, previousVersionMethod, walFrame, journalRecord);
                        RecoveredVersions[tableName].Add((rowId, ValueKey(schema, cell.FieldValues)));
                        addedSet.Add(rowId);
                        RecoveredValueKeys[tableName].Add(ValueKey(schema, cell.FieldValues));
                        inserted++;
                    }
                }
            }

            if (DeletedDataFlags is null) return inserted;

            // Deleted data inside the image: the same three techniques as in-tree recovery
            var recordStructure = RecordStructures[tableName];
            var candidates = new List<(BTreeLeafCell Cell, string Method)>();
            if (DeletedDataFlags.DeletedCells)
                candidates.AddRange(imagePage.DeletedCells.Select(c => (c, RecoveryMethodDeletedCell)));
            if (DeletedDataFlags.InTreeCarving)
            {
                imagePage.CarveDeletedCells(recordStructure);
                candidates.AddRange(imagePage.CarvedCells.Select(c => (c, RecoveryMethodCarving)));
            }
            if (DeletedDataFlags.FreeblockCarving)
            {
                imagePage.CarveFreeblockCells(recordStructure);
                candidates.AddRange(imagePage.FreeblockCells.Select(c => (c, RecoveryMethodFreeblock)));
            }

            var liveRows = LiveRows[tableName];
            var seenKeys = RecoveredValueKeys[tableName];
            foreach (var (cell, technique) in candidates)
            {
                if (cell.FieldValues.All(v => v?.Value is null)) continue;   // nothing left to recover
                string key = ValueKey(schema, cell.FieldValues);
                long rowId = cell.RowId.Value;

                if (liveRows.CopyOf(cell, key) is not null) continue;
                // Already recovered, from this image or an earlier one, or by in-tree recovery —
                // unless this copy kept its rowid and the earlier ones didn't
                bool replacesPartial = rowId > 0 && PartialCopies[tableName].ContainsKey(key);
                if (!seenKeys.Add(key) && !replacesPartial) continue;
                if (replacesPartial)
                    ReplacePartialCopies(connection, transaction, schema, PartialCopies[tableName], key);

                string method = assigned ? deletedMethod : technique;
                long shadowRowId = InsertRecoveredCellInTransaction(connection, transaction, insertSql, schema, cell, pageNum, method, walFrame, journalRecord);
                if (rowId <= 0)
                {
                    if (!PartialCopies[tableName].TryGetValue(key, out var ids))
                        PartialCopies[tableName][key] = ids = [];
                    ids.Add(shadowRowId);
                }
                inserted++;
            }
            return inserted;
        }

        /// <summary>Reads, for every table, the rowids a source recovering under these two methods
        /// has already inserted (e.g. on an earlier run). Call before opening the transaction
        /// <see cref="InsertRows"/> uses, as it reads the shadow database outside it.</summary>
        public void LoadPreviouslyAdded(string deletedMethod, string previousVersionMethod)
        {
            foreach (var (_, (schema, _)) in AllSchemas)
            {
                var key = (schema.TableName.ToLowerInvariant(), deletedMethod, previousVersionMethod);
                if (!_previouslyAdded.ContainsKey(key))
                    _previouslyAdded[key] = GetRecoveredRowIdsFromShadow(Connection, schema, deletedMethod, previousVersionMethod);
            }
        }

        private HashSet<long> PreviouslyAdded(TableSchema schema, string deletedMethod, string previousVersionMethod) =>
            _previouslyAdded.TryGetValue((schema.TableName.ToLowerInvariant(), deletedMethod, previousVersionMethod), out var set)
                ? set
                : throw new InvalidOperationException($"{nameof(LoadPreviouslyAdded)} wasn't called for {deletedMethod}/{previousVersionMethod}");
    }

    /// <summary>
    /// A record's values as one comparable string, skipping the rowid-alias column (its value is the
    /// rowid, which deleted data often no longer has). Values are compared as text, so a value that
    /// round-trips through a shadow column's type affinity (e.g. 5 stored in a TEXT column as '5')
    /// still matches.
    /// </summary>
    internal static string ValueKey(TableSchema schema, IReadOnlyList<SqliteValue?> fieldValues) =>
        ValueKey(schema, i => i < fieldValues.Count ? fieldValues[i]?.Value : null);

    internal static string ValueKey(TableSchema schema, Func<int, object?> valueAt)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (schema.Columns[i].IsRowIdAlias) continue;
            object? v = valueAt(i);
            sb.Append(v switch
            {
                null or DBNull => "\u0001",
                byte[] bytes   => "x" + Convert.ToHexString(bytes),
                _              => "v" + Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
            });
            sb.Append('\u001f');
        }
        return sb.ToString();
    }

    /// <summary>
    /// <see cref="ValueKey(TableSchema, IReadOnlyList{SqliteValue?})"/> of every row already in the
    /// table's recovered table, plus — for rows recovered without a rowid (no rowid-alias column, or
    /// its value NULL or not positive) — their shadow rowids by key, so a complete copy can replace them.
    /// </summary>
    private static (HashSet<string> Keys, Dictionary<string, List<long>> Partials, HashSet<(long RowId, string Key)> Versions)
        GetRecoveredValueKeysFromShadow(SqliteConnection connection, TableSchema schema)
    {
        var keys = new HashSet<string>();
        var partials = new Dictionary<string, List<long>>();
        var versions = new HashSet<(long RowId, string Key)>();
        int aliasIndex = schema.Columns.FindIndex(c => c.IsRowIdAlias);
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT {string.Join(", ", schema.Columns.Select(c => QuoteIdentifier(c.Name)))}, rowid " +
                              $"FROM {QuoteIdentifier(RecoveredTablePrefix + schema.TableName)}";
            using var reader = cmd.ExecuteReader();
            int shadowRowIdOrdinal = schema.Columns.Count;
            while (reader.Read())
            {
                string key = ValueKey(schema, i => reader.IsDBNull(i) ? null : reader.GetValue(i));
                keys.Add(key);
                if (aliasIndex >= 0 && !reader.IsDBNull(aliasIndex) && reader.GetValue(aliasIndex) is long id && id > 0)
                {
                    versions.Add((id, key));
                    continue;
                }
                if (!partials.TryGetValue(key, out var ids)) partials[key] = ids = [];
                ids.Add(reader.GetInt64(shadowRowIdOrdinal));
            }
        }
        catch (SqliteException) { /* table may not exist yet */ }
        return (keys, partials, versions);
    }

    /// <summary>Deletes recovered rows that are rowid-less copies of the record with <paramref name="key"/>,
    /// about to be replaced by a complete copy.</summary>
    private static void ReplacePartialCopies(SqliteConnection connection, SqliteTransaction transaction,
        TableSchema schema, Dictionary<string, List<long>> partials, string key)
    {
        if (!partials.Remove(key, out var ids)) return;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"DELETE FROM {QuoteIdentifier(RecoveredTablePrefix + schema.TableName)} " +
                          $"WHERE rowid IN ({string.Join(", ", ids)})";
        cmd.ExecuteNonQuery();
    }

    private static TableSchema? CorrelatePageImageToSchema(
        TableBTreeLeafPage framePage,
        uint pageNum,
        SqliteForensicDatabase database,
        Dictionary<uint, string> pageTableMap,
        Dictionary<string, (TableSchema Schema, uint RootPage)> allSchemas,
        Dictionary<string, HashSet<long>> liveRowIds,
        Dictionary<string, HashSet<long>> recoveredRowIds,
        HashSet<uint> freelistPages)
    {
        var frameRowIds = framePage.Cells.Select(c => c.RowId.Value).ToHashSet();
        if (frameRowIds.Count == 0) return null;

        if (pageNum <= database.PageCount)
        {
            SqlitePage currentPage;
            try { currentPage = database.ReadPage(pageNum); }
            catch { return null; }

            if (currentPage is TableBTreeLeafPage currentLeaf)
            {
                if (!pageTableMap.TryGetValue(pageNum, out var tableName)) return null;
                if (!allSchemas.TryGetValue(tableName, out var entry)) return null;

                // Validate correlation: at least one frame rowid must appear in live or recovered records
                var knownIds = new HashSet<long>(currentLeaf.Cells.Select(c => c.RowId.Value));
                knownIds.UnionWith(liveRowIds.GetValueOrDefault(tableName) ?? []);
                knownIds.UnionWith(recoveredRowIds.GetValueOrDefault(tableName) ?? []);
                return frameRowIds.Any(id => knownIds.Contains(id)) ? entry.Schema : null;
            }

            if (freelistPages.Contains(pageNum))
            {
                // Page freed — match against all tables' known rowids; accept if exactly one table matches
                TableSchema? matched = null;
                foreach (var (tableName, (schema, _)) in allSchemas)
                {
                    var live      = liveRowIds.GetValueOrDefault(tableName)      ?? [];
                    var recovered = recoveredRowIds.GetValueOrDefault(tableName) ?? [];
                    if (frameRowIds.Any(id => live.Contains(id) || recovered.Contains(id)))
                    {
                        if (matched is not null) return null; // Ambiguous
                        matched = schema;
                    }
                }
                return matched;
            }

            // Interior, index, overflow, or other non-leaf type → skip
            return null;
        }

        // Page number beyond current DB page count (e.g., database was VACUUMed)
        // Accept only if exactly one known schema matches every cell's column count
        var candidates = allSchemas.Values
            .Where(e => framePage.Cells.All(c => CellMatchesSchema(c, e.Schema)))
            .Select(e => e.Schema)
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>A record has one field per column — including the rowid alias, whose slot SQLite
    /// fills with NULL — and fits <see cref="RecordFit"/>'s checks.</summary>
    private static bool CellMatchesSchema(BTreeLeafCell cell, TableSchema schema) =>
        cell.HeaderEntries.Count == schema.Columns.Count &&
        RecordFit.Check(cell, schema, RecordStructure.FromSchema(schema), out _) is null;

    internal static bool FieldsDiffer(List<SqliteValue?> frameFields, List<SqliteValue?> liveFields)
    {
        if (frameFields.Count != liveFields.Count) return true;
        for (int i = 0; i < frameFields.Count; i++)
        {
            var fv = frameFields[i];
            var lv = liveFields[i];
            if (fv is null && lv is null) continue;
            if (fv is null || lv is null) return true;
            if (!fv.Equals(lv)) return true;
        }
        return false;
    }

    /// <summary>Rowids already in the table's recovered table — restricted to rows recovered by one
    /// of <paramref name="methods"/> when any are given.</summary>
    private static HashSet<long> GetRecoveredRowIdsFromShadow(SqliteConnection connection, TableSchema schema, params string[] methods)
    {
        var ids = new HashSet<long>();
        var rowIdCol = schema.Columns.FirstOrDefault(c => c.IsRowIdAlias);
        if (rowIdCol is null) return ids; // No rowid alias — can't retrieve rowids

        string recoveredTable = RecoveredTablePrefix + schema.TableName;
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT {QuoteIdentifier(rowIdCol.Name)} FROM {QuoteIdentifier(recoveredTable)} WHERE {QuoteIdentifier(rowIdCol.Name)} IS NOT NULL";
            if (methods.Length > 0)
            {
                var placeholders = methods.Select((_, i) => $"@m{i}").ToList();
                cmd.CommandText += $" AND {QuoteIdentifier(RecoveryMethodColumn)} IN ({string.Join(", ", placeholders)})";
                for (int i = 0; i < methods.Length; i++)
                    cmd.Parameters.AddWithValue(placeholders[i], methods[i]);
            }
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) ids.Add(reader.GetInt64(0));
        }
        catch { /* table may not exist for this schema */ }

        return ids;
    }

    internal static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
