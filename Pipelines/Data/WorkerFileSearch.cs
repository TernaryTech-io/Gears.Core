using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Gears.Connectors;
using Gears.Data;
using Gears.Data.Query;
using Gears.Modeling;
using Gears.Querying;
using Gears.Records;
using Gears.Search;

namespace Gears.Pipelines.Data;

/// <summary>
/// The files' search in a Worker (Workflow-Builder-Plan F1), which has no Gears server to ask: the
/// same criteria and the same order of who answers (the engine its search pipeline indexes to,
/// once its files index is built, then the database), over what the Worker has. The files are read
/// from its database, and the records files are linked to through its compiled models. A run isn't a
/// person, so no File Category grants limit it.
/// </summary>
public sealed class WorkerFileSearch : IGearsFileSearch
{
    /// <summary>The Project Database's name in the Worker's configuration.</summary>
    private const string DatabaseName = "Database";

    /// <summary>The records asked for by key at once.</summary>
    private const int Batch = 500;

    private static readonly ConditionalWeakTable<PipelineRuntime, WorkerFileSearch> Of = [];

    private readonly IReadOnlyCollection<PipelineDefinition> _pipelines;
    private readonly IServiceProvider _services;
    private readonly ILogger? _log;
    private readonly SearchScope _scope;
    private readonly DatabaseSearchProvider _database;
    private readonly EngineSearchProvider _engine;
    private readonly Lock _lock = new();
    private (DateTime At, EngineTarget? Target)? _known;

    private WorkerFileSearch(PipelineRuntime runtime)
    {
        _pipelines = runtime.Pipelines;
        _services = runtime.Services;
        _log = _services.GetService<ILoggerFactory>()?.CreateLogger<WorkerFileSearch>();
        var settings = DependenctInjectionExtentions.ReadSettings(_services.GetRequiredService<IConfiguration>(), DatabaseName);
        // Nothing here is read by project, environment or caller: the Worker is its environment's.
        _scope = new SearchScope(new GearsProject { Provider = settings.Provider }, EnvironmentSlug.Development, new SearchCaller(null, null),
            _ => Task.CompletedTask, _ => Task.CompletedTask);
        _database = new DatabaseSearchProvider(new Reads(settings.Provider, settings.ConnectionString ?? "", _services.GetRequiredService<GearsModels>(),
            _services.GetService<GearsDefinitions>()));
        _engine = new EngineSearchProvider(_database, null);
    }

    /// <summary>The Worker's that <paramref name="services"/> are of; null when they aren't a Worker's.</summary>
    public static WorkerFileSearch? In(IServiceProvider services)
        => services.GetService<PipelineRuntime>() is { } runtime && services.GetService<GearsModels>() is not null && services.GetService<IConfiguration>() is not null
            ? Of.GetValue(runtime, r => new WorkerFileSearch(r)) : null;

