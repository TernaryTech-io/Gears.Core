using Microsoft.Extensions.Logging;
using Gears.Data;
using Gears.Data.Query;
using Gears.ApiBuilder;
using Gears.Files;
using Gears.Modeling;
using Gears.Pages;
using Gears.Projects;
using Gears.Querying;
using Gears.Records;

namespace Gears.Search;

/// <summary>
/// Search (Search-Plan SR1): works a request out into a plan for each target and runs it on the
/// database search. A target is a model at the environment's commit (Development's latest save),
/// or the files. Who may search follows model access (decision 10): <c>Read | Search</c> on each
/// model searched or whose records the files are linked to, and the File Category grants for the
/// files. Builders and up, and service keys, aren't limited.
/// </summary>
public sealed class SearchService(PageDataService data, QueryService queries, SearchSettingsService settings, ModelAccessService access,
    GroupService groups, EnvironmentCatalogs catalogs, SearchEngines engines, SearchChanges changes, ILogger<SearchService> log)
{
    /// <summary>The results a target returns when the request doesn't say.</summary>
    public const int DefaultTake = 25;

    /// <summary>The most results a target returns.</summary>
    public const int MaxTake = 100;

    /// <summary>The most targets a request names.</summary>
    public const int MaxTargets = 20;

    /// <summary>What a search on the models needs: reading them, and searching them.</summary>
    public const ApiOperation Operation = ApiOperation.Read | ApiOperation.Search;

    private readonly DatabaseSearchProvider _database = new(data, queries);

    private EngineSearchProvider Engine => field ??= new(_database, queries);

    /// <summary>What a search says when the engine couldn't answer and the database search did.</summary>
    public const string EngineDownNotice = "The search engine couldn't be reached, so these results are from the database search: they aren't ranked.";

    /// <summary>
    /// Runs <paramref name="request"/> in <paramref name="environment"/> for <paramref name="caller"/>. It may ask for
    /// <paramref name="most"/> results: <see cref="MaxTake"/>, or up to <see cref="QueryRunner.MaxRows"/> for the server's own use.
    /// </summary>
    /// <exception cref="GearsException">
    /// A target isn't a model, is left out of search, or can't take its criteria (validation, not
    /// found); the caller may not search a model it names (forbidden).
    /// </exception>
    public async Task<SearchResult> SearchAsync(GearsProject project, EnvironmentSlug environment, SearchCaller caller, SearchRequest request,
        CancellationToken token = default, int most = MaxTake)
    {
        if (request.Skip < 0 || request.Take < 1 || request.Take > most)
            throw new GearsException(GearsError.Validation, $"'skip' must be at least 0 and 'take' between 1 and {most}.");
        var named = request.Targets is { Count: > 0 };
        if (named && request.Targets!.Count > MaxTargets)
            throw new GearsException(GearsError.Validation, $"Search at most {MaxTargets} models at once.");
        if (!named && DatabaseSearchProvider.Words(request.Text).Count == 0)
            throw new GearsException(GearsError.Validation, "Type something to search for, or choose what to search.");

        var document = await data.DocumentAsync(project, environment, token);
        var file = await settings.InAsync(project, environment, token);
        var mine = caller.User is { } user ? groups.GroupsOf(project.Id, environment, user) : [];
        var limited = caller.Role is not null and < ProjectRole.Builder;
        var scope = new SearchScope(project, environment, caller,
            names => access.EnsureAsync(project, environment, [.. names.Where(n => !IsFiles(document, n))], Operation, caller.Role, caller.User, token),
            async query =>
            {
                if (!limited)
                    return;
                var seen = await catalogs.VisibleAsync(project, environment, new FileCaller(caller.Role!.Value, mine), token);
                FileQueryLimits.Apply(query, seen);
            });

        List<SearchPlan> plans;
        if (named)
            plans = [.. request.Targets!.Select(t => Plan(document, file, t))];
        else
        {
            // Everything searchable the caller may search, by the text alone; the files last.
            var grants = await access.InAsync(project, environment, token);
            plans = [.. Searchable(document, file)
                .Where(m => ModelAccess.Allows(grants, m.Name, Operation, caller.Role, mine))
                .Select(m => Plan(document, file, new SearchTarget(m.Name)))
                .Where(p => p.TextFields.Count > 0)];
            if (HasFiles(document))
                plans.Add(Plan(document, file, new SearchTarget(QuerySchema.FilesSource)));
        }

        // The search engine answers for the Project Database's models and the files, once its index is
        // built (Search-Plan SR4); an External Data Source's models, what the search pipeline doesn't
        // index (a model it leaves out; the files, when it sends only some), and everything while the
        // engine can't be reached, are the database search's.
        var (engine, ready) = await EngineAsync(project, environment, token);
        FileVisibility? seen = null;
        string? notice = null;
        var answered = false;
        List<SearchGroup> found = [];
        foreach (var asked in plans)
        {
            // Unclassified, as a file type, is a file with none (both searches read it so); what
            // the engine indexes is decided on the criteria as asked.
            var plan = asked.Kind == SearchKinds.Files ? asked with { Target = asked.Target with { Filter = Unclassified(asked.Target.Filter) } } : asked;
            if (engine is not null && plan.Source is null && engine.Answers(asked)
                && ready.Contains(plan.Kind == SearchKinds.Files ? SearchIndexKinds.Files : SearchIndexKinds.Records) && notice is null)
                try
                {
                    if (plan.Kind == SearchKinds.Files && limited)
                        seen ??= await catalogs.VisibleAsync(project, environment, new FileCaller(caller.Role!.Value, mine), token);
                    found.Add(await Engine.SearchAsync(scope, plan, document, engine, seen, request.Text, request.Skip, request.Take, file.For(plan.Target.Model).Facets, token));
                    answered = true;
                    continue;
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
                {
                    log.LogWarning(e, "The search engine of {Project} ({Environment}) couldn't answer; the database search did.", project.Slug, environment.Value);
                    notice = EngineDownNotice;
                }
            found.Add(await _database.SearchAsync(scope, plan, request.Text, request.Skip, request.Take, token));
        }
        return answered && notice is null
            ? new SearchResult(found, engine!.Kind, EngineSearchProvider.Capabilities)
            : new SearchResult(found, _database.Name, _database.Capabilities, notice);
    }

    /// <summary>
    /// A files filter with Unclassified, as a File type value, read as a file with no type: is
    /// Unclassified is Is empty, is not is Is not empty, and in a list it's Is empty beside the
    /// other types (or, for Is not one of, Is not empty beside them).
    /// </summary>
    internal static FilterGroup? Unclassified(FilterGroup? filter)
    {
        if (filter is null)
            return null;
        static bool Is(string? value) => string.Equals(value?.Trim(), DbFileTypeAttribute.Unclassified, StringComparison.OrdinalIgnoreCase);
        static FilterCondition Empty(bool empty) => new() { Field = nameof(FileRecord.FileType), Operator = empty ? FilterOperator.IsEmpty : FilterOperator.IsNotEmpty };
        static FilterNode Rewrite(FilterNode node)
        {
            if (node is FilterGroup group)
                return new FilterGroup { Logic = group.Logic, Children = [.. group.Children.Select(Rewrite)] };
            if (node is not FilterCondition { Field: nameof(FileRecord.FileType) } c)
                return node;
            switch (c.Operator)
            {
                case FilterOperator.Equals when Is(c.Value):
                    return Empty(true);
                case FilterOperator.NotEquals when Is(c.Value):
                    return Empty(false);
                case FilterOperator.In or FilterOperator.NotIn when c.Values?.Any(Is) == true:
                    var others = c.Values.Where(v => !Is(v)).ToList();
                    var none = Empty(c.Operator == FilterOperator.In);
                    if (others.Count == 0)
                        return none;
                    var rest = new FilterCondition { Field = c.Field, Operator = c.Operator, Values = others };
                    return new FilterGroup { Logic = c.Operator == FilterOperator.In ? FilterLogic.Or : FilterLogic.And, Children = [none, rest] };
                default:
                    return c;
            }
        }
        return (FilterGroup)Rewrite(filter);
    }

    /// <summary>The environment's search engine, and the kinds of index it has built; none while it has no search pipeline.</summary>
    private async Task<(EngineTarget? Engine, HashSet<string> Ready)> EngineAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token)
    {
        if (await changes.PipelineAsync(project, environment, token) is null)
            return (null, []);
        var (target, _) = await engines.ForAsync(project, environment, token);
        return target is null ? (null, []) : (target, changes.Built(project, environment, SearchIndexNames.EngineOf(target.Kind, target.Credential)));
    }

    /// <summary>
    /// What <paramref name="caller"/> may search in <paramref name="environment"/>, for the search form
    /// (Search-Plan SR2): the models not left out of search that they may search, each with the
    /// fields a criterion can name, and the files.
    /// </summary>
    public async Task<SearchSchema> SchemaAsync(GearsProject project, EnvironmentSlug environment, SearchCaller caller, CancellationToken token = default)
    {
        var document = await data.DocumentAsync(project, environment, token);
        var file = await settings.InAsync(project, environment, token);
        var grants = await access.InAsync(project, environment, token);
        var mine = caller.User is { } user ? groups.GroupsOf(project.Id, environment, user) : [];
        var searchable = document.Models
            .Where(m => m.Name.Length > 0 && !m.Embedded && !m.Missing && file.For(m.Name).Searchable != false && !IsFiles(document, m.Name)
                && ModelAccess.Allows(grants, m.Name, Operation, caller.Role, mine))
            .OrderBy(m => m.Source is null ? 0 : 1).ThenBy(m => m.Source, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
        // What each one's search can do now (SR5): the engine's, once it answers for it.
        var (engine, ready) = await EngineAsync(project, environment, token);
        SearchCapabilities CapabilitiesOf(SearchPlan plan) => engine is not null && plan.Source is null && engine.Answers(plan)
            && ready.Contains(plan.Kind == SearchKinds.Files ? SearchIndexKinds.Files : SearchIndexKinds.Records) ? EngineSearchProvider.Capabilities : _database.Capabilities;
        List<SearchSchemaModel> models = [.. searchable.Select(m =>
        {
            var plan = Plan(document, file, new SearchTarget(m.Name));
            var fields = FieldsOf(m, document);
            return new SearchSchemaModel(m.Name, ModelMapper.DisplayName(m.Name), SearchKinds.Records, m.Source, plan.TitleField, fields,
                Capabilities: CapabilitiesOf(plan), Facets: [.. (file.For(m.Name).Facets ?? []).Where(f => fields.Any(x => x.Name == f))]);
        })];
        if (HasFiles(document))
            models.Add(new SearchSchemaModel(QuerySchema.FilesSource, QuerySchema.FilesSource, SearchKinds.Files, null, nameof(FileRecord.FileName), FileFields(document),
                [.. searchable.Where(m => m.Source is null).Select(m => m.Name)],
                CapabilitiesOf(Plan(document, file, new SearchTarget(QuerySchema.FilesSource))), EngineSearchProvider.FileFacets));
        return new SearchSchema(models);
    }

    /// <summary>
    /// A model's fields a criterion can name: its own (not lists or files), and its datasets' keys
    /// with their values to choose from. Not its <c>Id</c>, nor keys to other models' records,
    /// which a form can't fill in.
    /// </summary>
    private static List<SearchField> FieldsOf(RecordModel model, ModelDocument document)
        => [.. PageDataService.ModelOf(model, document, []).Fields
            .Where(f => f.Operators.Count > 0 && !f.File && !f.Multiple && f.Name != "Id" && (f.Relation is null ? f.Type != QueryFieldType.Key : f.Relation.Dataset))
            .Select(f => f.Relation is { Dataset: true } dataset
                // A dataset's key is compared by the dataset's values (AI-Build-Quality-Plan step 1).
                ? new SearchField(f.Name, ModelMapper.DisplayName(f.Name.EndsWith("Id", StringComparison.Ordinal) && f.Name.Length > 2 ? f.Name[..^2] : f.Name),
                    f.Type, [FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.In, FilterOperator.NotIn, FilterOperator.IsEmpty, FilterOperator.IsNotEmpty],
                    dataset.Values)
                : new SearchField(f.Name, ModelMapper.DisplayName(f.Name), f.Type, f.Operators))];

    /// <summary>The files' fields a criterion can name: the catalog's, the tags, and the metadata.</summary>
    private static List<SearchField> FileFields(ModelDocument document)
    {
        var text = QueryValues.OperatorsFor(QueryFieldType.Text);
        // Unclassified first: the files with no type (the searches read it so).
        List<Pages.PageDataChoice> types = [new(DbFileTypeAttribute.Unclassified, DbFileTypeAttribute.Unclassified),
            .. document.Models.Where(m => m.FileType && m.Source is null).OrderBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => new Pages.PageDataChoice(m.Name, ModelMapper.DisplayName(m.Name)))];
        return
        [
            new(nameof(FileRecord.FileName), "Name", QueryFieldType.Text, text),
            new(nameof(FileRecord.FileType), "File type", QueryFieldType.Text, [FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.In, FilterOperator.NotIn,
                FilterOperator.IsEmpty, FilterOperator.IsNotEmpty], types),
            new(FileCriteria.Tags, "Tags", QueryFieldType.Text, [FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.Contains, FilterOperator.NotContains,
                FilterOperator.In, FilterOperator.NotIn, FilterOperator.IsEmpty, FilterOperator.IsNotEmpty], Special: SearchFieldKinds.Tags),
            new(FileCriteria.Metadata, "Metadata", QueryFieldType.Text, [FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.Contains, FilterOperator.NotContains,
                FilterOperator.StartsWith, FilterOperator.EndsWith, FilterOperator.IsEmpty, FilterOperator.IsNotEmpty], Special: SearchFieldKinds.Metadata),
            new(nameof(FileRecord.MimeType), "Content type", QueryFieldType.Text, text),
            new(nameof(FileRecord.Size), "Size (bytes)", QueryFieldType.Integer, QueryValues.OperatorsFor(QueryFieldType.Integer)),
            new(nameof(FileRecord.Path), "Path", QueryFieldType.Text, text),
            new(nameof(FileRecord.Storage), "Storage", QueryFieldType.Text, text),
            new(nameof(FileRecord.UploadedAt), "Uploaded", QueryFieldType.DateTime, QueryValues.OperatorsFor(QueryFieldType.DateTime)),
            new(nameof(FileRecord.UploadedBy), "Uploaded by", QueryFieldType.Text, text)
        ];
    }

    /// <summary>The Project Database's models searched when a request names none: those not left out, by name.</summary>
    public static IEnumerable<RecordModel> Searchable(ModelDocument document, SearchSettingsFile settings)
        => document.Models.Where(m => m.Name.Length > 0 && m.Source is null && !m.Embedded && settings.For(m.Name).Searchable != false)
            .OrderBy(m => m.Name, StringComparer.Ordinal);

    /// <summary>A target worked out: what it is, what its text matches, and its title field.</summary>
    /// <exception cref="GearsException">It isn't a model, is left out of search, or names links on a model.</exception>
    public static SearchPlan Plan(ModelDocument document, SearchSettingsFile settings, SearchTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Model))
            throw new GearsException(GearsError.Validation, "Choose a model to search, or Files.");
        if (IsFiles(document, target.Model))
        {
            foreach (var link in target.Linked ?? [])
                if (document.Models.FirstOrDefault(m => m.Name == link.Model && m.Source is null && !m.Embedded) is null)
                    throw new GearsException(GearsError.Validation, $"Files are linked to the Project Database's records: there's no model {link.Model} there.");
            return FilesPlan(target);
        }
        var model = document.Models.FirstOrDefault(m => m.Name == target.Model && !m.Embedded)
            ?? document.Models.FirstOrDefault(m => string.Equals(m.Name, target.Model, StringComparison.OrdinalIgnoreCase) && !m.Embedded)
            ?? throw new GearsException(GearsError.NotFound, $"There's no model {target.Model} to search.");
        var own = settings.For(model.Name);
        if (own.Searchable == false)
            throw new GearsException(GearsError.Validation, $"{model.Name} is left out of search.");
        if (target.Linked is { Count: > 0 })
            throw new GearsException(GearsError.Validation, "Only the files are found by the records they're linked to.");
        var text = model.Properties.Where(p => p.Name.Length > 0 && p.Type == PropertyType.String && !p.Missing && !p.Array).Select(p => p.Name).ToList();
        var fields = own.Fields is { Count: > 0 } chosen ? [.. text.Where(chosen.Contains)] : text;
        var title = own.Title is { } t && model.Properties.Any(p => p.Name == t) ? t : PageDataService.DisplayOf(model);
        return new SearchPlan(target with { Model = model.Name }, model.Source, SearchKinds.Records, fields, title);
    }

    /// <summary>A target of the files worked out.</summary>
    internal static SearchPlan FilesPlan(SearchTarget target)
        => new(target with { Model = QuerySchema.FilesSource }, null, SearchKinds.Files,
            [nameof(FileRecord.FileName), nameof(FileRecord.Path), nameof(FileRecord.FileType), FileCriteria.Tags], nameof(FileRecord.FileName));

    /// <summary>Whether a name is the files: <c>Files</c>, unless a model of the project has that name.</summary>
    private static bool IsFiles(ModelDocument document, string name)
        => string.Equals(name, QuerySchema.FilesSource, StringComparison.OrdinalIgnoreCase) && HasFiles(document);

    private static bool HasFiles(ModelDocument document) => !document.Models.Any(m => m.Name == QuerySchema.FilesSource && m.Source is null);
}
