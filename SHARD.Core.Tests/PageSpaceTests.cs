using System.Buffers.Binary;
using System.Text;
using SHARD.Core.Analysis;
using SHARD.Core.Enums;
using SHARD.Core.Pages;

namespace SHARD.Core.Tests;

/// <summary>
/// How a table leaf page's space outside its live cells is split (issues #74 and #75):
/// <see cref="TableBTreeLeafPage.UnallocatedRegions"/> is only the gap between the cell pointer
/// array and the cell content area; freeblocks are listed only as freeblocks; anything else in
/// the content area is a fragment or an unaccounted gap; and <see cref="TableBTreeLeafPage.FreeSpaceRegions"/>,
/// which carving and the unexplained-byte counts use, is unchanged. Pages are built by hand so
/// every offset is exact.
/// </summary>
public class PageSpaceTests
{
    private const int PageSize = 512;

    /// <summary>A table leaf cell: payload length, rowid, then a record of one text value.</summary>
    private static byte[] Cell(long rowId, string v)
    {
        byte[] text = Encoding.UTF8.GetBytes(v);
        var payload = new List<byte> { 2, (byte)(13 + 2 * text.Length) };
        payload.AddRange(text);
        return [(byte)payload.Count, (byte)rowId, .. payload];
    }

    private sealed class PageBuilder(uint pageNumber = 2)
    {
        private readonly byte[] _data = new byte[PageSize];
        private readonly List<ushort> _live = [];
        private readonly List<(int Offset, int Size)> _freeblocks = [];
        private int? _contentStart;
        private byte _fragmented;
        private int H => pageNumber == 1 ? 100 : 0;

        public PageBuilder Live(int offset, byte[] cell) { cell.CopyTo(_data, offset); _live.Add((ushort)offset); return this; }
        public PageBuilder Put(int offset, params byte[] bytes) { bytes.CopyTo(_data, offset); return this; }
        public PageBuilder Freeblock(int offset, int size) { _freeblocks.Add((offset, size)); return this; }
        public PageBuilder ContentStart(int offset) { _contentStart = offset; return this; }
        public PageBuilder Fragmented(byte count) { _fragmented = count; return this; }

        public TableBTreeLeafPage Build(int reservedBytes = 0)
        {
            // Freeblock chain in offset order: next pointer, then size.
            var chain = _freeblocks.OrderBy(f => f.Offset).ToList();
            for (int i = 0; i < chain.Count; i++)
            {
                ushort next = i + 1 < chain.Count ? (ushort)chain[i + 1].Offset : (ushort)0;
                BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(chain[i].Offset, 2), next);
                BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(chain[i].Offset + 2, 2), (ushort)chain[i].Size);
            }

            int contentStart = _contentStart
                ?? _live.Select(o => (int)o).Concat(chain.Select(f => f.Offset)).DefaultIfEmpty(PageSize - reservedBytes).Min();

