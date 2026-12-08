using System.Collections.ObjectModel;
using ReactiveUI;
using SHARD.Core;
using SHARD.Core.Pages;
using SHARD.Core.Records;
using SHARD.Core.Schema;
using SHARD.Core.WAL;

namespace SHARD.ViewModels;

public sealed class WalViewModel : ViewModelBase
{
    private readonly WalFile _walFile;
    private readonly SqliteForensicDatabase _database;
    private readonly IReadOnlyDictionary<uint, string> _pageTableMap;

    public WalFile WalFile  => _walFile;
    public string WalPath   { get; }
    public string TabHeader => $"WAL ({Frames.Count} frames)";

    public ObservableCollection<InfoRow>               HeaderRows { get; } = [];
    /// <summary>Every frame, in file order (frame N is at index N - 1).</summary>
    public ObservableCollection<WalFrameEntryViewModel> Frames    { get; } = [];
    /// <summary>The frames the list shows: all of them, or only unmatched ones.</summary>
    public ObservableCollection<WalFrameEntryViewModel> VisibleFrames { get; } = [];

    // ── Unmatched frames and assigning them to a table ───────────────────────

    private bool _showUnmatchedOnly;
    /// <summary>Show only table leaf frames WAL recovery couldn't attribute to a table and that
    /// haven't been added to one by hand yet.</summary>
    public bool ShowUnmatchedOnly
    {
        get => _showUnmatchedOnly;
        set
        {
            this.RaiseAndSetIfChanged(ref _showUnmatchedOnly, value);
            RefreshVisibleFrames();
        }
    }

    private int _unmatchedCount;
    public int UnmatchedCount
    {
        get => _unmatchedCount;
        private set
        {
            this.RaiseAndSetIfChanged(ref _unmatchedCount, value);
            this.RaisePropertyChanged(nameof(UnmatchedFilterLabel));
            this.RaisePropertyChanged(nameof(HasUnmatched));
        }
    }
    public bool   HasUnmatched         => _unmatchedCount > 0;
    public string UnmatchedFilterLabel => $"No table only ({_unmatchedCount})";

    // Every table frames could be added to; AssignableTables narrows it to those the selection fits
    private IReadOnlyList<TableSchema> _allTables = [];

    /// <summary>The tables every record in the selected unmatched frames fits (see
    /// <see cref="RecordFit"/>): the only ones offered.</summary>
    public ObservableCollection<AssignableTableViewModel> AssignableTables { get; } = [];

    private AssignableTableViewModel? _assignTable;
    public AssignableTableViewModel? AssignTable
    {
        get => _assignTable;
        set
        {
            this.RaiseAndSetIfChanged(ref _assignTable, value);
            this.RaisePropertyChanged(nameof(CanAssign));
        }
    }

    /// <summary>Shown in the empty table list: why there's nothing to choose.</summary>
    public string AssignTablePlaceholder => SelectedUnmatchedFrameNumbers.Count == 0
        ? "Select frames first"
        : AssignableTables.Count == 0 ? "No table fits these records" : "Table…";

    private IReadOnlyList<WalFrameEntryViewModel> _selectedFrames = [];
    /// <summary>The selected frames that are unmatched: the ones "Add records" adds.</summary>
    public IReadOnlyList<int> SelectedUnmatchedFrameNumbers =>
        _selectedFrames.Where(f => f.IsUnmatched).Select(f => f.FrameIndex).ToList();

    public bool   CanAssign   => _assignTable is not null && SelectedUnmatchedFrameNumbers.Count > 0;
    public string AssignLabel => SelectedUnmatchedFrameNumbers.Count switch
    {
        0 => "Select unmatched frames (Ctrl/Shift-click, Ctrl+A) to add their records to",
        1 => "Add records from the selected unmatched frame to",
        var n => $"Add records from {n} selected unmatched frames to",
    };

    /// <summary>Called by the view as the list's selection changes (it allows several).</summary>
    public void SetSelectedFrames(IReadOnlyList<WalFrameEntryViewModel> frames)
    {
        _selectedFrames = frames;
        RefreshAssignableTables();
    }

