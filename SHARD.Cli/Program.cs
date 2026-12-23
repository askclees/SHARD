using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SHARD.Core;
using SHARD.Core.Enums;
using SHARD.Core.Integrity;
using SHARD.Core.Pages;
using SHARD.Core.Recovery;
using SHARD.Core.Schema;

var Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented              = true,
    DefaultIgnoreCondition     = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy       = JsonNamingPolicy.CamelCase,
};

// ── Top-level dispatch ────────────────────────────────────────────────────────

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

string? outputPath = null;
string  format     = "json";
var     positional = new List<string>();

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-o" or "--output":
            if (++i >= args.Length) Die("--output requires a value.");
            outputPath = args[i];
            break;
        case "-f" or "--format":
            if (++i >= args.Length) Die("--format requires a value.");
            format = args[i].ToLowerInvariant();
            if (format is not ("json" or "text")) Die($"Unknown format '{format}'. Use 'json' or 'text'.");
            break;
        case "-h" or "--help":
            PrintHelp();
            return 0;
        default:
            positional.Add(args[i]);
            break;
    }
}

if (positional.Count == 0) { PrintHelp(); return 0; }

string command = positional[0];

try
{
    return command switch
    {
        "rows"    => RunRows(positional, outputPath, format),
        "deleted" => RunDeleted(positional, outputPath, format),
        "schema"  => RunSchema(positional, outputPath, format),
        "pages"   => RunPages(positional, outputPath, format),
        "header"  => RunHeader(positional, outputPath, format),
        "carve"   => RunCarve(positional, outputPath, format),
        "hash"    => RunHash(positional, outputPath, format),
        "residual" => RunResidual(positional, outputPath, format),
        _         => Die($"Unknown command '{command}'. Run 'shard-cli --help' for usage."),
    };
}
catch (InvalidDataException ex)
{
    // OpenDb already catches failures from SqliteForensicDatabase.Open() itself; this catches
    // the same class of corrupted-evidence error surfacing later, e.g. from ReadSqliteMaster()
    // when page 1's header is intact but its content isn't a valid table B-tree page.
    return Die($"Not a valid SQLite file: {ex.Message}");
}
catch (Exception ex)
{
    return Die($"Unexpected error: {ex.Message}");
}

// ── rows ─────────────────────────────────────────────────────────────────────

int RunRows(List<string> pos, string? outPath, string fmt)
{
    if (pos.Count < 3) Die("Usage: shard-cli rows <db-file> <table>");
    string dbPath    = pos[1];
    string tableName = pos[2];

    using var db = OpenDb(dbPath);
    var master = db.ReadSqliteMaster()
        .FirstOrDefault(r => r.ObjectType == SqliteMasterObjectType.Table
                          && string.Equals(r.Name, tableName, StringComparison.OrdinalIgnoreCase));
    if (master is null) Die($"Table '{tableName}' not found in '{dbPath}'.");

    var schema  = db.GetTableSchema(tableName);
    var columns = BuildColumnNames(schema);
    var rows    = db.ReadTableRows(master!.RootPage!.Value).ToList();

    var doc = new
    {
        table   = tableName,
        columns,
        count   = rows.Count,
        rows    = rows.Select(r => RowToDict(r.FieldValues, r.RowId, r.PageNumber, r.CellOffset, columns, schema)),
    };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Table: {tableName}  ({d.count} rows)");
        foreach (var r in (IEnumerable<object>)d.rows)
            sb.AppendLine(JsonSerializer.Serialize(r));
        return sb.ToString();
    });
    return 0;
}

// ── deleted ───────────────────────────────────────────────────────────────────

int RunDeleted(List<string> pos, string? outPath, string fmt)
{
    if (pos.Count < 3) Die("Usage: shard-cli deleted <db-file> <table>");
    string dbPath    = pos[1];
    string tableName = pos[2];

    using var db = OpenDb(dbPath);
    var master = db.ReadSqliteMaster()
        .FirstOrDefault(r => r.ObjectType == SqliteMasterObjectType.Table
                          && string.Equals(r.Name, tableName, StringComparison.OrdinalIgnoreCase));
    if (master is null) Die($"Table '{tableName}' not found in '{dbPath}'.");

    var schema  = db.GetTableSchema(tableName);
    var columns = BuildColumnNames(schema);

    // Delegates to the facade rather than re-walking pages here: it already carves freeblock
    // and orphaned deleted cells (via CarveDeletedCells/CarveFreeblockCells), not just the
    // freeblock-chain DeletedCells this used to read alone, which was silently under-counting
    // recoverable rows relative to the UI and the facade.
    var deleted = SqliteRecoveryFacade.GetDeletedRows(dbPath, tableName);

    var doc = new
    {
        table   = tableName,
        columns,
        count   = deleted.Count,
        rows    = deleted.Select(r => ToDict(r.Fields, r.RowId, r.PageNumber, r.CellOffset)),
    };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Table: {tableName}  ({d.count} recovered deleted rows)");
        foreach (var r in (IEnumerable<object>)d.rows)
            sb.AppendLine(JsonSerializer.Serialize(r));
        return sb.ToString();
    });
    return 0;
}

