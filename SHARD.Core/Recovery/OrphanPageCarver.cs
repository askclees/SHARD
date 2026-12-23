using SHARD.Core.Analysis;
using SHARD.Core.Enums;
using SHARD.Core.Pages;
using SHARD.Core.Records;
using SHARD.Core.Schema;

namespace SHARD.Core.Recovery;

/// <summary>How strictly a candidate table's columns must match observed byte content.</summary>
public enum CarveMode
{
    /// <summary>Match on schema-declared affinity only (today's <see cref="RecordStructure.FromSchema"/> behavior).</summary>
    Loose,

    /// <summary>Narrow every candidate to the (kind, content-length) pairs actually observed in that table's live rows (<see cref="RecordStructure.Tighten"/>).</summary>
    Tight,
}

/// <summary>A B-tree leaf cell carved from a page with no known owning table, attributed to one by content matching.</summary>
public readonly record struct CarvedOrphanRecord(TableSchema Schema, BTreeLeafCell Cell, uint PageNumber);

/// <summary>
/// One page <see cref="OrphanPageCarver.Carve"/> scanned: how many records it carved there, and how
/// many of the page's non-zero bytes those records and the page's own structure leave unexplained.
/// <see cref="PageType"/> is <see cref="Enums.PageType.FreelistTrunk"/> for a trunk found through the
/// freelist, which reading the page alone can't recognise.
/// </summary>
public readonly record struct OrphanPageResidual(uint PageNumber, PageType PageType, int CarvedRecords, ResidualCount Count);

/// <summary>
/// Explicit, user-triggered scan of pages that <see cref="SqliteForensicDatabase.GetUnclaimedPageNumbers"/>
/// reports as having no known owning table, trying every candidate live table's <see cref="RecordStructure"/>
/// against each page's raw bytes. This never runs automatically as part of building a shadow database —
/// callers (the CLI's <c>carve</c> command, or a UI command) invoke it explicitly. Read-only: it never
/// writes to a shadow database itself.
/// </summary>
/// <remarks>Persisting results into a shadow database is a separate, explicit step — see <c>ShadowDatabaseBuilder.PersistCarvedOrphanRecords</c> in <c>SHARD.Core.Shadow</c>.</remarks>
public static class OrphanPageCarver
{
    /// <summary>
    /// Builds one carving candidate per live table in <paramref name="database"/>, using the same
    /// exclusions <see cref="Shadow.ShadowDatabaseBuilder.Create"/> applies (skip sqlite_* tables,
    /// virtual tables, and any table whose CREATE TABLE SQL can't be parsed), optionally restricted
    /// to <paramref name="tableFilter"/> (case-insensitive table names).
    /// </summary>
    public static IReadOnlyList<(TableSchema Schema, RecordStructure Structure)> BuildCandidates(
        SqliteForensicDatabase database, CarveMode mode, IEnumerable<string>? tableFilter = null)
    {
        HashSet<string>? filter = tableFilter is null
            ? null
            : new HashSet<string>(tableFilter, StringComparer.OrdinalIgnoreCase);

        var candidates = new List<(TableSchema Schema, RecordStructure Structure)>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in database.ReadSqliteMaster())
        {
            if (row.ObjectType != SqliteMasterObjectType.Table) continue;
            if (row.Sql is null || row.RootPage is null) continue;
            if (row.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) continue;
            if (row.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase)) continue;
            if (filter is not null && !filter.Contains(row.Name)) continue;

            var schema = CreateTableParser.ExtractTableSchema(row.Sql);
            if (schema is null || schema.Columns.Count == 0) continue;

            var structure = mode == CarveMode.Tight
                ? RecordStructure.Tighten(schema, database.ReadTableRows(row.RootPage.Value))
                : RecordStructure.FromSchema(schema);

