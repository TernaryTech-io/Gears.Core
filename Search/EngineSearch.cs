using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Gears.Data;
using Gears.Data.Query;
using Gears.Automation;
using Gears.Connectors;
using Gears.Modeling;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;
using Gears.Querying;
using Gears.Records;
using Gears.Vault;

namespace Gears.Search;

/// <summary>
/// An environment's search engine, as its search pipeline names it (Search-Plan, "The server finds
/// the engine through the pipeline"): the Index for search node's engine kind, credential and
/// prefix, and the engine made from them.
/// </summary>
/// <param name="Records">The records index's alias.</param>
/// <param name="Files">The files index's alias.</param>
/// <param name="Covers">What the pipeline's read nodes send to the engine; everything when null.</param>
public sealed record EngineTarget(string Kind, string Credential, string Prefix, ISearchEngine Engine, string Records, string Files, SearchCoverage? Covers = null)
{
    /// <summary>
    /// The engine the search pipeline among <paramref name="pipelines"/> names, made from
    /// <paramref name="registry"/>'s connectors; null (with why, when there's one it can't make) when there's none.
    /// </summary>
    /// <param name="services">Where the connector's credentials come from.</param>
    /// <param name="project">The project's slug, and <paramref name="environment"/> its environment's: they name the indexes.</param>
    public static (EngineTarget? Target, string? Problem) Of(IEnumerable<PipelineDefinition> pipelines, ConnectorRegistry registry, IServiceProvider services,
        string? project, string? environment)
    {
        var pipeline = pipelines.FirstOrDefault(d => d.Nodes.Any(n => n.Type == "SearchChangesTrigger") && d.Nodes.Any(n => n.Type == "IndexForSearch"));
        if (pipeline?.Nodes.First(n => n.Type == "IndexForSearch") is not { } node)
            return (null, null);
        var settings = (IndexForSearchSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("IndexForSearch")!, node.Settings)!;
        if (string.IsNullOrWhiteSpace(settings.Engine) || string.IsNullOrWhiteSpace(settings.Credential))
            return (null, "The search pipeline's Index for search node names no engine or credential.");
        try
        {
            return (new EngineTarget(settings.Engine, settings.Credential, settings.Prefix, registry.CreateSearchEngine(settings.Engine, null, settings.Credential, services),
                SearchIndexNames.Alias(settings.Prefix, project, environment, SearchIndexKinds.Records),
                SearchIndexNames.Alias(settings.Prefix, project, environment, SearchIndexKinds.Files), SearchCoverage.Of(pipeline)), null);
        }
        catch (Exception e) when (e is GearsException or InvalidOperationException)
        {
            return (null, e.Message);
        }
    }

    /// <summary>
    /// Whether the engine's index has all of what a search of the plan asks for, and the engine can
    /// answer its criteria as the database would: the rest is the database search's.
    /// </summary>
    public bool Answers(SearchPlan plan) => (Covers is null || (plan.Kind == SearchKinds.Files ? Covers.HasFiles(plan.Target.Filter)
        : Covers.Models is null || Covers.Models.Contains(plan.Target.Model)))
        && (Engine is not { PatternsInFlattened: false } || !(plan.Kind == SearchKinds.Files && MetadataPattern(plan.Target.Filter)));

    /// <summary>Whether a criterion matches part of a metadata value (contains, starts or ends with): a pattern on the files' metadata.</summary>
    public static bool MetadataPattern(FilterNode? node) => node switch
    {
        FilterGroup g => g.Children.Any(MetadataPattern),
        FilterCondition c => c.Field?.StartsWith(FileCriteria.MetadataPrefix, StringComparison.Ordinal) == true
            && c.Operator is FilterOperator.Contains or FilterOperator.NotContains or FilterOperator.StartsWith or FilterOperator.EndsWith,
        _ => false
    };
}

/// <summary>Files a Read files for search node sends: of these file types, in these storages (any, when null).</summary>
/// <param name="Types">The file types (Unclassified for files with none).</param>
/// <param name="Storages">The storages (empty for App files).</param>
public sealed record SearchFileScope(IReadOnlySet<string>? Types, IReadOnlySet<string>? Storages)
{
    /// <summary>Whether it sends every file.</summary>
    public bool All => Types is null && Storages is null;
}

