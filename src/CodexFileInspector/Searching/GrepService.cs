using CodexFileInspector.Contracts;
using CodexFileInspector.Errors;
using CodexFileInspector.Platform;
using CodexFileInspector.Ripgrep;

namespace CodexFileInspector.Searching;

internal sealed class GrepService(
    IFileSystemPlatform fileSystem,
    RipgrepInvocationBuilder invocationBuilder,
    IRipgrepRunner runner)
{
    public async ValueTask<GrepOutput> SearchAsync(
        GrepRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        OutputBudget.EnsurePathFits(request.Path);
        FileAttributes attributes = fileSystem.GetAttributes(request.Path);
        bool pathIsDirectory = (attributes & FileAttributes.Directory) != 0;
        if (!pathIsDirectory)
        {
            using Stream readable = fileSystem.OpenRead(request.Path);
        }

        RipgrepRunRequest runRequest = invocationBuilder.BuildGrep(request);
        WarningCollector warnings = new();
        GrepJsonAccumulator accumulator = new(
            request,
            runRequest.WorkingDirectory,
            fileSystem,
            warnings,
            cancellationToken);
        RipgrepRunResult run = await runner.RunAsync(
            runRequest,
            accumulator.Handle,
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        bool incomplete = accumulator.HasAnomaly;
        if (run.OversizedRecord)
        {
            incomplete = true;
            warnings.Add(
                ToolErrorCodes.RipgrepEventTooLarge,
                "A ripgrep JSON event exceeded the fixed 8 MiB event budget.",
                null);
        }

        ToolExecutionException? queryFailure = RipgrepFailureClassifier.QueryFailure(
            run,
            searchesContents: true,
            request.IncludeGlobs ?? [],
            request.ExcludeGlobs ?? []);
        if (queryFailure is not null)
        {
            throw queryFailure;
        }

        bool traversalFailure = RipgrepFailureClassifier.HasTraversalFailure(run.StandardError);
        if (traversalFailure)
        {
            if (!pathIsDirectory)
            {
                throw new ToolExecutionException(
                    ToolErrorCodes.RipgrepFailed,
                    "Bundled ripgrep could not search the named file.",
                    path: request.Path,
                    actual: run.ExitCode);
            }

            incomplete = true;
            RipgrepFailureClassifier.AddTraversalWarning(
                warnings,
                run.StandardErrorTruncated);
        }
        if (run.ShouldValidateExitCode && run.ExitCode is not 0 and not 1 &&
            !(run.ExitCode == 2 && traversalFailure))
        {
            throw new ToolExecutionException(
                ToolErrorCodes.RipgrepFailed,
                "Bundled ripgrep terminated with an unexpected exit code.",
                path: request.Path,
                actual: run.ExitCode);
        }

        GrepOutput result = request.OutputMode switch
        {
            GrepOutputMode.Matches => BuildMatches(request, accumulator, run, warnings, incomplete, cancellationToken),
            GrepOutputMode.FilesWithMatches => BuildFiles(request, accumulator, run, warnings, incomplete, cancellationToken),
            GrepOutputMode.Count => BuildCounts(request, accumulator, warnings, incomplete, cancellationToken),
            _ => throw new ToolExecutionException(
                ToolErrorCodes.InvalidArgument,
                "output_mode is not supported.",
                field: "output_mode"),
        };
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static GrepOutput BuildMatches(
        GrepRequest request,
        GrepJsonAccumulator accumulator,
        RipgrepRunResult run,
        WarningCollector warnings,
        bool incomplete,
        CancellationToken cancellationToken)
    {
        if (!run.StoppedEarly && !incomplete &&
            request.ResultOffset > 0 && request.ResultOffset >= accumulator.MatchResultsSeen)
        {
            throw OffsetPastEnd(request, accumulator.MatchResultsSeen);
        }

        long? totalResults = !run.StoppedEarly && !incomplete
            ? accumulator.MatchResultsSeen
            : null;
        GrepMatchBudget budget = new(request, accumulator, totalResults, warnings, incomplete, cancellationToken);
        return budget.Fit();
    }

    private static GrepOutput BuildFiles(
        GrepRequest request,
        GrepJsonAccumulator accumulator,
        RipgrepRunResult run,
        WarningCollector warnings,
        bool incomplete,
        CancellationToken cancellationToken)
    {
        List<string> paths = accumulator.MatchingFiles.ToList();
        if (!run.StoppedEarly && !incomplete &&
            request.ResultOffset > 0 && request.ResultOffset >= accumulator.MatchingFileCount)
        {
            throw OffsetPastEnd(request, accumulator.MatchingFileCount);
        }

        long? totalResults = !run.StoppedEarly && !incomplete
            ? accumulator.MatchingFileCount
            : null;
        bool hasMore = accumulator.ExtraResultSeen;
        GrepOutput output = OutputBudget.FitPage(
            paths,
            static path => path,
            (page, cut) => CreateFilesOutput(request, page, totalResults, cut || hasMore,
                cut ? "byte_budget" : hasMore ? "result_limit" : null, warnings, incomplete),
            ToolJsonContext.Default.GrepOutput,
            cancellationToken);

        EnsureFits(output, request.Path);
        return output;
    }

    private static GrepOutput BuildCounts(
        GrepRequest request,
        GrepJsonAccumulator accumulator,
        WarningCollector warnings,
        bool incomplete,
        CancellationToken cancellationToken)
    {
        if (!incomplete && request.ResultOffset > 0 && request.ResultOffset >= accumulator.MatchingFileCount)
        {
            throw OffsetPastEnd(request, accumulator.MatchingFileCount);
        }

        List<GrepFileCount> counts = accumulator.CountPage.ToList();
        long? totalResults = incomplete ? null : accumulator.MatchingFileCount;
        bool hasMore = accumulator.MatchingFileCount > request.ResultOffset + counts.Count;
        GrepTotals? totals = incomplete ? null : new GrepTotals(
            accumulator.MatchingFileCount, accumulator.MatchingLines, accumulator.Occurrences);
        GrepOutput output = OutputBudget.FitPage(
            counts,
            static count => count.Path,
            (page, cut) => CreateCountOutput(request, page, totals, totalResults, cut || hasMore,
                cut ? "byte_budget" : hasMore ? "result_limit" : null, warnings, incomplete),
            ToolJsonContext.Default.GrepOutput,
            cancellationToken);

        EnsureFits(output, request.Path);
        return output;
    }

    private static GrepOutput CreateFilesOutput(
        GrepRequest request,
        IReadOnlyList<string> paths,
        long? totalResults,
        bool hasMore,
        string? truncatedBy,
        WarningCollector warnings,
        bool incomplete) => new()
    {
        Status = incomplete ? ToolStatus.Partial : ToolStatus.Success,
        Path = request.Path,
        Paths = paths,
        ReturnedResults = paths.Count,
        TotalResults = incomplete ? null : totalResults,
        HasMore = incomplete ? null : hasMore,
        NextResultOffset = incomplete || !hasMore ? null : request.ResultOffset + paths.Count,
        TruncatedBy = truncatedBy,
        Warnings = incomplete ? warnings.Items : null,
        WarningsOmitted = incomplete && warnings.Omitted > 0 ? warnings.Omitted : null,
    };

    private static GrepOutput CreateCountOutput(
        GrepRequest request,
        IReadOnlyList<GrepFileCount> counts,
        GrepTotals? totals,
        long? totalResults,
        bool hasMore,
        string? truncatedBy,
        WarningCollector warnings,
        bool incomplete) => new()
    {
        Status = incomplete ? ToolStatus.Partial : ToolStatus.Success,
        Path = request.Path,
        Counts = counts,
        Totals = totals,
        ReturnedResults = counts.Count,
        TotalResults = incomplete ? null : totalResults,
        HasMore = incomplete ? null : hasMore,
        NextResultOffset = incomplete || !hasMore ? null : request.ResultOffset + counts.Count,
        TruncatedBy = truncatedBy,
        Warnings = incomplete ? warnings.Items : null,
        WarningsOmitted = incomplete && warnings.Omitted > 0 ? warnings.Omitted : null,
    };

    private static ToolExecutionException OffsetPastEnd(GrepRequest request, long total) => new(
        ToolErrorCodes.ResultOffsetPastEnd,
        "result_offset is past the complete grep result set.",
        field: "result_offset",
        path: request.Path,
        actual: request.ResultOffset,
        total: total);

    private static bool Fits(GrepOutput output) =>
        ToolResultFactory.GetCanonicalByteCount(output, ToolJsonContext.Default.GrepOutput) <=
        ToolBudgets.CanonicalResultBytes;

    private static void EnsureFits(GrepOutput output, string path)
    {
        if (!Fits(output))
        {
            throw new ToolExecutionException(
                ToolErrorCodes.OutputRecordTooLarge,
                "The grep result cannot fit within the canonical result budget.",
                path: path,
                limit: ToolBudgets.CanonicalResultBytes);
        }
    }
}
