using Avalonia.Media;
using ReactiveUI;
using SHARD.Core.WAL;

namespace SHARD.ViewModels;

public sealed class WalFrameEntryViewModel : ViewModelBase
{
    public int      FrameIndex { get; }
    public uint     PageNumber { get; }
    public string   TypeLabel  { get; }
    public IBrush   TypeBrush  { get; }
    public bool     IsCommit   { get; }
    public string   StatusLabel { get; }
    public bool     HasStatusLabel => StatusLabel.Length > 0;
    public string   StatusTip  { get; }
    public double   RowOpacity { get; }
    public string   TableName  { get; }
    public bool     HasTable   { get; }
    public WalFrame Frame      { get; }

    private bool _isUnmatched;
    /// <summary>A table leaf page WAL recovery couldn't attribute to a table, so its records
    /// weren't recovered unless assigned by hand.</summary>
    public bool IsUnmatched
    {
        get => _isUnmatched;
        set
        {
            this.RaiseAndSetIfChanged(ref _isUnmatched, value);
            RaiseMarkerChanged();
        }
    }

    private IReadOnlyList<string> _assignedTables = [];
    /// <summary>The table(s) this frame's records were added to by hand.</summary>
    public IReadOnlyList<string> AssignedTables
    {
        get => _assignedTables;
        set
        {
            this.RaiseAndSetIfChanged(ref _assignedTables, value);
            RaiseMarkerChanged();
        }
    }

    /// <summary>"NO TABLE" for an unmatched frame, "→ messages" once it's been assigned.</summary>
    public string MatchMarker => _assignedTables.Count > 0
        ? "→ " + string.Join(", ", _assignedTables)
        : _isUnmatched ? "NO TABLE" : "";
    public bool   HasMatchMarker => MatchMarker.Length > 0;
    public string MatchMarkerTip => _assignedTables.Count > 0
        ? $"Records added to {string.Join(", ", _assignedTables)} by hand (recovery method wal_frame_assigned)."
        : "WAL recovery couldn't tell which table this page belonged to, so its records weren't recovered. " +
          "Select it and use \"Add records\" to add them to a table.";

    private void RaiseMarkerChanged()
    {
        this.RaisePropertyChanged(nameof(MatchMarker));
        this.RaisePropertyChanged(nameof(HasMatchMarker));
        this.RaisePropertyChanged(nameof(MatchMarkerTip));
    }

    public WalFrameEntryViewModel(WalFrame frame, int index, IReadOnlyDictionary<uint, string> pageTableMap)
    {
        FrameIndex = index;
        PageNumber = frame.Header.PageNumber;
        TypeLabel  = frame.Page.PageType.ToString();
        TypeBrush  = PageTypeBrushes.For(frame.Page.PageType);
        IsCommit   = frame.Header.SizeOfDatabaseInPages > 0;
        (StatusLabel, StatusTip) = frame.Status switch
        {
            WalFrameStatus.Committed         => ("", "Committed: SQLite reads this frame."),
            WalFrameStatus.Uncommitted       => ("UNCOMMITTED", "Valid, but no commit frame follows it: the transaction never committed, so SQLite ignores it."),
            WalFrameStatus.InvalidChecksum   => ("BAD CHECKSUM", "The checksum doesn't continue the chain: SQLite stops reading the WAL here."),
            WalFrameStatus.InvalidPageNumber => ("BAD PAGE", "Page number 0: SQLite stops reading the WAL here."),
            WalFrameStatus.AfterInvalid      => ("IGNORED", "After the point where SQLite stops reading the WAL, so it is ignored."),
            WalFrameStatus.OldGeneration     => ("OLD", "From an earlier generation of the WAL (before it was last reset): history SQLite ignores."),
            _                                => ("", ""),
        };
        if (frame.ChecksumValid == false && frame.Status != WalFrameStatus.InvalidChecksum)
            StatusTip += " Its checksum doesn't chain from the previous frame.";
        RowOpacity = frame.Status == WalFrameStatus.Committed ? 1.0 : 0.6;
        Frame      = frame;
        TableName  = pageTableMap.TryGetValue(frame.Header.PageNumber, out var name) ? name : string.Empty;
        HasTable   = TableName.Length > 0;
    }
}