// ── schema ────────────────────────────────────────────────────────────────────

int RunSchema(List<string> pos, string? outPath, string fmt)
{
    if (pos.Count < 2) Die("Usage: shard-cli schema <db-file>");
    using var db = OpenDb(pos[1]);

    var entries = db.ReadSqliteMaster().Select(r => new
    {
        type     = r.ObjectType.ToString().ToLowerInvariant(),
        name     = r.Name,
        table    = r.TableName,
        rootPage = r.RootPage,
        sql      = r.Sql,
        page     = r.PageNumber,
        offset   = r.CellOffset,
    }).ToList();

    var doc = new { count = entries.Count, entries };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        foreach (var e in d.entries)
            sb.AppendLine($"{e.type,-8}  {e.name,-40}  root={e.rootPage}");
        return sb.ToString();
    });
    return 0;
}

// ── pages ─────────────────────────────────────────────────────────────────────

int RunPages(List<string> pos, string? outPath, string fmt)
{
    if (pos.Count < 2) Die("Usage: shard-cli pages <db-file>");
    using var db = OpenDb(pos[1]);

    var pageMap = db.BuildPageTableMap();
    var pages = Enumerable.Range(1, (int)db.PageCount).Select(n =>
    {
        var page = db.ReadPage((uint)n);
        pageMap.TryGetValue((uint)n, out string? tableName);
        int? deleted = page is TableBTreeLeafPage tlp ? tlp.DeletedCells.Count : null;
        return new
        {
            page     = n,
            type     = page.PageType.ToString(),
            table    = tableName,
            deleted,
        };
    }).ToList();

    var doc = new
    {
        pageSize  = db.Header.PageSize,
        pageCount = db.PageCount,
        pages,
    };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page size: {d.pageSize}  Pages: {d.pageCount}");
        foreach (var p in d.pages)
            sb.AppendLine($"  {p.page,4}  {p.type,-22}  {p.table ?? ""}");
        return sb.ToString();
    });
    return 0;
}

// ── header ────────────────────────────────────────────────────────────────────

int RunHeader(List<string> pos, string? outPath, string fmt)
{
    if (pos.Count < 2) Die("Usage: shard-cli header <db-file>");
    using var db = OpenDb(pos[1]);
    var h = db.Header;

    var doc = new
    {
        magic                  = h.Magic.TrimEnd('\0'),
        pageSize               = h.PageSize,
        writeVersion           = h.WriteVersionName,
        readVersion            = (int)h.ReadVersion,
        reservedBytesPerPage   = (int)h.ReservedBytesPerPage,
        fileChangeCounter      = h.FileChangeCounter,
        databaseSizeInPages    = h.DatabaseSizeInPages,
        firstFreelistTrunkPage = h.FirstFreelistTrunkPage,
        totalFreelistPages     = h.TotalFreelistPages,
        schemaCookie           = h.SchemaCookie,
        schemaFormat           = h.SchemaFormat,
        textEncoding           = h.TextEncodingName,
        userVersion            = h.UserVersion,
        applicationId          = h.ApplicationId,
        sqliteVersion          = $"{h.SqliteVersionNumber / 1_000_000}.{h.SqliteVersionNumber % 1_000_000 / 1_000}.{h.SqliteVersionNumber % 1_000}",
    };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        foreach (var prop in d.GetType().GetProperties())
            sb.AppendLine($"{prop.Name,-25} {prop.GetValue(d)}");
        return sb.ToString();
    });
    return 0;
}

// ── hash ──────────────────────────────────────────────────────────────────────

int RunHash(List<string> pos, string? outPath, string fmt)
{
    if (pos.Count < 2) Die("Usage: shard-cli hash <db-file>");
    string dbPath = pos[1];
    if (!File.Exists(dbPath)) Die($"File not found: '{dbPath}'.");

    var hashes = EvidenceHasher.HashEvidenceSet(dbPath);
    var doc = new { files = hashes };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        foreach (var h in d.files)
        {
            sb.AppendLine($"{h.Role}  {h.Path}");
            sb.AppendLine($"  size      {h.Length:N0} bytes");
            sb.AppendLine($"  modified  {h.LastWriteUtc:O}");
            sb.AppendLine($"  md5       {h.Md5}");
            sb.AppendLine($"  sha1      {h.Sha1}");
            sb.AppendLine($"  sha256    {h.Sha256}");
            sb.AppendLine($"  hashed    {h.HashedUtc:O}");
        }
        return sb.ToString();
    });
    return 0;
}