            candidates.Add((schema, structure));
            seenNames.Add(row.Name);
        }

        // Dropped tables: a non-root leaf page belonging to a dropped table's b-tree has no
        // sqlite_master trace of its own (only the table's root page, if recovered, does) — content
        // matching against its schema is often the only way such pages are ever recovered. Skip any
        // name a live table already claims (live wins — more likely current/correct).
        try
        {
            foreach (var deleted in database.ReadDeletedSqliteMaster())
            {
                if (deleted.Row.ObjectType != SqliteMasterObjectType.Table) continue;
                if (deleted.Row.Sql is null) continue;
                if (!seenNames.Add(deleted.Row.Name)) continue; // already live, or already added from another deleted-master hit
                if (filter is not null && !filter.Contains(deleted.Row.Name)) continue;

                var schema = CreateTableParser.ExtractTableSchema(deleted.Row.Sql);
                if (schema is null || schema.Columns.Count == 0) continue;

                RecordStructure structure = RecordStructure.FromSchema(schema);
                if (mode == CarveMode.Tight && deleted.RootPageStatus == RootPageStatus.Valid && deleted.Row.RootPage is not null)
                {
                    try
                    {
                        structure = RecordStructure.Tighten(schema, database.ReadTableRows(deleted.Row.RootPage.Value));
                    }
                    catch { /* root page not actually walkable — fall back to loose for this candidate */ }
                }

                candidates.Add((schema, structure));
            }
        }
        catch { /* dropped-table detection is a forensic aid, not required for correctness */ }

        return candidates;
    }

    /// <summary>
    /// Scans every page <see cref="SqliteForensicDatabase.GetUnclaimedPageNumbers"/> reports against
    /// all of <paramref name="candidates"/>, returning every uniquely-matched record found. Does not
    /// write to any database — callers persist the results themselves.
    /// </summary>
    public static IReadOnlyList<CarvedOrphanRecord> Carve(
        SqliteForensicDatabase database,
        IReadOnlyList<(TableSchema Schema, RecordStructure Structure)> candidates,
        out int ambiguousSkipped)
    {
        ambiguousSkipped = 0;
        var results = new List<CarvedOrphanRecord>();
        if (candidates.Count == 0) return results;

        var candidateTuples = candidates
            .Select(c => (c.Schema.TableName, c.Structure))
            .ToList();
        var schemaByName = candidates
            .GroupBy(c => c.Schema.TableName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Schema, StringComparer.OrdinalIgnoreCase);

        int reserved = database.Header.ReservedBytesPerPage;

        foreach (uint pageNumber in database.GetUnclaimedPageNumbers())
        {
            SqlitePage page;
            try { page = database.ReadPage(pageNumber); }
            catch { continue; }

            ReadOnlySpan<byte> scanArea = reserved > 0 && reserved < page.Data.Length
                ? page.Data.AsSpan(0, page.Data.Length - reserved)
                : page.Data;

            var matches = DeletedRecordParser.CarveRawBytesAnySchema(
                scanArea, database.Header.TextEncoding, candidateTuples, out int pageAmbiguous);
            ambiguousSkipped += pageAmbiguous;

            foreach (var (tableName, cell) in matches)
                results.Add(new CarvedOrphanRecord(schemaByName[tableName], cell, pageNumber));
        }

        return results;
    }

    /// <summary>
    /// For each page <see cref="Carve"/> scans that holds any non-zero data, the bytes
    /// <paramref name="results"/> (from that scan) leave unexplained. The whole page is counted,
    /// as the carver scans the whole page; see <see cref="ResidualBytes.ForWholePage"/>. Freelist
    /// trunk pages are read as trunks, so their header and leaf list count as explained.
    /// </summary>
    public static IReadOnlyList<OrphanPageResidual> Residuals(
        SqliteForensicDatabase database, IReadOnlyList<CarvedOrphanRecord> results)
    {
        var cellsByPage = results.GroupBy(r => r.PageNumber)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Cell).ToList());
        int reserved = database.Header.ReservedBytesPerPage;
        var trunks = ReadFreelistTrunks(database);
        var residuals = new List<OrphanPageResidual>();

        foreach (uint pageNumber in database.GetUnclaimedPageNumbers())
        {
            SqlitePage page;
            try { page = database.ReadPage(pageNumber); }
            catch { continue; }

            var cells = cellsByPage.TryGetValue(pageNumber, out var c) ? c : [];
            var count = WholePageResidual(page, reserved, cells, trunks);
            if (count.NonZeroBytes > 0)
                residuals.Add(new OrphanPageResidual(pageNumber,
                    trunks.ContainsKey(pageNumber) ? PageType.FreelistTrunk : page.PageType, cells.Count, count));
        }

        return residuals;
    }

    /// <summary>
    /// The database's freelist trunk pages by page number. A trunk has no type byte, so reading
    /// the page alone can't recognise one; the freelist chain can. Empty if the chain can't be read.
    /// </summary>
    public static IReadOnlyDictionary<uint, FreelistTrunkPage> ReadFreelistTrunks(SqliteForensicDatabase database)
    {
        var trunks = new Dictionary<uint, FreelistTrunkPage>();
        try
        {
            foreach (var trunk in database.ReadFreelistChain()) trunks.TryAdd(trunk.PageNumber, trunk);
        }
        catch { /* a damaged freelist: its pages are counted as ordinary pages */ }
        return trunks;
    }

    /// <summary>
    /// <see cref="ResidualBytes.ForWholePage"/> for a page the carver scans, reading it as a freelist
    /// trunk if it is one (see <see cref="ReadFreelistTrunks"/>) so its header and leaf list count
    /// as explained.
    /// </summary>
    public static ResidualCount WholePageResidual(SqlitePage page, int reservedBytes, IEnumerable<BTreeLeafCell> cells,
        IReadOnlyDictionary<uint, FreelistTrunkPage> trunks) =>
        ResidualBytes.ForWholePage(trunks.TryGetValue(page.PageNumber, out var trunk) ? trunk : page, reservedBytes, cells);

    /// <summary><see cref="FreeSpace.CountWholePage"/> for a page the carver scans, reading it as a
    /// freelist trunk when <paramref name="trunks"/> says it is one.</summary>
    public static SpaceCount WholePageSpace(SqlitePage page, int reservedBytes, IEnumerable<BTreeLeafCell> cells,
        IReadOnlyDictionary<uint, FreelistTrunkPage> trunks) =>
        FreeSpace.CountWholePage(trunks.TryGetValue(page.PageNumber, out var trunk) ? trunk : page, reservedBytes, cells);
}