/// <summary>
/// What a search pipeline indexes, from its read nodes: Read records for search's Models (every
/// searchable model when one of them ticks none), and the files each Read files for search sends.
/// A search of what isn't indexed falls back to the database's.
/// </summary>
/// <param name="Models">The models whose records are indexed; every searchable one when null.</param>
/// <param name="FileScopes">The files each read node sends; none when the pipeline indexes no files.</param>
public sealed record SearchCoverage(IReadOnlySet<string>? Models, IReadOnlyList<SearchFileScope> FileScopes)
{
    /// <summary>Whether every file is indexed.</summary>
    public bool AllFiles => FileScopes.Any(s => s.All);

    /// <summary>
    /// Whether a files search with this filter asks only for indexed files: every file is, or its
    /// criteria (those all must meet) keep it to file types and storages a read node sends. File
    /// type Is empty is Unclassified.
    /// </summary>
    public bool HasFiles(FilterGroup? filter)
    {
        if (AllFiles)
            return true;
        HashSet<string>? types = null, storages = null;
        Narrow(filter, ref types, ref storages);
        return FileScopes.Any(s => (s.Types is null || (types is not null && types.IsSubsetOf(s.Types)))
            && (s.Storages is null || (storages is not null && storages.IsSubsetOf(s.Storages))));
    }