// ── carve ─────────────────────────────────────────────────────────────────────

int RunCarve(List<string> pos, string? outPath, string fmt)
{
    string? dbPath = null;
    string  modeArg = "loose";
    var     tableFilter = new List<string>();

    for (int i = 1; i < pos.Count; i++)
    {
        switch (pos[i])
        {
            case "--mode":
                if (++i >= pos.Count) Die("--mode requires a value.");
                modeArg = pos[i].ToLowerInvariant();
                break;
            case "--table":
                if (++i >= pos.Count) Die("--table requires a value.");
                tableFilter.Add(pos[i]);
                break;
            default:
                if (dbPath is null) dbPath = pos[i];
                else Die($"Unexpected argument '{pos[i]}'.");
                break;
        }
    }
    if (dbPath is null) Die("Usage: shard-cli carve <db-file> [--mode loose|tight] [--table <name> ...]");
    if (modeArg is not ("loose" or "tight")) Die($"Unknown mode '{modeArg}'. Use 'loose' or 'tight'.");
    var mode = modeArg == "tight" ? CarveMode.Tight : CarveMode.Loose;

    using var db = OpenDb(dbPath!);
    var candidates = OrphanPageCarver.BuildCandidates(db, mode, tableFilter.Count > 0 ? tableFilter : null);
    var carved = OrphanPageCarver.Carve(db, candidates, out int ambiguousSkipped);
    var carvedPages = OrphanPageCarver.Residuals(db, carved).Where(r => r.CarvedRecords > 0).ToList();

    var doc = new
    {
        mode            = modeArg,
        candidateTables = candidates.Select(c => c.Schema.TableName).ToList(),
        count           = carved.Count,
        ambiguousSkipped,
        // Each page records were carved from: its non-zero bytes, and how many no carved record
        // or page structure explains.
        pages = carvedPages.Select(r => new
        {
            page                    = r.PageNumber,
            carvedRecords           = r.CarvedRecords,
            nonZeroBytes            = r.Count.NonZeroBytes,
            unexplainedNonZeroBytes = r.Count.UnexplainedNonZeroBytes,
        }).ToList(),
        records = carved.Select(r =>
        {
            var columns = BuildColumnNames(r.Schema);
            var dict = RowToDict(r.Cell.FieldValues, r.Cell.RowId.Value, r.PageNumber, r.Cell.PageOffset, columns, r.Schema);
            dict["_table"] = r.Schema.TableName;
            return dict;
        }).ToList(),
    };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Mode: {d.mode}  Candidates: {d.candidateTables.Count}  Carved: {d.count}  Ambiguous skipped: {d.ambiguousSkipped}");
        foreach (var p in d.pages)
            sb.AppendLine($"  Page {p.page,4}: {p.carvedRecords} record(s), {p.unexplainedNonZeroBytes} of {p.nonZeroBytes} non-zero bytes unexplained");
        foreach (var r in d.records)
            sb.AppendLine(JsonSerializer.Serialize(r));
        return sb.ToString();
    });
    return 0;
}

// ── residual ──────────────────────────────────────────────────────────────────

int RunResidual(List<string> pos, string? outPath, string fmt)
{
    string? dbPath = null;
    string? modeArg = null;
    for (int i = 1; i < pos.Count; i++)
    {
        if (pos[i] == "--carve")
        {
            if (++i >= pos.Count) Die("--carve requires a value.");
            modeArg = pos[i].ToLowerInvariant();
        }
        else if (dbPath is null) dbPath = pos[i];
        else Die($"Unexpected argument '{pos[i]}'.");
    }
    if (dbPath is null) Die("Usage: shard-cli residual <db-file> [--carve loose|tight]");
    if (modeArg is not (null or "loose" or "tight")) Die($"Unknown mode '{modeArg}'. Use 'loose' or 'tight'.");
    CarveMode? mode = modeArg switch { "loose" => CarveMode.Loose, "tight" => CarveMode.Tight, _ => null };

    using (OpenDb(dbPath!)) { } // the same file checks and error messages as the other commands
    var pages = SqliteRecoveryFacade.GetPageResiduals(dbPath!, mode);

    var doc = new
    {
        nonZeroBytes            = pages.Sum(p => p.NonZeroBytes),
        unexplainedNonZeroBytes = pages.Sum(p => p.UnexplainedNonZeroBytes),
        pages,
    };

    Write(outPath, fmt, doc, d =>
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Unexplained after recovery: {d.unexplainedNonZeroBytes} of {d.nonZeroBytes} non-zero bytes");
        foreach (var p in d.pages)
            sb.AppendLine($"  {p.PageNumber,4}  {p.Type,-18}  {p.Area,-11}  {p.UnexplainedNonZeroBytes,6} of {p.NonZeroBytes,-6}  {p.RecoveredRecords} recovered  {p.TableName ?? ""}");
        return sb.ToString();
    });
    return 0;
}

