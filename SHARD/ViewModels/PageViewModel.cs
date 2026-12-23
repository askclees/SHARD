using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media;
using ReactiveUI;
using SHARD.Controls;
using SHARD.Core.Analysis;
using SHARD.Core.Decoding;
using SHARD.Core.Enums;
using SHARD.Core.Pages;
using SHARD.Core.Records;

namespace SHARD.ViewModels;

/// <summary>ViewModel wrapping a single <see cref="SqlitePage"/> for display.</summary>
public sealed class PageViewModel : ViewModelBase
{
    public SqlitePage Page { get; }

    /// <summary>Reserved bytes at the end of each page (database header offset 20), counted as
    /// explained when counting what recovery leaves unexplained on a whole page.</summary>
    private readonly int _reservedBytes;

    /// <summary>For a page no B-tree claims, counts what recovery leaves unexplained over the whole
    /// page (see <c>OrphanPageCarver.WholePageResidual</c>); null for other pages.</summary>
    private readonly Func<ResidualCount>? _wholePageResidual;

    // ── List display ──────────────────────────────────────────────────────
    public uint   PageNumber => Page.PageNumber;
    public string TypeLabel  => Page.PageType.ToString();

    /// <summary>Colour swatch shown next to each page in the list.</summary>
    public IBrush TypeBrush => PageTypeBrushes.For(Page.PageType);

    // ── Detail panel ──────────────────────────────────────────────────────
    public string Summary => BuildSummary(Page, _reservedBytes, _wholePageResidual);

    public byte[] PageBytes => Page.Data;

    public IReadOnlyList<HexHighlight> PageHighlights => BuildPageHighlights(Page);

    /// <summary>
    /// Re-render after recovered cells were added or removed: the hex view's highlights, and the
    /// unexplained-byte counts in the summary and unallocated regions.
    /// </summary>
    public void RefreshHighlights()
    {
        this.RaisePropertyChanged(nameof(PageHighlights));
        this.RaisePropertyChanged(nameof(Summary));
        foreach (var section in UnallocatedRegionSections) section.Refresh();
        foreach (var section in ContentAreaGapSections) section.Refresh();
    }

    /// <summary>
    /// Adds a newly annotated cell to the Recovered tab after the page was already loaded.
    /// </summary>
    public void AddAnnotatedCell(BTreeLeafCell cell)
    {
        if (Page is not TableBTreeLeafPage tlp) return;
        int index = AnnotatedCellSections.Count;
        RemovableCellSectionViewModel? vm = null;
        vm = new RemovableCellSectionViewModel(cell, index, cell.PageOffset, () =>
        {
            tlp.AnnotatedCells.Remove(cell);
            AnnotatedCellSections.Remove(vm!);
            RefreshHighlights();
        });
        AnnotatedCellSections.Add(vm);
    }

    // ── Cell pointers expander (a pointer-map page's entries use it too) ───
    public bool HasCellPointers => CellPointerRows.Count > 0;

    public string CellPointerHeader => Page switch
    {
        BTreePage bpH       => $"Cell Pointers ({bpH.CellPointers.Length})",
        PointerMapPage map  => $"Pointer Map Entries ({map.Entries.Count})",
        _                   => "Cell Pointers",
    };

    public IReadOnlyList<InfoRow> CellPointerRows { get; }

    // ── Per-cell expanders (table leaf pages only) ────────────────────────
    public IReadOnlyList<CellSectionViewModel> CellSections { get; }
    public bool HasCellSections => CellSections.Count > 0;
    public IReadOnlyList<CellSectionViewModel> DeletedCellSections { get; }
    public bool HasDeletedCells => DeletedCellSections.Count > 0;

    // ── Freeblock expanders (table leaf pages only) ───────────────────────
    public IReadOnlyList<FreeBlockSectionViewModel> FreeBlockSections { get; }
    public bool HasFreeBlocks => FreeBlockSections.Count > 0;

    // ── Unallocated region expanders (table leaf pages only) ──────────────
    public IReadOnlyList<UnallocatedRegionSectionViewModel> UnallocatedRegionSections { get; }
    public bool HasUnallocatedRegions => UnallocatedRegionSections.Count > 0;