    /// <summary>Offers only the tables the selected unmatched frames' records all fit, keeping the
    /// chosen one if it still fits.</summary>
    private void RefreshAssignableTables()
    {
        var pages = _selectedFrames
            .Where(f => f.IsUnmatched && f.Frame.Page is TableBTreeLeafPage)
            .Select(f => (TableBTreeLeafPage)f.Frame.Page)
            .ToList();
        var fitting = pages.Count == 0
            ? []
            : RecordFit.FittingTables(_allTables, pages)
                .Select(t => new AssignableTableViewModel(t.Schema.TableName, t.TypeMismatches))
                .ToList();

        string? keep = _assignTable?.Name;
        AssignableTables.Clear();
        foreach (var t in fitting) AssignableTables.Add(t);
        AssignTable = AssignableTables.FirstOrDefault(t => t.Name == keep)
                   ?? (AssignableTables.Count == 1 ? AssignableTables[0] : null);

        this.RaisePropertyChanged(nameof(AssignLabel));
        this.RaisePropertyChanged(nameof(AssignTablePlaceholder));
        this.RaisePropertyChanged(nameof(CanAssign));
    }

    /// <summary>Marks which frames are unmatched and which were assigned to a table by hand, and
    /// the tables they can be assigned to.</summary>
    public void SetMatchState(IReadOnlyCollection<int> unmatchedFrames,
        IReadOnlyDictionary<int, IReadOnlyList<string>> assignedFrames, IReadOnlyList<TableSchema> tables)
    {
        var unmatched = unmatchedFrames.ToHashSet();
        foreach (var frame in Frames)
        {
            frame.IsUnmatched    = unmatched.Contains(frame.FrameIndex);
            frame.AssignedTables = assignedFrames.GetValueOrDefault(frame.FrameIndex) ?? [];
        }
        int waiting = Frames.Count(AwaitsTable);
        UnmatchedCount = waiting;
        _allTables = tables;

        // Frames just added to a table drop out of the filtered list. With none left, the filter
        // (whose checkbox is then hidden) is turned off rather than left showing an empty list.
        if (waiting == 0 && _showUnmatchedOnly) ShowUnmatchedOnly = false;
        else if (_showUnmatchedOnly) RefreshVisibleFrames();
        RefreshAssignableTables();
    }

    /// <summary>A frame recovery can't attribute to a table that hasn't been added to one by hand:
    /// what the No table filter lists and counts. (An assigned frame stays unmatched, since
    /// automatic recovery still can't place it, but is marked with its table instead.)</summary>
    private static bool AwaitsTable(WalFrameEntryViewModel f) => f.IsUnmatched && f.AssignedTables.Count == 0;

    private void RefreshVisibleFrames()
    {
        var wanted = Frames
            .Where(f => !_showUnmatchedOnly || AwaitsTable(f))
            .ToList();
        if (wanted.SequenceEqual(VisibleFrames)) return; // keeps the list's selection

        var selected = SelectedFrame;
        VisibleFrames.Clear();
        foreach (var f in wanted) VisibleFrames.Add(f);
        if (selected is not null && VisibleFrames.Contains(selected)) SelectedFrame = selected;
    }

    /// <summary>For a page and its table: which of its deleted cells and carved records are copies
    /// of a live row, to label in the page view (see <see cref="PageViewModel"/>).</summary>
    public Func<SqlitePage, string?, Func<BTreeLeafCell, long?>?>? CopyOfLiveRowFor { get; init; }