// ── Helpers ───────────────────────────────────────────────────────────────────

SqliteForensicDatabase OpenDb(string path)
{
    if (!File.Exists(path)) Die($"File not found: {path}");
    try   { return SqliteForensicDatabase.Open(path); }
    catch (Exception ex) { Die($"Cannot open '{path}': {ex.Message}"); throw; }
}

void Write<T>(string? outPath, string fmt, T doc, Func<T, string> textRenderer)
{
    string content = fmt == "text"
        ? textRenderer(doc)
        : JsonSerializer.Serialize(doc, jsonOptions);

    if (outPath is not null)
    {
        File.WriteAllText(outPath, content, Utf8NoBom);
        Console.Error.WriteLine($"Written to {outPath}");
    }
    else
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom, leaveOpen: true);
        stdout.Write(content);
        if (!content.EndsWith('\n')) stdout.WriteLine();
    }
}

List<string> BuildColumnNames(TableSchema? schema) =>
    schema is null ? [] : schema.Columns.Select(c => c.Name).ToList();

/// <summary>Adapts a facade RowInfo/CarvedRowInfo's already-correct Fields dictionary to this CLI's output shape.</summary>
Dictionary<string, object?> ToDict(IReadOnlyDictionary<string, object?> fields, long rowId, uint pageNumber, int cellOffset)
{
    var dict = new Dictionary<string, object?>(fields)
    {
        ["_rowid"]  = rowId,
        ["_page"]   = pageNumber,
        ["_offset"] = cellOffset,
    };
    return dict;
}

Dictionary<string, object?> RowToDict(
    IList<SHARD.Core.Records.SqliteValue?> fields,
    long rowId, uint pageNumber, int cellOffset,
    List<string> columns, TableSchema? schema)
{
    // fields has one entry per declared column, in order — including a placeholder NULL entry
    // for a rowid-alias column (SQLite reserves its header slot even though the alias's real
    // value lives in the cell's rowid, not the record payload). Index directly by column
    // position; do NOT maintain a separate skip-on-rowid-alias counter, or every field after
    // the alias silently reports the wrong column's value.
    var dict = new Dictionary<string, object?>();
    for (int i = 0; i < (schema?.Columns.Count ?? fields.Count); i++)
    {
        string colName      = i < columns.Count ? columns[i] : $"col{i}";
        bool   isRowIdAlias = schema?.Columns[i].IsRowIdAlias ?? false;
        dict[colName] = isRowIdAlias ? rowId : (i < fields.Count ? fields[i]?.Value : null);
    }
    for (int i = schema?.Columns.Count ?? 0; i < fields.Count; i++)
        dict[$"col{i}"] = fields[i]?.Value;

    dict["_rowid"]  = rowId;
    dict["_page"]   = pageNumber;
    dict["_offset"] = cellOffset;
    return dict;
}

int Die(string message)
{
    Console.Error.WriteLine($"error: {message}");
    Environment.Exit(2);
    return 2;
}

// ── Help ──────────────────────────────────────────────────────────────────────

static void PrintHelp() => Console.WriteLine("""
    shard-cli — SHARD forensic SQLite inspector

    Usage:
      shard-cli <command> [args] [options]

    Commands:
      rows    <db> <table>   Dump live rows from a table
      deleted <db> <table>   Dump recovered deleted rows from a table
      schema  <db>           List all sqlite_master entries
      pages   <db>           List all pages with type and table assignment
      header  <db>           Dump database header fields
      carve   <db>           Try every live table's schema against unclaimed pages
                              [--mode loose|tight] [--table <name> ...]
      hash    <db>           MD5, SHA-1 and SHA-256 of the database and any
                              -wal, -journal or -shm file beside it
      residual <db>          Per page, the non-zero bytes recovery leaves
                              unexplained in table leaf pages' free space
                              (unallocated space, freeblocks and
                              fragments); --carve also counts unclaimed pages
                              after the orphan-page carve
                              [--carve loose|tight]

    Global options:
      -f, --format json|text   Output format (default: json)
      -o, --output <file>      Write to file instead of stdout
      -h, --help               Show this help

    Exit codes:
      0  Success
      2  Usage or file error

    Examples:
      shard-cli rows    mydb.sqlite users
      shard-cli deleted mydb.sqlite users
      shard-cli schema  mydb.sqlite
      shard-cli pages   mydb.sqlite -f text
      shard-cli header  mydb.sqlite
      shard-cli hash    mydb.sqlite -f text
      shard-cli rows    mydb.sqlite users -o rows.json
      shard-cli carve   mydb.sqlite --mode tight
      shard-cli carve   mydb.sqlite --mode loose --table users --table notes
      shard-cli residual mydb.sqlite --carve loose -f text
    """);
