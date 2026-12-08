using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using SHARD.Controls;
using SHARD.Core.Search;

namespace SHARD.ViewModels;

/// <summary>The hits on one page image: a database page, a WAL frame or a journal record.</summary>
public sealed class SearchPageGroupViewModel
{
    public SearchSource Source     { get; }
    /// <summary>1-based WAL frame or journal record number; 0 for a database page.</summary>
    public int          Index      { get; }
    public uint         PageNumber { get; }
    public string       Header     { get; }
    public byte[]       PageBytes  { get; }

    /// <summary>A WAL frame or journal record can be opened in its own tab.</summary>
    public bool   CanShowInTab   => Source != SearchSource.Database;
    public string ShowInTabLabel => Source switch
    {
        SearchSource.Wal     => $"Show frame {Index} in WAL tab",
        SearchSource.Journal => $"Show record {Index} in Journal tab",
        _                    => "",
    };

    public IReadOnlyList<SearchHitViewModel>  Hits       { get; }
    public IReadOnlyList<HexHighlight>        Highlights { get; }

    public SearchPageGroupViewModel(SearchTarget target, byte[] pageBytes, IReadOnlyList<SearchHitViewModel> hits, string? tableName = null)
    {
        Source     = target.Source;
        Index      = target.Index;
        PageNumber = target.PageNumber;
        PageBytes  = pageBytes;
        Hits       = hits;

        string where = Source switch
        {
            SearchSource.Wal     => $"WAL frame {Index} · page {PageNumber}",
            SearchSource.Journal => $"Journal record {Index} · page {PageNumber}",
            _                    => $"Page {PageNumber}",
        };
        var tableLabel = string.IsNullOrEmpty(tableName) ? "" : $"  [{tableName}]";
        Header     = $"{where}{tableLabel}  —  {hits.Count} hit{(hits.Count == 1 ? "" : "s")}";

        var colour = Color.FromRgb(255, 215, 0); // gold
        Highlights = hits
            .Select(h => new HexHighlight(h.Offset, Math.Max(1, h.Length), colour, $"0x{h.Offset:X4}"))
            .ToList();
    }
}
