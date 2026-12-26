using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Gears.Data;
using Gears.Automation;
using Gears.Hosting;
using Gears.Projects;
using Gears.Records;
using Gears.Workspaces;

namespace Gears.Search;

/// <summary>
/// The Search changes triggers (Search-Plan SR3, decision 12): the Gears server looks at each
/// environment with a search pipeline every so many seconds (its trigger's), and starts a run in
/// the environment's running Worker only when there's something to do (<see cref="SearchChanges.HasWork"/>)
/// and the pipeline's last run is done. A stopped Worker misses nothing: the queue and the catalog
/// keep the changes for the next run.
/// </summary>
public sealed class SearchTriggers(SearchChanges changes, AppHostManager hosts, EnvironmentService environments, PipelineRuns runs, BuildQueue queue,
    IDataSourceProvider<IGearsRecord, Key> db, ILogger<SearchTriggers> log)
{
    /// <summary>How often the server looks for environments that are due.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<(Key Project, EnvironmentSlug Environment), DateTime> _looked = new();
    private readonly SemaphoreSlim _ticking = new(1, 1);

    /// <summary>Looks at every environment that's due; returns how many runs it started.</summary>
    public async Task<int> TickAsync(CancellationToken token = default)
    {
        await _ticking.WaitAsync(token);
        try
        {
            var started = 0;
            foreach (var project in db.Find<GearsProject>(q => q.ToList()).Where(p => !queue.IsBusy(p)))
                foreach (var info in environments.List(project))
                {
                    token.ThrowIfCancellationRequested();
                    if (!info.Slug.IsDevelopment && info.AppliedCommit is null)
                        continue;
                    try
                    {
                        if (await TickAsync(project, info.Slug, DateTime.UtcNow, token))
                            started++;
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log.LogWarning(e, "The search pipeline of {Project} ({Environment}) couldn't be looked at.", project.Slug, info.Slug.Value);
                    }
                    finally
                    {
                        if (project.Provider == DataSourceProvider.Sqlite && environments.ConnectionString(project, info.Slug) is { } connection)
                            Data.SqlitePools.Release(connection);
                    }
                }
            return started;
        }
        finally
        {
            _ticking.Release();
        }
    }

    /// <summary>Starts the environment's search pipeline when it's due and has something to do; whether it did.</summary>
    public async Task<bool> TickAsync(GearsProject project, EnvironmentSlug environment, DateTime now, CancellationToken token = default)
    {
        if (await changes.PipelineAsync(project, environment, token) is not { } pipeline)
            return false;
        if (_looked.TryGetValue((project.Id, environment), out var last) && now - last < TimeSpan.FromSeconds(pipeline.Seconds))
            return false;
        _looked[(project.Id, environment)] = now;
        bool work;
        try
        {
            work = changes.HasWork(project, environment, now);
        }
        catch (GearsException)
        {
            // No database there yet.
            return false;
        }
        if (!work)
            return false;
        // One run at a time: the next starts once this one's done, and takes what came meanwhile.
        if ((await runs.ListAsync(project, environment, pipeline.Pipeline, 1, token)).FirstOrDefault() is { Status: "Running" })
            return false;
        try
        {
            var started = await hosts.WorkerCommandAsync(project, environment,
                ["start", pipeline.Pipeline, "--node", pipeline.TriggerNode, "--values", "{}", "--by", "search"], token);
            return started.TryGetProperty("runId", out _);
        }
        catch (GearsException e)
        {
            // The Worker isn't running: the changes wait for it.
            log.LogDebug("The search pipeline of {Project} ({Environment}) wasn't started: {Reason}", project.Slug, environment.Value, e.Message);
            return false;
        }
    }
}