    /// <summary>The unallocated regions the Unallocated tab lists: all of them, or on the Pages tab
    /// those passing the page list's unallocated filters (see <see cref="ApplyUnallocatedFilter"/>).</summary>
    public ObservableCollection<UnallocatedRegionSectionViewModel> ShownUnallocatedSections { get; } = [];
    public bool HasShownUnallocatedSections => ShownUnallocatedSections.Count > 0;

    public string UnallocatedEmptyMessage => UnallocatedRegionSections.Count > 0
        ? "No unallocated regions pass the current filters"
        : "No unallocated space on this page";

    /// <summary>Lists only the unallocated regions <paramref name="filter"/> passes; null lists them all.</summary>
    public void ApplyUnallocatedFilter(Func<UnallocatedRegionSectionViewModel, bool>? filter)
    {
        ShownUnallocatedSections.Clear();
        foreach (var section in UnallocatedRegionSections)
            if (filter is null || filter(section))
                ShownUnallocatedSections.Add(section);
        this.RaisePropertyChanged(nameof(HasShownUnallocatedSections));
        this.RaisePropertyChanged(nameof(UnallocatedTabHeader));
    }

    // ── Fragmented-byte and unaccounted-gap expanders (table leaf pages only)
    public IReadOnlyList<UnallocatedRegionSectionViewModel> ContentAreaGapSections { get; }
    public bool HasContentAreaGaps => ContentAreaGapSections.Count > 0;

    // ── Recovered cell expanders (carved / freeblock / annotated) ────────
    public ObservableCollection<RemovableCellSectionViewModel> CarvedCellSections      { get; } = [];
    public ObservableCollection<RemovableCellSectionViewModel> FreeblockCellSections   { get; } = [];
    public ObservableCollection<RemovableCellSectionViewModel> AnnotatedCellSections   { get; } = [];
    /// <summary>Cells carved from the whole page: by the orphan-page carver, or from a dropped table's freed root page.</summary>
    public ObservableCollection<RemovableCellSectionViewModel> PageCarvedCellSections  { get; } = [];

    /// <summary>Every record recovered from the page, however it was found.</summary>
    public int RecoveredCount =>
        DeletedCellSections.Count + CarvedCellSections.Count + FreeblockCellSections.Count
        + AnnotatedCellSections.Count + PageCarvedCellSections.Count;

    public bool HasRecoveredSections => RecoveredCount > 0;

    // ── Tab headers with counts ───────────────────────────────────────────
    /// <summary>Live cells plus every recovered record.</summary>
    public string CellsTabHeader       => WithCount("Cells", CellSections.Count + RecoveredCount);
    public string LiveTabHeader        => WithCount("Live", CellSections.Count);
    public string FreeBlocksTabHeader  => WithCount("Freeblocks", FreeBlockSections.Count);
    public string UnallocatedTabHeader => WithCount("Unallocated", ShownUnallocatedSections.Count);

    private static string WithCount(string name, int count) => count > 0 ? $"{name} ({count})" : name;
    public string FragmentsTabHeader => ContentAreaGapSections.Count > 0
        ? $"Fragmented Bytes ({ContentAreaGapSections.Count})"
        : "Fragmented Bytes";

    public string RecoveredTabHeader => WithCount("Recovered", RecoveredCount);

    /// <summary>A recovered record was added or removed: update the counts that include it.</summary>
    private void OnRecoveredChanged()
    {
        this.RaisePropertyChanged(nameof(RecoveredTabHeader));
        this.RaisePropertyChanged(nameof(CellsTabHeader));
        this.RaisePropertyChanged(nameof(HasRecoveredSections));
    }

    /// <summary>For a deleted cell or carved record, the rowid of the live row it is a copy of, if
    /// any; null when the page's table isn't known.</summary>
    private readonly Func<BTreeLeafCell, long?>? _copyOfLiveRow;