            _data[H] = (byte)PageType.BTreeLeafTable;
            BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(H + 1, 2), chain.Count > 0 ? (ushort)chain[0].Offset : (ushort)0);
            BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(H + 3, 2), (ushort)_live.Count);
            BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(H + 5, 2), (ushort)contentStart);
            _data[H + 7] = _fragmented;
            int p = H + 8;
            foreach (var o in _live) { BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(p, 2), o); p += 2; }
            return Assert.IsType<TableBTreeLeafPage>(
                SqlitePage.FromBytes(pageNumber, PageSize, _data, TextEncoding.Utf8, reservedBytes));
        }
    }

    private static (int Offset, int Size)[] Ranges(IEnumerable<PageUnallocatedRegion> regions) =>
        regions.Select(r => (r.Offset, r.Size)).ToArray();

    /// <summary>Every byte of <paramref name="page"/>'s free space is in exactly one of unallocated
    /// space, a freeblock or a content-area gap, apart from the reserved bytes at the end.</summary>
    private static void AssertPartitionsFreeSpace(TableBTreeLeafPage page)
    {
        var free = page.FreeSpaceRegions.SelectMany(r => Enumerable.Range(r.Offset, r.Size))
            .Where(b => b < PageSize - page.ReservedBytes).ToList();
        var parts = page.UnallocatedRegions.SelectMany(r => Enumerable.Range(r.Offset, r.Size))
            .Concat(page.FreeBlocks.SelectMany(f => Enumerable.Range((int)f.PageOffset, (int)f.BlockSize)))
            .Concat(page.ContentAreaGaps.SelectMany(r => Enumerable.Range(r.Offset, r.Size)))
            .ToList();
        Assert.Equal(parts.Count, parts.Distinct().Count());   // nothing listed twice
        Assert.Equal(free.Order(), parts.Order());
    }

    [Fact]
    public void NoFreeblocks_UnallocatedIsTheGapBeforeTheContentArea()
    {
        var cellA = Cell(1, "alpha");
        var cellB = Cell(2, "beta");
        int b = PageSize - cellB.Length, a = b - cellA.Length;
        var page = new PageBuilder().Live(a, cellA).Live(b, cellB).Build();

        Assert.Equal([(12, a - 12)], Ranges(page.UnallocatedRegions));
        Assert.Empty(page.ContentAreaGaps);
        AssertPartitionsFreeSpace(page);
    }

    [Fact]
    public void Freeblocks_BeforeBetweenAndAfterLiveCells_AreNotUnallocated()
    {
        var page = new PageBuilder()
            .Freeblock(300, 20)                 // before the first live cell, at the content area start
            .Live(320, Cell(1, "one"))
            .Freeblock(400, 16)                 // between live cells
            .Live(416, Cell(2, "two"))
            .Freeblock(480, 32)                 // after the last live cell, to the end of the page
            .Put(305, 0x41, 0x42)               // leftover data inside a freeblock
            .Build();

        // The gap after the 2 pointers, up to the first freeblock (the content area start).
        Assert.Equal([(12, 288)], Ranges(page.UnallocatedRegions));
        Assert.Equal(3, page.FreeBlocks.Count);
        // What's left between the cells and freeblocks is unaccounted space, not unallocated.
        Assert.All(page.ContentAreaGaps, g => Assert.True(g.Offset >= 300));
        AssertPartitionsFreeSpace(page);

        // Carving's free space still includes the freeblocks, as before.
        Assert.Contains(page.FreeSpaceRegions, r => r.Offset <= 305 && r.End > 306);
    }

    [Fact]
    public void Fragments_AreFoundAndMatchTheHeaderCount()
    {
        var cellA = Cell(1, "aa");
        var cellB = Cell(2, "bb");
        var cellC = Cell(3, "cc");
        int c = PageSize - cellC.Length;
        int b = c - cellB.Length - 2;            // 2-byte fragment between B and C
        int a = b - cellA.Length - 3;            // 3-byte fragment between A and B
        var page = new PageBuilder()
            .Live(a, cellA).Live(b, cellB).Live(c, cellC)
            .Put(c - 2, 0x99)                    // a leftover byte in a fragment
            .Fragmented(5)
            .Build();

        Assert.Equal([(a + cellA.Length, 3), (b + cellB.Length, 2)], Ranges(page.ContentAreaGaps));
        Assert.All(page.ContentAreaGaps, g => Assert.True(TableBTreeLeafPage.IsFragment(g)));
        Assert.Equal(5, page.LocatedFragmentBytes);
        Assert.Equal(page.FragmentedFreeBytes, page.LocatedFragmentBytes);
        Assert.Equal(1, page.ContentAreaGaps[1].NonZeroBytes);
        Assert.Equal([(12 + 2, a - 14)], Ranges(page.UnallocatedRegions));
        AssertPartitionsFreeSpace(page);
    }

    [Fact]
    public void DamagedFreeblockChain_LeavesAnUnaccountedGap()
    {
        // The second freeblock's next pointer points backwards, so the chain is cut there: the
        // first block is still a freeblock, but the second's space is a gap of 4 bytes or more.
        var built = new PageBuilder()
            .Live(300, Cell(1, "one"))
            .Freeblock(400, 24)
            .Freeblock(450, 30)
            .Live(480, Cell(2, "two"))
            .Build();
        byte[] data = built.Data;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(450, 2), 420);
        var page = Assert.IsType<TableBTreeLeafPage>(SqlitePage.FromBytes(2, PageSize, data, TextEncoding.Utf8, 0));

        Assert.Equal(400u, Assert.Single(page.FreeBlocks).PageOffset);
        // The dead block joins the empty space before it in one gap.
        Assert.Contains(page.ContentAreaGaps, g => g.Offset <= 450 && g.End >= 480 && !TableBTreeLeafPage.IsFragment(g));
        AssertPartitionsFreeSpace(page);
    }

    [Fact]
    public void ReservedBytes_AreNeitherUnallocatedNorAGap()
    {
        const int reserved = 16;
        var cell = Cell(1, "only");
        int a = PageSize - reserved - cell.Length;
        var page = new PageBuilder().Live(a, cell).Put(PageSize - 4, 0xEE).Build(reserved);

        Assert.Equal([(10, a - 10)], Ranges(page.UnallocatedRegions));
        Assert.Empty(page.ContentAreaGaps);
        Assert.All(page.UnallocatedRegions.Concat(page.ContentAreaGaps), r => Assert.True(r.End <= PageSize - reserved));
        AssertPartitionsFreeSpace(page);
    }

    [Fact]
    public void Page1_StartsAfterTheDatabaseHeader()
    {
        var cell = Cell(1, "first");
        int a = PageSize - cell.Length;
        var page = new PageBuilder(pageNumber: 1).Live(a, cell).Build();

        Assert.Equal([(100 + 8 + 2, a - 110)], Ranges(page.UnallocatedRegions));
        AssertPartitionsFreeSpace(page);
    }

    [Fact]
    public void NoCells_WholePageAfterTheHeaderIsUnallocated()
    {
        var page = new PageBuilder().Build();

        Assert.Equal([(8, PageSize - 8)], Ranges(page.UnallocatedRegions));
        Assert.Empty(page.ContentAreaGaps);
    }

    [Theory]
    [InlineData(0)]       // means 65536: past the end of this page
    [InlineData(5000)]    // past the end of the page
    [InlineData(4)]       // inside the header, before the pointer array ends
    public void CorruptContentAreaStart_IsClampedToThePage(int contentStart)
    {
        var cell = Cell(1, "x");
        int a = PageSize - cell.Length;
        var page = new PageBuilder().Live(a, cell).ContentStart(contentStart).Build();

        Assert.All(page.UnallocatedRegions.Concat(page.ContentAreaGaps),
            r => Assert.True(r.Offset >= 10 && r.End <= PageSize));
        // Nothing inside the live cell is listed.
        Assert.DoesNotContain(page.UnallocatedRegions.Concat(page.ContentAreaGaps), r => r.End > a && r.Offset < PageSize);
        AssertPartitionsFreeSpace(page);
    }

    [Fact]
    public void CorruptContentAreaStart_NoCells_StillReadsAsAnUnknownPage()
    {
        // With no cells and a content area start of 0 (65536) on a smaller page, the free-space
        // calculation (kept exactly as before, since carving depends on it) runs off the page, so
        // the page is read as unknown. That predates #74; this pins it so a change is deliberate.
        var data = new byte[PageSize];
        data[0] = (byte)PageType.BTreeLeafTable;
        Assert.IsType<UnknownPage>(SqlitePage.FromBytes(2, PageSize, data, TextEncoding.Utf8, 0));
    }
}
