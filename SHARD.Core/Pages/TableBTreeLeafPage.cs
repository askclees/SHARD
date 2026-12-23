using System.Buffers.Binary;
using SHARD.Core.Analysis;
using SHARD.Core.Comparison;
using SHARD.Core.Decoding;
using SHARD.Core.Enums;
using SHARD.Core.Records;
using SHARD.Core.Recovery;

namespace SHARD.Core.Pages;

public sealed class TableBTreeLeafPage : BTreeLeafPage
{
    public override PageType PageType => PageType.BTreeLeafTable;
    public List<BTreeLeafCell> Cells { get; } = new();
    public List<BTreeLeafCell> DeletedCells { get; } = new();
    public List<BTreeLeafCell> CarvedCells { get; } = new();
    public List<BTreeLeafCell> FreeblockCells { get; } = new();
    /// <summary>Cells manually annotated by the user via the corrupt-record annotation dialog.</summary>
    public List<BTreeLeafCell> AnnotatedCells { get; } = new();
    public List<(ushort Pointer, string Error)> DeletedCellParseErrors { get; } = new();
    public List<PageFreeBlock> FreeBlocks { get; } = new();
    /// <summary>
    /// The gap between the end of the cell pointer array and the start of the cell content area,
    /// where SQLite allocates new cells. Normally one region; on a damaged page, live cells or
    /// freeblocks found inside it are left out, which can split it.
    /// </summary>
    public List<PageUnallocatedRegion> UnallocatedRegions { get; } = new();
    /// <summary>
    /// Space in the cell content area (from its start to the end of the usable page, less the
    /// reserved bytes) that is neither a live cell nor a freeblock. SQLite doesn't record where
    /// these are, only the total of the small ones (the header's fragmented byte count): a gap
    /// of 1-3 bytes is a fragment (see <see cref="IsFragment"/>); a larger one is unaccounted
    /// for, and may mean a damaged freeblock chain or page.
    /// </summary>
    public List<PageUnallocatedRegion> ContentAreaGaps { get; } = new();
    /// <summary>
    /// Every gap on the page not covered by a live cell: before the first cell, between cells, and
    /// after the last one to the end of the page. This is the space carving scans and the
    /// unexplained-byte counts cover; it includes freeblocks, fragments and unallocated space.
    /// </summary>
    public List<PageUnallocatedRegion> FreeSpaceRegions { get; } = new();

    private readonly TextEncoding _encoding;

    /// <summary>Bytes at the end of each page that SQLite reserves (database header offset 20).</summary>
    public int ReservedBytes { get; }

    public TableBTreeLeafPage(uint pageNumber, int pageSize, byte[] data, TextEncoding encoding, int reservedBytes)
        : base(pageNumber, pageSize, data)
    {
        _encoding = encoding;
        ReservedBytes = reservedBytes;
        foreach (int i in this.CellPointers)
        {
            var varintData = Varint.ReadAt(data, i);
            var rowId = Varint.ReadAt(data, i + varintData.Length);
            int varlengths = varintData.Length + rowId.Length;

            int localSize = PayloadSizeCalculator.GetLocalPayloadSize(varintData.Value, pageSize, reservedBytes);
            bool hasOverflow = localSize < varintData.Value;

            var recordData = data.AsSpan(i..(i + varlengths + localSize));
            uint overflowPage = hasOverflow
                ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i + varlengths + localSize, 4))
                : 0;