    /// <summary>The file types and storages a filter's must-meet criteria keep a search to; null where it doesn't.</summary>
    private static void Narrow(FilterGroup? group, ref HashSet<string>? types, ref HashSet<string>? storages)
    {
        if (group is null || group.Logic == FilterLogic.Or)
            return;
        foreach (var child in group.Children)
        {
            if (child is FilterGroup inner)
            {
                Narrow(inner, ref types, ref storages);
                continue;
            }
            if (child is not FilterCondition c)
                continue;
            IEnumerable<string>? values = c.Operator switch
            {
                FilterOperator.Equals when c.Value?.Trim() is { Length: > 0 } v => [v],
                FilterOperator.In when c.Values is { Count: > 0 } list => list.Select(v => v?.Trim() ?? ""),
                FilterOperator.IsEmpty => [c.Field == nameof(FileRecord.FileType) ? DbFileTypeAttribute.Unclassified : ""],
                _ => null
            };
            if (values is null)
                continue;
            var set = new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
            if (c.Field == nameof(FileRecord.FileType))
                types = types is null ? set : [.. types.Intersect(set, StringComparer.OrdinalIgnoreCase)];
            else if (c.Field == nameof(FileRecord.Storage))
                storages = storages is null ? set : [.. storages.Intersect(set, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>What the pipeline's read nodes send on.</summary>
    public static SearchCoverage Of(PipelineDefinition pipeline)
    {
        HashSet<string>? models = new(StringComparer.OrdinalIgnoreCase);
        foreach (var node in pipeline.Nodes.Where(n => n.Type == "ReadRecordsForSearch"))
        {
            var settings = (ReadRecordsForSearchSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("ReadRecordsForSearch")!, node.Settings)!;
            if (settings.Models is not { Count: > 0 })
            {
                models = null;
                break;
            }
            models.UnionWith(settings.Models);
        }
        static HashSet<string>? Set(List<string>? names) => names is { Count: > 0 } ? new(names.Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase) : null;
        List<SearchFileScope> files = [.. pipeline.Nodes.Where(n => n.Type == "ReadFilesForSearch")
            .Select(n => (ReadFilesForSearchSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("ReadFilesForSearch")!, n.Settings)!)
            .Select(s => new SearchFileScope(Set(s.FileTypes), Set(s.Storages)))];
        return new SearchCoverage(models, files);
    }
}

/// <summary>
/// Finds and makes environments' search engines (Search-Plan SR4): from the Index for search node
/// of the environment's search pipeline (at its commit), through the server's connectors and the
/// environment's Vault. Remembered for a minute, so a changed credential is soon used.
/// </summary>
public class SearchEngines(PipelineService pipelines, ProjectConnectors connectors, ProjectVault vault, ILoggerFactory loggers)
{
    /// <summary>How long an engine is kept before it's made again.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(Key Project, EnvironmentSlug Environment), (DateTime At, EngineTarget? Target, string? Problem)> _known = new();

    /// <summary>The environment's engine; null (with why) when its search pipeline has none, or it can't be made.</summary>
    public virtual async Task<(EngineTarget? Target, string? Problem)> ForAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token = default)
    {
        var now = DateTime.UtcNow;
        if (_known.TryGetValue((project.Id, environment), out var known) && now - known.At < Remember)
            return (known.Target, known.Problem);
        EngineTarget? target = null;
        string? problem = null;
        try
        {
            var services = new ServiceCollection().AddSingleton(loggers)
                .AddSingleton<IConnectorCredentials>(new VaultCredentials(new Secrets(vault, project, environment))).BuildServiceProvider();
            (target, problem) = EngineTarget.Of(await pipelines.CommittedDefinitionsAsync(project, environment, token), connectors.ServerRegistry(project, environment), services,
                project.Slug, environment.Value);
        }
        catch (Exception e) when (e is GearsException or InvalidOperationException)
        {
            problem = e.Message;
        }
        _known[(project.Id, environment)] = (now, target, problem);
        return (target, problem);
    }

    private sealed class Secrets(ProjectVault vault, GearsProject project, EnvironmentSlug environment) : IGearsSecrets
    {
        public string? Reveal(string name) => vault.Reveal(project, environment, name);
    }
}

/// <summary>
/// The search engine's search (Search-Plan SR4): a target's text and criteria as the engine's
/// query, narrowed to what the caller may see (its model; the files of the file types the File
/// Category grants show them), its page of hits in the engine's order with their scores, then each
/// read back through the database search (by id), so model access, the grants and the values are
/// exactly the database's. A hit the database doesn't give the caller is left out.
/// </summary>
/// <param name="database">The database search its hits are read back through.</param>
/// <param name="queries">What turns a dataset's values into keys, for a model's records; none where only files are searched (a Worker).</param>
public sealed class EngineSearchProvider(DatabaseSearchProvider database, QueryService? queries)
{
    /// <summary>What it can do (SR5: typos, facets and highlights too).</summary>
    public static readonly SearchCapabilities Capabilities = new(Relevance: true, Fuzzy: true, FacetCounts: true, Highlights: true, Contents: false);

    /// <summary>The files' facets: their type, tags and storage.</summary>
    public static readonly IReadOnlyList<string> FileFacets = [nameof(FileRecord.FileType), FileCriteria.Tags, nameof(FileRecord.Storage)];

    /// <summary>How many of a facet's values are counted.</summary>
    public const int FacetValues = 20;

    /// <summary>One target's results, from the engine.</summary>
    /// <param name="seen">For the files: the file types the caller may see; null when they see every file.</param>
    /// <param name="facets">For a model's records: the fields to count (its search settings' facets); the files count <see cref="FileFacets"/>.</param>
    public async Task<SearchGroup> SearchAsync(SearchScope scope, SearchPlan plan, ModelDocument document, EngineTarget target, FileVisibility? seen,
        string? text, int skip, int take, IReadOnlyList<string>? facets = null, CancellationToken token = default)
    {
        var files = plan.Kind == SearchKinds.Files;
        List<SearchClause> must = [];
        RecordModel? model = null;
        if (files)
        {
            if (seen is { IsAll: false } or { Unclassified: false })
                must.Add(FileTypesSeen(seen));
            foreach (var link in plan.Target.Linked ?? [])
            {
                var (linked, _) = await database.LinkedFilesAsync(scope, link, token);
                if (linked.Count == 0)
                    return new SearchGroup(plan.Target.Model, plan.Kind, null, plan.TitleField, 0, false, []);
                must.Add(new TermsClause("id", linked));
            }
        }
        else
        {
            model = document.Models.First(m => m.Name == plan.Target.Model);
            must.Add(new TermsClause("model", [model.Name]));
        }
        // Typos too (SR5): a word a letter or two off still matches, below the words as typed.
        var words = DatabaseSearchProvider.Words(text);
        if (words.Count > 0)
            must.Add(new MatchClause(string.Join(' ', words), ["text"], Fuzzy: true));
        if (plan.Target.Filter is { Children.Count: > 0 } filter)
        {
            // A dataset's values become its records' keys, as the database search's are.
            if (model is not null)
            {
                var query = new QueryModel { Source = model.Name, Filter = Clone(filter) };
                await queries!.DatasetKeysAsync(scope.Project, query, scope.Environment, token);
                filter = query.Filter!;
            }
            must.Add(Translate(filter, name => files ? FileField(name) : RecordField(model!, name)));
        }
        var sort = plan.Target.Sort is { Count: > 0 } sorts
            ? sorts.Select(s => new SearchSort(SortPath(files, model, s.Field), s.Descending)).ToList()
            : null;
        // The facets' values among everything that matched; a text field's whole values are its keyword's.
        List<SearchFacetRequest> counting = [];
        foreach (var name in files ? FileFacets : facets ?? [])
        {
            var field = files ? FileField(name) : RecordField(model!, name);
            if (field.Kind != SearchFieldKind.Flattened)
                counting.Add(new SearchFacetRequest(name, field.Kind == SearchFieldKind.Text ? $"{field.Path}.keyword" : field.Path, FacetValues));
        }
        var found = await target.Engine.SearchAsync(files ? target.Files : target.Records,
            new SearchEngineQuery(new BoolClause(Must: must), skip, take, sort, counting, words.Count > 0 ? ["text"] : null), token);
        var counted = await FacetsAsync(scope, model, counting, found, token);
        if (found.Hits.Count == 0)
            return new SearchGroup(plan.Target.Model, plan.Kind, null, plan.TitleField, found.Total, false, [], counted);

        // Read back through the database search, by id: access, the grants and the values are the database's.
        var ids = found.Hits.Select(h => files ? h.Id : h.Id[(h.Id.IndexOf(':') + 1)..]).ToList();
        var back = await database.SearchAsync(scope, plan with
        {
            Target = new SearchTarget(plan.Target.Model, new FilterGroup
            {
                Children = [new FilterCondition { Field = "Id", Operator = FilterOperator.In, Values = ids }]
            })
        }, null, 0, ids.Count, token);
        var byId = back.Hits.Where(h => h.Id is not null).GroupBy(h => h.Id!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        List<SearchHit> hits = [];
        for (var i = 0; i < ids.Count; i++)
            if (byId.TryGetValue(ids[i], out var hit))
                hits.Add(hit with { Score = found.Hits[i].Score, Highlight = Parts(found.Hits[i].Highlights) });
        // Those the database didn't give the caller are out of the total too.
        var total = Math.Max(hits.Count + skip, found.Total - (ids.Count - hits.Count));
        return new SearchGroup(plan.Target.Model, plan.Kind, null, plan.TitleField, total, false, hits, counted);
    }

    /// <summary>
    /// The facets the engine counted, as the search form names their values: a dataset's keys as its
    /// data values (two keys of one value counted together), a yes or no as <c>true</c> or <c>false</c>.
    /// </summary>
    private async Task<List<SearchFacet>?> FacetsAsync(SearchScope scope, RecordModel? model, List<SearchFacetRequest> counting, SearchEngineResult found,
        CancellationToken token)
    {
        if (counting.Count == 0 || found.Facets is not { } facets)
            return null;
        var datasets = model is null ? [] : await queries!.DatasetValuesAsync(scope.Project, model.Name, [.. counting.Select(c => c.Name)], scope.Environment, token);
        List<SearchFacet> list = [];
        foreach (var facet in counting)
        {
            if (!facets.TryGetValue(facet.Name, out var buckets))
                continue;
            var values = datasets.GetValueOrDefault(facet.Name);
            list.Add(new SearchFacet(facet.Name, [.. buckets
                .Select(b => (Value: values is not null && values.TryGetValue(b.Value, out var value) ? value : Boolean(b.Value), b.Count))
                .GroupBy(b => b.Value, StringComparer.OrdinalIgnoreCase)
                .Select(g => new SearchFacetCount(g.First().Value, g.Sum(b => b.Count)))
                .OrderByDescending(c => c.Count).ThenBy(c => c.Value, StringComparer.OrdinalIgnoreCase)]));
        }
        return list;
        // A yes or no as the form's true or false, whatever its case.
        static string Boolean(string value) => value is "True" or "False" ? value.ToLowerInvariant() : value;
    }

    /// <summary>A highlighted passage (the first) in pieces: the text, and what matched.</summary>
    private static List<SearchHighlightPart>? Parts(IReadOnlyList<string>? passages)
    {
        if (passages is not [var passage, ..])
            return null;
        List<SearchHighlightPart> parts = [];
        var at = 0;
        while (at < passage.Length)
        {
            var start = passage.IndexOf(SearchHighlights.Start, at, StringComparison.Ordinal);
            if (start < 0)
            {
                parts.Add(new SearchHighlightPart(passage[at..], false));
                break;
            }
            if (start > at)
                parts.Add(new SearchHighlightPart(passage[at..start], false));
            var end = passage.IndexOf(SearchHighlights.End, start + SearchHighlights.Start.Length, StringComparison.Ordinal);
            if (end < 0)
                end = passage.Length;
            parts.Add(new SearchHighlightPart(passage[(start + SearchHighlights.Start.Length)..end], true));
            at = Math.Min(passage.Length, end + SearchHighlights.End.Length);
        }
        return parts.Count > 0 ? parts : null;
    }

    /// <summary>The files of the file types the caller may see (and, when they may, those without one).</summary>
    private static SearchClause FileTypesSeen(FileVisibility seen)
    {
        List<SearchClause> any = [];
        if (seen.IsAll)
            any.Add(new ExistsClause("fileType"));
        else if (seen.Types.Count > 0)
            any.Add(new TermsClause("fileType", [.. seen.Types]));
        if (seen.Unclassified)
            any.Add(new BoolClause(MustNot: [new ExistsClause("fileType")]));
        // Nothing seen: nothing matches.
        return any.Count == 0 ? new TermsClause("id", ["\u0000"]) : new BoolClause(Should: any);
    }

    /// <summary>A field's path and how it's kept, for a criterion.</summary>
    private sealed record EngineField(string Path, SearchFieldKind Kind);

    private static EngineField RecordField(RecordModel model, string name)
    {
        if (name == "Id")
            return new EngineField("id", SearchFieldKind.Keyword);
        var property = model.Properties.FirstOrDefault(p => p.Name == name);
        if (property is not null)
            return new EngineField($"values.{model.Name}.{property.Name}", property.Array ? SearchFieldKind.Keyword : property.Type switch
            {
                PropertyType.String => SearchFieldKind.Text,
                PropertyType.Int or PropertyType.Long => SearchFieldKind.Integer,
                PropertyType.Decimal or PropertyType.Double => SearchFieldKind.Decimal,
                PropertyType.Bool => SearchFieldKind.Boolean,
                PropertyType.Date or PropertyType.DateTime => SearchFieldKind.Date,
                _ => SearchFieldKind.Keyword
            });
        // A relation's key (a dataset's): a keyword.
        return new EngineField($"values.{model.Name}.{name}", SearchFieldKind.Keyword);
    }

    private static EngineField FileField(string name) => name switch
    {
        nameof(FileRecord.FileName) => new("name", SearchFieldKind.Text),
        nameof(FileRecord.Path) => new("path", SearchFieldKind.Text),
        nameof(FileRecord.MimeType) => new("mimeType", SearchFieldKind.Keyword),
        nameof(FileRecord.Size) => new("size", SearchFieldKind.Integer),
        nameof(FileRecord.Storage) => new("storage", SearchFieldKind.Keyword),
        nameof(FileRecord.FileType) => new("fileType", SearchFieldKind.Keyword),
        nameof(FileRecord.UploadedAt) => new("uploadedAt", SearchFieldKind.Date),
        nameof(FileRecord.UploadedBy) => new("uploadedBy", SearchFieldKind.Keyword),
        "Id" => new("id", SearchFieldKind.Keyword),
        FileCriteria.Tags => new("tags", SearchFieldKind.Keyword),
        _ when name.StartsWith(FileCriteria.MetadataPrefix, StringComparison.Ordinal) && name.Length > FileCriteria.MetadataPrefix.Length
            => new($"metadata.{name[FileCriteria.MetadataPrefix.Length..]}", SearchFieldKind.Flattened),
        _ => throw new GearsException(GearsError.Validation, $"The files have no field {name} to search by.")
    };

    private static string SortPath(bool files, RecordModel? model, string field)
    {
        var f = files ? FileField(field) : RecordField(model!, field);
        return f.Kind == SearchFieldKind.Text ? $"{f.Path}.keyword" : f.Path;
    }

    /// <summary>The criteria as engine clauses: a group's children all (And) or any (Or) of them.</summary>
    private static SearchClause Translate(FilterNode node, Func<string, EngineField> field) => node switch
    {
        FilterGroup { Logic: FilterLogic.Or } g => new BoolClause(Should: [.. g.Children.Select(c => Translate(c, field))]),
        FilterGroup g => new BoolClause(Must: [.. g.Children.Select(c => Translate(c, field))]),
        FilterCondition c => Condition(c, field(c.Field)),
        _ => throw new GearsException(GearsError.Validation, "A criterion isn't one the search takes.")
    };

    private static SearchClause Condition(FilterCondition c, EngineField f)
    {
        var text = f.Kind == SearchFieldKind.Text;
        // Text is compared whole on its keyword, case aside; other fields as they're kept.
        var exact = text ? $"{f.Path}.keyword" : f.Path;
        var caseless = f.Kind is SearchFieldKind.Text or SearchFieldKind.Keyword;
        string Value() => c.Value?.Trim() is { Length: > 0 } v ? v : throw new GearsException(GearsError.Validation, $"Give {c.Field} a value to compare with.");
        List<string> Values() => c.Values?.Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).ToList() is { Count: > 0 } list ? list
            : throw new GearsException(GearsError.Validation, $"Give {c.Field} the values to compare with.");
        var has = new ExistsClause(f.Path);
        SearchClause Not(SearchClause clause) => new BoolClause(Must: [has], MustNot: [clause]);
        return c.Operator switch
        {
            FilterOperator.Equals => new TermsClause(exact, [Normal(Value(), f.Kind)], caseless),
            FilterOperator.NotEquals => Not(new TermsClause(exact, [Normal(Value(), f.Kind)], caseless)),
            FilterOperator.Contains => new PatternClause(exact, $"*{Wild(Value())}*"),
            FilterOperator.NotContains => Not(new PatternClause(exact, $"*{Wild(Value())}*")),
            FilterOperator.StartsWith => new PatternClause(exact, $"{Wild(Value())}*"),
            FilterOperator.EndsWith => new PatternClause(exact, $"*{Wild(Value())}"),
            FilterOperator.GreaterThan => new RangeClause(f.Path, Gt: Normal(Value(), f.Kind)),
            FilterOperator.GreaterThanOrEqual => new RangeClause(f.Path, Gte: Normal(Value(), f.Kind)),
            FilterOperator.LessThan => new RangeClause(f.Path, Lt: Normal(Value(), f.Kind)),
            FilterOperator.LessThanOrEqual => new RangeClause(f.Path, Lte: Normal(Value(), f.Kind)),
            FilterOperator.Between when Values() is [var from, var to] => new RangeClause(f.Path, Gte: Normal(from, f.Kind), Lte: Normal(to, f.Kind)),
            FilterOperator.In => new TermsClause(exact, [.. Values().Select(v => Normal(v, f.Kind))], caseless),
            FilterOperator.NotIn => Not(new TermsClause(exact, [.. Values().Select(v => Normal(v, f.Kind))], caseless)),
            FilterOperator.IsEmpty => text ? new BoolClause(Should: [new BoolClause(MustNot: [has]), new TermsClause(exact, [""])]) : new BoolClause(MustNot: [has]),
            FilterOperator.IsNotEmpty => text ? new BoolClause(Must: [has], MustNot: [new TermsClause(exact, [""])]) : has,
            _ => throw new GearsException(GearsError.Validation, $"{c.Field} can't be compared with {c.Operator}.")
        };
    }

    /// <summary>A value as the engine keeps it: a key in lower-case hex (as documents hold it), a yes or no as true or false.</summary>
    private static string Normal(string value, SearchFieldKind kind) => kind switch
    {
        SearchFieldKind.Boolean => bool.TryParse(value, out var b) ? (b ? "true" : "false") : value,
        SearchFieldKind.Keyword when value.Length == 24 && value.All(char.IsAsciiHexDigit) => value.ToLowerInvariant(),
        SearchFieldKind.Decimal or SearchFieldKind.Integer => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d.ToString(CultureInfo.InvariantCulture) : value,
        _ => value
    };

    /// <summary>A value inside a pattern: its own <c>*</c>, <c>?</c> and <c>\</c> are taken as they are.</summary>
    private static string Wild(string value) => value.Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?");

    private static FilterGroup Clone(FilterGroup group) => (FilterGroup)System.Text.Json.JsonSerializer.Deserialize<FilterNode>(
        System.Text.Json.JsonSerializer.Serialize<FilterNode>(group, PageJson), PageJson)!;

    private static readonly System.Text.Json.JsonSerializerOptions PageJson = new(System.Text.Json.JsonSerializerDefaults.Web);
}