    /// <param name="wholePageResidual">For a page no B-tree claims: counts the whole page's
    /// unexplained bytes, which the summary then shows instead of the unallocated-space count.</param>
    /// <param name="copyOfLiveRow">For a page of a known table: which of its deleted cells and carved
    /// records are copies of a live row (labelled, as recovery leaves them out).</param>
    public PageViewModel(SqlitePage page, int reservedBytes = 0, Func<ResidualCount>? wholePageResidual = null,
        Func<BTreeLeafCell, long?>? copyOfLiveRow = null)
    {
        Page = page;
        _copyOfLiveRow = copyOfLiveRow;
        _wholePageResidual = wholePageResidual;
        _reservedBytes = page is TableBTreeLeafPage leaf ? leaf.ReservedBytes : reservedBytes;

        if (page is BTreePage bp)
        {
            var rows = new List<InfoRow>(bp.CellPointers.Length);
            for (int i = 0; i < bp.CellPointers.Length; i++)
                rows.Add(new InfoRow($"[{i}]", $"0x{bp.CellPointers[i]:X4}  ({bp.CellPointers[i]})"));
            CellPointerRows = rows;
        }
        else if (page is PointerMapPage map)
        {
            CellPointerRows = map.Entries
                .Select(e => new InfoRow($"{e.PageNumber}", DescribeEntry(e)))
                .ToList();
        }
        else
        {
            CellPointerRows = [];
        }

        if (page is TableBTreeLeafPage tlp)
        {
            var sections = new List<CellSectionViewModel>(tlp.Cells.Count);
            for (int i = 0; i < tlp.Cells.Count; i++)
                sections.Add(new CellSectionViewModel(tlp.Cells[i], i, tlp.CellPointers[i]));
            CellSections = sections;

            var deletedSections = new List<CellSectionViewModel>(tlp.DeletedCells.Count);
            for (int i = 0; i < tlp.DeletedCells.Count; i++)
                deletedSections.Add(new CellSectionViewModel(tlp.DeletedCells[i], i, tlp.DeletedCells[i].PageOffset,
                    _copyOfLiveRow?.Invoke(tlp.DeletedCells[i])));
            DeletedCellSections = deletedSections;

            var fbSections = new List<FreeBlockSectionViewModel>(tlp.FreeBlocks.Count);
            for (int i = 0; i < tlp.FreeBlocks.Count; i++)
                fbSections.Add(new FreeBlockSectionViewModel(tlp.FreeBlocks[i], i, tlp.FreeblockCells));
            FreeBlockSections = fbSections;

            var urSections = new List<UnallocatedRegionSectionViewModel>(tlp.UnallocatedRegions.Count);
            for (int i = 0; i < tlp.UnallocatedRegions.Count; i++)
                urSections.Add(new UnallocatedRegionSectionViewModel(tlp.UnallocatedRegions[i], i, tlp.Residual));
            UnallocatedRegionSections = urSections;

            int fragments = 0, gaps = 0;
            ContentAreaGapSections = tlp.ContentAreaGaps
                .Select(g => TableBTreeLeafPage.IsFragment(g)
                    ? new UnallocatedRegionSectionViewModel(g, fragments++, tlp.Residual, "Fragmented bytes")
                    : new UnallocatedRegionSectionViewModel(g, gaps++, tlp.Residual, "Unaccounted gap"))
                .ToList();

            PopulateRecoveredSections(tlp);
        }
        else if (page is IndexBTreeLeafPage ilp)
        {
            var sections = new List<CellSectionViewModel>(ilp.Cells.Count);
            for (int i = 0; i < ilp.Cells.Count; i++)
                sections.Add(new CellSectionViewModel(ilp.Cells[i], i, ilp.CellPointers[i]));
            CellSections              = sections;
            DeletedCellSections       = [];
            FreeBlockSections         = [];
            UnallocatedRegionSections = [];
            ContentAreaGapSections    = [];
        }
        else
        {
            CellSections              = [];
            DeletedCellSections       = [];
            FreeBlockSections         = [];
            UnallocatedRegionSections = [];
            ContentAreaGapSections    = [];
        }

        for (int i = 0; i < page.CarvedRecoveredCells.Count; i++)
        {
            var cell = page.CarvedRecoveredCells[i];
            RemovableCellSectionViewModel? vm = null;
            vm = new RemovableCellSectionViewModel(cell, i, cell.PageOffset, () =>
            {
                page.CarvedRecoveredCells.Remove(cell);
                PageCarvedCellSections.Remove(vm!);
                RefreshHighlights();
            });
            PageCarvedCellSections.Add(vm);
        }
        PageCarvedCellSections.CollectionChanged += (_, _) => OnRecoveredChanged();
        ApplyUnallocatedFilter(null);
    }

