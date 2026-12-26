using Microsoft.Extensions.Logging;
using Gears.Automation;
using Gears.Hosting;
using Gears.Projects;
using Gears.Records;

namespace Gears.Search;

/// <summary>
/// The environment's search engine, for the Search card: the kind, credential and prefix its
/// search pipeline names, what the engine says it is, and how many documents each index holds.
/// </summary>
/// <param name="Engine">What the engine says it is (<c>OpenSearch 3.1.0</c>); null when it couldn't be reached.</param>
/// <param name="Problem">Why it couldn't be made or reached.</param>
/// <param name="Records">The records index's documents, as the engine counts them.</param>
/// <param name="Files">The files index's documents.</param>
/// <param name="Models">The models the pipeline indexes (the engine answers for them, the database for the rest); every searchable one when null.</param>
/// <param name="AllFiles">Whether it indexes every file.</param>
/// <param name="FileScopes">When it sends only some, which (<c>Contract, Invoice in Box-Storage</c>), one per read node: a files
/// search whose criteria keep to one of them is the engine's, any other the database's.</param>
public sealed record SearchEngineStatus(string Kind, string Credential, string Prefix, string? Engine, string? Problem, long? Records, long? Files,
    IReadOnlyList<string>? Models = null, bool AllFiles = true, IReadOnlyList<string>? FileScopes = null);

/// <summary>
/// An environment's search, for the Search card (Search-Plan SR4): its search pipeline and its
/// last run, its engine, its queue, and each index's state.
/// </summary>
/// <param name="Provider">What answers a search there now: the engine's kind once its indexes are built, else <c>Database</c>.</param>
public sealed record SearchStatus(string Provider, SearchPipelineInfo? Pipeline, RunSummary? LastRun, SearchEngineStatus? Engine, string? EngineProblem,
    int Queued, DateTime? Oldest, SearchStateEntry? Records, SearchStateEntry? Files);

/// <summary>The Search card's reads and its Rebuild (Search-Plan SR4).</summary>
public sealed class SearchStatusService(SearchChanges changes, SearchEngines engines, PipelineRuns runs, AppHostManager hosts, ILogger<SearchStatusService> log)
{
    /// <summary>The environment's search as it stands.</summary>
    /// <exception cref="GearsException">The environment has no database yet.</exception>
    public async Task<SearchStatus> StatusAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token = default)
    {
        var queue = await changes.StatusAsync(project, environment, token);
        if (queue.Pipeline is not { } pipeline)
            return new SearchStatus("Database", null, null, null, null, queue.Queued, queue.Oldest, queue.Records, queue.Files);
        RunSummary? last = null;
        try
        {
            last = (await runs.ListAsync(project, environment, pipeline.Pipeline, 1, token)).FirstOrDefault();
        }
        catch (GearsException)
        {
            // Not built there yet: no runs.
        }
        var (target, problem) = await engines.ForAsync(project, environment, token);
        SearchEngineStatus? engine = null;
        // Built on the engine the pipeline names now (SR6): what's on another isn't searched.
        var on = target is null ? null : SearchIndexNames.EngineOf(target.Kind, target.Credential);
        bool Here(SearchStateEntry? state) => state?.Index is not null && (state.Engine is null || state.Engine == on);
        if (target is not null)
        {
            string? described = null, down = null;
            long? records = null, files = null;
            try
            {
                described = await target.Engine.DescribeAsync(token);
                if (Here(queue.Records))
                    records = await target.Engine.CountAsync(target.Records, token);
                if (Here(queue.Files))
                    files = await target.Engine.CountAsync(target.Files, token);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
            {
                log.LogDebug(e, "The search engine of {Project} ({Environment}) couldn't be reached.", project.Slug, environment.Value);
                down = e.Message;
            }
            engine = new SearchEngineStatus(target.Kind, target.Credential, target.Prefix, described, down, records, files,
                target.Covers?.Models is { } models ? [.. models.Order(StringComparer.OrdinalIgnoreCase)] : null, target.Covers?.AllFiles ?? true,
                target.Covers is { AllFiles: false } covers ? [.. covers.FileScopes.Select(Describe)] : null);
        }
        var provider = target is not null && (Here(queue.Records) || Here(queue.Files)) ? target.Kind : "Database";
        return new SearchStatus(provider, pipeline, last, engine, problem, queue.Queued, queue.Oldest, queue.Records, queue.Files);
    }

    /// <summary>
    /// Starts the search pipeline at its Rebuild trigger, in the environment's running Worker:
    /// everything is sent to new indexes, which the search switches to when they're done.
    /// Returns the run's id.
    /// </summary>
    /// <exception cref="GearsException">
    /// No search pipeline, or one without a Manual trigger that takes everything (validation); the
    /// Worker isn't running, or a run is already going (conflict).
    /// </exception>
    public async Task<Guid> RebuildAsync(GearsProject project, EnvironmentSlug environment, string by, CancellationToken token = default)
    {
        var pipeline = await changes.PipelineAsync(project, environment, token)
            ?? throw new GearsException(GearsError.Validation, "There's no search pipeline here: set up search from the Automation templates first.");
        if (pipeline.RebuildNode is not { } node)
            throw new GearsException(GearsError.Validation, $"{pipeline.Pipeline} has no Manual trigger linked to a Take search changes node that takes everything.");
        if ((await runs.ListAsync(project, environment, pipeline.Pipeline, 1, token)).FirstOrDefault() is { Status: "Running" })
            throw new GearsException(GearsError.Conflict, $"{pipeline.Pipeline} is running: rebuild once it's done.");
        var started = await hosts.WorkerCommandAsync(project, environment, ["start", pipeline.Pipeline, "--node", node, "--values", "{}", "--by", by], token);
        return started.TryGetProperty("runId", out var id) && id.TryGetGuid(out var run)
            ? run
            : throw new GearsException(GearsError.Conflict, "The Worker didn't start the rebuild.");
    }

    /// <summary>A read node's files, for the card: their file types, in their storages.</summary>
    private static string Describe(SearchFileScope scope)
    {
        static string List(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase).Select(n => n.Length == 0 ? "App files" : n));
        var types = scope.Types is null ? "Every file type" : List(scope.Types);
        return scope.Storages is null ? types : $"{types} in {List(scope.Storages)}";
    }
}
