using Avalonia.Media;
using SHARD.Core.Analysis;
using SHARD.Core.Enums;

namespace SHARD.ViewModels;

/// <summary>Lightweight entry for the Pages tab's list — page number and type, and what its
/// filters need, but no retained page bytes.</summary>
public sealed class PageListEntryViewModel
{
    public uint     PageNumber          { get; }
    public PageType PageType            { get; }
    public string?  TableName           { get; }
    public bool     HasDeletedPointers  { get; }

    /// <summary>A table leaf page's free space by kind, as read (before recovery). The
    /// unexplained counts equal the totals.</summary>
    public IReadOnlyDictionary<FreeSpaceKind, SpaceCount> FreeSpace { get; }

    /// <summary>
    /// The free space by kind after recovery, with what it leaves unexplained, and for a page no
    /// B-tree uses the whole page as <see cref="FreeSpaceKind.WholePage"/>. Null until counted,
    /// which the filters do on demand, as it means running recovery on every page.
    /// </summary>
    public IReadOnlyDictionary<FreeSpaceKind, SpaceCount>? FreeSpaceAfterRecovery { get; set; }

    /// <summary>The kinds of record recovered from the page. Only <see cref="RecoveredRecordKind.DeletedPointer"/>
    /// is known from reading the page; the rest are set when recovery runs on every page.</summary>
    public RecoveredRecordKind Recovered { get; set; }

    public string TypeLabel => PageType.ToString();
    public IBrush TypeBrush => PageTypeBrushes.For(PageType);

    public PageListEntryViewModel(uint pageNumber, PageType pageType, string? tableName = null,
        IReadOnlyDictionary<FreeSpaceKind, SpaceCount>? freeSpace = null,
        bool hasDeletedPointers = false,
        RecoveredRecordKind recovered = RecoveredRecordKind.None)
    {
        PageNumber         = pageNumber;
        PageType           = pageType;
        TableName          = tableName;
        FreeSpace          = freeSpace ?? new Dictionary<FreeSpaceKind, SpaceCount>();
        HasDeletedPointers = hasDeletedPointers;
        Recovered          = recovered;
    }
}
