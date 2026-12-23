using SHARD.Core.Analysis;

namespace SHARD.ViewModels;

/// <summary>How records were recovered from a page, as grouped under Cells → Recovered.</summary>
[Flags]
public enum RecoveredRecordKind
{
    None           = 0,
    DeletedPointer = 1,
    Freeblock      = 2,
    Carved         = 4,
    PageCarved     = 8,
    Annotated      = 16,
}

/// <summary>
/// The Pages tab's content filters: which kinds of free space a page has and how much, which
/// kinds of recovered record, and leftover cell pointers. Page type and table are applied
/// separately and always narrow the list.
/// </summary>
/// <param name="Kinds">Free-space kinds a page must have any of; <see cref="FreeSpaceKind.None"/> for no such test.</param>
/// <param name="MinBytes">Free space a page must have at least, summed over <paramref name="Kinds"/>
/// (or every table leaf kind when none is ticked); null for no such test.</param>
/// <param name="ExcludeRecovered">For <paramref name="MinBytes"/>: leave out bytes recovered records
/// or SQLite structure account for.</param>
/// <param name="NonZeroOnly">For <paramref name="MinBytes"/>: count only non-zero bytes.</param>
/// <param name="Recovered">Recovered record kinds a page must have any of.</param>
/// <param name="DeletedPointers">Whether a page must have leftover cell pointers.</param>
/// <param name="UseOr">Whether a page must pass any of the tests above (true) or all of them.</param>
public sealed record PageFilterSettings(
    FreeSpaceKind Kinds = FreeSpaceKind.None,
    int? MinBytes = null,
    bool ExcludeRecovered = false,
    bool NonZeroOnly = false,
    RecoveredRecordKind Recovered = RecoveredRecordKind.None,
    bool DeletedPointers = false,
    bool UseOr = false)
{
    /// <summary>The kinds a table leaf page's own free space is split into; the size test sums
    /// these when no kind is ticked. Whole unused pages count only when ticked.</summary>
    public const FreeSpaceKind LeafKinds =
        FreeSpaceKind.Freeblocks | FreeSpaceKind.FragmentedBytes | FreeSpaceKind.UnaccountedGaps | FreeSpaceKind.Unallocated;

    /// <summary>
    /// Whether matching needs recovery to have run on every page first: for the unexplained
    /// counts, whole unused pages, or any recovered record kind other than deleted pointer (the
    /// only one known from reading the page).
    /// </summary>
    public bool NeedsRecovery =>
        (MinBytes is not null && ExcludeRecovered)
        || Kinds.HasFlag(FreeSpaceKind.WholePage)
        || (Recovered & ~RecoveredRecordKind.DeletedPointer) != RecoveredRecordKind.None;
}

/// <summary>Matches page list entries against <see cref="PageFilterSettings"/>.</summary>
public static class PageFilter
{
    public static bool Matches(PageListEntryViewModel page, PageFilterSettings filter)
    {
        var counts = page.FreeSpaceAfterRecovery ?? page.FreeSpace;
        var tests = new List<bool>(4);

        if (filter.Kinds != FreeSpaceKind.None)
            tests.Add(counts.Any(c => filter.Kinds.HasFlag(c.Key) && c.Value.Bytes > 0));

        if (filter.MinBytes is { } min)
        {
            var kinds = filter.Kinds == FreeSpaceKind.None ? PageFilterSettings.LeafKinds : filter.Kinds;
            // A whole unused page already covers any free space inside it: count it alone.
            if (kinds.HasFlag(FreeSpaceKind.WholePage) && counts.ContainsKey(FreeSpaceKind.WholePage))
                kinds = FreeSpaceKind.WholePage;
            int total = counts.Where(c => kinds.HasFlag(c.Key))
                .Sum(c => c.Value.Measure(filter.ExcludeRecovered, filter.NonZeroOnly));
            tests.Add(total >= min);
        }

        if (filter.Recovered != RecoveredRecordKind.None)
            tests.Add((page.Recovered & filter.Recovered) != RecoveredRecordKind.None);

        if (filter.DeletedPointers)
            tests.Add(page.HasDeletedPointers);

        if (tests.Count == 0) return true;
        return filter.UseOr ? tests.Contains(true) : !tests.Contains(false);
    }
}
