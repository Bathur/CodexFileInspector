using System.Text;
using CodexFileInspector.Contracts;

namespace CodexFileInspector.Searching;

// Input is in rg's stable file order, with increasing line numbers within each
// file. Only the full selection can keep original context. After that context
// is exhausted, shrinking the match prefix can demote one more match at a time.
internal sealed class GrepBlockBuilder(
    GrepJsonAccumulator data,
    int contextLines,
    CancellationToken cancellationToken)
{
    private readonly IReadOnlyList<GrepLineData> _matches = data.SelectedMatches;
    private readonly Dictionary<GrepLineKey, int> _removalRanks = [];
    private IReadOnlyList<GrepLineData>? _orderedLines;

    public int ContextCount => _removalRanks.Count;

    // The first removal in a gap between hits can split their block and add a
    // second copy of the path. Mark these steps before searching monotone runs.
    public Queue<(int Rank, int PathLength)> PrepareContextCuts()
    {
        IReadOnlyList<GrepLineKey> order = ContextRemovalOrder(_matches, data.Lines, cancellationToken);
        for (int i = 0; i < order.Count; i++)
        {
            _removalRanks.Add(order[i], i + 1);
        }

        List<(int Rank, int PathLength)> splits = [];
        for (int i = 1; i < _matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GrepLineData before = _matches[i - 1];
            GrepLineData after = _matches[i];
            if (before.Path != after.Path || after.LineNumber - before.LineNumber > 2 * contextLines + 1)
            {
                continue;
            }

            int first = int.MaxValue;
            for (long number = before.LineNumber + 1; number < after.LineNumber; number++)
            {
                if (_removalRanks.TryGetValue(new(before.Path, number), out int rank))
                {
                    first = Math.Min(first, rank);
                }
            }

            if (first != int.MaxValue)
            {
                splits.Add((first, before.Path.Length));
            }
        }

        splits.Sort();
        return new(splits);
    }

    public IReadOnlyList<GrepMatchBlock> Build(int count, int removed = 0, bool retainNext = false)
    {
        bool full = count == _matches.Count;
        IReadOnlyList<GrepLineData> rows = full && contextLines > 0
            ? _orderedLines ??= CollectLines()
            : _matches;
        int limit = full ? rows.Count : count + (retainNext ? 1 : 0);
        List<GrepMatchBlock> blocks = [];
        int start = 0;
        for (int i = 0; i < limit; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GrepLineData row = rows[i];
            if (!row.IsSelectedMatch && removed > 0 && _removalRanks[new(row.Path, row.LineNumber)] <= removed)
            {
                AppendBlock(start, i);
                start = i + 1;
            }
            else if (i > start && (rows[i - 1].Path != row.Path || rows[i - 1].LineNumber + 1 != row.LineNumber))
            {
                AppendBlock(start, i);
                start = i;
            }
        }

        AppendBlock(start, limit);
        return blocks;

        void AppendBlock(int begin, int end)
        {
            if (begin == end)
            {
                return;
            }

            List<GrepMatchLine> hits = [];
            for (int i = begin; i < end; i++)
            {
                if (rows[i].IsSelectedMatch && (full || i < count))
                {
                    hits.Add(new(rows[i].LineNumber, rows[i].OccurrenceCount));
                }
            }

            if (hits.Count == 0)
            {
                return;
            }

            GrepLineData first = rows[begin];
            GrepLineData last = rows[end - 1];
            // Check only the windows belonging to this final contiguous block.
            // A gap elsewhere in the original merged interval is irrelevant.
            bool truncated = contextLines > 0 &&
                (LostContext(first.Path, Math.Max(1, hits[0].LineNumber - contextLines), first.LineNumber - 1) ||
                 LostContext(first.Path, last.LineNumber + 1, hits[^1].LineNumber + contextLines));

            StringBuilder content = new();
            List<LineTruncation> truncations = [];
            for (int i = begin; i < end; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                GrepLineData row = rows[i];
                if (i > begin)
                {
                    content.Append('\n');
                }

                content.Append('L').Append(row.LineNumber).Append(": ").Append(row.Excerpt.Text);
                if (row.Excerpt.IsTruncated)
                {
                    truncations.Add(new(row.LineNumber, row.Excerpt.ReturnedUtf8Bytes, row.Excerpt.TotalUtf8Bytes));
                }
            }

            blocks.Add(new(first.Path, first.LineNumber, last.LineNumber, content.ToString(), hits, truncations, truncated));
        }

        bool LostContext(string path, long from, long through)
        {
            for (long number = from; number <= through; number++)
            {
                GrepLineKey key = new(path, number);
                if (data.PreRemovedContext.Contains(key))
                {
                    return true;
                }

                if (full)
                {
                    if (removed > 0 && _removalRanks.TryGetValue(key, out int rank) && rank <= removed)
                    {
                        return true;
                    }
                }
                else if (data.Lines.TryGetValue(key, out GrepLineData? row))
                {
                    GrepLineData tail = _matches[count - 1];
                    if (!row.IsSelectedMatch || (tail.Path == path && number > tail.LineNumber &&
                        !(retainNext && number == _matches[count].LineNumber)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    private List<GrepLineData> CollectLines()
    {
        // Walk each selected window only once, including overlaps. No resorting
        // all files or rescanning the dictionary per interval on each probe.
        List<GrepLineData> rows = new(data.Lines.Count);
        string? previousPath = null;
        long previousEnd = 0;
        foreach (GrepLineData match in _matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long start = Math.Max(1, match.LineNumber - contextLines);
            if (match.Path == previousPath)
            {
                start = Math.Max(previousEnd + 1, start);
            }

            previousEnd = match.LineNumber + contextLines;
            previousPath = match.Path;
            for (long number = start; number <= previousEnd; number++)
            {
                if (data.Lines.TryGetValue(new(match.Path, number), out GrepLineData? row))
                {
                    rows.Add(row);
                }
            }
        }

        return rows;
    }

    public static IReadOnlyList<GrepLineKey> ContextRemovalOrder(
        IReadOnlyList<GrepLineData> selectedMatches,
        IReadOnlyDictionary<GrepLineKey, GrepLineData> availableLines,
        CancellationToken cancellationToken)
    {
        Dictionary<string, long[]> selectedByPath = selectedMatches
            .GroupBy(static match => match.Path, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(match => match.LineNumber).ToArray(),
                StringComparer.Ordinal);

        List<(GrepLineKey Key, long Distance)> order = [];
        foreach ((GrepLineKey key, GrepLineData line) in availableLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.IsSelectedMatch)
            {
                continue;
            }

            long[] selected = selectedByPath[key.Path];
            int index = ~Array.BinarySearch(selected, key.LineNumber);
            long before = index > 0 ? key.LineNumber - selected[index - 1] : long.MaxValue;
            long after = index < selected.Length ? selected[index] - key.LineNumber : long.MaxValue;
            order.Add((key, Math.Min(before, after)));
        }

        order.Sort(static (left, right) =>
        {
            int comparison = right.Distance.CompareTo(left.Distance);
            if (comparison == 0)
            {
                comparison = StringComparer.OrdinalIgnoreCase.Compare(right.Key.Path, left.Key.Path);
            }
            if (comparison == 0)
            {
                comparison = StringComparer.Ordinal.Compare(right.Key.Path, left.Key.Path);
            }
            return comparison == 0 ? right.Key.LineNumber.CompareTo(left.Key.LineNumber) : comparison;
        });
        cancellationToken.ThrowIfCancellationRequested();
        return order.Select(static item => item.Key).ToArray();
    }
}
