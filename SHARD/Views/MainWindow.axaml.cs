using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ReactiveUI.Primitives;
using SHARD.Controls;
using SHARD.Core.Enums;
using SHARD.Core.Records;
using SHARD.Core.Recovery;
using SHARD.Core.Schema;
using SHARD.Settings;
using SHARD.ViewModels;

namespace SHARD.Views;

public partial class MainWindow : Window
{
    // SQLite file-type filter used by the open dialog
    private static readonly FilePickerFileType SqliteFilter = new("SQLite Database")
    {
        Patterns           = ["*.db", "*.sqlite", "*.sqlite3", "*.db3"],
        MimeTypes          = ["application/x-sqlite3", "application/vnd.sqlite3"],
        AppleUniformTypeIdentifiers = ["com.apple.sqlite3"],
    };

    private static readonly FilePickerFileType WalFilter = new("SQLite WAL File")
    {
        Patterns = ["*.db-wal", "*.sqlite-wal", "*.wal"],
    };

    private static readonly FilePickerFileType JournalFilter = new("SQLite Rollback Journal")
    {
        Patterns = ["*-journal"],
    };

    public MainWindow()
    {
        InitializeComponent();

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        Title = $"SHARD — SQLite Forensic Analyser v{version?.Major}.{version?.Minor}.{version?.Build}";

        // Wire up named controls
        this.FindControl<MenuItem>("MenuOpen")!.Click          += OnOpenClick;
        this.FindControl<MenuItem>("MenuClose")!.Click         += OnCloseClick;
        this.FindControl<MenuItem>("MenuSaveProject")!.Click   += OnSaveProjectClick;
        this.FindControl<MenuItem>("MenuOpenProject")!.Click   += OnOpenProjectClick;
        this.FindControl<MenuItem>("MenuLoadWal")!.Click       += OnLoadWalClick;
        this.FindControl<MenuItem>("MenuLoadJournal")!.Click   += OnLoadJournalClick;
        this.FindControl<MenuItem>("MenuVerifyHashes")!.Click  += async (_, _) => await Vm.VerifyEvidenceHashesAsync();
        this.FindControl<MenuItem>("MenuSettings")!.Click      += (_, _) => new SettingsWindow().ShowDialog(this);
        this.FindControl<MenuItem>("MenuExit")!.Click          += (_, _) => Close();
        this.FindControl<Button>("BtnOpen")!.Click             += OnOpenClick;

        // Wire PageHexView cursor offset → ViewModel
        this.FindControl<HexView>("PageHexView")!.PropertyChanged += (_, e) =>
        {
            if (e.Property == HexView.CursorOffsetProperty && DataContext is MainWindowViewModel vm)
                vm.SelectedByteOffset = (int)(e.NewValue ?? -1);
        };

        // Drag-and-drop
        AddHandler(DragDrop.DropEvent,     OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);

        // Clean up the open file's temp shadow database (if any — CloseFile no-ops otherwise)
        // however the window closes: the X button, Alt+F4, or Exit (which just calls Close()
        // too, so this covers it as well) — without this, an unsaved project's temp .db is
        // orphaned on disk, since nothing else in the app ever deletes it on a normal quit.
        Closing += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm) vm.CloseFile();
        };

        // Scroll hex view to selected schema row after bindings settle
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.SelectedSchemaRow) && vm.SelectedSchemaRow is { } row)
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            this.FindControl<HexView>("SchemaHexView")?.ScrollToByteOffset(row.CellOffset));

                    if (e.PropertyName is nameof(MainWindowViewModel.HasWal) or nameof(MainWindowViewModel.HasJournal))
                        Avalonia.Threading.Dispatcher.UIThread.Post(() => KeepSelectedTabVisible(vm));
                };

                vm.QueryTab.ResultsUpdated    += (_, _) => RebuildQueryResultColumns(vm.QueryTab);
                vm.QueryTab.NavigationRequested += OnQueryNavigation;
            }
        };
    }

    // The WAL and Journal tabs replace each other (and both hide on close). A hidden TabItem stays
    // selected and keeps showing its now-empty content, so move to whichever tab took its place.
    private void KeepSelectedTabVisible(MainWindowViewModel vm)
    {
        var tabs = this.FindControl<TabControl>("MainTabControl");
        if (tabs?.SelectedItem is not TabItem { IsVisible: false }) return;

        TabItem? replacement = vm.HasWal     ? this.FindControl<TabItem>("WalTabItem")
                             : vm.HasJournal ? this.FindControl<TabItem>("JournalTabItem")
                             : null;
        tabs.SelectedIndex = replacement is not null ? tabs.Items.IndexOf(replacement) : 0;
    }

    // ── Query ────────────────────────────────────────────────────────────────

    private void RebuildQueryResultColumns(QueryViewModel queryTab)
    {
        var grid = this.FindControl<DataGrid>("ResultsGrid");
        if (grid is null) return;

        grid.Columns.Clear();
        for (int i = 0; i < queryTab.ColumnNames.Count; i++)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = queryTab.ColumnNames[i],
                Binding = new Binding($"[{i}]"),
            });
        }
    }

    private void OnQueryBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        if (e.KeyModifiers == KeyModifiers.Shift)
        {
            // Insert a newline at the caret for multi-line SQL
            if (sender is TextBox tb)
            {
                int pos = tb.CaretIndex;
                tb.Text = (tb.Text ?? string.Empty).Insert(pos, "\n");
                tb.CaretIndex = pos + 1;
            }
        }
        else
        {
            Vm.QueryTab.RunQueryCommand.Execute(default).Subscribe();
        }
        e.Handled = true;
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        var file = await (TopLevel.GetTopLevel(this)?.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = "Export Query Results as CSV",
                SuggestedFileName = "query_results.csv",
                FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
            }) ?? Task.FromResult<IStorageFile?>(null));

        if (file is null) return;

        string csv = Vm.QueryTab.BuildCsv();
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new System.IO.StreamWriter(stream, System.Text.Encoding.UTF8);
        await writer.WriteAsync(csv);
    }

    private void OnTableDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: QueryTableViewModel table })
            Vm.QueryTab.RunQueryForTable(table.ActualName);
    }

    private void OnQueryResultDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not DataGrid { SelectedItem: QueryResultRow row }) return;
        Vm.QueryTab.RequestNavigationFromRow(row);
    }

    private void OnQueryNavigation(object? sender, QueryViewModel.QueryNavigationEventArgs e)
    {
        this.FindControl<TabControl>("MainTabControl")!.SelectedIndex = 1;
        if (!Vm.NavigateToPage(e.PageNumber)) return;

        int innerTab = e.RecoveryMethod switch
        {
            Core.Shadow.ShadowDatabaseBuilder.RecoveryMethodDeletedCell => 3,
            Core.Shadow.ShadowDatabaseBuilder.RecoveryMethodCarving     => 4,
            Core.Shadow.ShadowDatabaseBuilder.RecoveryMethodFreeblock   => 4,
            Core.Shadow.ShadowDatabaseBuilder.RecoveryMethodManual      => 4,
            _                                                            => 1,
        };

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            this.FindControl<TabControl>("PageDetailTabControl")!.SelectedIndex = innerTab;
            if (e.CellOffset >= 0)
            {
                Vm.SelectedByteOffset = e.CellOffset;
                var hex = this.FindControl<HexView>("PageHexView");
                hex?.ScrollToByteOffset(e.CellOffset);
                hex?.SetCursorOffset(e.CellOffset);
            }
        });
    }

    // ── Pop-out panels ───────────────────────────────────────────────────────

    private QueryWindow? _queryWindow;

    private void OnQueryPopOut(object? sender, RoutedEventArgs e)
    {
        if (_queryWindow is not null) { _queryWindow.Activate(); return; }
        _queryWindow = new QueryWindow(Vm.QueryTab);
        MainTabControl.SelectedIndex = 1;  // switch to Pages before hiding the Query tab
        QueryTabItem.IsVisible = false;
        _queryWindow.Closed += (_, _) =>
        {
            _queryWindow = null;
            QueryTabItem.IsVisible = true;
        };
        _queryWindow.Show(this);
    }

    private DataInspectorWindow? _pageInspectorWindow;
    private DataInspectorWindow? _searchInspectorWindow;
    private DataInspectorWindow? _walInspectorWindow;
    private DataInspectorWindow? _journalInspectorWindow;

    private void OnPageInspectorPopOut(object? sender, RoutedEventArgs e) =>
        OpenInspectorPopOut(
            w => _pageInspectorWindow = w, () => _pageInspectorWindow,
            "Data Inspector — Page",
            this.FindControl<HexView>("PageHexView")!,
            this.FindControl<Grid>("PageHexGrid")!,
            this.FindControl<GridSplitter>("PageInspectorSplitter")!,
            this.FindControl<DataInspectorControl>("PageDataInspector")!,
            this.FindControl<Grid>("PageContentGrid")!);

    private void OnSearchInspectorPopOut(object? sender, RoutedEventArgs e) =>
        OpenInspectorPopOut(
            w => _searchInspectorWindow = w, () => _searchInspectorWindow,
            "Data Inspector — Search",
            this.FindControl<HexView>("SearchHexView")!,
            this.FindControl<Grid>("SearchHexGrid")!,
            this.FindControl<GridSplitter>("SearchInspectorSplitter")!,
            this.FindControl<DataInspectorControl>("SearchDataInspector")!);

    private void OnWalInspectorPopOut(object? sender, RoutedEventArgs e) =>
        OpenInspectorPopOut(
            w => _walInspectorWindow = w, () => _walInspectorWindow,
            "Data Inspector — WAL",
            this.FindControl<HexView>("WalHexView")!,
            this.FindControl<Grid>("WalHexGrid")!,
            this.FindControl<GridSplitter>("WalInspectorSplitter")!,
            this.FindControl<DataInspectorControl>("WalDataInspector")!,
            this.FindControl<Grid>("WalContentGrid")!);

    private void OnJournalInspectorPopOut(object? sender, RoutedEventArgs e) =>
        OpenInspectorPopOut(
            w => _journalInspectorWindow = w, () => _journalInspectorWindow,
            "Data Inspector — Journal",
            this.FindControl<HexView>("JournalHexView")!,
            this.FindControl<Grid>("JournalHexGrid")!,
            this.FindControl<GridSplitter>("JournalInspectorSplitter")!,
            this.FindControl<DataInspectorControl>("JournalDataInspector")!,
            this.FindControl<Grid>("JournalContentGrid")!);

    private void OpenInspectorPopOut(
        Action<DataInspectorWindow?> setField,
        Func<DataInspectorWindow?> getField,
        string title,
        HexView hexView,
        Grid hexGrid,
        GridSplitter splitter,
        DataInspectorControl inlineInspector,
        Grid? outerContentGrid = null)
    {
        var existing = getField();
        if (existing is not null) { existing.Activate(); return; }

        var win = new DataInspectorWindow(title);
        win.Inspector.Data            = hexView.Data;
        win.Inspector.Offset          = hexView.CursorOffset;
        win.Inspector.SelectionLength = hexView.SelectionLength;

        void OnHexChanged(object? s, AvaloniaPropertyChangedEventArgs pe)
        {
            if      (pe.Property == HexView.DataProperty)            win.Inspector.Data            = hexView.Data;
            else if (pe.Property == HexView.CursorOffsetProperty)    win.Inspector.Offset          = hexView.CursorOffset;
            else if (pe.Property == HexView.SelectionLengthProperty) win.Inspector.SelectionLength = hexView.SelectionLength;
        }

        hexView.PropertyChanged += OnHexChanged;

        // Collapse the splitter and inspector columns in the inner hex grid
        var savedCol0 = hexGrid.ColumnDefinitions[0].Width;
        var savedCol1 = hexGrid.ColumnDefinitions[1].Width;
        var savedCol2 = hexGrid.ColumnDefinitions[2].Width;
        hexGrid.ColumnDefinitions[1].Width = new GridLength(0);
        hexGrid.ColumnDefinitions[2].Width = new GridLength(0);
        splitter.IsVisible        = false;
        inlineInspector.IsVisible = false;

        // Pages/WAL: shrink the outer *,4,* col to Auto so the detail tabs expand.
        // Search: no outer grid — expand inner col 0 to fill the outer * instead.
        GridLength savedOuterCol2 = default;
        if (outerContentGrid is not null)
        {
            savedOuterCol2 = outerContentGrid.ColumnDefinitions[2].Width;
            outerContentGrid.ColumnDefinitions[2].Width = GridLength.Auto;
        }
        else
        {
            hexGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        }

        win.Closed += (_, _) =>
        {
            hexView.PropertyChanged -= OnHexChanged;
            hexGrid.ColumnDefinitions[0].Width = savedCol0;
            hexGrid.ColumnDefinitions[1].Width = savedCol1;
            hexGrid.ColumnDefinitions[2].Width = savedCol2;
            splitter.IsVisible        = true;
            inlineInspector.IsVisible = true;
            if (outerContentGrid is not null)
                outerContentGrid.ColumnDefinitions[2].Width = savedOuterCol2;
            setField(null);
        };

        setField(win);
        win.Show(this);
    }

    // ── File open ────────────────────────────────────────────────────────────

    private async void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title             = "Open SQLite Database",
            AllowMultiple     = false,
            FileTypeFilter    = [SqliteFilter, FilePickerFileTypes.All],
        });

        if (files is [var file])
            await OpenDatabaseFileAsync(file.Path.LocalPath);
    }

    /// <summary>
    /// Opens an evidence file, first prompting for a project folder if it's large enough
    /// that building its shadow database as a temp file is worth avoiding (see
    /// <see cref="AppSettings.LargeDatabaseThresholdBytes"/>, configurable via the
    /// Settings window). Declining the prompt (or a small file) falls back to the normal
    /// temp-backed open. Internal (not private) so <see cref="App"/> can call it for a file
    /// passed on the command line (e.g. a Windows "Open with SHARD" file association).
    /// </summary>
    internal async Task OpenDatabaseFileAsync(string path)
    {
        string? projectFolder = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length >= AppSettings.Current.LargeDatabaseThresholdBytes)
            {
                double gib = info.Length / 1024.0 / 1024.0 / 1024.0;
                var dialog = new CreateProjectWindow(
                    promptMessage: $"This database is {gib:F1} GB. Choose a folder on disk to build the " +
                                   "project there directly, instead of temporary storage that may use memory.",
                    skipButtonText: "Skip");
                var result = await dialog.ShowDialog<CreateProjectResult?>(this);
                if (result is not null)
                    projectFolder = result.FolderPath;
            }
        }
        catch { /* size check is best-effort — fall through to a normal open */ }

        await Vm.LoadFileAsync(path, projectFolder);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) =>
        Vm.CloseFile();

    private async void OnLoadWalClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Open WAL File",
            AllowMultiple  = false,
            FileTypeFilter = [WalFilter, FilePickerFileTypes.All],
        });

        if (files is [var file])
            await Vm.LoadWalFileAsync(file.Path.LocalPath);
    }

    private async void OnLoadJournalClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Open Rollback Journal File",
            AllowMultiple  = false,
            FileTypeFilter = [JournalFilter, FilePickerFileTypes.All],
        });

        if (files is [var file])
            await Vm.LoadJournalFileAsync(file.Path.LocalPath);
    }

    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title         = "Save Project To Folder",
            AllowMultiple = false,
        });

        if (folders is [var folder])
            await Vm.SaveProjectAsync(folder.Path.LocalPath);
    }

    private async void OnOpenProjectClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title         = "Open Project Folder",
            AllowMultiple = false,
        });

        if (folders is [var folder])
            await Vm.OpenProjectAsync(folder.Path.LocalPath);
    }

    // ── Recovery ─────────────────────────────────────────────────────────────

    private async void OnRunStandardCarveClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CarveTab: { } carveTab } vm) return;
        await vm.CarveUnknownPagesAsync(carveTab.RunStandardCandidates());
    }

    private async void OnRunFocusedCarveClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CarveTab: { } carveTab } vm) return;
        await vm.CarveUnknownPagesAsync(carveTab.RunFocusedCandidates());
    }

    private static readonly FilePickerFileType CarvingProfileFilter = new("Carving Profile")
    {
        Patterns = ["*.json"],
    };

    private async void OnExportCarvingParametersClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CarveTab: { } } vm) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title             = "Export Carving Parameters",
            SuggestedFileName = "carving-parameters.json",
            FileTypeChoices   = [CarvingProfileFilter],
        });
        if (file is null) return;

        vm.ExportCarvingParameters(file.Path.LocalPath);
    }

    private async void OnLoadCarvingParametersClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CarveTab: { } } vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Load Carving Parameters",
            AllowMultiple  = false,
            FileTypeFilter = [CarvingProfileFilter, FilePickerFileTypes.All],
        });
        if (files is not [var file]) return;

        var summary = vm.LoadCarvingParameters(file.Path.LocalPath);
        if (summary is null) return; // failure already reported via StatusText

        var resultVm = new CarvingProfileLoadResultViewModel
        {
            AppliedTables  = summary.TablesApplied,
            NewTables      = summary.NewTablesNotInProfile,
            MissingTables  = summary.TablesMissingFromDatabase,
            ColumnWarnings = summary.ColumnsIgnoredPerTable
                .SelectMany(kv => kv.Value.Select(col => $"{kv.Key}.{col}"))
                .ToList(),
        };
        await new CarvingProfileLoadResultWindow(resultVm).ShowDialog(this);
    }

    // ── Drag-and-drop ────────────────────────────────────────────────────────

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var file = e.DataTransfer.TryGetFile();
        if (file is not null)
            await OpenDatabaseFileAsync(file.Path.LocalPath);
        e.Handled = true;
    }

    // ── Cell section expand → scroll hex ─────────────────────────────────────

    private void OnCellSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander exp) return;
        var hexView = this.FindControl<HexView>("PageHexView");
        int offset = exp.DataContext switch
        {
            CellSectionViewModel vm            => vm.ByteOffset,
            RemovableCellSectionViewModel rvm  => rvm.ByteOffset,
            _                                  => -1,
        };
        if (offset < 0) return;
        hexView?.ScrollToByteOffset(offset);
        hexView?.SetCursorOffset(offset);
    }

    private void OnFreeBlockSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: FreeBlockSectionViewModel vm }) return;
        this.FindControl<HexView>("PageHexView")?.ScrollToByteOffset(vm.ByteOffset);
    }

    private void OnWalCellSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: CellSectionViewModel vm }) return;
        var hexView = this.FindControl<HexView>("WalHexView");
        hexView?.ScrollToByteOffset(vm.ByteOffset);
        hexView?.SetCursorOffset(vm.ByteOffset);
    }

    private void OnWalFreeBlockSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: FreeBlockSectionViewModel vm }) return;
        this.FindControl<HexView>("WalHexView")?.ScrollToByteOffset(vm.ByteOffset);
    }

    private void OnJournalCellSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: CellSectionViewModel vm }) return;
        var hexView = this.FindControl<HexView>("JournalHexView");
        hexView?.ScrollToByteOffset(vm.ByteOffset);
        hexView?.SetCursorOffset(vm.ByteOffset);
    }

    private void OnJournalFreeBlockSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: FreeBlockSectionViewModel vm }) return;
        this.FindControl<HexView>("JournalHexView")?.ScrollToByteOffset(vm.ByteOffset);
    }

    private void OnFreeBlockRecordClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FreeBlockRecordEntry entry }) return;
        var hexView = this.FindControl<HexView>("PageHexView");
        hexView?.ScrollToByteOffset(entry.ByteOffset);
        hexView?.SetCursorOffset(entry.ByteOffset);
    }

    private void OnWalFreeBlockRecordClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FreeBlockRecordEntry entry }) return;
        var hexView = this.FindControl<HexView>("WalHexView");
        hexView?.ScrollToByteOffset(entry.ByteOffset);
        hexView?.SetCursorOffset(entry.ByteOffset);
    }

    private void OnJournalFreeBlockRecordClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FreeBlockRecordEntry entry }) return;
        var hexView = this.FindControl<HexView>("JournalHexView");
        hexView?.ScrollToByteOffset(entry.ByteOffset);
        hexView?.SetCursorOffset(entry.ByteOffset);
    }

    private void OnUnallocatedRegionSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: UnallocatedRegionSectionViewModel vm }) return;
        this.FindControl<HexView>("PageHexView")?.ScrollToByteOffset(vm.ByteOffset);
    }

    private void OnWalUnallocatedRegionSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: UnallocatedRegionSectionViewModel vm }) return;
        this.FindControl<HexView>("WalHexView")?.ScrollToByteOffset(vm.ByteOffset);
    }

    private void OnJournalUnallocatedRegionSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: UnallocatedRegionSectionViewModel vm }) return;
        this.FindControl<HexView>("JournalHexView")?.ScrollToByteOffset(vm.ByteOffset);
    }

    // ── Go to offset ─────────────────────────────────────────────────────────
    //
    // Manual counterpart to the click-driven scrolls above: the scrollbar alone is imprecise for
    // landing on a specific offset, especially one already known from elsewhere in the UI (a cell
    // offset, a shard-cli/Python report, etc). Accepts decimal or 0x-prefixed hex; out-of-range
    // input is clamped rather than rejected outright.

    private static void GoToHexOffset(HexView? hexView, TextBox? offsetBox)
    {
        if (hexView is null || offsetBox is null) return;

        string text = offsetBox.Text?.Trim() ?? "";
        if (text.Length == 0) return;

        bool isHex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        string digits = isHex ? text[2..] : text;
        var style = isHex ? NumberStyles.HexNumber : NumberStyles.Integer;
        if (!int.TryParse(digits, style, CultureInfo.InvariantCulture, out int offset)) return;

        int length = hexView.Data?.Length ?? 0;
        if (length == 0) return;
        offset = Math.Clamp(offset, 0, length - 1);

        hexView.SetCursorOffset(offset);
        hexView.ScrollToByteOffset(offset);
    }

    private void OnHdrGoToOffsetClick(object? sender, RoutedEventArgs e) =>
        GoToHexOffset(this.FindControl<HexView>("HdrHexView"), this.FindControl<TextBox>("HdrGoToOffsetBox"));

    private void OnHdrGoToOffsetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnHdrGoToOffsetClick(sender, e);
    }

    private void OnPageGoToOffsetClick(object? sender, RoutedEventArgs e) =>
        GoToHexOffset(this.FindControl<HexView>("PageHexView"), this.FindControl<TextBox>("PageGoToOffsetBox"));

    private void OnPageGoToOffsetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnPageGoToOffsetClick(sender, e);
    }

    private void OnSchemaGoToOffsetClick(object? sender, RoutedEventArgs e) =>
        GoToHexOffset(this.FindControl<HexView>("SchemaHexView"), this.FindControl<TextBox>("SchemaGoToOffsetBox"));

    private void OnSchemaGoToOffsetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnSchemaGoToOffsetClick(sender, e);
    }

    private void OnSearchGoToOffsetClick(object? sender, RoutedEventArgs e) =>
        GoToHexOffset(this.FindControl<HexView>("SearchHexView"), this.FindControl<TextBox>("SearchGoToOffsetBox"));

    private void OnSearchGoToOffsetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnSearchGoToOffsetClick(sender, e);
    }

    private void OnWalGoToOffsetClick(object? sender, RoutedEventArgs e) =>
        GoToHexOffset(this.FindControl<HexView>("WalHexView"), this.FindControl<TextBox>("WalGoToOffsetBox"));

    private void OnWalGoToOffsetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnWalGoToOffsetClick(sender, e);
    }

    private void OnJournalGoToOffsetClick(object? sender, RoutedEventArgs e) =>
        GoToHexOffset(this.FindControl<HexView>("JournalHexView"), this.FindControl<TextBox>("JournalGoToOffsetBox"));

    private void OnJournalGoToOffsetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnJournalGoToOffsetClick(sender, e);
    }

    // ── WAL: unmatched frames ────────────────────────────────────────────────

    private void OnWalFramesSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox list && Vm.WalTab is { } wal)
            wal.SetSelectedFrames(list.SelectedItems?.OfType<WalFrameEntryViewModel>().ToList() ?? []);
    }

    private async void OnAddWalFramesToTableClick(object? sender, RoutedEventArgs e) =>
        await Vm.AddSelectedWalFramesToTableAsync();

    // ── Search ───────────────────────────────────────────────────────────────

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            Vm.SearchTab.SearchCommand.Execute(null);
    }

    private void OnSearchGroupExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: SearchPageGroupViewModel group }) return;
        Vm.SearchTab.SelectedGroup = group;
    }

    // The hit last clicked, so Show in WAL/Journal tab can scroll to it
    private SearchHitViewModel? _lastSearchHit;

    private void OnSearchHitClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SearchHitViewModel hit }) return;
        _lastSearchHit = hit;
        this.FindControl<HexView>("SearchHexView")?.ScrollToByteOffset(hit.Offset);
    }

    /// <summary>Opens a WAL frame's or journal record's hits in its own tab: selects the frame or
    /// record there and scrolls its hex view to the hit last clicked (or the first hit).</summary>
    private void OnSearchShowInTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SearchPageGroupViewModel group }) return;
        var hit = _lastSearchHit is { } last && group.Hits.Contains(last) ? last : group.Hits.FirstOrDefault();

        string tabName, listName, hexName;
        switch (group.Source)
        {
            case Core.Search.SearchSource.Wal when Vm.WalTab is { } wal && group.Index <= wal.Frames.Count:
                var frame = wal.Frames[group.Index - 1];
                if (!wal.VisibleFrames.Contains(frame)) wal.ShowUnmatchedOnly = false; // the filter hides it
                wal.SelectedFrame = frame;
                (tabName, listName, hexName) = ("WalTabItem", "WalFrameList", "WalHexView");
                break;
            case Core.Search.SearchSource.Journal when Vm.JournalTab is { } journal && group.Index <= journal.Records.Count:
                journal.SelectedRecord = journal.Records[group.Index - 1];
                (tabName, listName, hexName) = ("JournalTabItem", "JournalRecordList", "JournalHexView");
                break;
            default:
                return;
        }

        this.FindControl<TabControl>("MainTabControl")!.SelectedItem = this.FindControl<TabItem>(tabName);
        // After the tab has laid out its frame/record list and hex view
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var list = this.FindControl<ListBox>(listName);
            if (list?.SelectedItem is { } item) list.ScrollIntoView(item);
            if (hit is not null) this.FindControl<HexView>(hexName)?.ScrollToByteOffset(hit.Offset);
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    // ── Record recovery ──────────────────────────────────────────────────────

    private async void OnTryRecoverRecordClicked(object? sender, RoutedEventArgs e)
    {
        var overlap = Vm.FindLiveCellAtOffset(Vm.SelectedByteOffset);
        if (overlap is not null)
        {
            bool proceed = await ShowLiveRecordWarning(overlap);
            if (!proceed) return;
        }

        string? preconditionError = Vm.TryRecoverRecordAtOffset();
        if (preconditionError is not null)
        {
            var errDlg = new RecoveryResultWindow(new RecoveryResultViewModel
            {
                IsValid = false,
                Title   = "Cannot decode record",
                Errors  = [preconditionError],
            });
            await errDlg.ShowDialog(this);
            return;
        }

        var result = Vm.LastRecoveryResult!;

        TableSchema? schema = null;
        if (Vm.SelectedPage?.TableName is { } tableName && Vm.Database is not null)
            schema = Vm.Database.GetTableSchema(tableName);

        var vm = new RecoveryResultViewModel
        {
            IsValid  = result.IsValid,
            Title    = result.IsValid
                ? $"Valid record — RowId: {result.Cell!.RowId.Value}"
                : "Could not decode record at this location",
            Subtitle = result.IsValid
                ? $"Offset {Vm.SelectedByteOffset} on page {Vm.SelectedPage?.PageNumber}" +
                  (Vm.SelectedPage?.TableName is { } tn ? $", table: {tn}" : "")
                : $"Offset {Vm.SelectedByteOffset} on page {Vm.SelectedPage?.PageNumber}",
            Fields   = result.IsValid ? BuildFieldRows(result.Cell!, schema) : [],
            Errors   = result.ValidationErrors,
            CanAdd   = Vm.CanSaveRecoveryToProject,
        };

        bool save = await new RecoveryResultWindow(vm).ShowDialog<bool>(this);
        if (save) Vm.SaveRecoveryToProject();
    }

    private static List<RecoveryFieldRow> BuildFieldRows(BTreeLeafCell cell, TableSchema? schema)
    {
        var rows = new List<RecoveryFieldRow>();
        if (schema is not null)
        {
            for (int i = 0; i < schema.Columns.Count; i++)
            {
                var col = schema.Columns[i];
                string value = col.IsRowIdAlias
                    ? cell.RowId.Value.ToString()
                    : (i < cell.FieldValues.Count ? cell.FieldValues[i]?.Value?.ToString() : null) ?? "NULL";
                rows.Add(new RecoveryFieldRow(col.Name, value));
            }
        }
        else
        {
            rows.Add(new RecoveryFieldRow("RowId", cell.RowId.Value.ToString()));
            for (int i = 0; i < cell.FieldValues.Count; i++)
                rows.Add(new RecoveryFieldRow($"Field {i}", cell.FieldValues[i]?.Value?.ToString() ?? "NULL"));
        }
        return rows;
    }

    // ── Dialogs ───────────────────────────────────────────────────────────────

    private Task<bool> ShowLiveRecordWarning(BTreeLeafCell overlap)
    {
        var dlg = new Window
        {
            Title                  = "Offset inside live record",
            Width                  = 440,
            SizeToContent          = SizeToContent.Height,
            WindowStartupLocation  = WindowStartupLocation.CenterOwner,
            ShowInTaskbar          = false,
            CanResize              = false,
        };

        var text = new TextBlock
        {
            Text = $"The selected offset falls inside live record RowId {overlap.RowId.Value} " +
                   $"(bytes {overlap.PageOffset}–{overlap.PageOffset + overlap.CellByteLengthOnPage - 1}).\n\n" +
                   "Decoding at this position is unlikely to produce a valid deleted record. " +
                   "Do you want to proceed anyway?",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 12,
            Margin       = new Thickness(0, 0, 0, 16),
        };

        var proceedBtn = new Button { Content = "Proceed anyway", Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn  = new Button { Content = "Cancel" };
        proceedBtn.Click += (_, _) => dlg.Close(true);
        cancelBtn.Click  += (_, _) => dlg.Close(false);

        var buttons = new StackPanel
        {
            Orientation         = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(proceedBtn);
        buttons.Children.Add(cancelBtn);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(text);
        root.Children.Add(buttons);
        dlg.Content = root;

        return dlg.ShowDialog<bool>(this);
    }

    // ── Corrupt record annotation ────────────────────────────────────────────

    // Hardcoded sqlite_master schema used when annotating records on page 1.
    private static readonly TableSchema SqliteMasterSchema = BuildSqliteMasterSchema();
    private static TableSchema BuildSqliteMasterSchema()
    {
        var s = new TableSchema { TableName = "sqlite_master" };
        s.Columns.Add(new SHARD.Core.Schema.ColumnDefinition { Name = "type",     Affinity = TypeAffinity.Text });
        s.Columns.Add(new SHARD.Core.Schema.ColumnDefinition { Name = "name",     Affinity = TypeAffinity.Text });
        s.Columns.Add(new SHARD.Core.Schema.ColumnDefinition { Name = "tbl_name", Affinity = TypeAffinity.Text });
        s.Columns.Add(new SHARD.Core.Schema.ColumnDefinition { Name = "rootpage", Affinity = TypeAffinity.Integer });
        s.Columns.Add(new SHARD.Core.Schema.ColumnDefinition { Name = "sql",      Affinity = TypeAffinity.Text });
        return s;
    }

    private async void OnAnnotateCorruptRecordClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm.SelectedPage?.PageType != PageType.BTreeLeafTable ||
            Vm.SelectedPage.TableName is null ||
            Vm.SelectedByteOffset < 0 ||
            Vm.SelectedPageDetail is null ||
            Vm.Database is null)
            return;

        var schema = Vm.Database.GetTableSchema(Vm.SelectedPage.TableName)
                  ?? (Vm.SelectedPage.TableName == "sqlite_master" ? SqliteMasterSchema : null);
        if (schema is null) return;

        var vm = new CorruptRecordAnnotationViewModel(
            Vm.SelectedByteOffset,
            Vm.SelectedPageDetail.PageBytes,
            Vm.Database.Header.TextEncoding,
            schema);

        bool save = await new CorruptRecordAnnotationWindow(vm).ShowDialog<bool>(this);
        if (save) Vm.SaveCorruptRecordAnnotation(vm);
        if (vm.WantToRegisterSchema && vm.ExtractedSchema is not null)
            Vm.RegisterManualSchema(
                vm.ExtractedSchema,
                vm.ExtractedRootPage,
                vm.ExtractedSql,
                Vm.SelectedPage!.PageNumber,
                vm.AnchorOffset,
                vm.DecodedCell?.CellByteLengthOnPage ?? 0);
    }

    // ── Convenience ──────────────────────────────────────────────────────────

    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;
}
