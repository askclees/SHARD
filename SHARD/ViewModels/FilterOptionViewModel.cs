using ReactiveUI;

namespace SHARD.ViewModels;

/// <summary>One tick box in a multi-select filter, such as a kind of free space.</summary>
public sealed class FilterOptionViewModel : ViewModelBase
{
    private readonly Action _changed;
    private bool _isSelected;

    public string Label { get; }
    public string? ToolTip { get; }

    /// <summary>The option's flag value (a <c>FreeSpaceKind</c> or <see cref="RecoveredRecordKind"/>).</summary>
    public int Flag { get; }

    public FilterOptionViewModel(string label, int flag, Action changed, string? toolTip = null)
    {
        Label    = label;
        Flag     = flag;
        ToolTip  = toolTip;
        _changed = changed;
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            this.RaiseAndSetIfChanged(ref _isSelected, value);
            _changed();
        }
    }
}
