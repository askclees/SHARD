using System.Text.RegularExpressions;

namespace SHARD.Core.Shadow;

/// <summary>Which of a table's rows a Query tab query runs against.</summary>
public enum QueryScope
{
    /// <summary>The live shadow table only.</summary>
    Live,
    /// <summary>The table's <c>_shard_recovered_*</c> rows only.</summary>
    Recovered,
    /// <summary>Both, with an <see cref="ScopedQuery.IsRecoveredColumn"/> column telling them apart.</summary>
    LiveAndRecovered,
}

/// <summary>
/// Rewrites a query on a shadow database so its tables hold the rows a <see cref="QueryScope"/>
/// chooses. Each table the query reads gets a common table expression of the same name, which
/// SQLite then reads in place of the table. The query itself isn't changed, so its select list
/// (e.g. <c>datetime(col, 'unixepoch')</c>), WHERE, joins, aliases, grouping and ordering apply
/// to every row in scope.
/// </summary>
public static class ScopedQuery
{
    /// <summary>For <see cref="QueryScope.LiveAndRecovered"/>: 0 for a live row, 1 for a recovered one.</summary>
    public const string IsRecoveredColumn = "_is_recovered";

    /// <summary>
    /// The tables of <paramref name="candidates"/> that <paramref name="query"/> reads, i.e. that
    /// follow FROM or JOIN, quoted or bare.
    /// </summary>
    public static IReadOnlyList<string> ReferencedTables(string query, IEnumerable<string> candidates)
    {
        string code = BlankLiteralsAndComments(query);
        return candidates.Where(t => Regex.IsMatch(code, ReferencePattern(t), RegexOptions.IgnoreCase)).ToList();
    }

    /// <summary><paramref name="sql"/> with its string literals and comments replaced by spaces,
    /// so text in them isn't taken for a table reference.</summary>
    private static string BlankLiteralsAndComments(string sql) =>
        Regex.Replace(sql, @"'(?:[^']|'')*'?|--[^\n]*|/\*.*?(?:\*/|$)",
            m => new string(' ', m.Length), RegexOptions.Singleline);

    /// <summary>
    /// <paramref name="query"/> with each of <paramref name="tables"/> (live tables it reads) scoped
    /// to <paramref name="scope"/>. <paramref name="columnsOf"/> gives a shadow table's columns, or
    /// none if it doesn't exist; a table with no recovered table is left as it is. The query is
    /// returned unchanged for <see cref="QueryScope.Live"/>, or when it isn't a SELECT.
    /// </summary>
    public static string Build(string query, QueryScope scope, IEnumerable<string> tables,
        Func<string, IReadOnlyList<string>> columnsOf)
    {
        if (scope == QueryScope.Live) return query;

        int start = SkipCommentsAndSpace(query, 0);
        var withMatch = Regex.Match(query[start..], @"^WITH(\s+RECURSIVE)?\b", RegexOptions.IgnoreCase);
        if (!withMatch.Success && !Regex.IsMatch(query[start..], @"^(SELECT|VALUES)\b", RegexOptions.IgnoreCase))
            return query;

        var ctes = new List<string>();
        foreach (string table in tables)
        {
            string recovered = ShadowDatabaseBuilder.RecoveredTablePrefix + table;
            var recoveredCols = columnsOf(recovered);
            if (recoveredCols.Count == 0) continue;

            string body = scope == QueryScope.Recovered
                ? $"SELECT * FROM main.{Quote(recovered)}"
                : UnionBody(table, recovered, columnsOf(table), recoveredCols);
            ctes.Add($"{Quote(table)} AS ({body})");
        }
        if (ctes.Count == 0) return query;

        string defs = string.Join(",\n", ctes);
        if (withMatch.Success)
        {
            // Join the query's own WITH clause: ours come first, so its CTEs can read them
            int after = start + withMatch.Length;
            return query[..after] + " " + defs + "," + query[after..];
        }
        return $"WITH {defs}\n{query}";
    }

    /// <summary>The live rows then the recovered ones, over every column either table has (NULL
    /// where one lacks it, e.g. the live side's <c>_recovery_method</c>), and <see cref="IsRecoveredColumn"/>.</summary>
    private static string UnionBody(string live, string recovered, IReadOnlyList<string> liveCols, IReadOnlyList<string> recoveredCols)
    {
        var all = liveCols.Concat(recoveredCols).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string Side(IReadOnlyList<string> has, string table, int isRecovered)
        {
            var present = has.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cols = all.Select(c => present.Contains(c) ? Quote(c) : $"NULL AS {Quote(c)}");
            return $"SELECT {string.Join(", ", cols)}, {isRecovered} AS {IsRecoveredColumn} FROM main.{Quote(table)}";
        }
        return Side(liveCols, live, 0) + " UNION ALL " + Side(recoveredCols, recovered, 1);
    }

    private static string ReferencePattern(string table)
    {
        string name = Regex.Escape(table);
        string quoted = Regex.Escape(Quote(table));
        return $@"\b(FROM|JOIN)\s+({quoted}|`{name}`|\[{name}\]|{name}\b)";
    }

    private static int SkipCommentsAndSpace(string sql, int i)
    {
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i])) { i++; continue; }
            if (sql.AsSpan(i).StartsWith("--"))
            {
                int end = sql.IndexOf('\n', i);
                i = end < 0 ? sql.Length : end + 1;
                continue;
            }
            if (sql.AsSpan(i).StartsWith("/*"))
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                continue;
            }
            break;
        }
        return i;
    }

    private static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
