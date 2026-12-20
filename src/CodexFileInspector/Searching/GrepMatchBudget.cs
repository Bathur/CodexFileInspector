using System.Text.Json;
using CodexFileInspector.Contracts;
using CodexFileInspector.Errors;

namespace CodexFileInspector.Searching;

internal sealed class GrepMatchBudget(
    GrepRequest request,
    GrepJsonAccumulator data,
    long? totalResults,
    WarningCollector warnings,
    bool incomplete,
    CancellationToken cancellationToken)
{
    private const int Limit = ToolBudgets.CanonicalResultBytes;
    private static readonly int MinimumHitBytes = JsonSerializer.SerializeToUtf8Bytes(
        new GrepMatchLine(1, 1), ToolJsonContext.Default.GrepMatchLine).Length;
    private static readonly int MinimumBlockBytes = JsonSerializer.SerializeToUtf8Bytes(
        new GrepMatchBlock("", 1, 1, "", [], [], true), ToolJsonContext.Default.GrepMatchBlock).Length;

    private readonly GrepBlockBuilder _blocks = new(data, request.ContextLines, cancellationToken);

    public GrepOutput Fit()
    {
        int high = MatchUpperBound(request.ContextLines, out int remaining);
        if (high == data.SelectedMatches.Count)
        {
            GrepOutput full = Build(high);
            int bytes = Measure(full);
            if (bytes <= Limit)
            {
                return full;
            }

            if (request.ContextLines > 0 && FitContext(bytes, remaining) is { } trimmed)
            {
                return trimmed;
            }

            high--;
        }

        // Optional context is exhausted. With the byte_budget envelope fixed,
        // appending the next hit can only extend the last block or start a new
        // one. It cannot bridge two earlier blocks. Keep the longest prefix.
        if (request.ContextLines > 0)
        {
            // Without bridges, each nonadjacent hit needs its own block.
            high = Math.Min(high, MatchUpperBound(0, out _));
        }

        int low = 1;
        GrepOutput? best = null;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            GrepOutput candidate = Build(middle);
            if (Measure(candidate) <= Limit)
            {
                best = candidate;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        if (best is null)
        {
            throw new ToolExecutionException(
                ToolErrorCodes.OutputRecordTooLarge,
                "One minimum grep match result cannot fit within the canonical result budget.",
                path: request.Path,
                limit: Limit);
        }

        // In a one-at-a-time trim the last demoted hit becomes optional
        // context. Earlier demotions have already been removed to fit the page.
        int count = best.ReturnedResults!.Value;
        GrepLineData last = data.SelectedMatches[count - 1];
        GrepLineData next = data.SelectedMatches[count];
        if (request.ContextLines > 0 && last.Path == next.Path && last.LineNumber + 1 == next.LineNumber)
        {
            GrepOutput withNext = Build(count, retainNext: true);
            if (Measure(withNext) <= Limit)
            {
                return withNext;
            }
        }

        return best;
    }

    private int MatchUpperBound(int width, out int remaining)
    {
        // Count only unavoidable payload. A path is mandatory once per
        // disjoint window, even if all requested context is kept.
        remaining = Limit;
        GrepLineData? previous = null;
        int count = 0;
        foreach (GrepLineData match in data.SelectedMatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (previous is null || previous.Path != match.Path ||
                match.LineNumber - previous.LineNumber > 2 * width + 1)
            {
                remaining -= MinimumBlockBytes + match.Path.Length;
            }

            remaining -= match.Excerpt.ReturnedUtf8Bytes + MinimumHitBytes;
            if (remaining < 0)
            {
                break;
            }

            previous = match;
            count++;
        }

        return count;
    }

    private GrepOutput? FitContext(int bytes, int remaining)
    {
        var splits = _blocks.PrepareContextCuts();
        int removed = 0;
        while (removed < _blocks.ContextCount)
        {
            // Keep the established farthest-first batch cuts for large pages.
            // Near the boundary, search only runs where removing lines cannot
            // split a block. A split can increase size by repeating a path.
            int first = removed + 1;
            int last;
            if (bytes > 2 * Limit)
            {
                int divisor = bytes > 4 * Limit ? 2 : 4;
                last = removed + Math.Max(1, (_blocks.ContextCount - removed) / divisor);
                first = last;
            }
            else
            {
                last = splits.Count == 0 ? _blocks.ContextCount : Math.Max(first, splits.Peek().Rank - 1);
            }

            // Each cut between consecutive hits permanently separates their
            // blocks. Stop once the unavoidable payload alone exceeds budget.
            while (splits.TryPeek(out var split) && split.Rank <= last)
            {
                remaining -= MinimumBlockBytes + splits.Dequeue().PathLength;
                if (remaining < 0)
                {
                    return null;
                }
            }

            GrepOutput best = Build(data.SelectedMatches.Count, last);
            bytes = Measure(best);
            if (bytes > Limit)
            {
                removed = last;
                continue;
            }

            while (first < last)
            {
                int middle = first + (last - first) / 2;
                GrepOutput candidate = Build(data.SelectedMatches.Count, middle);
                if (Measure(candidate) <= Limit)
                {
                    best = candidate;
                    last = middle;
                }
                else
                {
                    first = middle + 1;
                }
            }

            return best;
        }

        return null;
    }

    private GrepOutput Build(int count, int removed = 0, bool retainNext = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool cut = count < data.SelectedMatches.Count;
        bool hasMore = cut || data.ExtraResultSeen;
        return new GrepOutput
        {
            Status = incomplete ? ToolStatus.Partial : ToolStatus.Success,
            Path = request.Path,
            Blocks = _blocks.Build(count, removed, retainNext),
            ReturnedResults = count,
            TotalResults = totalResults,
            HasMore = incomplete ? null : hasMore,
            NextResultOffset = incomplete || !hasMore ? null : request.ResultOffset + count,
            TruncatedBy = cut ? "byte_budget" : hasMore ? "result_limit" : null,
            Warnings = incomplete ? warnings.Items : null,
            WarningsOmitted = incomplete && warnings.Omitted > 0 ? warnings.Omitted : null,
        };
    }

    private int Measure(GrepOutput candidate)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int bytes = ToolResultFactory.GetCanonicalByteCount(candidate, ToolJsonContext.Default.GrepOutput);
        cancellationToken.ThrowIfCancellationRequested();
        return bytes;
    }
}
