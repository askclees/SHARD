using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SHARD.ViewModels;

namespace SHARD.Views;

/// <summary>Which tab of a <see cref="PageDetailView"/> to show.</summary>
public enum PageDetailTab { Information, Live, Recovered, Freeblocks, FragmentedBytes, Unallocated }

/// <summary>Arguments for <see cref="PageDetailView.RevealOffsetEvent"/>.</summary>
public sealed class RevealOffsetEventArgs(int offset, bool placeCursor) : RoutedEventArgs(PageDetailView.RevealOffsetEvent)
{
    /// <summary>Byte offset in the page to scroll the hex view to.</summary>
    public int Offset { get; } = offset;

    /// <summary>Whether to place the hex view's cursor there too (cells and records), or only scroll
    /// (freeblocks and regions).</summary>
    public bool PlaceCursor { get; } = placeCursor;
}

/// <summary>
/// The detail tabs for one parsed page (Page Information; Cells: Live, Recovered; Free Space:
/// Freeblocks, Fragmented Bytes, Unallocated), shared by the Pages, WAL and Journal tabs so the
/// three stay the same. The selected tab and sub-tab are kept when <see cref="Page"/> changes.
/// </summary>
public partial class PageDetailView : UserControl
{
    public static readonly StyledProperty<PageViewModel?> PageProperty =
        AvaloniaProperty.Register<PageDetailView, PageViewModel?>(nameof(Page));

    /// <summary>The page shown. Deliberately not the DataContext, which stays the host's, so
    /// <see cref="InfoHeader"/> and <see cref="ExtraTabs"/> bind to the host's view model.</summary>
    public PageViewModel? Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public static readonly StyledProperty<object?> InfoHeaderProperty =
        AvaloniaProperty.Register<PageDetailView, object?>(nameof(InfoHeader));

    /// <summary>Optional content shown above the page summary on Page Information, bound against
    /// the host's DataContext (the Journal tab puts the journal record there).</summary>
    public object? InfoHeader
    {
        get => GetValue(InfoHeaderProperty);
        set => SetValue(InfoHeaderProperty, value);
    }

    /// <summary>Tabs the host adds after Free Space (the WAL and Journal tabs' Changes), bound
    /// against the host's DataContext.</summary>
    public List<TabItem> ExtraTabs { get; } = [];

    public static readonly RoutedEvent<RevealOffsetEventArgs> RevealOffsetEvent =
        RoutedEvent.Register<PageDetailView, RevealOffsetEventArgs>(nameof(RevealOffset), RoutingStrategies.Bubble);

    /// <summary>Raised when an entry is expanded or a record link clicked, for the host to scroll
    /// its hex view.</summary>
    public event EventHandler<RevealOffsetEventArgs>? RevealOffset
    {
        add    => AddHandler(RevealOffsetEvent, value);
        remove => RemoveHandler(RevealOffsetEvent, value);
    }

    public PageDetailView()
    {
        InitializeComponent();
    }

    private bool _extraTabsAdded;

    protected override void OnInitialized()
    {
        base.OnInitialized();
        if (_extraTabsAdded) return;
        _extraTabsAdded = true;
        var tabs = this.FindControl<TabControl>("Tabs")!;
        foreach (var tab in ExtraTabs)
        {
            // Inherit the host's DataContext, not the page's.
            tab[!DataContextProperty] = this[!DataContextProperty];
            tabs.Items.Add(tab);
        }
    }

    /// <summary>Selects <paramref name="tab"/>, and its parent tab for a sub-tab.</summary>
    public void ShowTab(PageDetailTab tab)
    {
        var tabs = this.FindControl<TabControl>("Tabs")!;
        (string outer, string? inner, string? innerTabs) = tab switch
        {
            PageDetailTab.Information     => ("InfoTab", null, null),
            PageDetailTab.Live            => ("CellsTab", "LiveTab", "CellsTabs"),
            PageDetailTab.Recovered       => ("CellsTab", "RecoveredTab", "CellsTabs"),
            PageDetailTab.Freeblocks      => ("FreeSpaceTab", "FreeblocksTab", "FreeSpaceTabs"),
            PageDetailTab.FragmentedBytes => ("FreeSpaceTab", "FragmentedTab", "FreeSpaceTabs"),
            PageDetailTab.Unallocated     => ("FreeSpaceTab", "UnallocatedTab", "FreeSpaceTabs"),
            _                             => ("InfoTab", null, null),
        };
        tabs.SelectedItem = this.FindControl<TabItem>(outer);
        if (inner is not null && innerTabs is not null)
            this.FindControl<TabControl>(innerTabs)!.SelectedItem = this.FindControl<TabItem>(inner);
    }

    private void OnSectionExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander exp) return;
        (int offset, bool cursor) = exp.DataContext switch
        {
            CellSectionViewModel vm              => (vm.ByteOffset, true),
            RemovableCellSectionViewModel rvm    => (rvm.ByteOffset, true),
            FreeBlockSectionViewModel fb         => (fb.ByteOffset, false),
            UnallocatedRegionSectionViewModel ur => (ur.ByteOffset, false),
            _                                    => (-1, false),
        };
        if (offset >= 0) RaiseEvent(new RevealOffsetEventArgs(offset, cursor));
    }

    private void OnFreeBlockRecordClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FreeBlockRecordEntry entry })
            RaiseEvent(new RevealOffsetEventArgs(entry.ByteOffset, true));
    }
}