    private void PopulateRecoveredSections(TableBTreeLeafPage tlp)
    {
        for (int i = 0; i < tlp.CarvedCells.Count; i++)
        {
            var cell = tlp.CarvedCells[i];
            RemovableCellSectionViewModel? vm = null;
            vm = new RemovableCellSectionViewModel(cell, i, cell.PageOffset, () =>
            {
                tlp.CarvedCells.Remove(cell);
                CarvedCellSections.Remove(vm!);
                RefreshHighlights();
            }, _copyOfLiveRow?.Invoke(cell));
            CarvedCellSections.Add(vm);
        }

        for (int i = 0; i < tlp.FreeblockCells.Count; i++)
        {
            var cell = tlp.FreeblockCells[i];
            RemovableCellSectionViewModel? vm = null;
            vm = new RemovableCellSectionViewModel(cell, i, cell.PageOffset, () =>
            {
                tlp.FreeblockCells.Remove(cell);
                FreeblockCellSections.Remove(vm!);
                RefreshHighlights();
            }, _copyOfLiveRow?.Invoke(cell));
            FreeblockCellSections.Add(vm);
        }

        for (int i = 0; i < tlp.AnnotatedCells.Count; i++)
        {
            var cell = tlp.AnnotatedCells[i];
            RemovableCellSectionViewModel? vm = null;
            vm = new RemovableCellSectionViewModel(cell, i, cell.PageOffset, () =>
            {
                tlp.AnnotatedCells.Remove(cell);
                AnnotatedCellSections.Remove(vm!);
                RefreshHighlights();
            });
            AnnotatedCellSections.Add(vm);
        }

        CarvedCellSections.CollectionChanged    += (_, _) => OnRecoveredChanged();
        FreeblockCellSections.CollectionChanged += (_, _) => OnRecoveredChanged();
        AnnotatedCellSections.CollectionChanged += (_, _) => OnRecoveredChanged();
    }

    private static string BuildSummary(SqlitePage page, int reservedBytes, Func<ResidualCount>? wholePageResidual)
    {
        string summary = BuildPageSummary(page);
        string residual = BuildResidualSummary(page, reservedBytes, wholePageResidual);
        return residual.Length == 0 ? summary : summary + Environment.NewLine + residual;
    }

    /// <summary>
    /// How many non-zero bytes recovery has explained: in a table leaf page's free space,
    /// or over the whole page when cells were carved from it as a whole. Empty when there is
    /// nothing to report.
    /// </summary>
    private static string BuildResidualSummary(SqlitePage page, int reservedBytes, Func<ResidualCount>? wholePageResidual)
    {
        var sb = new StringBuilder();
        if (wholePageResidual is not null)
        {
            var count = wholePageResidual();
            if (count.NonZeroBytes == 0) return "";
            sb.AppendLine("Whole page (no B-tree uses it) after recovery:");
            sb.AppendLine($"Non-zero bytes   : {count.NonZeroBytes}");
            sb.AppendLine($"Explained        : {count.ExplainedNonZeroBytes}");
            sb.AppendLine($"Unexplained      : {count.UnexplainedNonZeroBytes}");
        }
        else if (page is TableBTreeLeafPage tlp)
        {
            var count = tlp.FreeSpaceResidual();
            if (count.NonZeroBytes == 0) return "";
            sb.AppendLine("Free space after recovery:");
            sb.AppendLine($"Non-zero bytes   : {count.NonZeroBytes}");
            sb.AppendLine($"Explained        : {count.ExplainedNonZeroBytes}");
            sb.AppendLine($"Unexplained      : {count.UnexplainedNonZeroBytes}");
        }
        else if (page.CarvedRecoveredCells.Count > 0)
        {
            var count = ResidualBytes.ForWholePage(page, reservedBytes, page.CarvedRecoveredCells);
            sb.AppendLine("Whole page after carving:");
            sb.AppendLine($"Non-zero bytes   : {count.NonZeroBytes}");
            sb.AppendLine($"Explained        : {count.ExplainedNonZeroBytes}");
            sb.AppendLine($"Unexplained      : {count.UnexplainedNonZeroBytes}");
        }
        return sb.ToString();
    }

