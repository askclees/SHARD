using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Media;
using ReactiveUI;
using SHARD.Controls;
using SHARD.Core;
using SHARD.Core.Analysis;
using SHARD.Core.Enums;
using SHARD.Core.Integrity;
using SHARD.Core.Journal;
using SHARD.Core.Pages;
using SHARD.Core.Records;
using SHARD.Core.Recovery;
using SHARD.Core.Schema;
using SHARD.Core.Session;
using SHARD.Core.Shadow;
using SHARD.Core.WAL;

namespace SHARD.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase
{
    // ── Loaded database ───────────────────────────────────────────────────
    private string? _currentFilePath;
    public string? CurrentFilePath => _currentFilePath;

    private SqliteForensicDatabase? _database;
    public SqliteForensicDatabase? Database
    {
        get => _database;
        private set
        {
            this.RaiseAndSetIfChanged(ref _database, value);
            _liveRowIndexes.Clear();
            _livePageTableMap = null;
            // CarveTab is a lazily-computed property (built on first access from Database, not a
            // stored field Database's setter would otherwise refresh) — without this, a binding
            // that evaluated CarveTab before any database was open would stay stuck on that
            // stale null result even after one loads.
            this.RaisePropertyChanged(nameof(CarveTab));
        }
    }

    private EvidenceSession? _session;
    private Dictionary<uint, string>? _pageTableMap;
    private readonly Dictionary<string, TableSchema> _manualSchemas  = new();
    private readonly Dictionary<uint, TableSchema>   _freedPageSchemas = new();

