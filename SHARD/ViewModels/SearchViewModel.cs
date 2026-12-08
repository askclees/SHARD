using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Input;
using ReactiveUI;
using SHARD.Controls;
using SHARD.Core.Journal;
using SHARD.Core.Pages;
using SHARD.Core.Schema;
using SHARD.Core.Search;
using SHARD.Core.WAL;

namespace SHARD.ViewModels;

public sealed class SearchViewModel : ViewModelBase
{
    private readonly IReadOnlyList<PageListEntryViewModel> _pages;
    private readonly Func<uint, Core.Pages.SqlitePage?> _readPage;
    private readonly Func<uint, string?> _getTableName;
    private readonly Func<string, TableSchema?> _getTableSchema;
    private readonly Func<int> _getPageSize;
    private readonly Func<WalFile?> _getWal;
    private readonly Func<RollbackJournalFile?> _getJournal;

    // Bumped by each search and by Clear, so a search that finishes after the database was
    // closed or another search started doesn't show its stale results
    private int _searchGeneration;

    // ── Input ─────────────────────────────────────────────────────────────────

    private string _pattern = "";
    public string Pattern
    {
        get => _pattern;
        set => this.RaiseAndSetIfChanged(ref _pattern, value);
    }

    private bool _ignoreCase;
    /// <summary>Match letters regardless of case. Off by default, so a pattern matches
    /// exactly what was typed.</summary>
    public bool IgnoreCase
    {
        get => _ignoreCase;
        set => this.RaiseAndSetIfChanged(ref _ignoreCase, value);
    }

    private bool _searchDatabase = true;
    /// <summary>Search the database file's pages.</summary>
    public bool SearchDatabase
    {
        get => _searchDatabase;
        set => this.RaiseAndSetIfChanged(ref _searchDatabase, value);
    }

    private bool _searchWal = true;
    /// <summary>Search every frame of the loaded WAL, if there is one.</summary>
    public bool SearchWal
    {
        get => _searchWal;
        set => this.RaiseAndSetIfChanged(ref _searchWal, value);
    }

    private bool _searchJournal = true;
    /// <summary>Search every record of the loaded rollback journal, if there is one.</summary>
    public bool SearchJournal
    {
        get => _searchJournal;
        set => this.RaiseAndSetIfChanged(ref _searchJournal, value);
    }