    /// <inheritdoc/>
    public async Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken token = default)
    {
        if (request.Take is < 1 or > QueryRunner.MaxRows)
            throw new GearsException(GearsError.Validation, $"'take' must be between 1 and {QueryRunner.MaxRows}.");
        var asked = SearchService.FilesPlan(Files(request.Targets));
        var plan = asked with { Target = asked.Target with { Filter = SearchService.Unclassified(asked.Target.Filter) } };
        string? notice = null;
        // As the server's search goes: the engine for what it has indexed, the database for the rest, and while the engine can't be reached.
        if (Engine() is { } engine && engine.Answers(asked) && Built(engine))
            try
            {
                var found = await _engine.SearchAsync(_scope, plan, new ModelDocument(), engine, null, request.Text, request.Skip, request.Take, token: token);
                return new SearchResult([found], engine.Kind, EngineSearchProvider.Capabilities);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
            {
                _log?.LogWarning(e, "The search engine couldn't answer; the database search did.");
                notice = SearchService.EngineDownNotice;
            }
        return new SearchResult([await _database.SearchAsync(_scope, plan, request.Text, request.Skip, request.Take, token)], _database.Name, _database.Capabilities, notice);
    }

    private static SearchTarget Files(IReadOnlyList<SearchTarget>? targets)
        => targets is [{ Model: QuerySchema.FilesSource } files] ? files : throw new GearsException(GearsError.Validation, "A pipeline searches the files only.");

    /// <summary>The engine the search pipeline names, made again each minute, so a changed credential is soon used.</summary>
    private EngineTarget? Engine()
    {
        if (_services.GetService<ConnectorRegistry>() is not { } registry)
            return null;
        lock (_lock)
        {
            if (_known is { } known && DateTime.UtcNow - known.At < SearchEngines.Remember)
                return known.Target;
            var configuration = _services.GetRequiredService<IConfiguration>();
            var (target, problem) = EngineTarget.Of(_pipelines, registry, _services, configuration["Gears:Project"], configuration["Gears:Environment"]);
            if (problem is not null)
                _log?.LogWarning("The search engine can't be used, so the database is searched: {Problem}", problem);
            _known = (DateTime.UtcNow, target);
            return target;
        }
    }

    /// <summary>Whether the files' index is built on this engine (SR6: one built on another isn't there to search).</summary>
    private bool Built(EngineTarget engine)
        => _services.GetService<ISearchQueue>()?.State(SearchIndexKinds.Files) is { Index.Length: > 0 } state
            && (state.Engine is null || state.Engine == SearchIndexNames.EngineOf(engine.Kind, engine.Credential));

    /// <summary>The database search's reads, on the Worker's database.</summary>
    private sealed class Reads(DataSourceProvider provider, string connection, GearsModels models, GearsDefinitions? definitions) : ISearchReads
    {
        private readonly QueryRunner _runner = new();

        public async Task<SearchRows> QueryAsync(SearchScope scope, SearchPlan plan, FilterGroup? filter, int skip, int take, CancellationToken token)
        {
            if (Model(QuerySchema.FilesSource) is not null)
                throw new GearsException(GearsError.Validation, "The project has a model named Files, so its files can't be searched.");
            var result = await RunAsync(QuerySchema.Files(provider, provider is DataSourceProvider.MongoDb or DataSourceProvider.LiteDb ? "_id" : "Id"),
                new QueryModel { Source = QuerySchema.FilesSource, Filter = filter, Sort = [.. plan.Target.Sort ?? []], Skip = skip, Take = take }, token);
            return new SearchRows([.. result.Columns.Select(c => c.Name)], result.Rows, result.Total);
        }

        public async Task<(List<string> Ids, bool More)> LinkedFilesAsync(SearchScope scope, SearchLink link, CancellationToken token)
        {
            var model = Model(link.Model)
                ?? throw new GearsException(GearsError.Validation, $"Files are linked to the Project Database's records: there's no model {link.Model} there.");
            HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
            var more = false;
            FilterCondition OfModel() => new() { Field = nameof(FileLink.RecordType), Operator = FilterOperator.Equals, Value = model.Name };
            foreach (var keys in Records(model, link.Filter).Chunk(Batch))
            {
                var links = await RunAsync(QuerySchema.FileLinks(provider), new QueryModel
                {
                    Source = nameof(FileLink), Columns = [nameof(FileLink.FileId)], Take = QueryRunner.MaxRows,
                    Filter = new FilterGroup { Children = [OfModel(), new FilterCondition { Field = nameof(FileLink.RecordKey), Operator = FilterOperator.In, Values = [.. keys] }] }
                }, token);
                files.UnionWith(links.Rows.Select(r => r[0]?.ToString()).OfType<string>());
                more |= (links.Total ?? 0) > links.Rows.Count;
                if (files.Count < QueryRunner.MaxRows)
                    continue;
                more = true;
                break;
            }
            return ([.. files.Take(QueryRunner.MaxRows)], more);
        }

        /// <summary>The keys of the model's records that meet the filter.</summary>
        private IEnumerable<string> Records(GearsModel model, FilterGroup? filter)
        {
            if (filter is not null)
                DatasetKeys(model, filter);
            using var records = models.Query(model, filter is { Children.Count: > 0 } ? filter : null).GetEnumerator();
            while (Next())
                if (records.Current is IRecord { Id: { IsNull: false } id })
                    yield return id.ToString();

            bool Next()
            {
                try
                {
                    return records.MoveNext();
                }
                catch (QueryException e)
                {
                    throw new GearsException(GearsError.Validation, e.Message, e);
                }
            }
        }

        /// <summary>A dataset's values as its records' keys, as the server's queries read them: one it doesn't have matches nothing.</summary>
        private void DatasetKeys(GearsModel model, FilterNode node)
        {
            if (node is FilterGroup group)
                foreach (var child in group.Children)
                    DatasetKeys(model, child);
            if (node is not FilterCondition { Operator: FilterOperator.Equals or FilterOperator.NotEquals or FilterOperator.In or FilterOperator.NotIn } condition)
                return;
            string? KeyOf(string? value)
            {
                try
                {
                    return models.WithDatasetKeys(model, new JsonObject { [condition.Field] = value })[condition.Field]?.GetValue<string>();
                }
                catch (JsonException)
                {
                    return QueryService.NoRecord;
                }
            }
            if (condition.Value is { } one)
                condition.Value = KeyOf(one);
            if (condition.Values is { } many)
                condition.Values = [.. many.Select(KeyOf).OfType<string>()];
        }

        /// <summary>A model of the Project Database (not a shape, nor an External Data Source's).</summary>
        private GearsModel? Model(string name)
            => models.Find(name) is { IsShape: false } model && definitions?.DataSources.Any(s => definitions.ModelOf(s, name) is not null) != true ? model : null;

        private async Task<QueryResult> RunAsync(QuerySource source, QueryModel query, CancellationToken token)
        {
            TranslatedQuery translated;
            try
            {
                translated = QueryTranslator.Translate(query, source, QuerySchema.DialectOf(provider));
            }
            catch (QueryException e)
            {
                throw new GearsException(GearsError.Validation, e.Message, e);
            }
            return await _runner.RunAsync(provider, connection, translated, token);
        }
    }
}
