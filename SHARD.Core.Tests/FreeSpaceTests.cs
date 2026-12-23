using System.Buffers.Binary;
using System.Text;
using SHARD.Core.Analysis;
using SHARD.Core.Enums;
using SHARD.Core.Pages;
using SHARD.Core.Recovery;

namespace SHARD.Core.Tests;

/// <summary>Counting a page's free space by kind for the Pages tab's filters (issue #76).</summary>
public class FreeSpaceTests
{
    private const int PageSize = 512;

    private static byte[] Cell(long rowId, string v)
    {
        byte[] text = Encoding.UTF8.GetBytes(v);
        var payload = new List<byte> { 3, 0, (byte)(13 + 2 * text.Length) };
        payload.AddRange(text);
        return [(byte)payload.Count, (byte)rowId, .. payload];
    }

    /// <summary>
    /// A page with two live cells, a freeblock between them holding 3 leftover bytes, a 2-byte
    /// fragment before the last cell holding one, and 5 non-zero bytes in unallocated space.
    /// </summary>
    private static TableBTreeLeafPage BuildPage(out int cellA, out int cellB)
    {
        var data = new byte[PageSize];
        var a = Cell(1, "alpha");
        var b = Cell(2, "beta");
        cellB = PageSize - b.Length;
        int fragment = cellB - 2;
        int freeblock = fragment - 20;
        cellA = freeblock - a.Length;

        a.CopyTo(data, cellA);
        b.CopyTo(data, cellB);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(freeblock, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(freeblock + 2, 2), 20);
        data[freeblock + 5] = data[freeblock + 6] = data[freeblock + 7] = 0x41;
        data[fragment] = 0x42;
        for (int i = 0; i < 5; i++) data[100 + i] = 0x7A;

        data[0] = (byte)PageType.BTreeLeafTable;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1, 2), (ushort)freeblock);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(3, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(5, 2), (ushort)cellA);
        data[7] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8, 2), (ushort)cellA);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10, 2), (ushort)cellB);
        return Assert.IsType<TableBTreeLeafPage>(SqlitePage.FromBytes(2, PageSize, data, TextEncoding.Utf8, 0));
    }

    [Fact]
    public void CountByKind_CountsEachKindsBytesAndNonZeroBytes()
    {
        var page = BuildPage(out int cellA, out _);
        var counts = FreeSpace.CountByKind(page);

        Assert.Equal(new SpaceCount(20, 4, 20, 4), counts[FreeSpaceKind.Freeblocks]);        // header (size 0x0014: one non-zero byte) + 3 leftover bytes
        Assert.Equal(new SpaceCount(2, 1, 2, 1), counts[FreeSpaceKind.FragmentedBytes]);
        Assert.Equal(new SpaceCount(cellA - 12, 5, cellA - 12, 5), counts[FreeSpaceKind.Unallocated]);
        Assert.False(counts.ContainsKey(FreeSpaceKind.UnaccountedGaps));
        Assert.False(counts.ContainsKey(FreeSpaceKind.WholePage));
    }

    [Fact]
    public void CountByKind_CoversExactlyTheOldFreeSpace()
    {
        var page = BuildPage(out _, out _);
        int total = FreeSpace.CountByKind(page).Values.Sum(c => c.Bytes);
        Assert.Equal(page.FreeSpaceRegions.Sum(r => r.Size), total);
    }

    [Fact]
    public void CountByKind_WithExplainedRanges_LeavesOutWhatTheyCover()
    {
        var page = BuildPage(out _, out _);
        var counts = FreeSpace.CountByKind(page, page.ExplainedRanges().ToList());

        // The freeblock's 4-byte header is SQLite structure, so explained.
        var fb = counts[FreeSpaceKind.Freeblocks];
        Assert.Equal(16, fb.UnexplainedBytes);
        Assert.Equal(3, fb.UnexplainedNonZeroBytes);
        // Nothing has been recovered, so the rest is all unexplained.
        Assert.Equal(1, counts[FreeSpaceKind.FragmentedBytes].UnexplainedNonZeroBytes);
        Assert.Equal(5, counts[FreeSpaceKind.Unallocated].UnexplainedNonZeroBytes);
    }

    [Fact]
    public void CountWholePage_ExplainsCarvedCells()
    {
        var page = BuildPage(out int cellA, out _);
        var cell = DeletedRecordParser.RecoverBTreeLeafRecord(page.Data, cellA, TextEncoding.Utf8).Cell!;

        var none   = FreeSpace.CountWholePage(page, 0, []);
        var carved = FreeSpace.CountWholePage(page, 0, [cell]);

        Assert.Equal(PageSize, none.Bytes);
        Assert.Equal(none.NonZeroBytes, carved.NonZeroBytes);
        Assert.True(carved.UnexplainedNonZeroBytes < none.UnexplainedNonZeroBytes);
        Assert.True(carved.UnexplainedBytes <= none.UnexplainedBytes - cell.CellByteLengthOnPage);
    }

    [Theory]
    [InlineData(false, false, 10)]
    [InlineData(false, true,  4)]
    [InlineData(true,  false, 7)]
    [InlineData(true,  true,  2)]
    public void Measure_PicksTheCountTheOptionsAskFor(bool excludeRecovered, bool nonZeroOnly, int expected) =>
        Assert.Equal(expected, new SpaceCount(10, 4, 7, 2).Measure(excludeRecovered, nonZeroOnly));
}
