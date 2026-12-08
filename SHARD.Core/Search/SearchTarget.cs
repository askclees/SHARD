using SHARD.Core.Journal;
using SHARD.Core.Pages;
using SHARD.Core.WAL;

namespace SHARD.Core.Search;

/// <summary>Which file a <see cref="SearchTarget"/>'s page image was read from.</summary>
public enum SearchSource { Database, Wal, Journal }

/// <summary>
/// One page image to search: a database page, a WAL frame's page or a rollback journal record's
/// page, with where its bytes sit in the file it came from. A match at page offset <c>o</c> is at
/// <c>DataFileOffset + o</c> in that file.
/// </summary>
/// <param name="Source">The file the page image was read from.</param>
/// <param name="Index">1-based WAL frame or journal record number, as the WAL and Journal tabs
/// number them; 0 for a database page.</param>
/// <param name="PageNumber">The database page the image is of.</param>
/// <param name="Page">The parsed page image.</param>
/// <param name="DataFileOffset">Offset of the page's first byte in the file it came from.</param>
public sealed record SearchTarget(SearchSource Source, int Index, uint PageNumber, SqlitePage Page, long DataFileOffset)
{
    /// <summary>Size of the WAL file header, before the first frame.</summary>
    public const int WalHeaderSize = 32;

    /// <summary>Size of each WAL frame's header, before its page data.</summary>
    public const int WalFrameHeaderSize = 24;

    /// <summary>Size of the page number that starts each journal record, before its page data.</summary>
    public const int JournalPageNumberSize = 4;

    /// <summary>A page of the database file itself.</summary>
    public static SearchTarget ForDatabasePage(SqlitePage page, int pageSize) =>
        new(SearchSource.Database, 0, page.PageNumber, page, (long)(page.PageNumber - 1) * pageSize);

    /// <summary>
    /// Every frame of <paramref name="wal"/>, in file order, including frames SQLite wouldn't
    /// use (uncommitted, or left from an earlier generation): their bytes are still evidence.
    /// </summary>
    public static IEnumerable<SearchTarget> ForWal(WalFile wal)
    {
        long frameSize = WalFrameHeaderSize + wal.Header.DatabasePageSize;
        for (int i = 0; i < wal.Frames.Count; i++)
        {
            var frame = wal.Frames[i];
            long dataOffset = WalHeaderSize + i * frameSize + WalFrameHeaderSize;
            yield return new SearchTarget(SearchSource.Wal, i + 1, frame.Header.PageNumber, frame.Page, dataOffset);
        }
    }

    /// <summary>
    /// Every page record of <paramref name="journal"/>, numbered across its segments in file
    /// order, whatever their status: a record SQLite wouldn't play back still holds old data.
    /// </summary>
    public static IEnumerable<SearchTarget> ForJournal(RollbackJournalFile journal)
    {
        int index = 1;
        foreach (var segment in journal.Segments)
        foreach (var record in segment.PageRecords)
            yield return new SearchTarget(SearchSource.Journal, index++, record.PageNumber, record.Page,
                record.FileOffset + JournalPageNumberSize);
    }
}
