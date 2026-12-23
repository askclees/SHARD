using SHARD.Core.Pages;
using SHARD.Core.Records;

namespace SHARD.Core.Analysis;

/// <summary>The kinds of free space on a page, as the Pages tab's filters and Free Space sub-tabs split it.</summary>
[Flags]
public enum FreeSpaceKind
{
    None            = 0,
    /// <summary>Freeblocks in the page's freeblock chain, headers included.</summary>
    Freeblocks      = 1,
    /// <summary>Runs of 1-3 bytes in the cell content area that are neither a cell nor a freeblock.</summary>
    FragmentedBytes = 2,
    /// <summary>Runs of 4 or more bytes in the cell content area that are neither a cell nor a freeblock.</summary>
    UnaccountedGaps = 4,
    /// <summary>The gap between the cell pointer array and the cell content area.</summary>
    Unallocated     = 8,
    /// <summary>A page no B-tree uses (freelist, orphaned or unknown), counted as a whole.</summary>
    WholePage       = 16,
}

/// <summary>
/// The bytes in an area of a page, and how many of them are non-zero, both in all and leaving out
/// what recovered records and SQLite's own structure account for (see <see cref="ResidualBytes"/>).
/// </summary>
public readonly record struct SpaceCount(int Bytes, int NonZeroBytes, int UnexplainedBytes, int UnexplainedNonZeroBytes)
{
    public static readonly SpaceCount Zero = new(0, 0, 0, 0);

    public static SpaceCount operator +(SpaceCount a, SpaceCount b) => new(
        a.Bytes + b.Bytes, a.NonZeroBytes + b.NonZeroBytes,
        a.UnexplainedBytes + b.UnexplainedBytes, a.UnexplainedNonZeroBytes + b.UnexplainedNonZeroBytes);

    /// <summary>The count a filter compares: all bytes or only non-zero ones, with or without the
    /// bytes recovered records account for.</summary>
    public int Measure(bool excludeRecovered, bool nonZeroOnly) => (excludeRecovered, nonZeroOnly) switch
    {
        (false, false) => Bytes,
        (false, true)  => NonZeroBytes,
        (true,  false) => UnexplainedBytes,
        (true,  true)  => UnexplainedNonZeroBytes,
    };
}

/// <summary>Splits a page's free space by <see cref="FreeSpaceKind"/> and counts each kind's bytes.</summary>
public static class FreeSpace
{
    /// <summary>
    /// The areas of a table leaf page's free space, by kind: its freeblocks, fragmented bytes and
    /// unaccounted gaps (<see cref="TableBTreeLeafPage.ContentAreaGaps"/>), and unallocated space.
    /// No byte is in more than one area.
    /// </summary>
    public static IEnumerable<(FreeSpaceKind Kind, ByteRange Range)> Areas(TableBTreeLeafPage page)
    {
        int end = page.Data.Length;
        foreach (var fb in page.FreeBlocks)
            yield return (FreeSpaceKind.Freeblocks,
                new ByteRange((int)fb.PageOffset, (int)Math.Min(fb.PageOffset + fb.BlockSize, (uint)end)));
        foreach (var gap in page.ContentAreaGaps)
            yield return (TableBTreeLeafPage.IsFragment(gap) ? FreeSpaceKind.FragmentedBytes : FreeSpaceKind.UnaccountedGaps,
                new ByteRange(gap.Offset, gap.End));
        foreach (var region in page.UnallocatedRegions)
            yield return (FreeSpaceKind.Unallocated, new ByteRange(region.Offset, region.End));
    }

    /// <summary>
    /// Counts each kind of free space on a table leaf page. With <paramref name="explained"/>
    /// (see <see cref="TableBTreeLeafPage.ExplainedRanges"/>), also how much of it is unexplained;
    /// without, the unexplained counts equal the totals. Kinds the page doesn't have are left out.
    /// </summary>
    public static Dictionary<FreeSpaceKind, SpaceCount> CountByKind(TableBTreeLeafPage page, IReadOnlyCollection<ByteRange>? explained = null)
    {
        var counts = new Dictionary<FreeSpaceKind, SpaceCount>();
        foreach (var (kind, range) in Areas(page))
        {
            var count = Count(page.Data, range, explained ?? []);
            counts[kind] = counts.GetValueOrDefault(kind, SpaceCount.Zero) + count;
        }
        return counts;
    }

    /// <summary>
    /// A whole page no B-tree uses, counted as free space: every byte, leaving out as explained its
    /// structure, <paramref name="cells"/> carved from it, and surviving pointers to them (as
    /// <see cref="ResidualBytes.ForWholePage"/>).
    /// </summary>
    public static SpaceCount CountWholePage(SqlitePage page, int reservedBytes, IEnumerable<BTreeLeafCell> cells) =>
        Count(page.Data, new ByteRange(0, page.Data.Length), ResidualBytes.WholePageExplained(page, reservedBytes, cells));

    /// <summary>Counts <paramref name="area"/> of <paramref name="data"/>, each byte once however
    /// many <paramref name="explained"/> ranges cover it.</summary>
    public static SpaceCount Count(ReadOnlySpan<byte> data, ByteRange area, IEnumerable<ByteRange> explained)
    {
        int start = Math.Clamp(area.Start, 0, data.Length);
        int end   = Math.Clamp(area.End, start, data.Length);
        var covered = new bool[end - start];
        foreach (var range in explained)
        {
            int from = Math.Max(range.Start, start);
            int to   = Math.Min(range.End, end);
            for (int i = from; i < to; i++) covered[i - start] = true;
        }

        int nonZero = 0, unexplained = 0, unexplainedNonZero = 0;
        for (int i = start; i < end; i++)
        {
            bool isNonZero = data[i] != 0;
            if (isNonZero) nonZero++;
            if (covered[i - start]) continue;
            unexplained++;
            if (isNonZero) unexplainedNonZero++;
        }
        return new SpaceCount(end - start, nonZero, unexplained, unexplainedNonZero);
    }
}
