using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodexFileInspector.Errors;

namespace CodexFileInspector.Contracts;

internal static class OutputBudget
{
    public static void EnsurePathFits(string path)
    {
        int byteCount = JsonSerializer.SerializeToUtf8Bytes(path).Length;
        if (byteCount > ToolBudgets.PathRecordBytes)
        {
            throw new ToolExecutionException(
                ToolErrorCodes.OutputRecordTooLarge,
                "The serialized path exceeds the fixed output-record budget.",
                path: null,
                limit: ToolBudgets.PathRecordBytes,
                actual: byteCount);
        }
    }

    public static bool EntryFits(DirectoryEntry entry, out int byteCount)
    {
        byteCount = JsonSerializer.SerializeToUtf8Bytes(entry, ToolJsonContext.Default.DirectoryEntry).Length;
        return byteCount <= ToolBudgets.PathRecordBytes;
    }

    // Flat pages only. Every item contains its full path and the paging fields
    // are monotone once the envelope switches to byte_budget. Test the uncut
    // page separately because a final page can omit continuation fields.
    public static TOutput FitPage<TItem, TOutput>(
        List<TItem> items,
        Func<TItem, string> pathOf,
        Func<IReadOnlyList<TItem>, bool, TOutput> create,
        JsonTypeInfo<TOutput> json,
        CancellationToken cancellationToken)
        where TOutput : ToolOutput
    {
        cancellationToken.ThrowIfCancellationRequested();
        TOutput full = create(items, false);
        if (items.Count == 0 || (items.Count == 1 && full.Status == ToolStatus.Success))
        {
            return full;
        }

        int high = 0;
        int remaining = ToolBudgets.CanonicalResultBytes;
        while (high < items.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // UTF-16 length is a cheap lower bound on JSON bytes, even for
            // non-ASCII or escaped paths. Avoid serializing multi-MiB pages.
            remaining -= pathOf(items[high]).Length;
            if (remaining < 0)
            {
                break;
            }

            high++;
        }

        if (high == items.Count)
        {
            if (Fits(full))
            {
                return full;
            }

            high--;
        }

        int low = 1;
        TOutput? best = null;
        while (low <= high)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int middle = low + (high - low) / 2;
            TOutput candidate = create(items.GetRange(0, middle), true);
            if (Fits(candidate))
            {
                best = candidate;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        // Callers check the minimum payload and may trim partial warnings.
        // A nonempty complete page must never lose its first item silently.
        return best ?? create(items.GetRange(0, full.Status == ToolStatus.Partial ? 0 : 1), true);

        bool Fits(TOutput candidate)
        {
            int bytes = ToolResultFactory.GetCanonicalByteCount(candidate, json);
            cancellationToken.ThrowIfCancellationRequested();
            return bytes <= ToolBudgets.CanonicalResultBytes;
        }
    }
}
