using SHARD.Core.Analysis;
using SHARD.Core.Enums;
using SHARD.ViewModels;

namespace SHARD.Tests;

/// <summary>The Pages tab's content filters (issue #76): free space by kind and size, recovered
/// record kinds, and leftover cell pointers.</summary>
public class PageFilterTests
{
    private static SpaceCount Space(int bytes, int nonZero, int unexplained, int unexplainedNonZero) =>
        new(bytes, nonZero, unexplained, unexplainedNonZero);

    private static PageListEntryViewModel Page(
        Dictionary<FreeSpaceKind, SpaceCount>? freeSpace = null,
        Dictionary<FreeSpaceKind, SpaceCount>? afterRecovery = null,
        RecoveredRecordKind recovered = RecoveredRecordKind.None,
        bool deletedPointers = false) =>
        new(2, PageType.BTreeLeafTable, "t", freeSpace, deletedPointers, recovered)
        {
            FreeSpaceAfterRecovery = afterRecovery,
        };

    private static bool Matches(PageListEntryViewModel page, PageFilterSettings filter) => PageFilter.Matches(page, filter);

    // ── No filters ───────────────────────────────────────────────────────────

    [Fact]
    public void NoFilters_MatchEveryPage() => Assert.True(Matches(Page(), new PageFilterSettings()));

    // ── Recovered records: the #76 bug ───────────────────────────────────────

    [Fact]
    public void PageWhoseOnlyRecoveredRecordsAreFreeblockRecords_MatchesFreeblock_NotDeletedPointer()
    {
        var page = Page(afterRecovery: [], recovered: RecoveredRecordKind.Freeblock);
        Assert.True(Matches(page, new PageFilterSettings(Recovered: RecoveredRecordKind.Freeblock)));
        Assert.False(Matches(page, new PageFilterSettings(Recovered: RecoveredRecordKind.DeletedPointer)));
    }

    [Fact]
    public void PageWhoseOnlyRecoveredRecordsAreCarved_MatchesCarved()
    {
        var page = Page(afterRecovery: [], recovered: RecoveredRecordKind.Carved);
        Assert.True(Matches(page, new PageFilterSettings(Recovered: RecoveredRecordKind.Carved)));
        Assert.True(Matches(page, new PageFilterSettings(Recovered: RecoveredRecordKind.Carved | RecoveredRecordKind.Annotated)));
        Assert.False(Matches(page, new PageFilterSettings(Recovered: RecoveredRecordKind.PageCarved | RecoveredRecordKind.Annotated)));
    }

    [Fact]
    public void DeletedPointersFilter_IsSeparateFromRecoveredRecords()
    {
        // Leftover pointers that didn't decode: not a recovered record.
        var page = Page(deletedPointers: true);
        Assert.True(Matches(page, new PageFilterSettings(DeletedPointers: true)));
        Assert.False(Matches(page, new PageFilterSettings(Recovered: RecoveredRecordKind.DeletedPointer)));
    }

    // ── Has free space ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(FreeSpaceKind.Freeblocks)]
    [InlineData(FreeSpaceKind.FragmentedBytes)]
    [InlineData(FreeSpaceKind.UnaccountedGaps)]
    [InlineData(FreeSpaceKind.Unallocated)]
    public void HasFreeSpace_MatchesAPageWithThatKind_Only(FreeSpaceKind kind)
    {
        var page = Page(new() { [kind] = Space(10, 0, 10, 0) });
        Assert.True(Matches(page, new PageFilterSettings(Kinds: kind)));
        var others = PageFilterSettings.LeafKinds & ~kind;
        Assert.False(Matches(page, new PageFilterSettings(Kinds: others)));
        Assert.True(Matches(page, new PageFilterSettings(Kinds: others | kind)));   // any of
    }

    [Fact]
    public void HasFreeSpace_IgnoresAKindWithNoBytes()
    {
        var page = Page(new() { [FreeSpaceKind.Freeblocks] = SpaceCount.Zero });
        Assert.False(Matches(page, new PageFilterSettings(Kinds: FreeSpaceKind.Freeblocks)));
    }

    [Fact]
    public void WholeUnusedPage_IsOnlyKnownAfterRecovery()
    {
        var before = Page();
        var after  = Page(afterRecovery: new() { [FreeSpaceKind.WholePage] = Space(4096, 300, 4096, 120) });
        var filter = new PageFilterSettings(Kinds: FreeSpaceKind.WholePage);

        Assert.True(filter.NeedsRecovery);
        Assert.False(Matches(before, filter));
        Assert.True(Matches(after, filter));
    }