    private static string BuildPageSummary(SqlitePage page)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page       : {page.PageNumber}");
        sb.AppendLine($"Type       : {page.PageType}");
        sb.AppendLine($"Size       : {page.PageSize} bytes");

        if (page is UnknownPage unknown)
        {
            if (unknown.DeclaredTypeByte != PageType.Unknown)
                sb.AppendLine($"Type byte  : 0x{(byte)unknown.DeclaredTypeByte:X2} ({unknown.DeclaredTypeByte}) — parse failed");
            if (unknown.ParseError is not null)
                sb.AppendLine($"Parse error: {unknown.ParseError.GetType().Name}: {unknown.ParseError.Message}");
            return sb.ToString();
        }

        if (page is PointerMapPage map)
        {
            sb.AppendLine();
            sb.AppendLine("Pointer map of an auto-vacuum database: what each following page is, and its parent.");
            if (map.Entries.Count > 0)
                sb.AppendLine($"Covers pages     : {map.Entries[0].PageNumber}–{map.Entries[^1].PageNumber}");
            foreach (var group in map.Entries.GroupBy(e => e.Type))
                sb.AppendLine($"{EntryTypeLabel(group.Key),-17}: {group.Count()}");
            return sb.ToString();
        }

        if (page is LockBytePage)
        {
            sb.AppendLine();
            sb.AppendLine("Holds file offset 1 GiB, which SQLite uses only for file locks.");
            sb.AppendLine("SQLite never writes to this page, so nothing in it came from SQLite.");
            return sb.ToString();
        }

        if (page is not BTreePage bp) return sb.ToString();

        sb.AppendLine();
        sb.AppendLine($"First Freeblock  : {bp.FirstFreeblock}");
        sb.AppendLine($"Cell Count       : {bp.CellCount}");
        uint cca = bp.CellContentAreaStart == 0 ? 65536u : bp.CellContentAreaStart;
        sb.AppendLine($"Cell Content At  : {cca} (0x{cca:X4})");
        sb.AppendLine($"Fragmented Bytes : {bp.FragmentedFreeBytes}");
        if (page is TableBTreeLeafPage leaf)
        {
            // Where the fragmented bytes are, found by looking at the page, against the header's count.
            int places  = leaf.ContentAreaGaps.Count(TableBTreeLeafPage.IsFragment);
            int located = leaf.LocatedFragmentBytes;
            if (places > 0 || bp.FragmentedFreeBytes > 0)
                sb.AppendLine($"  Located        : {located} in {places} place{(places == 1 ? "" : "s")}"
                    + (located == bp.FragmentedFreeBytes ? "" : $" (not the header's {bp.FragmentedFreeBytes})"));
        }
        if (bp is BTreeInteriorPage ip)
            sb.AppendLine($"Rightmost Ptr    : {ip.RightmostPointer}");

        if (page is TableBTreeLeafPage tlp)
        {
            sb.AppendLine($"Freeblocks       : {tlp.FreeBlocks.Count}");
            var unaccounted = tlp.ContentAreaGaps.Where(g => !TableBTreeLeafPage.IsFragment(g)).ToList();
            if (unaccounted.Count > 0)
                sb.AppendLine($"Unaccounted gaps : {unaccounted.Count} ({unaccounted.Sum(g => g.Size)} bytes)");
        }

