using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Gears.Data;
using Gears.Automation;
using Gears.Files;
using Gears.Pipelines;
using Gears.Pipelines.Standard;
using Gears.Projects;
using Gears.Records;
using Gears.Vault;

namespace Gears.Search;

/// <summary>An environment's search pipeline: its name, its Search changes trigger, and how often the server looks.</summary>
/// <param name="RebuildNode">The Manual trigger that takes everything (the Search card's Rebuild starts it); null when it has none.</param>
public sealed record SearchPipelineInfo(string Pipeline, string TriggerNode, int Seconds, string? RebuildNode = null);

/// <summary>
/// An environment's search, as the server sees it (Search-Plan SR3; its Search card is SR4's): its
/// search pipeline, how many changes are queued and since when, and each index's state.
/// </summary>
public sealed record SearchQueueStatus(SearchPipelineInfo? Pipeline, int Queued, DateTime? Oldest, SearchStateEntry? Records, SearchStateEntry? Files);

/// <summary>
/// The search change queue on the Gears server's side (Search-Plan SR3): the records the app's API
/// and the workflows write are queued for the environment's search pipeline, when it has one (a
/// pipeline with a Search changes trigger, at the environment's commit); and whether there's
/// anything for a run: a change in the queue, or a catalog event after the files' cursor.
/// </summary>
public sealed class SearchChanges(PipelineService pipelines, ProjectVault vault, ProjectFiles files, ILogger<SearchChanges> log)
{
    /// <summary>How long an environment's search pipeline is remembered before git is read again.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(Key Project, EnvironmentSlug Environment), (DateTime At, SearchPipelineInfo? Info)> _pipelines = new();

    /// <summary>The environment's search pipeline; null when it has none.</summary>
    public async Task<SearchPipelineInfo?> PipelineAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token = default)
    {
        var now = DateTime.UtcNow;
        if (_pipelines.TryGetValue((project.Id, environment), out var known) && now - known.At < Remember)
            return known.Info;
        SearchPipelineInfo? info = null;
        try
        {
            foreach (var definition in await pipelines.CommittedDefinitionsAsync(project, environment, token))
                if (definition.Nodes.FirstOrDefault(n => string.Equals(n.Type, "SearchChangesTrigger", StringComparison.OrdinalIgnoreCase)) is { } trigger)
                {
                    var settings = (SearchChangesSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("SearchChangesTrigger")!, trigger.Settings)!;
                    info = new SearchPipelineInfo(definition.Name, trigger.Id, Math.Clamp(settings.Seconds, 10, 3600), RebuildNode(definition));
                    break;
                }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not built there yet, no repository, or no commit yet: no search pipeline.
        }
        _pipelines[(project.Id, environment)] = (now, info);
        return info;
    }

    /// <summary>A Manual trigger linked to a Take search changes node that takes everything.</summary>
    private static string? RebuildNode(PipelineDefinition definition)
    {
        var take = NodeHost.Standard.Find("TakeSearchChanges")!;
        var everything = definition.Nodes.Where(n => string.Equals(n.Type, "TakeSearchChanges", StringComparison.OrdinalIgnoreCase)
                && ((TakeSearchChangesSettings)NodeTypeRegistry.ReadSettings(take, n.Settings)!).Mode == SearchTakeMode.Rebuild)
            .Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        return definition.Connections.Where(c => everything.Contains(c.To))
            .Select(c => definition.Nodes.FirstOrDefault(n => n.Id == c.From))
            .FirstOrDefault(n => n is not null && string.Equals(n.Type, "ManualTrigger", StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>
    /// Queues records' changes for the search pipeline, when the environment has one: by their ids,
    /// or the whole model when none are given (an upsert, a bulk write). Never fails the write that
    /// caused it: a change that can't be queued is logged (the nightly rebuild has it).
    /// </summary>
    /// <param name="model">The model, by its class name or its API route's name.</param>
    /// <param name="deleted">Whether the records were deleted.</param>
    public async Task QueueAsync(GearsProject project, EnvironmentSlug environment, string model, bool deleted, IReadOnlyCollection<string> ids,
        CancellationToken token = default)
    {
        try
        {
            if (await PipelineAsync(project, environment, token) is null)
                return;
            var now = DateTime.UtcNow;
            List<SearchChange> rows = ids.Count == 0
                ? [new SearchChange { Kind = SearchChangeKinds.Record, Model = model, Change = SearchChangeKinds.Model, At = now }]
                : [.. ids.Distinct(StringComparer.Ordinal).Select(id => new SearchChange
                {
                    Kind = SearchChangeKinds.Record, Model = model, RecordId = id, Change = deleted ? SearchChangeKinds.Deleted : SearchChangeKinds.Changed, At = now
                })];
            vault.Use(project, environment, source => source.Insert(rows));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "{Model}'s changes in {Project} ({Environment}) couldn't be queued for search.", model, project.Slug, environment.Value);
        }
    }

    /// <summary>The environment's search pipeline, its queue and its indexes' state.</summary>
    /// <exception cref="GearsException">The environment has no database yet.</exception>
    public async Task<SearchQueueStatus> StatusAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token = default)
    {
        var pipeline = await PipelineAsync(project, environment, token);
        return vault.Use(project, environment, source =>
        {
            var queued = source.Query<SearchChange>(q => q.ToList()).ToList();
            var states = source.Query<SearchState>(q => q.ToList()).ToDictionary(s => s.Name, SearchQueueRows.State, StringComparer.Ordinal);
            return new SearchQueueStatus(pipeline, queued.Count, queued.Count == 0 ? null : DateTime.SpecifyKind(queued.Min(c => c.At), DateTimeKind.Utc),
                states.GetValueOrDefault(SearchIndexKinds.Records), states.GetValueOrDefault(SearchIndexKinds.Files));
        });
    }

    /// <summary>The kinds of index (<see cref="SearchIndexKinds"/>) the search pipeline has built: those it has an index for.</summary>
    public HashSet<string> Built(GearsProject project, EnvironmentSlug environment, string? engine = null)
    {
        try
        {
            // On the engine asked about (SR6): what was built on another isn't there to search.
            return vault.Use(project, environment, source => source.Query<SearchState>(q => q.ToList())
                .Where(s => !string.IsNullOrEmpty(s.Index) && (engine is null || s.Engine is null || string.Equals(s.Engine, engine, StringComparison.Ordinal)))
                .Select(s => s.Name).ToHashSet(StringComparer.Ordinal));
        }
        catch (GearsException)
        {
            return [];
        }
    }

    /// <summary>
    /// Whether a search pipeline run has something to do: a queued change that can be taken, a
    /// catalog event after the files' cursor (up to <see cref="TakeSearchChangesNode.Lag"/> ago), or no
    /// cursor yet (the first run starts it).
    /// </summary>
    public bool HasWork(GearsProject project, EnvironmentSlug environment, DateTime now)
    {
        var (queued, cursor) = vault.Use(project, environment, source => (
            source.Query<SearchChange>(q => q.Where(c => c.LeasedUntil == null || c.LeasedUntil < now).Take(1).ToList()).Any(),
            source.Query<SearchState>(q => q.Where(s => s.Name == SearchIndexKinds.Files).ToList()).FirstOrDefault()?.Cursor));
        if (queued || cursor is null)
            return true;
        var since = DateTime.SpecifyKind(cursor.Value, DateTimeKind.Utc);
        var until = now - TakeSearchChangesNode.Lag;
        using var store = files.OpenStore(project, environment, write: false);
        return SearchItems.Records(store).Query<FileEvent>(q => q.Where(e => e.At > since && e.At <= until).Take(1).ToList()).Any();
    }
}
