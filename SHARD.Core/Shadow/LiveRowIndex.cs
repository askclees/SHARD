using SHARD.Core.Records;
using SHARD.Core.Schema;

namespace SHARD.Core.Shadow;

/// <summary>
/// A table's live rows, for telling which deleted cells and carved records are copies of a live
/// row rather than deleted records. When SQLite moves cells between pages (e.g. rebalancing the tree
/// after a delete), the bytes it moved stay behind in the old page's free space and look like
/// deleted cells. Recovery skips these copies, and the page view labels them.
/// </summary>
public sealed class LiveRowIndex
{
    private readonly TableSchema _schema;
    private readonly IReadOnlyDictionary<long, List<SqliteValue?>> _byRowId;
    private readonly Dictionary<string, long> _byValues = new();

    /// <param name="payloads">The live rows' field values, by rowid.</param>
    public LiveRowIndex(TableSchema schema, IReadOnlyDictionary<long, List<SqliteValue?>> payloads)
    {
        _schema = schema;
        _byRowId = payloads;
        foreach (var (rowId, values) in payloads)
            _byValues.TryAdd(ShadowDatabaseBuilder.ValueKey(schema, values), rowId);
    }

    public static LiveRowIndex FromRows(TableSchema schema, IEnumerable<TableRow> rows)
    {
        var payloads = new Dictionary<long, List<SqliteValue?>>();
        foreach (var row in rows)
            payloads[row.RowId] = row.FieldValues;
        return new LiveRowIndex(schema, payloads);
    }

    /// <summary>
    /// The rowid of the live row <paramref name="cell"/> is a copy of, or null if it isn't one:
    /// the same rowid and values when its rowid survives, otherwise the same values. A cell with a
    /// live rowid but other values is an older version of that row, so isn't a copy.
    /// <paramref name="valueKey"/> is the cell's <see cref="ShadowDatabaseBuilder.ValueKey(TableSchema, IReadOnlyList{SqliteValue?})"/>,
    /// if the caller already has it.
    /// </summary>
    public long? CopyOf(BTreeLeafCell cell, string? valueKey = null)
    {
        long rowId = cell.RowId.Value;
        if (rowId > 0)
            return _byRowId.TryGetValue(rowId, out var live) && !ShadowDatabaseBuilder.FieldsDiffer(cell.FieldValues, live)
                ? rowId
                : null;
        return _byValues.TryGetValue(valueKey ?? ShadowDatabaseBuilder.ValueKey(_schema, cell.FieldValues), out long liveRowId)
            ? liveRowId
            : null;
    }
}