    // ── Free space ≥ N bytes ─────────────────────────────────────────────────

    // A page with 40 bytes of unallocated space (12 non-zero, 5 left unexplained, 30 bytes
    // unexplained in all) and a 3-byte fragment (2 non-zero, both unexplained).
    private static readonly Dictionary<FreeSpaceKind, SpaceCount> Counts = new()
    {
        [FreeSpaceKind.Unallocated]     = Space(40, 12, 30, 5),
        [FreeSpaceKind.FragmentedBytes] = Space(3, 2, 3, 2),
    };

    [Theory]
    [InlineData(false, false, 43)]   // every byte
    [InlineData(false, true,  14)]   // non-zero bytes
    [InlineData(true,  false, 33)]   // bytes not accounted for by recovered records
    [InlineData(true,  true,  7)]    // non-zero bytes not accounted for
    public void MinBytes_SumsTheTickedKinds_WithEachCombinationOfOptions(bool excludeRecovered, bool nonZeroOnly, int total)
    {
        var page = Page(Counts, afterRecovery: Counts);
        var kinds = FreeSpaceKind.Unallocated | FreeSpaceKind.FragmentedBytes;

        Assert.True(Matches(page, new PageFilterSettings(Kinds: kinds, MinBytes: total,
            ExcludeRecovered: excludeRecovered, NonZeroOnly: nonZeroOnly)));
        Assert.False(Matches(page, new PageFilterSettings(Kinds: kinds, MinBytes: total + 1,
            ExcludeRecovered: excludeRecovered, NonZeroOnly: nonZeroOnly)));
    }

    [Fact]
    public void MinBytes_CountsOnlyTheTickedKinds()
    {
        var page = Page(Counts);
        Assert.True(Matches(page, new PageFilterSettings(Kinds: FreeSpaceKind.FragmentedBytes, MinBytes: 3)));
        Assert.False(Matches(page, new PageFilterSettings(Kinds: FreeSpaceKind.FragmentedBytes, MinBytes: 4)));
    }

    [Fact]
    public void MinBytes_WithNoKindTicked_SumsEveryTableLeafKind()
    {
        var page = Page(Counts);
        Assert.True(Matches(page, new PageFilterSettings(MinBytes: 43)));
        Assert.False(Matches(page, new PageFilterSettings(MinBytes: 44)));
    }

    [Fact]
    public void MinBytes_AWholeUnusedPageCountsAlone_NotAlsoItsLeafKinds()
    {
        var counts = new Dictionary<FreeSpaceKind, SpaceCount>(Counts)
        {
            [FreeSpaceKind.WholePage] = Space(512, 100, 512, 60),
        };
        var page = Page(Counts, afterRecovery: counts);
        var kinds = FreeSpaceKind.WholePage | FreeSpaceKind.Unallocated;

        Assert.True(Matches(page, new PageFilterSettings(Kinds: kinds, MinBytes: 512)));
        Assert.False(Matches(page, new PageFilterSettings(Kinds: kinds, MinBytes: 513)));
    }

    [Fact]
    public void ExcludeRecovered_NeedsRecovery_OnlyWithTheSizeFilter()
    {
        Assert.True(new PageFilterSettings(MinBytes: 1, ExcludeRecovered: true).NeedsRecovery);
        Assert.False(new PageFilterSettings(ExcludeRecovered: true).NeedsRecovery);
        Assert.False(new PageFilterSettings(MinBytes: 1, NonZeroOnly: true).NeedsRecovery);
    }

    [Fact]
    public void RecoveredKindsOtherThanDeletedPointer_NeedRecovery()
    {
        Assert.False(new PageFilterSettings(Recovered: RecoveredRecordKind.DeletedPointer).NeedsRecovery);
        Assert.True(new PageFilterSettings(Recovered: RecoveredRecordKind.Freeblock).NeedsRecovery);
        Assert.True(new PageFilterSettings(Recovered: RecoveredRecordKind.Annotated).NeedsRecovery);
    }

    // ── AND / OR ─────────────────────────────────────────────────────────────

    [Fact]
    public void Groups_CombineWithAndByDefault_OrWhenAsked()
    {
        var page = Page(Counts, recovered: RecoveredRecordKind.DeletedPointer);
        var filter = new PageFilterSettings(Kinds: FreeSpaceKind.Freeblocks, Recovered: RecoveredRecordKind.DeletedPointer);

        Assert.False(Matches(page, filter));                    // has no freeblocks
        Assert.True(Matches(page, filter with { UseOr = true })); // but has a deleted pointer record
    }
}
