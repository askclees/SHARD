using SHARD.Core.Enums;
using SHARD.Core.Pages;
using SHARD.Core.Schema;

namespace SHARD.Core.Records;

/// <summary>
/// Whether records could belong to a table, judged by their headers against the table's schema.
/// Used before records are attributed to a table by hand, where nothing else confirms the choice.
/// <para>
/// A record <b>doesn't fit</b> when it has more fields than the table has columns, or none, or a
/// value in the rowid-alias column's slot (SQLite always stores NULL there). A record with
/// <i>fewer</i> fields fits: a column added later with <c>ALTER TABLE ADD COLUMN</c> leaves older
/// records shorter. A value whose storage type the column's affinity wouldn't produce (e.g. text in
/// an INTEGER column), or a NULL in a NOT NULL column, is a <b>type mismatch</b>: suspicious, but
/// SQLite allows it in an ordinary table, so it doesn't rule the table out.
/// </para>
/// </summary>
public static class RecordFit
{
    /// <summary>Why <paramref name="cell"/> can't be a record of <paramref name="schema"/>, or
    /// null if it can; <paramref name="typeMismatches"/> counts its values of an unexpected type.</summary>
    public static string? Check(BTreeLeafCell cell, TableSchema schema, RecordStructure structure, out int typeMismatches)
    {
        typeMismatches = 0;
        int fields = cell.HeaderEntries.Count;
        if (fields == 0)
            return "has no fields";
        if (fields > structure.NumColumns)
            return $"has {fields} fields, but {schema.TableName} has {Columns(structure.NumColumns)}";

        for (int i = 0; i < fields; i++)
        {
            var kind = cell.HeaderEntries[i].Kind;
            if (schema.Columns[i].IsRowIdAlias)
            {
                if (kind != SerialTypeKind.Null)
                    return $"has a value where {schema.TableName}.{schema.Columns[i].Name} (the rowid) would be NULL";
                continue;
            }
            if (!structure.AllowedKindsPerColumn[i].Contains(kind))
                typeMismatches++;
        }
        return null;
    }

    /// <summary>
    /// Whether every record (live cell) on <paramref name="page"/> fits <paramref name="schema"/>:
    /// null if so, otherwise why not, e.g. "7 of 7 records have 3 fields, but a has 2 columns".
    /// A page with no records fits any table. <paramref name="typeMismatches"/> totals the
    /// records' values of an unexpected type.
    /// </summary>
    public static string? CheckPage(TableBTreeLeafPage page, TableSchema schema, RecordStructure structure, out int typeMismatches)
    {
        typeMismatches = 0;
        string? firstReason = null;
        int misfits = 0;
        foreach (var cell in page.Cells)
        {
            string? reason = Check(cell, schema, structure, out int mismatches);
            typeMismatches += mismatches;
            if (reason is null) continue;
            misfits++;
            firstReason ??= reason;
        }
        if (misfits == 0) return null;
        return page.Cells.Count == 1
            ? $"its record {firstReason}"
            : $"{misfits} of {page.Cells.Count} records don't fit (e.g. one {firstReason})";
    }

    /// <summary>
    /// The tables, of <paramref name="schemas"/>, that every record on every one of
    /// <paramref name="pages"/> fits, with how many of the records' values are of an unexpected
    /// type for that table. These are the tables the pages' records can be attributed to.
    /// </summary>
    public static IReadOnlyList<(TableSchema Schema, int TypeMismatches)> FittingTables(
        IEnumerable<TableSchema> schemas, IReadOnlyCollection<TableBTreeLeafPage> pages)
    {
        var result = new List<(TableSchema, int)>();
        foreach (var schema in schemas)
        {
            var structure = RecordStructure.FromSchema(schema);
            int mismatches = 0;
            bool fits = true;
            foreach (var page in pages)
            {
                if (CheckPage(page, schema, structure, out int m) is not null) { fits = false; break; }
                mismatches += m;
            }
            if (fits) result.Add((schema, mismatches));
        }
        return result;
    }

    private static string Columns(int n) => $"{n} column{(n == 1 ? "" : "s")}";
}