    // ── Open / empty state ────────────────────────────────────────────────
    private bool _hasDatabase;
    public bool HasDatabase
    {
        get => _hasDatabase;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasDatabase, value);
            this.RaisePropertyChanged(nameof(HasNoDatabase));
        }
    }
    public bool HasNoDatabase => !HasDatabase;

    // ── Page list (left panel) ────────────────────────────────────────────
    public ObservableCollection<PageListEntryViewModel> Pages         { get; } = [];
    public BulkObservableCollection<PageListEntryViewModel> FilteredPages { get; } = [];

    // ── Page filters ──────────────────────────────────────────────────────
    /// <summary>Has free space: the kinds a page must have any of.</summary>
    public IReadOnlyList<FilterOptionViewModel> FreeSpaceOptions { get; } = [];

    /// <summary>Has recovered records: the kinds a page must have any of.</summary>
    public IReadOnlyList<FilterOptionViewModel> RecoveredOptions { get; } = [];

    private bool _filterMinFreeSpaceEnabled;
    public bool FilterMinFreeSpaceEnabled
    {
        get => _filterMinFreeSpaceEnabled;
        set { this.RaiseAndSetIfChanged(ref _filterMinFreeSpaceEnabled, value); RebuildFilteredPages(); }
    }

    private int _filterMinFreeSpace = 1;
    public int FilterMinFreeSpace
    {
        get => _filterMinFreeSpace;
        set { this.RaiseAndSetIfChanged(ref _filterMinFreeSpace, value); if (_filterMinFreeSpaceEnabled) RebuildFilteredPages(); }
    }

    private bool _filterExcludeRecovered;
    /// <summary>
    /// Makes the free space size filter leave out bytes recovered records (or SQLite structure)
    /// account for. Needs recovery run on every page, so the counts are taken the first time it's
    /// needed and kept until the page list is rebuilt (see <see cref="CountAfterRecoveryThenRebuildAsync"/>).
    /// </summary>
    public bool FilterExcludeRecovered
    {
        get => _filterExcludeRecovered;
        set { this.RaiseAndSetIfChanged(ref _filterExcludeRecovered, value); if (_filterMinFreeSpaceEnabled) RebuildFilteredPages(); }
    }

    private bool _filterNonZeroOnly;
    /// <summary>Makes the free space size filter count only non-zero bytes.</summary>
    public bool FilterNonZeroOnly
    {
        get => _filterNonZeroOnly;
        set { this.RaiseAndSetIfChanged(ref _filterNonZeroOnly, value); if (_filterMinFreeSpaceEnabled) RebuildFilteredPages(); }
    }

    private bool _filterHasDeletedPointers;
    public bool FilterHasDeletedPointers
    {
        get => _filterHasDeletedPointers;
        set { this.RaiseAndSetIfChanged(ref _filterHasDeletedPointers, value); RebuildFilteredPages(); }
    }

    private bool _useOrLogic;
    public bool UseOrLogic
    {
        get => _useOrLogic;
        set
        {
            this.RaiseAndSetIfChanged(ref _useOrLogic, value);
            this.RaisePropertyChanged(nameof(LogicModeLabel));
            RebuildFilteredPages();
        }
    }
    public string LogicModeLabel => UseOrLogic ? "OR" : "AND";

    /// <summary>The drop-down buttons' labels: what is ticked, or "any".</summary>
    public string FreeSpaceFilterLabel => OptionsLabel("Has free space", FreeSpaceOptions);
    public string RecoveredFilterLabel => OptionsLabel("Has recovered records", RecoveredOptions);

    private static string OptionsLabel(string name, IReadOnlyList<FilterOptionViewModel> options)
    {
        var ticked = options.Where(o => o.IsSelected).Select(o => o.Label).ToList();
        return ticked.Count switch
        {
            0 => name,
            1 => $"{name}: {ticked[0]}",
            _ => $"{name}: {ticked.Count} kinds",
        };
    }

    private string _filterCountLabel = "";
    public string FilterCountLabel
    {
        get => _filterCountLabel;
        private set => this.RaiseAndSetIfChanged(ref _filterCountLabel, value);
    }

    private PageFilterSettings CurrentFilter => new(
        Kinds:            (FreeSpaceKind)FreeSpaceOptions.Where(o => o.IsSelected).Sum(o => o.Flag),
        MinBytes:         FilterMinFreeSpaceEnabled ? FilterMinFreeSpace : null,
        ExcludeRecovered: FilterExcludeRecovered,
        NonZeroOnly:      FilterNonZeroOnly,
        Recovered:        (RecoveredRecordKind)RecoveredOptions.Where(o => o.IsSelected).Sum(o => o.Flag),
        DeletedPointers:  FilterHasDeletedPointers,
        UseOr:            UseOrLogic);

    private void OnFilterOptionChanged()
    {
        this.RaisePropertyChanged(nameof(FreeSpaceFilterLabel));
        this.RaisePropertyChanged(nameof(RecoveredFilterLabel));
        RebuildFilteredPages();
    }

    private void RebuildFilteredPages()
    {
        // The after-recovery counts are made on a background thread the first time a filter needs
        // them; the list is rebuilt once they're in, with whatever the filters are by then. While
        // other work runs (e.g. a file loading), counting waits until it's done.
        if (_countingAfterRecovery) return;
        var filter = CurrentFilter;
        if (filter.NeedsRecovery && Database is not null && Pages.Any(p => p.FreeSpaceAfterRecovery is null))
        {
            if (IsLoading) _rebuildWhenIdle = true;
            else _ = CountAfterRecoveryThenRebuildAsync();
            return;
        }

        bool anyTypeSelected = PageTypeFilters.Any(f => f.IsSelected);
        bool hasTableFilter  = !string.IsNullOrEmpty(_filterTableName);

        var matches = new List<PageListEntryViewModel>();
        foreach (var page in Pages)
        {
            if (anyTypeSelected && !PageTypeFilters.Any(f => f.IsSelected && f.PageType == page.PageType))
                continue;
            if (hasTableFilter && page.TableName != _filterTableName)
                continue;
            if (!PageFilter.Matches(page, filter))
                continue;
            matches.Add(page);
        }
        FilteredPages.ReplaceAll(matches);

        FilterCountLabel = FilteredPages.Count == Pages.Count
            ? $"{Pages.Count} pages"
            : $"{FilteredPages.Count} of {Pages.Count} pages";
    }

    // ── Page type filter ──────────────────────────────────────────────────
    public IReadOnlyList<PageTypeToggleViewModel> PageTypeFilters { get; } = [];

    // ── Table filter ──────────────────────────────────────────────────────
    private string? _filterTableName;
    public string? FilterTableName
    {
        get => _filterTableName;
        set
        {
            var actual = value == "All tables" ? null : value;
            this.RaiseAndSetIfChanged(ref _filterTableName, actual);
            RebuildFilteredPages();
        }
    }
    public ObservableCollection<string> AvailableTableNames { get; } = [];
    public bool HasAvailableTableNames => AvailableTableNames.Count > 0;

    private void RefreshAvailableTableNames()
    {
        AvailableTableNames.Clear();
        AvailableTableNames.Add("All tables");
        foreach (var name in Pages.Select(p => p.TableName).Where(n => n != null).Distinct().OrderBy(n => n))
            AvailableTableNames.Add(name!);
        this.RaisePropertyChanged(nameof(HasAvailableTableNames));
    }

    private static PageListEntryViewModel MakePageListEntry(SqlitePage page, string? tableName = null)
    {
        var freeSpace = page is TableBTreeLeafPage tlp ? FreeSpace.CountByKind(tlp) : null;
        bool hasDeletedPointers = page is BTreePage bp && bp.DeletedCellPointers.Count > 0;
        var recovered = page is TableBTreeLeafPage { DeletedCells.Count: > 0 }
            ? RecoveredRecordKind.DeletedPointer : RecoveredRecordKind.None;
        return new PageListEntryViewModel(page.PageNumber, page.PageType, tableName, freeSpace, hasDeletedPointers, recovered);
    }

    /// <summary>
    /// Runs the recovery the Pages tab shows for <paramref name="page"/>: in-tree carving with its
    /// table's schema, carving a dropped table's freed root page, and the records Carve Unknown
    /// Pages stored for it (<paramref name="orphanOffsets"/> if already read, else read now).
    /// </summary>
    private void RunPageRecovery(SqlitePage page, string? tableName, IEnumerable<int>? orphanOffsets = null)
    {
        if (Database is null) return;
        if (page is TableBTreeLeafPage tlp && tableName is not null)
        {
            var schema = Database.GetTableSchema(tableName)
                      ?? (_manualSchemas.TryGetValue(tableName, out var ms) ? ms : null);
            if (schema is not null)
            {
                var rs = RecordStructure.FromSchema(schema);
                tlp.CarveDeletedCells(rs);
                tlp.CarveFreeblockCells(rs);
            }
        }
        else if (_freedPageSchemas.TryGetValue(page.PageNumber, out var freedSchema))
        {
            var rs     = RecordStructure.FromSchema(freedSchema);
            var carved = DeletedRecordParser.CarveRawBytes(page.Data, Database.Header.TextEncoding, rs);
            page.CarvedRecoveredCells.AddRange(carved);
        }
        AddOrphanCarvedCells(page, orphanOffsets);
    }

    // Pages no B-tree claims (the ones Carve Unknown Pages scans) and the freelist trunks among
    // them, read once per open database.
    private HashSet<uint>? _unclaimedPages;
    private IReadOnlyDictionary<uint, FreelistTrunkPage>? _freelistTrunks;

    private bool IsUnclaimed(uint pageNumber)
    {
        if (Database is null) return false;
        if (_unclaimedPages is null)
        {
            try { _unclaimedPages = Database.GetUnclaimedPageNumbers().ToHashSet(); }
            catch { _unclaimedPages = []; }
        }
        return _unclaimedPages.Contains(pageNumber);
    }

    /// <summary>
    /// Finds the unclaimed pages and freelist trunks up front. Each means walking every B-tree,
    /// which takes seconds on a large database, and would otherwise happen the first time a page
    /// is selected, freezing the window on that click.
    /// </summary>
    private void FindUnclaimedPages()
    {
        if (Database is null) return;
        IsUnclaimed(0);
        try { _freelistTrunks ??= OrphanPageCarver.ReadFreelistTrunks(Database); }
        catch { /* left unread; WholePageResidual reads it if a page needs it */ }
    }

    /// <summary>
    /// What recovery leaves unexplained over the whole of an unclaimed <paramref name="page"/>.
    /// Recovered and carved cells count as explained; cells that merely parse as live don't, as no
    /// table owns the page, so its rows aren't recovered until something carves them.
    /// </summary>
    private ResidualCount WholePageResidual(SqlitePage page)
    {
        _freelistTrunks ??= Database is null
            ? new Dictionary<uint, FreelistTrunkPage>()
            : OrphanPageCarver.ReadFreelistTrunks(Database);
        IEnumerable<BTreeLeafCell> cells = page.CarvedRecoveredCells;
        if (page is TableBTreeLeafPage tlp)
            cells = cells.Concat(tlp.DeletedCells).Concat(tlp.CarvedCells)
                .Concat(tlp.FreeblockCells).Concat(tlp.AnnotatedCells);
        return OrphanPageCarver.WholePageResidual(page, Database?.Header.ReservedBytesPerPage ?? 0,
            cells.ToList(), _freelistTrunks);
    }

    /// <summary>
    /// <see cref="FreeSpace.CountWholePage"/> for a page no B-tree claims, explaining the records
    /// recovered from it (see <see cref="WholePageResidual"/>).
    /// </summary>
    private SpaceCount WholePageSpace(SqlitePage page)
    {
        _freelistTrunks ??= Database is null
            ? new Dictionary<uint, FreelistTrunkPage>()
            : OrphanPageCarver.ReadFreelistTrunks(Database);
        IEnumerable<BTreeLeafCell> cells = page.CarvedRecoveredCells;
        if (page is TableBTreeLeafPage tlp)
            cells = cells.Concat(tlp.DeletedCells).Concat(tlp.CarvedCells)
                .Concat(tlp.FreeblockCells).Concat(tlp.AnnotatedCells);
        return OrphanPageCarver.WholePageSpace(page, Database?.Header.ReservedBytesPerPage ?? 0,
            cells.ToList(), _freelistTrunks);
    }

    /// <summary>
    /// Runs the same recovery as selecting a page does on every page in the list not yet counted,
    /// and records its free space after recovery and the kinds of record recovered from it.
    /// </summary>
    private async Task CountAfterRecoveryThenRebuildAsync()
    {
        if (Database is null) return;
        _countingAfterRecovery = true;
        BeginBusy();
        try
        {
            Report("Running recovery on every page…");
            var orphanOffsets = ReadOrphanOffsets();
            var annotatedPages = ReadAnnotatedPages();
            var entries = Pages.ToList();
            var database = Database;
            await InBackground(() => CountAfterRecovery(database, entries, orphanOffsets, annotatedPages));
        }
        catch { /* uncounted pages fall back to their counts as read */ }
        finally
        {
            _countingAfterRecovery = false;
            EndBusy();
        }
        RebuildFilteredPages();
    }

    private bool _countingAfterRecovery;
    private bool _rebuildWhenIdle;

    /// <summary>The offsets Carve Unknown Pages stored for each page, read from the project.</summary>
    private Dictionary<uint, List<int>> ReadOrphanOffsets()
    {
        if (Project is null) return [];
        try
        {
            return Project.ReadAllOrphanCarvedCells()
                .GroupBy(c => c.PageNumber)
                .ToDictionary(g => g.Key, g => g.Select(c => c.CellOffset).ToList());
        }
        catch { return []; } // nothing carved yet, or the project can't be read
    }

    /// <summary>The pages with records annotated by hand, read from the project.</summary>
    private IReadOnlySet<uint> ReadAnnotatedPages()
    {
        if (Project is null) return new HashSet<uint>();
        try { return Project.ReadAnnotatedPages(); }
        catch { return new HashSet<uint>(); } // no recovered tables yet, or the project can't be read
    }

    /// <summary>
    /// Sets <see cref="PageListEntryViewModel.FreeSpaceAfterRecovery"/> and
    /// <see cref="PageListEntryViewModel.Recovered"/> on each of <paramref name="entries"/> not yet
    /// counted. Runs on a background thread: it touches only the entries, pages it reads itself,
    /// and caches filled in while loading.
    /// </summary>
    private void CountAfterRecovery(SqliteForensicDatabase database, List<PageListEntryViewModel> entries,
        Dictionary<uint, List<int>> orphanOffsets, IReadOnlySet<uint> annotatedPages)
    {
        int done = 0;
        foreach (var entry in entries)
        {
            if (++done % 2000 == 0)
                Report($"Running recovery on every page… {done:N0}/{entries.Count:N0} pages");
            if (entry.FreeSpaceAfterRecovery is not null) continue;
            try
            {
                var page = database.ReadPage(entry.PageNumber);
                RunPageRecovery(page, entry.TableName, orphanOffsets.GetValueOrDefault(entry.PageNumber) ?? []);

                var recovered = RecoveredRecordKind.None;
                if (page is TableBTreeLeafPage leaf)
                {
                    if (leaf.DeletedCells.Count > 0)   recovered |= RecoveredRecordKind.DeletedPointer;
                    if (leaf.FreeblockCells.Count > 0) recovered |= RecoveredRecordKind.Freeblock;
                    if (leaf.CarvedCells.Count > 0)    recovered |= RecoveredRecordKind.Carved;
                }
                if (page.CarvedRecoveredCells.Count > 0)        recovered |= RecoveredRecordKind.PageCarved;
                if (annotatedPages.Contains(entry.PageNumber))  recovered |= RecoveredRecordKind.Annotated;
                entry.Recovered = recovered;

                var counts = page is TableBTreeLeafPage tlp
                    ? FreeSpace.CountByKind(tlp, tlp.ExplainedRanges().ToList())
                    : new Dictionary<FreeSpaceKind, SpaceCount>();
                if (IsUnclaimed(entry.PageNumber))
                    counts[FreeSpaceKind.WholePage] = WholePageSpace(page);
                entry.FreeSpaceAfterRecovery = counts;
            }
            catch
            {
                entry.FreeSpaceAfterRecovery = entry.FreeSpace; // fall back to the counts as read
            }
        }
    }

    /// <summary>
    /// Adds the records Carve Unknown Pages carved from <paramref name="page"/> (read back from the
    /// project) to its <see cref="SqlitePage.CarvedRecoveredCells"/>, so they're listed, highlighted
    /// and counted as explained. Each is re-read at its stored offset; its record header gives its
    /// length. Offsets already holding a recovered cell are skipped; a live-looking cell doesn't
    /// count, since on a page no B-tree uses it isn't a live row.
    /// </summary>
    private void AddOrphanCarvedCells(SqlitePage page, IEnumerable<int>? storedOffsets = null)
    {
        if (Project is null || Database is null) return;
        if (storedOffsets is null)
        {
            try { storedOffsets = Project.ReadOrphanCarvedCells(page.PageNumber).Select(c => c.CellOffset).ToList(); }
            catch { return; } // no recovered tables yet, or the project can't be read: nothing to add
        }

        var known = new HashSet<int>(page.CarvedRecoveredCells.Select(c => c.PageOffset));
        if (page is TableBTreeLeafPage tlp)
            known.UnionWith(tlp.DeletedCells.Concat(tlp.CarvedCells)
                .Concat(tlp.FreeblockCells).Concat(tlp.AnnotatedCells).Select(c => c.PageOffset));

        foreach (int offset in storedOffsets.Distinct().Order())
        {
            if (!known.Add(offset)) continue;
            try
            {
                var result = DeletedRecordParser.RecoverBTreeLeafRecord(page.Data, offset, Database.Header.TextEncoding);
                if (result.IsValid) page.CarvedRecoveredCells.Add(result.Cell!);
            }
            catch { /* the stored offset no longer parses (e.g. the evidence changed): skip it */ }
        }
    }

    // Each table's live rows, read the first time one of its pages with deleted cells or carved
    // records is shown, to label the ones that are copies of a live row (see LiveRowIndex)
    private readonly Dictionary<string, LiveRowIndex?> _liveRowIndexes = new(StringComparer.OrdinalIgnoreCase);
    // Which table each page belongs to in that state, for WAL frames and journal records whose page
    // the file doesn't know (e.g. the WAL grew the database)
    private Dictionary<uint, string>? _livePageTableMap;

    /// <summary>
    /// For a leaf page of <paramref name="tableName"/> (in the file, the WAL or the journal): which
    /// of its deleted cells and carved records are copies of a row live in the project's live tables,
    /// which recovery leaves out; null if there's nothing to label. Without a table name, the page
    /// number's table in the live tables' state is used, as recovery does.
    /// </summary>
    private Func<BTreeLeafCell, long?>? CopyOfLiveRowFor(SqlitePage page, string? tableName)
    {
        if (page is not TableBTreeLeafPage tlp) return null;
        if (tlp.DeletedCells.Count + tlp.CarvedCells.Count + tlp.FreeblockCells.Count == 0) return null;
        var source = _session?.LiveTablesSource(Project) ?? Database;
        if (source is null) return null;
        if (string.IsNullOrEmpty(tableName))
        {
            try { _livePageTableMap ??= source.BuildPageTableMap(); }
            catch { _livePageTableMap = []; }
            if (!_livePageTableMap.TryGetValue(page.PageNumber, out tableName)) return null;
        }
        // Recovery doesn't recover SQLite's own tables, so it leaves nothing out of them either
        if (tableName.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) return null;
        if (!_liveRowIndexes.TryGetValue(tableName, out var index))
            _liveRowIndexes[tableName] = index = ReadLiveRows(source, tableName);
        return index is null ? null : cell => index.CopyOf(cell);
    }

    private static LiveRowIndex? ReadLiveRows(SqliteForensicDatabase source, string tableName)
    {
        try
        {
            var row = source.ReadSqliteMaster().FirstOrDefault(r =>
                r.ObjectType == SqliteMasterObjectType.Table && r.RootPage is not null && r.Sql is not null &&
                string.Equals(r.Name, tableName, StringComparison.OrdinalIgnoreCase));
            var schema = row is null ? null : CreateTableParser.ExtractTableSchema(row.Sql!);
            return schema is null ? null : LiveRowIndex.FromRows(schema, source.ReadTableRows(row!.RootPage!.Value));
        }
        catch { return null; } // the table can't be read: show its pages without labels
    }

    // ── Selected page (left panel selection; right panel detail) ─────────
    private PageListEntryViewModel? _selectedPage;
    public PageListEntryViewModel? SelectedPage
    {
        get => _selectedPage;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedPage, value);
            SqlitePage? page = value is not null && Database is not null
                ? Database.ReadPage(value.PageNumber)
                : null;
            if (page is not null) RunPageRecovery(page, value!.TableName);
            SelectedPageDetail = page is not null
                ? new PageViewModel(page, Database?.Header.ReservedBytesPerPage ?? 0,
                    IsUnclaimed(page.PageNumber) ? () => WholePageResidual(page) : null,
                    CopyOfLiveRowFor(page, value!.TableName))
                : null;
            LastRecoveryResult = null;
            this.RaisePropertyChanged(nameof(CanTryRecoverRecord));
        }
    }

    private PageViewModel? _selectedPageDetail;
    public PageViewModel? SelectedPageDetail
    {
        get => _selectedPageDetail;
        private set
        {
            this.RaiseAndSetIfChanged(ref _selectedPageDetail, value);
        }
    }

    // ── Overview panel info rows ──────────────────────────────────────────
    public ObservableCollection<InfoRow> DatabaseInfoRows { get; } = [];

    // ── Evidence integrity ────────────────────────────────────────────────
    private string? _integrityWarning;
    /// <summary>Set when a hash check finds an evidence file changed, missing or added; shown as
    /// a banner above the status bar until the file is closed or a later check passes.</summary>
    public string? IntegrityWarning
    {
        get => _integrityWarning;
        private set
        {
            this.RaiseAndSetIfChanged(ref _integrityWarning, value);
            this.RaisePropertyChanged(nameof(HasIntegrityWarning));
        }
    }
    public bool HasIntegrityWarning => IntegrityWarning is not null;

    // ── Raw bytes + highlights for the HexView ────────────────────────────
    private byte[] _headerBytes = [];
    public byte[] HeaderBytes
    {
        get => _headerBytes;
        private set => this.RaiseAndSetIfChanged(ref _headerBytes, value);
    }

    private IReadOnlyList<HexHighlight> _headerHighlights = [];
    public IReadOnlyList<HexHighlight> HeaderHighlights
    {
        get => _headerHighlights;
        private set => this.RaiseAndSetIfChanged(ref _headerHighlights, value);
    }

    // ── Schema (sqlite_master) rows + selection ───────────────────────────
    public ObservableCollection<SqliteMasterRow> SchemaRows { get; } = [];

    private SqliteMasterRow? _selectedSchemaRow;
    public SqliteMasterRow? SelectedSchemaRow
    {
        get => _selectedSchemaRow;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedSchemaRow, value);
            this.RaisePropertyChanged(nameof(HasSchemaSelection));
            if (value is not null && Database is not null)
            {
                SchemaPageBytes  = Database.ReadPage(value.PageNumber).Data;
                SchemaHighlights = [new HexHighlight(value.CellOffset, value.CellLength, Color.FromRgb(78, 201, 176), value.Name)];
            }
            else if (_selectedDeletedSchemaRow is null)
            {
                SchemaPageBytes  = [];
                SchemaHighlights = [];
            }
        }
    }

    // ── Deleted schema rows + selection ───────────────────────────────────
    public ObservableCollection<DeletedSchemaRowViewModel> DeletedSchemaRows { get; } = [];
    public bool HasDeletedSchemaRows => DeletedSchemaRows.Count > 0;
    public string DeletedSchemaHeader => DeletedSchemaRows.Count > 0
        ? $"Deleted Tables ({DeletedSchemaRows.Count})"
        : "Deleted Tables";

    private DeletedSchemaRowViewModel? _selectedDeletedSchemaRow;
    public DeletedSchemaRowViewModel? SelectedDeletedSchemaRow
    {
        get => _selectedDeletedSchemaRow;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedDeletedSchemaRow, value);
            this.RaisePropertyChanged(nameof(HasSchemaSelection));
            if (value is not null && Database is not null)
            {
                SchemaPageBytes  = Database.ReadPage(value.PageNumber).Data;
                SchemaHighlights = [new HexHighlight(value.CellOffset, value.CellLength, Color.FromRgb(220, 140, 40), value.Name ?? "deleted")];
                LoadRecoveredRecords(value);
            }
            else
            {
                if (_selectedSchemaRow is null)
                {
                    SchemaPageBytes  = [];
                    SchemaHighlights = [];
                }
                ClearRecoveredRecords();
            }
        }
    }

    public bool HasSchemaSelection => _selectedSchemaRow is not null || _selectedDeletedSchemaRow is not null;

    // ── Recovered records from a valid deleted table ───────────────────────
    public ObservableCollection<RecoveredDeletedRecordViewModel> RecoveredDeletedRecords { get; } = [];
    public bool HasRecoveredDeletedRecords => RecoveredDeletedRecords.Count > 0;
    public string RecoveredDeletedRecordsHeader => RecoveredDeletedRecords.Count > 0
        ? $"Records ({RecoveredDeletedRecords.Count})"
        : "Records";

    private void LoadRecoveredRecords(DeletedSchemaRowViewModel vm)
    {
        ClearRecoveredRecords();
        if (vm.RootPageStatus != RootPageStatus.Valid) return;
        if (!vm.RootPage.HasValue || Database is null) return;

        TableSchema? schema = vm.Sql is not null
            ? CreateTableParser.ExtractTableSchema(vm.Sql)
            : null;

        try
        {
            foreach (var row in Database.ReadTableRows(vm.RootPage.Value))
                RecoveredDeletedRecords.Add(new RecoveredDeletedRecordViewModel(row, schema));
        }
        catch { /* non-fatal — show whatever was read */ }

        this.RaisePropertyChanged(nameof(HasRecoveredDeletedRecords));
        this.RaisePropertyChanged(nameof(RecoveredDeletedRecordsHeader));
    }

    private void ClearRecoveredRecords()
    {
        RecoveredDeletedRecords.Clear();
        this.RaisePropertyChanged(nameof(HasRecoveredDeletedRecords));
        this.RaisePropertyChanged(nameof(RecoveredDeletedRecordsHeader));
    }

    private byte[] _schemaPageBytes = [];
    public byte[] SchemaPageBytes
    {
        get => _schemaPageBytes;
        private set => this.RaiseAndSetIfChanged(ref _schemaPageBytes, value);
    }

    private IReadOnlyList<HexHighlight> _schemaHighlights = [];
    public IReadOnlyList<HexHighlight> SchemaHighlights
    {
        get => _schemaHighlights;
        private set => this.RaiseAndSetIfChanged(ref _schemaHighlights, value);
    }

    // ── Search tab ────────────────────────────────────────────────────────────
    public SearchViewModel SearchTab { get; }

    // ── Query tab ─────────────────────────────────────────────────────────────
    public QueryViewModel QueryTab { get; }

    // ── WAL file ──────────────────────────────────────────────────────────
    private WalViewModel? _walTab;
    public WalViewModel? WalTab
    {
        get => _walTab;
        private set
        {
            this.RaiseAndSetIfChanged(ref _walTab, value);
            this.RaisePropertyChanged(nameof(HasWal));
        }
    }
    public bool HasWal => WalTab is not null;

    // ── Rollback journal file ────────────────────────────────────────────
    // A database is in either WAL or rollback-journal mode, so only one of WalTab / JournalTab
    // is ever set: loading one clears the other.
    private JournalViewModel? _journalTab;
    public JournalViewModel? JournalTab
    {
        get => _journalTab;
        private set
        {
            this.RaiseAndSetIfChanged(ref _journalTab, value);
            this.RaisePropertyChanged(nameof(HasJournal));
        }
    }
    public bool HasJournal => JournalTab is not null;

    // ── Shadow project ───────────────────────────────────────────────────
    private ShadowProject? _project;
    public ShadowProject? Project
    {
        get => _project;
        private set
        {
            this.RaiseAndSetIfChanged(ref _project, value);
            _liveRowIndexes.Clear();
            _livePageTableMap = null;
            this.RaisePropertyChanged(nameof(HasProject));
            this.RaisePropertyChanged(nameof(ProjectFolderPath));
            this.RaisePropertyChanged(nameof(CanTryRecoverRecord));
        }
    }
    public bool HasProject => Project is not null;
    public string? ProjectFolderPath => Project?.IsUnsaved == true ? "(unsaved)" : Project?.ProjectFolder;

    // ── Carve Unknown Pages tab ──────────────────────────────────────────────
    // Lazily created the first time the tab is actually opened (Avalonia's TabControl only
    // realizes — and therefore binds — a tab's content once it's selected), since building the
    // Focused review grid reads every candidate table's live rows. Once created it stays alive
    // for the rest of the session, so edited ranges survive switching tabs and coming back.
    private CarveUnknownPagesViewModel? _carveTab;
    public CarveUnknownPagesViewModel? CarveTab =>
        _carveTab ??= Database is not null ? new CarveUnknownPagesViewModel(Database) : null;

    /// <summary>Exports the Carve Unknown Pages tab's current include/exclude and Focused-range
    /// tuning to <paramref name="filePath"/> as JSON (see <see cref="CarvingProfile"/>).</summary>
    public void ExportCarvingParameters(string filePath)
    {
        if (CarveTab is not { } carveTab) { StatusText = "No database open."; return; }
        try
        {
            string? sourceName = CurrentFilePath is { } p ? Path.GetFileName(p) : null;
            File.WriteAllText(filePath, carveTab.BuildExportProfile(sourceName).ToJson());
            StatusText = $"Exported carving parameters to {filePath}";
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to export carving parameters: {ex.Message}";
        }
    }

    /// <summary>
    /// Loads a previously-exported carving profile from <paramref name="filePath"/> and applies it
    /// to the Carve Unknown Pages tab. Returns the reconciliation summary (tables applied/new/
    /// missing, columns ignored) for the caller to display, or null if it couldn't be loaded at
    /// all (already reported via <see cref="StatusText"/> in that case).
    /// </summary>
    public CarveUnknownPagesViewModel.LoadProfileSummary? LoadCarvingParameters(string filePath)
    {
        if (CarveTab is not { } carveTab) { StatusText = "No database open."; return null; }
        try
        {
            var summary = carveTab.LoadProfile(File.ReadAllText(filePath));
            StatusText = $"Loaded carving parameters — {summary.TablesApplied.Count} table(s) applied" +
                (summary.NewTablesNotInProfile.Count > 0 ? $", {summary.NewTablesNotInProfile.Count} new table(s) found" : "");
            return summary;
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to load carving parameters: {ex.Message}";
            return null;
        }
    }

    // ── Record recovery ────────────────────────────────────────────────────
    private int _selectedByteOffset = -1;
    public int SelectedByteOffset
    {
        get => _selectedByteOffset;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedByteOffset, value);
            this.RaisePropertyChanged(nameof(CanTryRecoverRecord));
        }
    }

    public bool CanTryRecoverRecord =>
        Project is not null &&
        SelectedByteOffset >= 0 &&
        SelectedPage?.PageType == PageType.BTreeLeafTable;

    public bool CanSaveRecoveryToProject =>
        HasProject &&
        LastRecoveryResult?.IsValid == true &&
        SelectedPage?.TableName is not null;

    private DeletedBTreeLeafCellResult? _lastRecoveryResult;
    public DeletedBTreeLeafCellResult? LastRecoveryResult
    {
        get => _lastRecoveryResult;
        private set
        {
            this.RaiseAndSetIfChanged(ref _lastRecoveryResult, value);
            this.RaisePropertyChanged(nameof(CanSaveRecoveryToProject));
        }
    }

    /// <summary>
    /// Selects the page with <paramref name="pageNumber"/> in the Pages list.
    /// Returns true when found; false when the page number is unknown.
    /// </summary>
    public bool NavigateToPage(uint pageNumber)
    {
        var entry = Pages.FirstOrDefault(p => p.PageNumber == pageNumber);
        if (entry is null) return false;
        SelectedPage = entry;
        return true;
    }

    /// <summary>
    /// Returns the live cell whose byte range contains <paramref name="offset"/>,
    /// or null if the offset does not fall inside any cell on the current page.
    /// </summary>
    public BTreeLeafCell? FindLiveCellAtOffset(int offset)
    {
        if (SelectedPageDetail?.Page is not TableBTreeLeafPage leafPage) return null;
        return leafPage.Cells.FirstOrDefault(c =>
            offset >= c.PageOffset && offset < c.PageOffset + c.CellByteLengthOnPage);
    }

    /// <summary>
    /// Attempts to decode a deleted B-tree leaf record at the current cursor position.
    /// Returns an error string if preconditions are not met, or null on success.
    /// On success, <see cref="LastRecoveryResult"/> is populated.
    /// </summary>
    public string? TryRecoverRecordAtOffset()
    {
        if (SelectedPage?.PageType != PageType.BTreeLeafTable)
                                 return "Record recovery is only available on table leaf pages.";
        if (SelectedPageDetail is null || SelectedByteOffset < 0 || Database is null)
                                 return "No page or byte offset selected.";

        LastRecoveryResult = DeletedRecordParser.RecoverBTreeLeafRecord(
            SelectedPageDetail.PageBytes,
            SelectedByteOffset,
            Database.Header.TextEncoding,
            null);
        return null;
    }

    /// <summary>
    /// Saves the last successful recovery result to the shadow database.
    /// Returns true on success; sets <see cref="StatusText"/> in both cases.
    /// </summary>
    public bool SaveRecoveryToProject()
    {
        if (Project is null || LastRecoveryResult?.IsValid != true || Database is null) return false;
        string? tableName = SelectedPage?.TableName;
        if (tableName is null)
        {
            StatusText = "Cannot save: this page is not associated with a known table.";
            return false;
        }

        var schema = Database.GetTableSchema(tableName);
        if (schema is null)
        {
            StatusText = $"Cannot save: schema for table '{tableName}' could not be read.";
            return false;
        }

        try
        {
            Project.SaveRecoveredRecord(schema, LastRecoveryResult.Cell!, SelectedPage!.PageNumber, SelectedByteOffset);
            StatusText = $"Record saved — RowId {LastRecoveryResult.Cell!.RowId.Value} → " +
                         $"{ShadowDatabaseBuilder.RecoveredTablePrefix}{tableName}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Save failed: {ex.Message}";
            return false;
        }
    }

    // ── Corrupt record annotation ─────────────────────────────────────────

    /// <summary>
    /// Saves a completed corrupt-record annotation to the shadow database and adds the decoded
    /// cell to the page's <see cref="TableBTreeLeafPage.AnnotatedCells"/> so it is highlighted
    /// in the hex view immediately.
    /// Sets <see cref="StatusText"/> in both success and failure cases.
    /// </summary>
    public void SaveCorruptRecordAnnotation(CorruptRecordAnnotationViewModel annotationVm)
    {
        if (Project is null)
        {
            StatusText = "No project open — open or create a project to save records.";
            return;
        }

        string? tableName = SelectedPage?.TableName;
        if (tableName is null)
        {
            StatusText = "Cannot save: this page is not associated with a known table.";
            return;
        }

        try
        {
            annotationVm.SaveToProject(Project, SelectedPage!.PageNumber);
            // So the "Annotated" filter finds the page (taking effect when the filters next change)
            SelectedPage.Recovered |= RecoveredRecordKind.Annotated;
            StatusText = $"Corrupt record annotation saved at offset {SelectedByteOffset} " +
                         $"→ {ShadowDatabaseBuilder.RecoveredTablePrefix}{tableName}";

            // Add the decoded cell to the live page so it is highlighted immediately
            if (SelectedPageDetail?.Page is TableBTreeLeafPage tlp && annotationVm.DecodedCell is { } cell)
            {
                tlp.AnnotatedCells.Add(cell);
                SelectedPageDetail.AddAnnotatedCell(cell);
                SelectedPageDetail.RefreshHighlights();
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Save failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Registers a manually extracted table schema and adds it as a deleted-table entry in the UI.
    /// Creates a shadow table and attempts to carve records from the root page if it is still valid.
    /// </summary>
    public void RegisterManualSchema(
        TableSchema schema, long? rootPage, string? sql,
        uint onPageNumber, int cellOffset, int cellLength)
    {
        // Keep in the manual schema map so navigating to the root page uses the correct columns.
        _manualSchemas[schema.TableName] = schema;

        // Determine root page validity.
        uint? rootPageUint = rootPage is > 0 and <= (long)uint.MaxValue ? (uint)rootPage.Value : null;
        RootPageStatus rootPageStatus = RootPageStatus.Invalid;
        if (rootPageUint.HasValue && Database is not null)
        {
            try
            {
                var pg = Database.ReadPage(rootPageUint.Value);
                if (pg is TableBTreeLeafPage)
                {
                    bool isClaimed = _pageTableMap?.ContainsKey(rootPageUint.Value) == true;
                    rootPageStatus = isClaimed ? RootPageStatus.Reused : RootPageStatus.Valid;
                }
                else
                {
                    rootPageStatus = RootPageStatus.Freed;
                }
            }
            catch { rootPageStatus = RootPageStatus.Invalid; }
        }

        // Build a synthetic sqlite_master entry and add it to the Deleted Tables panel.
        var masterRow = new SqliteMasterRow
        {
            ObjectType = SqliteMasterObjectType.Table,
            Name       = schema.TableName,
            TableName  = schema.TableName,
            RootPage   = rootPageUint,
            Sql        = sql,
            PageNumber = onPageNumber,
            CellOffset = cellOffset,
            CellLength = cellLength,
        };
        var deletedRow = new DeletedSqliteMasterRow(masterRow, "annotated", rootPageStatus);
        DeletedSchemaRows.Add(new DeletedSchemaRowViewModel(deletedRow));
        this.RaisePropertyChanged(nameof(HasDeletedSchemaRows));
        this.RaisePropertyChanged(nameof(DeletedSchemaHeader));

        // Create shadow table and carve records from the root page when possible.
        if (Project is not null && rootPageStatus == RootPageStatus.Valid && rootPageUint.HasValue && Database is not null)
        {
            try
            {
                var pageNums = Database.GetTreePageNumbers(rootPageUint.Value).ToList();
                Project.AddDeletedTableRecords(schema, Database.ReadTableRows(rootPageUint.Value));
                Project.TagDeletedTablePages(schema.TableName, pageNums);
                StatusText = $"Registered '{schema.TableName}' — records carved from page {rootPageUint}.";
            }
            catch (Exception ex)
            {
                StatusText = $"Registered '{schema.TableName}' but carving failed: {ex.Message}";
            }
        }
        else
        {
            string hint = rootPageUint is { } rp ? $" Navigate to page {rp} to carve records." : "";
            StatusText = $"Registered '{schema.TableName}' ({rootPageStatus}).{hint}";
        }
    }

    // ── Status bar ────────────────────────────────────────────────────────
    private string _statusText = "Open a SQLite database to begin.";
    public string StatusText
    {
        get => _statusText;
        private set => this.RaiseAndSetIfChanged(ref _statusText, value);
    }

    // ── Loading overlay ──────────────────────────────────────────────────
    // LoadFile runs synchronously on the UI thread (see its doc comment), so this
    // reports coarse-grained stage text rather than a true progress percentage —
    // enough to show the user the app hasn't hung on a large evidence file.
    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set => this.RaiseAndSetIfChanged(ref _isLoading, value);
    }

    private string _loadingStatusText = "";
    public string LoadingStatusText
    {
        get => _loadingStatusText;
        private set => this.RaiseAndSetIfChanged(ref _loadingStatusText, value);
    }

    public MainWindowViewModel()
    {
        SearchTab = new SearchViewModel(
            Pages,
            pageNumber => Database?.ReadPage(pageNumber),
            pageNumber => _pageTableMap?.GetValueOrDefault(pageNumber),
            tableName => Database?.GetTableSchema(tableName),
            () => Database?.Header.PageSize ?? 0,
            () => WalTab?.WalFile,
            () => JournalTab?.JournalFile);
        QueryTab  = new QueryViewModel();

        PageTypeFilters = new List<PageTypeToggleViewModel>
        {
            new(PageType.BTreeLeafTable,     RebuildFilteredPages),
            new(PageType.BTreeLeafIndex,     RebuildFilteredPages),
            new(PageType.BTreeInteriorTable, RebuildFilteredPages),
            new(PageType.BTreeInteriorIndex, RebuildFilteredPages),
            new(PageType.Overflow,           RebuildFilteredPages),
            new(PageType.FreelistTrunk,      RebuildFilteredPages),
            new(PageType.FreelistLeaf,       RebuildFilteredPages),
            new(PageType.PointerMap,         RebuildFilteredPages),
            new(PageType.LockByte,           RebuildFilteredPages),
            new(PageType.Unknown,            RebuildFilteredPages),
        };

        FreeSpaceOptions = new List<FilterOptionViewModel>
        {
            new("Freeblocks",        (int)FreeSpaceKind.Freeblocks,      OnFilterOptionChanged),
            new("Fragmented bytes",  (int)FreeSpaceKind.FragmentedBytes, OnFilterOptionChanged,
                "Runs of 1-3 bytes in the cell content area that are neither a cell nor a freeblock"),
            new("Unaccounted gaps",  (int)FreeSpaceKind.UnaccountedGaps, OnFilterOptionChanged,
                "Runs of 4 or more bytes in the cell content area that are neither a cell nor a freeblock"),
            new("Unallocated space", (int)FreeSpaceKind.Unallocated,     OnFilterOptionChanged,
                "The gap between the cell pointer array and the cell content area"),
            new("Whole unused page", (int)FreeSpaceKind.WholePage,       OnFilterOptionChanged,
                "Freelist, orphaned and unknown pages, counted as a whole. Runs recovery on every page the first time it's used."),
        };
        RecoveredOptions = new List<FilterOptionViewModel>
        {
            new("Deleted pointer",              (int)RecoveredRecordKind.DeletedPointer, OnFilterOptionChanged),
            new("Freeblock",                    (int)RecoveredRecordKind.Freeblock,      OnFilterOptionChanged),
            new("Carved (from free space)",     (int)RecoveredRecordKind.Carved,         OnFilterOptionChanged),
            new("Carved (from the whole page)", (int)RecoveredRecordKind.PageCarved,     OnFilterOptionChanged),
            new("Annotated",                    (int)RecoveredRecordKind.Annotated,      OnFilterOptionChanged),
        };
    }

    // ── Actions ───────────────────────────────────────────────────────────

    /// <summary>
    /// Load a SQLite file by path.  Called from the view after the file picker resolves.
    /// Populates <see cref="DatabaseInfoRows"/> and <see cref="Pages"/>. Each slow step (hashing,
    /// scanning pages, building the shadow database, recovery) runs on a background thread, with
    /// progress in the loading overlay, so the window keeps responding on a large file. Does
    /// nothing if other work is already running.
    /// <paramref name="projectFolder"/>, when given (e.g. for a large evidence file the user
    /// chose to build a project for up front), builds the shadow database directly there
    /// instead of a temp file, so the working data doesn't need to be re-saved later —
    /// and, on systems where the temp directory is RAM-backed (e.g. tmpfs on Linux), avoids
    /// implicitly consuming memory for a large database.
    /// </summary>
    public async Task LoadFileAsync(string path, string? projectFolder = null)
    {
        if (IsLoading) return;
        BeginBusy();
        try
        {
            await LoadFileCoreAsync(path, projectFolder);
        }
        finally
        {
            EndBusy();
        }
    }

    private async Task LoadFileCoreAsync(string path, string? projectFolder)
    {
        try
        {
            CloseFile();
            Report("Opening database…");

            var info = new FileInfo(path);

            bool inferZeroedHeader = InferZeroedJournalHeader;
            var hashProgress = ReportHashProgress();
            _session = await InBackground(() => EvidenceSession.Open(path, hashProgress,
                inferZeroedJournalHeader: inferZeroedHeader));
            var session = _session;
            var db = session.Database;

            // The Carve Unknown Pages tab builds its candidates from every table's live rows, which
            // takes seconds on a large database, so it's built here rather than when Database's
            // setter tells bindings it exists.
            Report("Reading tables…");
            (_pageTableMap, _carveTab) = await InBackground(() =>
            {
                CarveUnknownPagesViewModel? carveTab;
                try { carveTab = new CarveUnknownPagesViewModel(db); }
                catch { carveTab = null; } // left for CarveTab to build when first used, as before
                return (db.BuildPageTableMap(), carveTab);
            });
            Database = db;
            _currentFilePath = path;

            var page1 = db.ReadPage(1);
            HeaderBytes      = page1.Data[..100];
            HeaderHighlights = BuildHeaderHighlights();

            var header = db.Header;

            // ── File info ────────────────────────────────────────────────────
            DatabaseInfoRows.Add(new InfoRow("File",                        info.Name));
            DatabaseInfoRows.Add(new InfoRow("Path",                        path));
            DatabaseInfoRows.Add(new InfoRow("Size",                        FormatBytes(info.Length)));
            AddHashRows(_session.Hashes);

            // ── Header fields in byte-offset order ───────────────────────────
            // Offset 0
            DatabaseInfoRows.Add(new InfoRow("Magic (0)",                   header.Magic.TrimEnd('\0')));
            // Offset 16
            DatabaseInfoRows.Add(new InfoRow("Page Size (16)",              $"{header.PageSize:N0} bytes  (raw: {header.PageSizeRaw})"));
            // Offset 18
            DatabaseInfoRows.Add(new InfoRow("Write Version (18)",          $"{header.WriteVersion}  —  {header.WriteVersionName}"));
            // Offset 19
            DatabaseInfoRows.Add(new InfoRow("Read Version (19)",           $"{header.ReadVersion}"));
            // Offset 20
            DatabaseInfoRows.Add(new InfoRow("Reserved Per Page (20)",      $"{header.ReservedBytesPerPage} bytes"));
            // Offset 21
            DatabaseInfoRows.Add(new InfoRow("Max Payload Fraction (21)",   $"{header.MaxEmbeddedPayloadFraction}"));
            // Offset 22
            DatabaseInfoRows.Add(new InfoRow("Min Payload Fraction (22)",   $"{header.MinEmbeddedPayloadFraction}"));
            // Offset 23
            DatabaseInfoRows.Add(new InfoRow("Leaf Payload Fraction (23)",  $"{header.LeafPayloadFraction}"));
            // Offset 24
            DatabaseInfoRows.Add(new InfoRow("File Change Counter (24)",    $"{header.FileChangeCounter}"));
            // Offset 28
            DatabaseInfoRows.Add(new InfoRow("DB Size in Pages (28)",       $"{header.DatabaseSizeInPages:N0}"));
            // Offset 32
            DatabaseInfoRows.Add(new InfoRow("First Freelist Page (32)",    $"{header.FirstFreelistTrunkPage}"));
            // Offset 36
            DatabaseInfoRows.Add(new InfoRow("Total Freelist Pages (36)",   $"{header.TotalFreelistPages:N0}"));
            // Offset 40
            DatabaseInfoRows.Add(new InfoRow("Schema Cookie (40)",          $"{header.SchemaCookie}"));
            // Offset 44
            DatabaseInfoRows.Add(new InfoRow("Schema Format (44)",          $"{header.SchemaFormat}"));
            // Offset 48
            DatabaseInfoRows.Add(new InfoRow("Default Cache Size (48)",     $"{header.DefaultPageCacheSize:N0}"));
            // Offset 52
            DatabaseInfoRows.Add(new InfoRow("Largest Root Page (52)",      $"{header.LargestRootBTreePage}"));
            // Offset 56
            DatabaseInfoRows.Add(new InfoRow("Text Encoding (56)",          $"{header.TextEncoding}  —  {header.TextEncodingName}"));
            // Offset 60
            DatabaseInfoRows.Add(new InfoRow("User Version (60)",           $"{header.UserVersion}"));
            // Offset 64
            DatabaseInfoRows.Add(new InfoRow("Incremental Vacuum (64)",     $"{header.IncrementalVacuumMode}"));
            // Offset 68
            DatabaseInfoRows.Add(new InfoRow("Application ID (68)",         $"0x{header.ApplicationId:X8}"));
            // Offset 72–91: reserved (not shown)
            // Offset 92
            DatabaseInfoRows.Add(new InfoRow("Version Valid For (92)",      $"{header.VersionValidFor}"));
            // Offset 96
            DatabaseInfoRows.Add(new InfoRow("SQLite Version (96)",         $"{header.SqliteVersionNumber}  —  {FormatSqliteVersion(header.SqliteVersionNumber)}"));

            Report("Reading schema…");
            var (schemaRows, deletedSchema) = await InBackground(() =>
            {
                var rows = db.ReadSqliteMaster().ToList();
                List<DeletedSqliteMasterRow> deleted;
                try { deleted = db.ReadDeletedSqliteMaster().ToList(); }
                catch { deleted = []; } // non-fatal — proceed without deleted table data
                return (rows, deleted);
            });
            foreach (var row in schemaRows)
                SchemaRows.Add(row);
            foreach (var deleted in deletedSchema)
                DeletedSchemaRows.Add(new DeletedSchemaRowViewModel(deleted));
            this.RaisePropertyChanged(nameof(HasDeletedSchemaRows));
            this.RaisePropertyChanged(nameof(DeletedSchemaHeader));

            Report($"Scanning pages… 0/{db.PageCount:N0}");
            var scanned = await InBackground(() =>
            {
                var entries = new List<PageListEntryViewModel>();
                foreach (var page in db.ReadAllPages())
                {
                    entries.Add(MakePageListEntry(page));
                    if (entries.Count % 2000 == 0) Report($"Scanning pages… {entries.Count:N0}/{db.PageCount:N0}");
                }
                return entries;
            });
            foreach (var entry in scanned) Pages.Add(entry);
            RefreshAvailableTableNames();
            RebuildFilteredPages();

            HasDatabase = true;
            StatusText = $"{info.Name}  ·  {header.PageSize:N0} bytes/page  ·  {header.TextEncodingName}  ·  {db.PageCount:N0} pages";

            // Build shadow DB immediately so Query and recovery work without a saved project.
            try
            {
                Report("Building shadow database…");
                var (project, warnings) = await InBackground(() => projectFolder is null
                    ? ShadowProject.CreateTemporary(path, session.ShadowSource(), reportProgress: Report,
                                                    evidenceHashes: session.Hashes, layoutDatabase: db)
                    : ShadowProject.Create(path, session.ShadowSource(), projectFolder, reportProgress: Report,
                                           evidenceHashes: session.Hashes, layoutDatabase: db));
                Project = project;

                Report("Recovering deleted records…");
                var droppedTables = DeletedSchemaRows
                    .Where(d => d.RootPage.HasValue && d.Sql is not null)
                    .Select(d => (Schema: CreateTableParser.ExtractTableSchema(d.Sql!), RootPage: d.RootPage!.Value, d.RootPageStatus))
                    .Where(t => t.Schema is not null)
                    .Select(t => (t.Schema!, t.RootPage, t.RootPageStatus))
                    .ToList();

                var recoveredDropped = await InBackground(() => session.RecoverDroppedTables(project, droppedTables));
                foreach (var entry in recoveredDropped.Where(e => e.Status == RootPageStatus.Freed))
                    // Register schema so navigating to the page triggers lazy carving for highlights.
                    _freedPageSchemas[entry.RootPage] = entry.Schema;

                Report("Refreshing page list…");
                QueryTab.SetShadowDatabasePath(project.ShadowDatabasePath);
                await RefreshPagesFromShadowDatabaseAsync();
                if (warnings.Count > 0)
                {
                    string logPath = path + ".warnings.log";
                    File.WriteAllText(logPath, string.Join("\n\n", warnings));
                    StatusText += $"  ·  {warnings.Count} table(s) skipped";
                }
            }
            catch (Exception ex)
            {
                StatusText += $"  ·  Shadow DB failed: {ex.Message}";
            }

            // EvidenceSession has already detected and parsed whichever sidecar matches the
            // database's journal mode; this only populates the tab or reports why it failed.
            if (_session.HasWal)
            {
                Report("Loading WAL file…");
                await LoadWalFileCoreAsync(_session.WalPath, _session.Wal);
            }
            else if (_session.WalError is not null)
            {
                StatusText = $"WAL file could not be loaded: {_session.WalError}";
            }
            else if (_session.HasJournal)
            {
                Report("Loading journal file…");
                await LoadJournalFileCoreAsync(_session.JournalPath, _session.Journal);
            }
            else if (_session.JournalError is not null)
            {
                StatusText = $"Journal file could not be loaded: {_session.JournalError}" +
                             (_session.JournalError.Contains("InferZeroedJournalHeader")
                                 ? " (Recovery → Read Journals with a Zeroed Header, then reopen)" : "");
            }
            if (_session.IgnoredSidecarNote is not null)
                StatusText += $"  ·  {_session.IgnoredSidecarNote}";

            if (AutoCarveUnknownPagesOnOpen)
            {
                Report("Carving unknown pages…");
                var candidates = await InBackground(() => OrphanPageCarver.BuildCandidates(db, CarveMode.Loose));
                await CarveUnknownPagesCoreAsync(candidates);
            }

            Report("Finding pages no table uses…");
            await InBackground(FindUnclaimedPages);

            Report("Labelling row states…");
            await UpdateRowStatesAsync();
        }
        catch (InvalidDataException ex)
        {
            StatusText = $"Not a valid SQLite file: {ex.Message}";
        }
        catch (Exception ex)
        {
            StatusText = $"Error: {ex.Message}";
        }
    }

    /// <summary>
    /// Shows <paramref name="message"/> in the loading overlay. Safe to call from the background
    /// work loading runs: off the UI thread the update is posted to it.
    /// </summary>
    private void Report(string message)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            LoadingStatusText = message;
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (IsLoading) LoadingStatusText = message; });
    }

    // Long-running work runs on a background thread so the window keeps responding (a window
    // that stops handling messages for a few seconds is marked as not responding, even if it
    // still repaints). While any runs, the loading overlay shows and the window's content is
    // disabled; the count lets one step run others without hiding the overlay early.
    private int _busyCount;

    private void BeginBusy()
    {
        if (_busyCount++ == 0) IsLoading = true;
    }

    private void EndBusy()
    {
        if (--_busyCount > 0) return;
        IsLoading = false;
        LoadingStatusText = "";
        if (_rebuildWhenIdle)
        {
            _rebuildWhenIdle = false;
            RebuildFilteredPages();
        }
    }

    /// <summary>Runs <paramref name="work"/> on a background thread.</summary>
    private static Task<T> InBackground<T>(Func<T> work) => Task.Run(work);
    private static Task InBackground(Action work) => Task.Run(work);

    /// <summary>
    /// Returns a hashing progress callback for <see cref="EvidenceSession.Open"/> that reports at
    /// most once per whole percent per file, so pumping the dispatcher doesn't slow hashing down.
    /// </summary>
    private Action<string, long, long> ReportHashProgress()
    {
        string? lastRole = null;
        int lastPercent = -1;
        return (role, done, total) =>
        {
            int percent = total == 0 ? 100 : (int)(done * 100 / total);
            if (role == lastRole && percent == lastPercent) return;
            lastRole = role;
            lastPercent = percent;
            Report($"Hashing {RoleLabel(role)} file… {percent}%");
        };
    }

    private static string RoleLabel(string role) => role switch
    {
        EvidenceFileRole.Database => "database",
        EvidenceFileRole.Wal      => "WAL",
        EvidenceFileRole.Journal  => "journal",
        EvidenceFileRole.Shm      => "SHM",
        _                         => role,
    };

    private void AddHashRows(IReadOnlyList<EvidenceFileHash> hashes)
    {
        foreach (var h in hashes)
        {
            bool isDatabase = h.Role == EvidenceFileRole.Database;
            string prefix = isDatabase ? "" : $"{RoleLabel(h.Role)} ";
            if (!isDatabase)
                DatabaseInfoRows.Add(new InfoRow($"{prefix}Size", FormatBytes(h.Length)));
            DatabaseInfoRows.Add(new InfoRow($"{prefix}MD5",     h.Md5));
            DatabaseInfoRows.Add(new InfoRow($"{prefix}SHA-1",   h.Sha1));
            DatabaseInfoRows.Add(new InfoRow($"{prefix}SHA-256", h.Sha256));
        }
        if (hashes.Count > 0)
            DatabaseInfoRows.Add(new InfoRow("Hashed (UTC)", hashes[^1].HashedUtc.ToString("yyyy-MM-dd HH:mm:ss")));
    }

    /// <summary>Compares the evidence as just opened against the hashes saved with the project.</summary>
    private void CheckProjectHashes(ShadowProject project)
    {
        if (_session is null) return;
        if (project.EvidenceHashes is not { } recorded)
        {
            StatusText += "  ·  project has no recorded evidence hashes (created before hashing was added)";
            return;
        }

        var results = EvidenceHasher.Compare(recorded, _session.Hashes);
        if (results.All(r => r.Status == HashVerificationStatus.Match))
            StatusText += $"  ·  evidence hashes match the project ({results.Count} file{(results.Count == 1 ? "" : "s")})";
        else
            IntegrityWarning = DescribeMismatch(results, "since the project was created");
    }

    /// <summary>Re-hashes the evidence files and reports whether any changed since they were opened.</summary>
    public async Task VerifyEvidenceHashesAsync()
    {
        if (_session is null || IsLoading) return;
        var session = _session;
        BeginBusy();
        try
        {
            var hashProgress = ReportHashProgress();
            var results = await InBackground(() => session.VerifyHashes(hashProgress));
            if (results.All(r => r.Status == HashVerificationStatus.Match))
            {
                IntegrityWarning = null;
                StatusText = $"Evidence hashes verified: {results.Count} file{(results.Count == 1 ? "" : "s")} unchanged since opened";
            }
            else
            {
                IntegrityWarning = DescribeMismatch(results, "since it was opened");
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Hash verification failed: {ex.Message}";
        }
        finally
        {
            EndBusy();
        }
    }

    private static string DescribeMismatch(IReadOnlyList<HashVerification> results, string since)
    {
        var problems = results
            .Where(r => r.Status != HashVerificationStatus.Match)
            .Select(r => $"{RoleLabel(r.Role)} file {r.Status.ToString().ToLowerInvariant()}");
        return $"Evidence has changed {since}: {string.Join(", ", problems)}.";
    }

    /// <summary>Close the current database and reset the UI state.</summary>
    public void CloseFile()
    {
        IntegrityWarning = null;
        _session?.Dispose(); // disposes Database — session owns that lifetime now
        _session = null;
        _carveTab = null; // clear before Database, so Database's setter-driven CarveTab notification sees it already gone
        Database = null;
        _currentFilePath = null;
        _pageTableMap = null;
        Pages.Clear();
        FilteredPages.Clear();
        FilterCountLabel = "";
        AvailableTableNames.Clear();
        FilterTableName = null;
        foreach (var f in PageTypeFilters) f.IsSelected = false;
        DatabaseInfoRows.Clear();
        SchemaRows.Clear();
        SelectedSchemaRow = null;
        DeletedSchemaRows.Clear();
        SelectedDeletedSchemaRow = null;
        this.RaisePropertyChanged(nameof(HasDeletedSchemaRows));
        this.RaisePropertyChanged(nameof(DeletedSchemaHeader));
        ClearRecoveredRecords();
        HeaderBytes      = [];
        HeaderHighlights = [];
        SelectedPage = null;
        HasDatabase  = false;
        WalTab       = null;
        JournalTab   = null;
        _manualSchemas.Clear();
        _freedPageSchemas.Clear();
        _unclaimedPages = null;
        _freelistTrunks = null;
        _project?.Dispose();
        Project      = null;
        StatusText   = "Open a SQLite database to begin.";
        SearchTab.Clear();
        QueryTab.Clear();
    }

    /// <summary>
    /// Save the current temporary project to <paramref name="folderPath"/> on disk,
    /// writing the manifest and persisting the shadow database.
    /// </summary>
    public async Task SaveProjectAsync(string folderPath)
    {
        if (Project is null || IsLoading) return;
        var project = Project;
        BeginBusy();
        try
        {
            Report("Saving project…");
            await InBackground(() => project.SaveTo(folderPath));
            // Saving moves the shadow database into the project folder and deletes the temporary
            // one, which the Query tab would otherwise go on opening (SQLite error 14)
            QueryTab.SetShadowDatabasePath(project.ShadowDatabasePath);
            this.RaisePropertyChanged(nameof(ProjectFolderPath));
            StatusText = $"Project saved to {folderPath}";
        }
        catch (Exception ex)
        {
            StatusText = $"Error saving project: {ex.Message}";
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>
    /// Open an existing project folder: loads its evidence file (re-parsing it byte-level,
    /// same as <see cref="LoadFileAsync"/>) and points the Query tab at the already-built shadow
    /// database, without rebuilding it.
    /// </summary>
    public async Task OpenProjectAsync(string projectFolder)
    {
        if (IsLoading) return;
        BeginBusy();
        try
        {
            var project = ShadowProject.Open(projectFolder);
            await LoadFileCoreAsync(project.EvidenceFilePath, null);

            if (Database is null)
            {
                StatusText = $"Error opening project: failed to load evidence file '{project.EvidenceFilePath}'.";
                return;
            }

            // Replace the temporary shadow project created by LoadFile with the saved one.
            _project?.Dispose();
            Project = project;
            QueryTab.SetShadowDatabasePath(project.ShadowDatabasePath);
            Report("Refreshing page list…");
            await RefreshPagesFromShadowDatabaseAsync();
            StatusText = $"Project opened from {projectFolder}";
            CheckProjectHashes(project);
            await SyncWalToProjectAsync();
            await SyncJournalToProjectAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Error opening project: {ex.Message}";
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>
    /// Replace the live-swept <see cref="Pages"/> list with the persisted, potentially more
    /// accurate classifications (e.g. overflow/freelist) recorded in the shadow database.
    /// </summary>
    private async Task RefreshPagesFromShadowDatabaseAsync()
    {
        if (Project is null) return;
        var project = Project;
        var db = Database;

        try
        {
            var entries = await InBackground(() => project.ReadPageTypes()
                .Select(t =>
                {
                    var page = db?.ReadPage(t.PageNumber);
                    return page is not null
                        ? MakePageListEntry(page, t.TableName)
                        : new PageListEntryViewModel(t.PageNumber, t.Type, t.TableName);
                })
                .ToList());
            Pages.Clear();
            foreach (var entry in entries) Pages.Add(entry);
            RefreshAvailableTableNames();
            RebuildFilteredPages();
        }
        catch (Exception ex)
        {
            StatusText = $"Error reading persisted page classifications: {ex.Message}";
        }
    }

    /// <summary>
    /// Explicit, user-triggered scan of pages with no known owning table (see
    /// <see cref="ShadowProject.CarveUnknownPages"/>). Not part of <see cref="LoadFileAsync"/> —
    /// invoked on demand from the UI (via the Carve Unknown Pages dialog, see
    /// <see cref="CarveUnknownPagesViewModel"/>) or, when <see cref="AutoCarveUnknownPagesOnOpen"/>
    /// is checked, automatically in Standard mode right after a file finishes loading.
    /// </summary>
    public async Task CarveUnknownPagesAsync(IReadOnlyList<(TableSchema Schema, RecordStructure Structure)> candidates)
    {
        if (IsLoading) return;
        BeginBusy();
        try
        {
            Report("Carving unknown pages…");
            await CarveUnknownPagesCoreAsync(candidates);
        }
        finally
        {
            EndBusy();
        }
    }

    private async Task CarveUnknownPagesCoreAsync(IReadOnlyList<(TableSchema Schema, RecordStructure Structure)> candidates)
    {
        if (Database is null || Project is null) return;
        var db = Database;
        var project = Project;
        try
        {
            var (carved, ambiguousSkipped) = await InBackground(() =>
            {
                int n = project.CarveUnknownPages(db, candidates, out int skipped);
                return (n, skipped);
            });
            StatusText = carved > 0
                ? $"Carved {carved} record{(carved == 1 ? "" : "s")} from unknown pages" +
                  (ambiguousSkipped > 0 ? $"  ·  {ambiguousSkipped} ambiguous byte range{(ambiguousSkipped == 1 ? "" : "s")} skipped" : "")
                : "Carve unknown pages: nothing recovered" +
                  (ambiguousSkipped > 0 ? $"  ·  {ambiguousSkipped} ambiguous byte range{(ambiguousSkipped == 1 ? "" : "s")} skipped" : "");
            Report("Refreshing page list…");
            await RefreshPagesFromShadowDatabaseAsync();
            Report("Labelling row states…");
            await UpdateRowStatesAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Carve unknown pages failed: {ex.Message}";
        }
    }

    /// <summary>When true, <see cref="LoadFileAsync"/> automatically runs <see cref="CarveUnknownPagesAsync"/> in loose mode right after a file finishes loading.</summary>
    public bool AutoCarveUnknownPagesOnOpen { get; set; }

    /// <summary>
    /// Experimental: read a journal whose header SQLite zeroed (journal_mode=PERSIST), inferring the
    /// header's values. Saved in the app settings; applies the next time a database or journal is
    /// opened.
    /// </summary>
    public bool InferZeroedJournalHeader
    {
        get => SHARD.Settings.AppSettings.Current.InferZeroedJournalHeader;
        set
        {
            var settings = SHARD.Settings.AppSettings.Current;
            if (settings.InferZeroedJournalHeader == value) return;
            settings.InferZeroedJournalHeader = value;
            try { settings.Save(); } catch { /* still applies for this session */ }
            this.RaisePropertyChanged();
            StatusText = value
                ? "Reading journals with a zeroed header (experimental) — applies the next time a database or journal is opened"
                : "No longer reading journals with a zeroed header — applies the next time a database or journal is opened";
        }
    }

    /// <summary>Loads a WAL file chosen from the "Load WAL File…" menu, which can be any path, not
    /// only the open evidence file's own sibling.</summary>
    public async Task LoadWalFileAsync(string walPath)
    {
        if (IsLoading) return;
        BeginBusy();
        try
        {
            Report("Loading WAL file…");
            await LoadWalFileCoreAsync(walPath, null);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary><paramref name="preloaded"/>, if given, is used instead of re-parsing
    /// <paramref name="walPath"/>: loading a file passes the sibling WAL
    /// <see cref="EvidenceSession.Wal"/> already parsed.</summary>
    private async Task LoadWalFileCoreAsync(string walPath, WalFile? preloaded)
    {
        if (Database is null) return;
        var db = Database;
        try
        {
            var wal = preloaded ?? await InBackground(() =>
                new WalFile(walPath, db.Header.TextEncoding, db.Header.ReservedBytesPerPage, db.Layout));
            WalTab = new WalViewModel(walPath, wal, Database) { CopyOfLiveRowFor = CopyOfLiveRowFor };
            JournalTab = null;
            StatusText += $"  ·  WAL: {wal.Frames.Count} frames";
            StatusText += $" ({wal.CommittedFrameCount} committed)";
            foreach (var problem in EvidenceSession.DescribeWalProblems(wal))
                StatusText += $"  ·  WAL: {problem}";

            // If a project is already open sync immediately; if not, CreateProject/OpenProject
            // will call SyncWalToProjectAsync once the project is set (WAL loads before the project
            // is created/opened in both flows).
            await SyncWalToProjectAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"WAL file could not be loaded: {ex.Message}";
        }
    }

    /// <summary>Loads a rollback journal chosen from the "Load Journal File…" menu into the
    /// Journal tab.</summary>
    public async Task LoadJournalFileAsync(string journalPath)
    {
        if (IsLoading) return;
        BeginBusy();
        try
        {
            Report("Loading journal file…");
            await LoadJournalFileCoreAsync(journalPath, null);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary><paramref name="preloaded"/> is passed when loading a file, where
    /// <see cref="EvidenceSession"/> has already parsed and validated the sibling journal.</summary>
    private async Task LoadJournalFileCoreAsync(string journalPath, RollbackJournalFile? preloaded)
    {
        if (Database is null) return;
        var db = Database;
        try
        {
            var journal = preloaded;
            if (journal is null)
            {
                bool inferZeroedHeader = InferZeroedJournalHeader;
                (journal, string? error) = await InBackground(() => EvidenceSession.LoadJournal(journalPath, db, inferZeroedHeader));
                if (journal is null)
                {
                    StatusText = $"Journal file could not be loaded: {error}";
                    return;
                }
            }

            JournalTab = new JournalViewModel(journalPath, journal, Database) { CopyOfLiveRowFor = CopyOfLiveRowFor };
            WalTab = null;
            int records = JournalTab.Records.Count;
            StatusText += $"  ·  Journal: {records} record{(records == 1 ? "" : "s")} in " +
                          $"{journal.Segments.Count} segment{(journal.Segments.Count == 1 ? "" : "s")}";
            foreach (var problem in EvidenceSession.DescribeJournalProblems(journal))
                StatusText += $"  ·  Journal: {problem}";

            // Same as the WAL: a project exists by now in both LoadFile and the manual menu
            // action; OpenProject calls this again once the saved project replaces it.
            await SyncJournalToProjectAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Journal file could not be loaded: {ex.Message}";
        }
    }

    private async Task SyncJournalToProjectAsync()
    {
        if (Project is null || JournalTab is null || _session is null) return;
        var (session, project, journal) = (_session, Project, JournalTab.JournalFile);
        Report("Recovering journal records…");
        var (recovered, error) = await InBackground(() => session.RecoverJournal(project, journal));
        if (recovered > 0)
            StatusText += $"  ·  {recovered} deleted journal record{(recovered == 1 ? "" : "s")} recovered";
        if (error is not null)
            StatusText += $"  ·  Journal recovery failed: {error}";
        await UpdateRowStatesAsync();
    }

    /// <summary>Recomputes the shadow database's row-state columns (_db_state, _log_state,
    /// _is_current) after a recovery step, against whichever WAL or journal its tab shows.</summary>
    private async Task UpdateRowStatesAsync()
    {
        if (Project is null || _session is null) return;
        var (session, shadowPath, wal, journal) = (_session, Project.ShadowDatabasePath, WalTab?.WalFile, JournalTab?.JournalFile);
        try
        {
            await InBackground(() => session.UpdateRowStates(shadowPath, wal: wal, journal: journal));
        }
        catch (Exception ex)
        {
            StatusText += $"  ·  Row states could not be computed: {ex.Message}";
        }
    }

    private async Task SyncWalToProjectAsync()
    {
        if (Project is null || WalTab is null || _session is null) return;
        var (session, project, walFile) = (_session, Project, WalTab.WalFile);
        Report("Syncing WAL records…");
        var result = await InBackground(() => session.SyncAndRecoverWal(project, walFile));
        if (result.Synced > 0)
            StatusText += $"  ·  {result.Synced} WAL record{(result.Synced == 1 ? "" : "s")} synced";
        if (result.SyncError is not null)
            StatusText += $"  ·  WAL sync failed: {result.SyncError}";
        if (result.Recovered > 0)
            StatusText += $"  ·  {result.Recovered} deleted WAL record{(result.Recovered == 1 ? "" : "s")} recovered";
        if (result.RecoveryError is not null)
            StatusText += $"  ·  WAL deleted recovery failed: {result.RecoveryError}";
        await UpdateRowStatesAsync();
        await RefreshWalMatchStateAsync(reportUnmatched: true);
    }

    /// <summary>Marks the WAL tab's frames that recovery couldn't attribute to a table, and those
    /// already added to one by hand.</summary>
    private async Task RefreshWalMatchStateAsync(bool reportUnmatched = false)
    {
        if (Project is null || WalTab is null || _session is null) return;
        var (session, project, walTab) = (_session, Project, WalTab);
        try
        {
            var (unmatched, assigned, tables) = await InBackground(() => (
                session.FindUnmatchedWalFrames(project, walTab.WalFile),
                EvidenceSession.ReadAssignedWalFrames(project),
                session.TablesForWalFrames(project, walTab.WalFile)));
            walTab.SetMatchState(unmatched, assigned, tables);
            int waiting = unmatched.Count(f => !assigned.ContainsKey(f));
            if (reportUnmatched && waiting > 0)
                StatusText += $"  ·  WAL: {waiting} leaf frame{(waiting == 1 ? "" : "s")} not matched to a table (WAL tab → No table only)";
        }
        catch (Exception ex)
        {
            StatusText += $"  ·  WAL: couldn't check frames against tables: {ex.Message}";
        }
    }

    /// <summary>Adds the records of the WAL tab's selected unmatched frames to the chosen table.</summary>
    public async Task AddSelectedWalFramesToTableAsync()
    {
        if (Project is null || WalTab is null || _session is null || IsLoading) return;
        var (session, project, walTab) = (_session, Project, WalTab);
        var frames = walTab.SelectedUnmatchedFrameNumbers;
        if (walTab.AssignTable?.Name is not { } table || frames.Count == 0) return;

        BeginBusy();
        try
        {
            Report($"Adding records from {frames.Count} WAL frame{(frames.Count == 1 ? "" : "s")} to {table}…");
            var result = await InBackground(() => session.AddWalFramesToTable(project, walTab.WalFile, frames, table));
            var added = frames.Except(result.Rejected.Select(r => r.Frame)).ToList();
            int inserted = result.Inserted;
            var status = new List<string>();
            if (added.Count > 0)
                status.Add($"{inserted} record{(inserted == 1 ? "" : "s")} added to {table} from WAL frame{(added.Count == 1 ? "" : "s")} " +
                           string.Join(", ", added) + (inserted == 0 ? " (all were already live or recovered)" : ""));
            if (result.TypeMismatches > 0)
                status.Add($"{result.TypeMismatches} value{(result.TypeMismatches == 1 ? "" : "s")} of a type {table}'s columns wouldn't hold");
            foreach (var (frame, reason) in result.Rejected)
                status.Add($"frame {frame} not added: {reason}");
            StatusText = string.Join("  ·  ", status);
            await RefreshWalMatchStateAsync();
            await UpdateRowStatesAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't add the WAL frames' records to {table}: {ex.Message}";
        }
        finally
        {
            EndBusy();
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024                => $"{bytes} B",
        < 1024 * 1024         => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024  => $"{bytes / (1024.0 * 1024):F1} MB",
        _                     => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    /// <summary>
    /// Highlights for every field in the 100-byte SQLite database header,
    /// in byte-offset order. Colours are chosen to be distinct and group
    /// related fields visually.
    /// </summary>
    private static IReadOnlyList<HexHighlight> BuildHeaderHighlights() =>
    [
        // Offset  0 — Magic string
        new(  0, 16, Color.FromRgb( 86, 156, 214), "Magic"),
        // Offset 16 — Page size
        new( 16,  2, Color.FromRgb( 78, 201, 176), "Page Size"),
        // Offset 18 — Write version
        new( 18,  1, Color.FromRgb(220, 220, 170), "Write Version"),
        // Offset 19 — Read version
        new( 19,  1, Color.FromRgb(206, 145, 120), "Read Version"),
        // Offset 20 — Reserved bytes per page
        new( 20,  1, Color.FromRgb(155, 155, 155), "Reserved Per Page"),
        // Offset 21-23 — Payload fractions (fixed values; group with same colour)
        new( 21,  1, Color.FromRgb(106, 153, 85),  "Max Payload Fraction"),
        new( 22,  1, Color.FromRgb(106, 153, 85),  "Min Payload Fraction"),
        new( 23,  1, Color.FromRgb(106, 153, 85),  "Leaf Payload Fraction"),
        // Offset 24 — File change counter
        new( 24,  4, Color.FromRgb(255, 215,   0), "File Change Counter"),
        // Offset 28 — Database size in pages
        new( 28,  4, Color.FromRgb(218, 165,  32), "DB Size in Pages"),
        // Offset 32 — First freelist trunk page
        new( 32,  4, Color.FromRgb(205,  92,  92), "First Freelist Page"),
        // Offset 36 — Total freelist pages
        new( 36,  4, Color.FromRgb(178,  34,  34), "Total Freelist Pages"),
        // Offset 40 — Schema cookie
        new( 40,  4, Color.FromRgb(147, 112, 219), "Schema Cookie"),
        // Offset 44 — Schema format
        new( 44,  4, Color.FromRgb(123,  91, 196), "Schema Format"),
        // Offset 48 — Default page cache size
        new( 48,  4, Color.FromRgb(255, 160, 122), "Default Cache Size"),
        // Offset 52 — Largest root b-tree page
        new( 52,  4, Color.FromRgb(255, 127,  80), "Largest Root Page"),
        // Offset 56 — Text encoding
        new( 56,  4, Color.FromRgb( 79, 193, 255), "Text Encoding"),
        // Offset 60 — User version
        new( 60,  4, Color.FromRgb(  0, 191, 255), "User Version"),
        // Offset 64 — Incremental vacuum mode
        new( 64,  4, Color.FromRgb(255,  99,  71), "Incremental Vacuum"),
        // Offset 68 — Application ID
        new( 68,  4, Color.FromRgb(255, 140,   0), "Application ID"),
        // Offset 72-91 — Reserved (not highlighted)
        // Offset 92 — Version valid for
        new( 92,  4, Color.FromRgb(189, 183, 107), "Version Valid For"),
        // Offset 96 — SQLite version number
        new( 96,  4, Color.FromRgb(240, 230, 140), "SQLite Version"),
    ];

    private static string FormatSqliteVersion(uint v)
    {
        // e.g. 3046000 → "3.46.0"
        int major = (int)(v / 1_000_000);
        int minor = (int)(v % 1_000_000 / 1_000);
        int patch = (int)(v % 1_000);
        return $"{major}.{minor}.{patch}";
    }
}