    // ── State ─────────────────────────────────────────────────────────────────

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    private bool _hasSearched;
    public bool HasSearched
    {
        get => _hasSearched;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasSearched, value);
            this.RaisePropertyChanged(nameof(ShowPlaceholder));
            this.RaisePropertyChanged(nameof(ShowNoResults));
        }
    }

    private bool _hasResults;
    public bool HasResults
    {
        get => _hasResults;
        private set
        {
            this.RaiseAndSetIfChanged(ref _hasResults, value);
            this.RaisePropertyChanged(nameof(ShowNoResults));
        }
    }

    public bool ShowPlaceholder => !_hasSearched;
    public bool ShowNoResults   => _hasSearched && !_hasResults;

    private string _summary = "";
    public string Summary
    {
        get => _summary;
        private set => this.RaiseAndSetIfChanged(ref _summary, value);
    }

    // ── Results ───────────────────────────────────────────────────────────────

    public ObservableCollection<SearchPageGroupViewModel> Results { get; } = [];

    private SearchPageGroupViewModel? _selectedGroup;
    public SearchPageGroupViewModel? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedGroup, value);
            this.RaisePropertyChanged(nameof(SelectedPageBytes));
            this.RaisePropertyChanged(nameof(SelectedHighlights));
        }
    }

    public byte[]?                     SelectedPageBytes  => _selectedGroup?.PageBytes;
    public IReadOnlyList<HexHighlight>? SelectedHighlights => _selectedGroup?.Highlights;

    // ── Command ───────────────────────────────────────────────────────────────

    public ICommand SearchCommand { get; }

    // ── Constructor ───────────────────────────────────────────────────────────

    public SearchViewModel(
        IReadOnlyList<PageListEntryViewModel> pages,
        Func<uint, Core.Pages.SqlitePage?> readPage,
        Func<uint, string?> getTableName,
        Func<string, TableSchema?> getTableSchema,
        Func<int> getPageSize,
        Func<WalFile?> getWal,
        Func<RollbackJournalFile?> getJournal)
    {
        _pages          = pages;
        _readPage       = readPage;
        _getTableName   = getTableName;
        _getTableSchema = getTableSchema;
        _getPageSize    = getPageSize;
        _getWal         = getWal;
        _getJournal     = getJournal;
        SearchCommand   = ReactiveCommand.CreateFromTask(RunSearchAsync);
    }

    // ── Search ────────────────────────────────────────────────────────────────

    private async Task RunSearchAsync()
    {
        int generation = ++_searchGeneration;
        Results.Clear();
        SelectedGroup = null;
        ErrorMessage  = null;

        if (string.IsNullOrWhiteSpace(_pattern))
        {
            HasSearched = false;
            HasResults  = false;
            Summary     = "";
            return;
        }

        Regex regex;
        try
        {
            regex = BuildRegex(_pattern, _ignoreCase);
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = $"Invalid pattern: {ex.Message}";
            HasSearched  = true;
            HasResults   = false;
            Summary      = "";
            return;
        }

        // Read what to search on the UI thread; the search itself runs in the background
        var pageNumbers = _searchDatabase ? _pages.Select(p => p.PageNumber).ToList() : [];
        var wal         = _searchWal ? _getWal() : null;
        var journal     = _searchJournal ? _getJournal() : null;
        int pageSize    = _getPageSize();

        Summary = "Searching…";
        List<SearchPageGroupViewModel> groups;
        try
        {
            groups = await Task.Run(() => Search(regex, pageNumbers, pageSize, wal, journal));
        }
        catch (Exception ex) when (generation == _searchGeneration)
        {
            ErrorMessage = $"Search failed: {ex.Message}";
            HasSearched  = true;
            HasResults   = false;
            Summary      = "";
            return;
        }
        catch
        {
            return; // the database was closed or another search started
        }
        if (generation != _searchGeneration) return;

        foreach (var group in groups) Results.Add(group);
        HasSearched = true;
        HasResults  = Results.Count > 0;
        Summary     = HasResults ? DescribeResults(Results) : "";
    }

    private List<SearchPageGroupViewModel> Search(
        Regex regex, List<uint> pageNumbers, int pageSize, WalFile? wal, RollbackJournalFile? journal)
    {
        var targets = pageNumbers
            .Select(n => _readPage(n))
            .OfType<SqlitePage>()
            .Select(page => SearchTarget.ForDatabasePage(page, pageSize));
        if (wal is not null)     targets = targets.Concat(SearchTarget.ForWal(wal));
        if (journal is not null) targets = targets.Concat(SearchTarget.ForJournal(journal));

        var groups = new List<SearchPageGroupViewModel>();
        foreach (var target in targets)
        {
            var page = target.Page;
            var data = page.Data;
            if (data is not { Length: > 0 }) continue;

            // Latin-1 gives a 1:1 byte↔char mapping, so match indices == byte offsets
            var text    = Encoding.Latin1.GetString(data);
            var matches = regex.Matches(text);
            if (matches.Count == 0) continue;

            var tableName = _getTableName(target.PageNumber);
            var schema    = tableName is not null ? _getTableSchema(tableName) : null;
            var tlp       = page as TableBTreeLeafPage;

            var hits = new List<SearchHitViewModel>(matches.Count);
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                string? context = null;
                if (tlp is not null)
                {
                    var hit = tlp.FindHitContext(m.Index);
                    if (hit.HasValue)
                    {
                        var (rowId, fieldIndex) = hit.Value;
                        string fieldLabel = fieldIndex.HasValue
                            ? (schema is not null && fieldIndex.Value < schema.Columns.Count
                                ? schema.Columns[fieldIndex.Value].Name
                                : $"field[{fieldIndex.Value}]")
                            : "header";
                        context = $"Row {rowId} · {fieldLabel}";
                    }
                }
                // A WAL or journal hit also gives where it is in that file
                long? fileOffset = target.Source == SearchSource.Database ? null : target.DataFileOffset + m.Index;
                hits.Add(new SearchHitViewModel(m.Index, m.Length, data, context, fileOffset));
            }

            groups.Add(new SearchPageGroupViewModel(target, data, hits, tableName));
        }
        return groups;
    }

    /// <summary>"12 matches across 5 pages: 3 database pages, 2 WAL frames".</summary>
    private static string DescribeResults(IReadOnlyCollection<SearchPageGroupViewModel> groups)
    {
        int totalHits = groups.Sum(g => g.Hits.Count);
        string summary = $"{totalHits} match{(totalHits == 1 ? "" : "es")} across {Plural(groups.Count, "page")}";

        var bySource = groups.GroupBy(g => g.Source).OrderBy(g => g.Key).ToList();
        if (bySource.Count == 1 && bySource[0].Key == SearchSource.Database) return summary;

        var parts = bySource.Select(g => g.Key switch
        {
            SearchSource.Wal     => Plural(g.Count(), "WAL frame"),
            SearchSource.Journal => Plural(g.Count(), "journal record"),
            _                    => Plural(g.Count(), "database page"),
        });
        return $"{summary}: {string.Join(", ", parts)}";

        static string Plural(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
    }

    /// <summary>
    /// Builds the search regex. Page bytes are searched as Latin-1 text, so ignoring case
    /// folds ASCII letters and the Latin-1 accented letters (À–Þ with à–þ). It's
    /// culture-invariant so results don't depend on the machine's locale. Letters written as
    /// hex escapes fold too: with case ignored, <c>\x41</c> matches both 'A' and 'a'.
    /// </summary>
    public static Regex BuildRegex(string pattern, bool ignoreCase)
    {
        var options = RegexOptions.Compiled;
        if (ignoreCase) options |= RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return new Regex(pattern, options);
    }

    // ── Reset ─────────────────────────────────────────────────────────────────

    public void Clear()
    {
        _searchGeneration++;
        Results.Clear();
        SelectedGroup = null;
        ErrorMessage  = null;
        HasSearched   = false;
        HasResults    = false;
        Summary       = "";
    }
}