        return sb.ToString();
    }

    private static string EntryTypeLabel(PointerMapEntryType? type) => type switch
    {
        PointerMapEntryType.RootPage  => "Root pages",
        PointerMapEntryType.FreePage  => "Free pages",
        PointerMapEntryType.Overflow1 => "Overflow (first)",
        PointerMapEntryType.Overflow2 => "Overflow (later)",
        PointerMapEntryType.BTree     => "B-tree pages",
        _                             => "Invalid type",
    };

    private static string DescribeEntry(PointerMapEntry e) => e.Type switch
    {
        PointerMapEntryType.RootPage  => "root page",
        PointerMapEntryType.FreePage  => "free page",
        PointerMapEntryType.Overflow1 => $"overflow, first page; cell on page {e.ParentPage}",
        PointerMapEntryType.Overflow2 => $"overflow; follows page {e.ParentPage}",
        PointerMapEntryType.BTree     => $"B-tree page; parent {e.ParentPage}",
        _                             => $"invalid type 0x{e.TypeByte:X2}; parent {e.ParentPage}",
    } + (e.ParentPage != 0 && e.Type is PointerMapEntryType.RootPage or PointerMapEntryType.FreePage
        ? $" (parent {e.ParentPage}, normally 0)" : "");

    /// <summary>Highlights <paramref name="region"/>, leaving out the parts recovered records cover
    /// (<paramref name="recoveredRanges"/>, sorted by start), which get their own highlights.</summary>
    private static void AddRegionHighlights(List<HexHighlight> list, PageUnallocatedRegion region,
        List<(int Start, int End)> recoveredRanges, Color colour, string label)
    {
        if (region.Size <= 0) return;
        int pos = region.Offset;
        int regionEnd = region.Offset + region.Size;
        foreach (var (rStart, rEnd) in recoveredRanges)
        {
            if (rStart >= regionEnd) break;
            if (rEnd <= pos) continue;
            if (pos < rStart)
                list.Add(new HexHighlight(pos, rStart - pos, colour, label));
            pos = Math.Max(pos, rEnd);
        }
        if (pos < regionEnd)
            list.Add(new HexHighlight(pos, regionEnd - pos, colour, label));
    }

    private static IReadOnlyList<HexHighlight> BuildPageHighlights(SqlitePage page)
    {
        var list = new List<HexHighlight>();

        // Cells carved from freed pages — emit before early return so they show on non-BTree pages.
        foreach (var cell in page.CarvedRecoveredCells)
            AddDeletedCellHighlights(list, cell, "Recovered",
                Color.FromRgb( 60, 180, 100),
                Color.FromRgb( 40, 150,  70),
                Color.FromRgb( 40, 160, 180));

        if (page is not BTreePage bp) return list;

        int h = page.HeaderOffset;

        list.Add(new(h + 0, 1, Color.FromRgb( 86, 156, 214), "Page Type"));
        list.Add(new(h + 1, 2, Color.FromRgb( 78, 201, 176), "First Freeblock"));
        list.Add(new(h + 3, 2, Color.FromRgb(220, 220, 170), "Cell Count"));
        list.Add(new(h + 5, 2, Color.FromRgb(206, 145, 120), "Cell Content Area"));
        list.Add(new(h + 7, 1, Color.FromRgb(155, 155, 155), "Fragmented Bytes"));

        int cellPtrStart = h + 8;
        if (bp.IsInterior)
        {
            list.Add(new(h + 8, 4, Color.FromRgb(205, 92, 92), "Rightmost Pointer"));
            cellPtrStart = h + 12;
        }

        for (int i = 0; i < bp.CellPointers.Length; i++)
            list.Add(new(cellPtrStart + i * 2, 2, Color.FromRgb(106, 153, 85), $"Cell Pointer {i}"));

        var payloadSizeColour = Color.FromRgb(180,  80,  80);
        var rowIdColour       = Color.FromRgb(218, 165,  32);
        var headerColourCell  = Color.FromRgb( 70, 170, 210);

        if (page is TableBTreeLeafPage tlp)
        {
            for (int j = 0; j < tlp.Cells.Count; j++)
            {
                var cell      = tlp.Cells[j];
                int cellStart = tlp.CellPointers[j];

                list.Add(new HexHighlight(cellStart, cell.SizeOfPayload.Length,
                    payloadSizeColour, $"Row {cell.RowId.Value} · Payload Size"));

                int rowIdStart = cellStart + cell.SizeOfPayload.Length;
                list.Add(new HexHighlight(rowIdStart, cell.RowId.Length,
                    rowIdColour, $"Row {cell.RowId.Value} · Row ID"));

                int headerStart = rowIdStart + cell.RowId.Length;
                list.Add(new HexHighlight(headerStart, (int)cell.HeaderSize.Value,
                    headerColourCell, $"Row {cell.RowId.Value} · Record Header"));

                int fieldOffset = headerStart + (int)cell.HeaderSize.Value;
                for (int i = 0; i < cell.HeaderEntries.Count; i++)
                {
                    int len = cell.HeaderEntries[i].ContentLength;
                    if (len > 0)
                        list.Add(new HexHighlight(fieldOffset, len, ColumnColour(i), $"Row {cell.RowId.Value} · Col {i}"));
                    fieldOffset += len;
                }
            }
        }
        else if (page is IndexBTreeLeafPage ilp)
        {
            for (int j = 0; j < ilp.Cells.Count; j++)
            {
                var cell      = ilp.Cells[j];
                int cellStart = ilp.CellPointers[j];

                list.Add(new HexHighlight(cellStart, cell.SizeOfPayload.Length,
                    payloadSizeColour, $"Cell {j} · Payload Size"));

                int headerStart = cellStart + cell.SizeOfPayload.Length;
                list.Add(new HexHighlight(headerStart, (int)cell.HeaderSize.Value,
                    headerColourCell, $"Cell {j} · Record Header"));

                int fieldOffset = headerStart + (int)cell.HeaderSize.Value;
                for (int i = 0; i < cell.HeaderEntries.Count; i++)
                {
                    int len = cell.HeaderEntries[i].ContentLength;
                    if (len > 0)
                        list.Add(new HexHighlight(fieldOffset, len, ColumnColour(i), $"Cell {j} · Col {i}"));
                    fieldOffset += len;
                }
            }
        }

        if (page is TableBTreeInteriorPage tip)
        {
            var childPtrColour   = Color.FromRgb(205,  92,  92); // same red as rightmost pointer
            var dividerKeyColour = Color.FromRgb(218, 165,  32); // same gold as leaf rowid
            for (int i = 0; i < tip.Cells.Count; i++)
            {
                int cellOff   = tip.CellPointers[i];
                uint childPage = tip.Cells[i].PageNumber;
                list.Add(new HexHighlight(cellOff, 4, childPtrColour, $"Cell {i} · Child Page {childPage}"));
                var divider = Varint.ReadAt(tip.Data, cellOff + 4);
                list.Add(new HexHighlight(cellOff + 4, divider.Length, dividerKeyColour, $"Cell {i} · Divider Key {divider.Value}"));
            }
        }
        else if (page is IndexBTreeInteriorPage iip)
        {
            var childPtrColour = Color.FromRgb(205, 92, 92);
            for (int i = 0; i < iip.CellPointers.Length; i++)
            {
                int cellOff    = iip.CellPointers[i];
                uint childPage = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(iip.Data.AsSpan(cellOff, 4));
                list.Add(new HexHighlight(cellOff, 4, childPtrColour, $"Cell {i} · Child Page {childPage}"));
            }
        }

        if (page is TableBTreeLeafPage tlpFb)
        {
            var headerColour  = Color.FromRgb(180,  80, 200);
            var contentColour = Color.FromRgb(210, 150, 230);
            foreach (var fb in tlpFb.FreeBlocks)
            {
                list.Add(new HexHighlight((int)fb.PageOffset,     4,                        headerColour,  $"Freeblock header"));
                int contentLen = (int)fb.BlockSize - 4;
                if (contentLen > 0)
                    list.Add(new HexHighlight((int)fb.PageOffset + 4, contentLen, contentColour, $"Freeblock content"));
            }

            var unallocColour = Color.FromRgb(255, 165, 0);
            var recoveredRanges = tlpFb.DeletedCells
                .Concat(tlpFb.CarvedCells)
                .Concat(tlpFb.FreeblockCells)
                .Concat(tlpFb.AnnotatedCells)
                .Select(c => (Start: c.PageOffset, End: c.PageOffset + c.CellByteLengthOnPage))
                .OrderBy(r => r.Start)
                .ToList();

            for (int i = 0; i < tlpFb.UnallocatedRegions.Count; i++)
                AddRegionHighlights(list, tlpFb.UnallocatedRegions[i], recoveredRanges, unallocColour, $"Unallocated Region {i}");

            // Fragmented bytes and unaccounted gaps in the cell content area
            var fragmentColour = Color.FromRgb(150, 150, 150);
            var gapColour      = Color.FromRgb(220,  70, 130);
            int fragmentIndex = 0, gapIndex = 0;
            foreach (var gap in tlpFb.ContentAreaGaps)
            {
                if (TableBTreeLeafPage.IsFragment(gap))
                    AddRegionHighlights(list, gap, recoveredRanges, fragmentColour, $"Fragmented bytes {fragmentIndex++}");
                else
                    AddRegionHighlights(list, gap, recoveredRanges, gapColour, $"Unaccounted gap {gapIndex++}");
            }

            // Deleted cells (via removed cell pointers) — layered on top of unallocated
            foreach (var cell in tlpFb.DeletedCells)
                AddDeletedCellHighlights(list, cell, "Deleted",
                    Color.FromRgb(210, 60,  60),
                    Color.FromRgb(180, 110, 20),
                    Color.FromRgb( 50, 130, 160));

            // Carved cells (found by scanning unallocated space)
            foreach (var cell in tlpFb.CarvedCells)
                AddDeletedCellHighlights(list, cell, "Carved",
                    Color.FromRgb( 60, 180, 100),
                    Color.FromRgb( 40, 150,  70),
                    Color.FromRgb( 40, 160, 180));

            // Freeblock cells (recovered from freeblocks) — highlight full range only
            foreach (var cell in tlpFb.FreeblockCells)
            {
                string rowLabel = cell.RowId.Value >= 0
                    ? $"Freeblock · Row {cell.RowId.Value}"
                    : "Freeblock · Row unknown";
                list.Add(new HexHighlight(cell.PageOffset, cell.CellByteLengthOnPage,
                    Color.FromRgb(60, 140, 220), rowLabel));
            }

            // Manually annotated cells — purple, component breakdown
            foreach (var cell in tlpFb.AnnotatedCells)
                AddDeletedCellHighlights(list, cell, "Annotated",
                    Color.FromRgb(180,  90, 240),
                    Color.FromRgb(140,  60, 210),
                    Color.FromRgb(210, 150, 255));
        }

        return list;
    }

    private static void AddDeletedCellHighlights(List<HexHighlight> list, BTreeLeafCell cell,
        string kind, Color payloadColour, Color rowIdColour, Color headerColour)
    {
        string prefix = $"{kind} · Row {cell.RowId.Value}";
        int pos = cell.PageOffset;

        list.Add(new HexHighlight(pos, cell.SizeOfPayload.Length, payloadColour, $"{prefix} · Payload Size"));
        pos += cell.SizeOfPayload.Length;

        list.Add(new HexHighlight(pos, cell.RowId.Length, rowIdColour, $"{prefix} · Row ID"));
        pos += cell.RowId.Length;

        list.Add(new HexHighlight(pos, (int)cell.HeaderSize.Value, headerColour, $"{prefix} · Record Header"));
        pos += (int)cell.HeaderSize.Value;

        for (int i = 0; i < cell.HeaderEntries.Count; i++)
        {
            int len = cell.HeaderEntries[i].ContentLength;
            if (len > 0)
                list.Add(new HexHighlight(pos, len, ColumnColour(i), $"{prefix} · Col {i}"));
            pos += len;
        }
    }

    private static Color ColumnColour(int columnIndex)
    {
        double hue = columnIndex * 137.508 % 360.0;
        const double s = 0.65;
        const double l = 0.55;

        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs(hue / 60.0 % 2.0 - 1.0));
        double m = l - c / 2.0;

        double r, g, b;
        if      (hue < 60)  { r = c; g = x; b = 0; }
        else if (hue < 120) { r = x; g = c; b = 0; }
        else if (hue < 180) { r = 0; g = c; b = x; }
        else if (hue < 240) { r = 0; g = x; b = c; }
        else if (hue < 300) { r = x; g = 0; b = c; }
        else                { r = c; g = 0; b = x; }

        return Color.FromRgb(
            (byte)((r + m) * 255),
            (byte)((g + m) * 255),
            (byte)((b + m) * 255));
    }
}