            var leafCell = new BTreeLeafCell(recordData.ToArray(), varintData, encoding, i, overflowPage);
            Cells.Add((leafCell));
        }

        if (DeletedCellPointers.Count > 0)
        {
            DeletedCells = ExtractDeletedCells(data, DeletedCellPointers, encoding);
        }
        FreeBlocks = MapFreeList(data);
        FreeSpaceRegions = MapFreeSpace(data, HeaderOffset);
        (UnallocatedRegions, ContentAreaGaps) = MapUnallocatedAndGaps(data);
    }

    /// <summary>Whether a <see cref="ContentAreaGaps"/> entry is small enough (1-3 bytes) to be a
    /// fragment rather than a freeblock, which needs at least 4.</summary>
    public static bool IsFragment(PageUnallocatedRegion gap) => gap.Size < 4;

    /// <summary>The bytes in fragments found on the page, to compare with the header's
    /// <see cref="BTreePage.FragmentedFreeBytes"/>.</summary>
    public int LocatedFragmentBytes => ContentAreaGaps.Where(IsFragment).Sum(g => g.Size);

    private List<BTreeLeafCell> ExtractDeletedCells(byte[] data, List<ushort> deletedCellPointers, TextEncoding encoding)
    {
        List<BTreeLeafCell> retVal = new();
        foreach (var pointer in deletedCellPointers)
        {
            try
            {
                var result = DeletedRecordParser.RecoverBTreeLeafRecord(data, pointer, encoding);
                if (result.IsValid)
                    retVal.Add(result.Cell!);
            }
            catch (Exception ex)
            {
                DeletedCellParseErrors.Add((pointer, $"{ex.GetType().Name}: {ex.Message}"));
            }
        }
        return retVal;
    }

    private List<PageFreeBlock> MapFreeList(byte[] data)
    {
        if (this.FirstFreeblock == 0)
        {
            return new List<PageFreeBlock>();
        }
        return ExtractFreeBlock(data, this.FirstFreeblock);
    }

    private List<PageUnallocatedRegion> MapFreeSpace(byte[] data, int headerOffset = 0)
    {
        List<PageUnallocatedRegion> retVal = new();
        int headerSize = headerOffset + 8 + (Cells.Count * 2);
        //new region for space between header and cellcontent start area/first cell
        int cellStartArea = CellContentAreaStart == 0 ? 65536 : CellContentAreaStart;
        //order cells by page offset
        List<BTreeLeafCell> cellsInOrder = Cells.OrderBy(x => x.PageOffset).ToList();
        int firstLiveCell = cellsInOrder.Count > 0 ? cellsInOrder.First().PageOffset : cellStartArea;
        if (headerSize < firstLiveCell)
        {
            retVal.Add(MapRegion(data[headerSize..(firstLiveCell)], headerSize));
        }

        if (cellsInOrder.Count > 0)
        for (int i = 0; i < cellsInOrder.Count; i++)
        {
            BTreeLeafCell current = cellsInOrder[i];
            int currentCellSize = (int)current.CellByteLengthOnPage;
            int nextCellOffset;
            //if no more cells, check till end of page
            if (i + 1 >= cellsInOrder.Count)
            {
                nextCellOffset = PageSize;
            }
            else
            {
                nextCellOffset = cellsInOrder[i + 1].PageOffset;
            }

            if (current.PageOffset + currentCellSize < nextCellOffset)
            {
                int gapStart = current.PageOffset + currentCellSize;
                retVal.Add(MapRegion(data[gapStart..nextCellOffset], gapStart));
            }
        }
        return retVal;
    }

    
    /// <summary>
    /// Splits the page's space outside the header and pointer array: <see cref="UnallocatedRegions"/>
    /// up to the cell content area start, and <see cref="ContentAreaGaps"/> from there to the end
    /// of the usable page, each leaving out live cells and freeblocks. Every bound is clamped to
    /// the page, so a corrupt header can't produce a range outside it.
    /// </summary>
    private (List<PageUnallocatedRegion> Unallocated, List<PageUnallocatedRegion> Gaps) MapUnallocatedAndGaps(byte[] data)
    {
        int usableEnd    = Math.Clamp(PageSize - ReservedBytes, 0, data.Length);
        int pointerEnd   = Math.Clamp(HeaderOffset + 8 + CellPointers.Length * 2, 0, usableEnd);
        int contentStart = Math.Clamp(CellContentAreaStart == 0 ? 65536 : CellContentAreaStart, pointerEnd, usableEnd);

        var covered = Cells.Select(c => (Start: c.PageOffset, End: c.PageOffset + c.CellByteLengthOnPage))
            .Concat(FreeBlocks.Select(f => (Start: (int)f.PageOffset, End: (int)(f.PageOffset + f.BlockSize))))
            .OrderBy(r => r.Start)
            .ToList();

        return (Uncovered(data, pointerEnd, contentStart, covered), Uncovered(data, contentStart, usableEnd, covered));
    }

    /// <summary>The parts of [<paramref name="start"/>, <paramref name="end"/>) outside every range in
    /// <paramref name="covered"/> (sorted by start; ranges may overlap or run outside the bounds).</summary>
    private List<PageUnallocatedRegion> Uncovered(byte[] data, int start, int end, List<(int Start, int End)> covered)
    {
        var regions = new List<PageUnallocatedRegion>();
        int pos = start;
        foreach (var (cStart, cEnd) in covered)
        {
            if (cStart >= end) break;
            if (cEnd <= pos) continue;
            if (cStart > pos) regions.Add(MapRegion(data[pos..cStart], pos));
            pos = Math.Max(pos, cEnd);
        }
        if (pos < end) regions.Add(MapRegion(data[pos..end], pos));
        return regions;
    }

    private PageUnallocatedRegion MapRegion(ReadOnlySpan<byte> data, int startOffset)
    {
        int nonzeroBytes = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0x00)
            {
                nonzeroBytes++;
            }
        }

        return new PageUnallocatedRegion(startOffset, data.Length,nonzeroBytes, data);
    }

    private List<PageFreeBlock> ExtractFreeBlock(byte[] data, uint offset)
    {
        List<PageFreeBlock> retVal = new List<PageFreeBlock>();
        //check data won't go off end of page
        if (offset + 4 > data.Length)
        {
            return retVal;
        }
        uint nextFreeblock =  BinaryPrimitives.ReadUInt16BigEndian(data[(int)offset..(int)(offset + 2)].AsSpan());
        uint freeblockSize =  BinaryPrimitives.ReadUInt16BigEndian(data[(int)(offset+2)..(int)(offset + 4)].AsSpan());
        //Size must be greater than >= 4 and freeblocks are in offset order (i.e beginning to end of page)
        if (freeblockSize < 4 || (nextFreeblock <= offset && nextFreeblock != 0))
        {
            return retVal;
        }
        retVal.Add(new PageFreeBlock(offset, nextFreeblock,freeblockSize));
        if (nextFreeblock != 0)
        {
            //ensure we don't go past page edge
            if (nextFreeblock < data.Length)
            {
                retVal.AddRange(ExtractFreeBlock(data, nextFreeblock));
            }
        }
        return retVal;
    }

    /// <summary>
    /// Scans each freeblock on this page for deleted records using schema-driven
    /// validation and live-cell statistics to constrain recovery. Results are stored
    /// in <see cref="FreeblockCells"/>; offsets already present in
    /// <see cref="DeletedCells"/> or <see cref="CarvedCells"/> are skipped.
    /// </summary>
    public void CarveFreeblockCells(RecordStructure recordStructure)
    {
        if (FreeBlocks.Count == 0) return;

        var knownOffsets = new HashSet<int>(
            DeletedCells.Select(c => c.PageOffset)
            .Concat(CarvedCells.Select(c => c.PageOffset))
            .Concat(FreeblockCells.Select(c => c.PageOffset)));

        foreach (var freeblock in FreeBlocks)
        {
            foreach (var cell in FreeblockRecordParser.RecoverFromFreeblock(
                         Data, freeblock, Cells, _encoding, recordStructure))
            {
                if (knownOffsets.Add(cell.PageOffset))
                    FreeblockCells.Add(cell);
            }
        }
    }

    /// <summary>
    /// Returns the row ID and field index (0-based) of the cell that contains
    /// <paramref name="pageOffset"/>. Returns null when no live cell covers that offset.
    /// FieldIndex is null when the offset falls in the cell header rather than a field value.
    /// </summary>
    public (long RowId, int? FieldIndex)? FindHitContext(int pageOffset)
    {
        foreach (var cell in Cells)
        {
            if (pageOffset < cell.PageOffset || pageOffset >= cell.PageOffset + cell.CellByteLengthOnPage)
                continue;

            long rowId = cell.RowId.Value;
            int recordDataStart = cell.PageOffset
                + cell.SizeOfPayload.Length
                + cell.RowId.Length
                + (int)cell.HeaderSize.Value;

            if (pageOffset < recordDataStart)
                return (rowId, null);

            int fieldStart = recordDataStart;
            for (int i = 0; i < cell.HeaderEntries.Count; i++)
            {
                int fieldEnd = fieldStart + cell.HeaderEntries[i].ContentLength;
                if (pageOffset < fieldEnd)
                    return (rowId, i);
                fieldStart = fieldEnd;
            }

            return (rowId, null);
        }
        return null;
    }

    // TODO: table leaf and table interior (see TableBTreeInteriorPage.Compare) pages are the
    // only SqlitePage subclasses with comparison support — the WAL Changes tab
    // (SHARD/ViewModels/WalViewModel.cs) still falls back to "no comparison available" for
    // index leaf/interior, overflow, and freelist pages. Worth a similar Compare() on those
    // types, with an analogous *Comparison record, if that coverage is wanted — see
    // https://github.com/askclees/SHARD/issues/23.
    public TableBTreeLeafPageComparison Compare(TableBTreeLeafPage comparePage)
    {
        TableBTreeLeafPageComparison retVal = new();
        List<long> thisRecords = Cells.Select(x => x.RowId.Value).ToList();
        List<long> compareRecords = comparePage.Cells.Select(x => x.RowId.Value).ToList();
        List<long> removedIds = RecordDifference(thisRecords, compareRecords);
        List<long> addedIds = RecordDifference(compareRecords, thisRecords);
        retVal.AddedRecords = comparePage.Cells.Where(x => addedIds.Contains(x.RowId.Value)).ToList();
        retVal.RemovedRecords = Cells.Where(x => removedIds.Contains(x.RowId.Value)).ToList();
        //compare records to see if any modified
        foreach (var recordId in thisRecords)
        {
            if (compareRecords.Contains((recordId)))
            {
                var firstRecord = Cells.FirstOrDefault(x => x.RowId.Value == recordId);
                var secondRecord = comparePage.Cells.FirstOrDefault(x => x.RowId.Value == recordId);
                if (firstRecord != null && secondRecord != null)
                {
                    var comparison = firstRecord.Compare(secondRecord);
                    if (comparison.HasChanges)
                    {
                        retVal.UpdatedRecords.Add(comparison);
                    }
                }
            }
        }
        return retVal;
    }

    //This function finds all records in List 1 that are not in List 2 and returns them as a list.
    //List order can be reversed when calling to get both (i.e. added/deleted)
    private List<long> RecordDifference(List<long> list1, List<long> list2)
    {
        return list1.Where(x => !list2.Contains(x)).ToList();
    }

    /// <summary>
    /// The byte ranges that account for data in this page's unallocated regions: every recovered
    /// cell (deleted, carved, freeblock, annotated and carved-from-freed-page) and the page's own
    /// structure (see <see cref="ResidualBytes.StructureRanges"/>). Read afresh on each call, so it
    /// follows cells being added or removed.
    /// </summary>
    public IEnumerable<ByteRange> ExplainedRanges() =>
        ResidualBytes.StructureRanges(this, ReservedBytes)
            .Concat(DeletedCells.Concat(CarvedCells).Concat(FreeblockCells)
                .Concat(AnnotatedCells).Concat(CarvedRecoveredCells)
                .Select(ByteRange.Of));

    /// <summary>
    /// <paramref name="region"/>'s non-zero bytes, and how many of them no recovered cell or SQLite
    /// structure accounts for. Reflects whatever recovery has run on this page so far.
    /// </summary>
    public ResidualCount Residual(PageUnallocatedRegion region) =>
        ResidualBytes.Count(Data, region.Offset, region.End, ExplainedRanges().ToList());

    /// <summary>The total of <see cref="Residual(PageUnallocatedRegion)"/> over every free-space region.</summary>
    public ResidualCount FreeSpaceResidual()
    {
        var explained = ExplainedRanges().ToList();
        var total = new ResidualCount(0, 0);
        foreach (var region in FreeSpaceRegions)
            total += ResidualBytes.Count(Data, region.Offset, region.End, explained);
        return total;
    }

    /// <summary>
    /// Scans the free-space regions on this page for deleted records, using
    /// <paramref name="recordStructure"/> for schema-driven validation.
    /// Slides through each region byte-by-byte (skipping zero runs), jumping
    /// past already-known cells by their exact size. Results are stored in
    /// <see cref="CarvedCells"/>; any offset already present in
    /// <see cref="DeletedCells"/> is skipped to avoid duplicates.
    /// </summary>
    public void CarveDeletedCells(RecordStructure recordStructure)
    {
        var knownOffsets = new HashSet<int>(DeletedCells.Select(c => c.PageOffset));
        var knownSizes   = DeletedCells.ToDictionary(c => c.PageOffset, c => c.CellByteLengthOnPage);

        foreach (var region in FreeSpaceRegions)
        {
            if (region.NonZeroBytes <= 1) continue;

            int pos = region.Offset;
            int end = region.Offset + region.Size;

            while (pos < end)
            {
                while (pos < end && Data[pos] == 0x00) pos++;
                if (pos >= end) break;

                if (knownOffsets.Contains(pos))
                {
                    pos += knownSizes.TryGetValue(pos, out int sz) ? sz : 1;
                    continue;
                }

                var result = DeletedRecordParser.RecoverBTreeLeafRecord(
                    Data, pos, _encoding, recordStructure);

                if (result.IsValid)
                {
                    CarvedCells.Add(result.Cell!);
                    knownOffsets.Add(pos);
                    knownSizes[pos] = result.Cell!.CellByteLengthOnPage;
                    pos += result.Cell!.CellByteLengthOnPage;
                }
                else
                {
                    pos++;
                }
            }
        }

        // Second pass: at the end of every known cell that touches a free-space
        // region, attempt template recovery for records whose first 4 bytes were
        // overwritten by a freeblock header (common when all cells on a page are
        // deleted and SQLite merges adjacent freeblocks).  Repeat until stable.
        //
        // Reference cells for TryK2's col-type-0 mode: prefer live cells; fall back
        // to deleted + carved cells when the page has no live rows.
        IReadOnlyList<BTreeLeafCell> refCells = Cells.Count > 0
            ? Cells
            : (IReadOnlyList<BTreeLeafCell>)DeletedCells.Concat(CarvedCells).ToList();

        bool foundNew = true;
        while (foundNew)
        {
            foundNew = false;

            // Re-snapshot reference when we only have carved cells (grows each pass).
            if (Cells.Count == 0)
                refCells = DeletedCells.Concat(CarvedCells).ToList();

            var seedCells = DeletedCells.Concat(CarvedCells).ToList();
            foreach (var cell in seedCells)
            {
                int startPos = cell.PageOffset + cell.CellByteLengthOnPage;

                var region = FreeSpaceRegions.FirstOrDefault(
                    r => startPos >= r.Offset && startPos < r.Offset + r.Size);
                if (region == null) continue;

                int regionEnd = region.Offset + region.Size;
                if (startPos >= regionEnd) continue;

                // Try at startPos directly first: the leading zero bytes may be the
                // next-pointer field of an overwritten freeblock header, so skipping
                // them would misalign the template.
                if (!knownOffsets.Contains(startPos))
                {
                    var recovered = FreeblockRecordParser.RecoverAtOffset(
                        Data, startPos, regionEnd - startPos, refCells, _encoding, recordStructure);
                    if (recovered != null && knownOffsets.Add(recovered.PageOffset))
                    {
                        CarvedCells.Add(recovered);
                        knownSizes[recovered.PageOffset] = recovered.CellByteLengthOnPage;
                        foundNew = true;
                        continue;
                    }
                }

                // Fall back: skip zeros (handles real padding gaps) and try again.
                int nextPos = startPos;
                while (nextPos < regionEnd && Data[nextPos] == 0x00) nextPos++;
                if (nextPos == startPos || nextPos >= regionEnd) continue;
                if (knownOffsets.Contains(nextPos)) continue;

                var recovered2 = FreeblockRecordParser.RecoverAtOffset(
                    Data, nextPos, regionEnd - nextPos, refCells, _encoding, recordStructure);
                if (recovered2 != null && knownOffsets.Add(recovered2.PageOffset))
                {
                    CarvedCells.Add(recovered2);
                    knownSizes[recovered2.PageOffset] = recovered2.CellByteLengthOnPage;
                    foundNew = true;
                }
            }
        }
    }

}