    private WalFrameEntryViewModel? _selectedFrame;
    public WalFrameEntryViewModel? SelectedFrame
    {
        get => _selectedFrame;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedFrame, value);
            SelectedFrameDetail     = value is not null
                ? new PageViewModel(value.Frame.Page, copyOfLiveRow: CopyOfLiveRowFor?.Invoke(value.Frame.Page, value.TableName))
                : null;
            SelectedFrameComparison = value is not null ? BuildComparison(value.Frame, _walFile.Frames.IndexOf(value.Frame)) : null;
            RefreshTransactionView();
        }
    }

    private PageViewModel? _selectedFrameDetail;
    public PageViewModel? SelectedFrameDetail
    {
        get => _selectedFrameDetail;
        private set => this.RaiseAndSetIfChanged(ref _selectedFrameDetail, value);
    }

    private IPageComparisonViewModel? _selectedFrameComparison;
    public IPageComparisonViewModel? SelectedFrameComparison
    {
        get => _selectedFrameComparison;
        private set
        {
            this.RaiseAndSetIfChanged(ref _selectedFrameComparison, value);
            this.RaisePropertyChanged(nameof(HasComparison));
            this.RaisePropertyChanged(nameof(ShowSingleFrameView));
            this.RaisePropertyChanged(nameof(ShowNoComparisonPlaceholder));
        }
    }
    public bool HasComparison => SelectedFrameComparison is not null;

    /// <summary>Toggle for the Changes tab: aggregate every page touched by the selected
    /// frame's whole transaction, instead of just the selected frame's own page.</summary>
    private bool _showWholeTransaction;
    public bool ShowWholeTransaction
    {
        get => _showWholeTransaction;
        set
        {
            this.RaiseAndSetIfChanged(ref _showWholeTransaction, value);
            this.RaisePropertyChanged(nameof(ShowSingleFrameView));
            this.RaisePropertyChanged(nameof(ShowNoComparisonPlaceholder));
            RefreshTransactionView();
        }
    }

    /// <summary>True while a frame is selected and the per-frame (not whole-transaction) view should render.</summary>
    public bool ShowSingleFrameView => HasComparison && !ShowWholeTransaction;

    /// <summary>True when neither the single-frame nor the whole-transaction view has anything
    /// to show — the selected frame's own page type isn't comparable, and we're not in
    /// whole-transaction mode (which can still have something to show even then).</summary>
    public bool ShowNoComparisonPlaceholder => !HasComparison && !ShowWholeTransaction;

    public ObservableCollection<WalTransactionPageEntryViewModel> TransactionPages { get; } = [];
    public bool HasAnyTransactionChanges { get; private set; }

    public WalViewModel(string walPath, WalFile walFile, SqliteForensicDatabase database)
    {
        WalPath   = walPath;
        _walFile  = walFile;
        _database = database;

        var h = walFile.Header;
        HeaderRows.Add(new InfoRow("Magic Number",        $"0x{h.MagicNumber:X8}"));
        HeaderRows.Add(new InfoRow("File Format Version", $"{h.FileFormatVersion}"));
        HeaderRows.Add(new InfoRow("Database Page Size",  $"{h.DatabasePageSize:N0} bytes"));
        HeaderRows.Add(new InfoRow("Checkpoint Sequence", $"{h.CheckpointSequenceNumber}"));
        HeaderRows.Add(new InfoRow("Salt-1",              $"0x{h.VerificationData.Salt1:X8}"));
        HeaderRows.Add(new InfoRow("Salt-2",              $"0x{h.VerificationData.Salt2:X8}"));
        HeaderRows.Add(new InfoRow("Checksum-1",          $"0x{h.VerificationData.Checksum1:X8}"));
        HeaderRows.Add(new InfoRow("Checksum-2",          $"0x{h.VerificationData.Checksum2:X8}"));
        HeaderRows.Add(new InfoRow("Frame Count",         $"{walFile.Frames.Count}"));
        HeaderRows.Add(new InfoRow("Header Checksum",     walFile.HeaderChecksumValid ? "Valid" : "Invalid (SQLite ignores every frame)"));
        HeaderRows.Add(new InfoRow("Committed Frames",    $"{walFile.CommittedFrameCount} of {walFile.Frames.Count} (what SQLite reads)"));
        if (walFile.ValidationStopReason is { } stop)
            HeaderRows.Add(new InfoRow("SQLite Stops",    stop));
        if (walFile.TrailingBytesOffset is { } trailingOffset)
            HeaderRows.Add(new InfoRow("Trailing Bytes",  $"{walFile.TrailingBytes.Length:N0} bytes at offset {trailingOffset:N0} (partial frame, ignored)"));

        _pageTableMap = database.BuildPageTableMap();
        for (int i = 0; i < walFile.Frames.Count; i++)
            Frames.Add(new WalFrameEntryViewModel(walFile.Frames[i], i + 1, _pageTableMap));
        RefreshVisibleFrames();
    }

    /// <summary>
    /// Compares <paramref name="frame"/>'s page against the last WAL write of that same page
    /// strictly before <paramref name="beforeIndex"/> — or, if there is none, the corresponding
    /// page in the main database. Used both for the single-frame view (beforeIndex = the
    /// frame's own index, i.e. "immediately before this frame") and the whole-transaction view
    /// (beforeIndex = the transaction's start index, i.e. "before this transaction began" — so a
    /// page written twice within the same transaction still diffs against its pre-transaction
    /// state, not just its own previous write).
    /// </summary>
    private IPageComparisonViewModel? BuildComparison(WalFrame frame, int beforeIndex)
    {
        var baselineFrame = _walFile.GetLastFrameForPage(frame.Header.PageNumber, beforeIndex);

        if (frame.Page is TableBTreeLeafPage walLeafPage)
        {
            var columnNames = ColumnNamesFor(frame.Header.PageNumber);

            if (baselineFrame?.Page is TableBTreeLeafPage baselineLeafPage)
            {
                int baselineFrameNumber = _walFile.Frames.IndexOf(baselineFrame) + 1;
                return new PageComparisonViewModel(
                    baselineLeafPage.Compare(walLeafPage),
                    $"Changes vs. frame {baselineFrameNumber}",
                    columnNames);
            }

            return BuildComparisonAgainstDatabase(frame, dbPage =>
                dbPage is TableBTreeLeafPage dbLeafPage
                    ? new PageComparisonViewModel(dbLeafPage.Compare(walLeafPage), "Changes vs. database page", columnNames)
                    : null);
        }

        if (frame.Page is TableBTreeInteriorPage walInteriorPage)
        {
            if (baselineFrame?.Page is TableBTreeInteriorPage baselineInteriorPage)
            {
                int baselineFrameNumber = _walFile.Frames.IndexOf(baselineFrame) + 1;
                return new InteriorPageComparisonViewModel(
                    baselineInteriorPage.Compare(walInteriorPage),
                    $"Changes vs. frame {baselineFrameNumber}");
            }

            return BuildComparisonAgainstDatabase(frame, dbPage =>
                dbPage is TableBTreeInteriorPage dbInteriorPage
                    ? new InteriorPageComparisonViewModel(dbInteriorPage.Compare(walInteriorPage), "Changes vs. database page")
                    : null);
        }

        // TODO: index leaf/interior, overflow, and freelist pages still have no Compare()
        // implementation, so they fall back to "No comparison available for this page type"
        // here — see https://github.com/askclees/SHARD/issues/23.
        return null;
    }

    private IPageComparisonViewModel? BuildComparisonAgainstDatabase(
        WalFrame frame, Func<SqlitePage, IPageComparisonViewModel?> compareAgainstDbPage)
    {
        if (frame.Header.PageNumber > _database.PageCount)
            return null;

        return compareAgainstDbPage(_database.ReadPage(frame.Header.PageNumber));
    }

    /// <summary>Column names of the table that owns <paramref name="pageNumber"/>, or null if unknown.</summary>
    private IReadOnlyList<string>? ColumnNamesFor(uint pageNumber) =>
        _pageTableMap.TryGetValue(pageNumber, out var table)
            ? _database.GetTableSchema(table)?.Columns.Select(c => c.Name).ToList()
            : null;

    private void RefreshTransactionView()
    {
        TransactionPages.Clear();
        HasAnyTransactionChanges = false;

        if (ShowWholeTransaction && SelectedFrame is not null)
        {
            var frame = SelectedFrame.Frame;
            int transactionStart = _walFile.GetTransactionStartIndex(frame);
            var transactionFrames = _walFile.GetTransactionFrames(frame);

            // A page can (rarely) be written more than once within the same transaction —
            // only its last write within the transaction reflects its state at commit time.
            var lastFramePerPage = new Dictionary<uint, WalFrame>();
            foreach (var f in transactionFrames)
                lastFramePerPage[f.Header.PageNumber] = f;

            foreach (var f in lastFramePerPage.Values.OrderBy(f => f.Header.PageNumber))
            {
                _pageTableMap.TryGetValue(f.Header.PageNumber, out var tableName);
                var comparison = BuildComparison(f, transactionStart);
                TransactionPages.Add(new WalTransactionPageEntryViewModel(f.Header.PageNumber, tableName, comparison));
                if (comparison?.HasAnyChanges == true) HasAnyTransactionChanges = true;
            }
        }

        this.RaisePropertyChanged(nameof(HasAnyTransactionChanges));
    }
}
