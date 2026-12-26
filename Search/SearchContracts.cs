using Gears.Data;
using Gears.Data.Query;
using Gears.Records;

namespace Gears.Search;

/// <summary>
/// A search (Search-Plan SR1): text, and what to search with which criteria. It's built and
/// then run, as a form is (decision 7): each target's criteria are typed filters on its own
/// fields, and the text is plain text matched against its searchable fields, never a query syntax.
/// </summary>
/// <param name="Text">Words each result must have in one of its searchable fields (any of them, case aside); none for criteria alone.</param>
/// <param name="Targets">
/// What to search: models, or the files (<see cref="Querying.QuerySchema.FilesSource"/>), each
/// with its criteria. <see langword="null"/> or empty searches every searchable Project Database
/// model and the files, by the text alone; there, a model the caller may not search is left out
/// rather than refused.
/// </param>
/// <param name="Skip">Results to skip in each target.</param>
/// <param name="Take">Results to return from each target, at most <see cref="SearchService.MaxTake"/>.</param>
public sealed record SearchRequest(string? Text = null, List<SearchTarget>? Targets = null, int Skip = 0, int Take = SearchService.DefaultTake);

/// <summary>A model to search, or the files, and its criteria.</summary>
/// <param name="Model">The model's name, or <c>Files</c> for the files.</param>
/// <param name="Filter">
/// The criteria, on the target's own fields, with the comparisons that suit each field's type.
/// The files have two more: <c>Tags</c> (is: has the tag, is not: doesn't, contains, is one of,
/// is none of, is empty) and <c>Metadata.{name}</c> (a property's value: the text comparisons; contains
/// and does not contain only at the top level, beside the other criteria).
/// </param>
/// <param name="Linked">For the files: each a record the file must be linked to, by its model and criteria.</param>
/// <param name="Sort">The results' order; none for the model's own.</param>
public sealed record SearchTarget(string Model, FilterGroup? Filter = null, List<SearchLink>? Linked = null, List<QuerySort>? Sort = null);

/// <summary>Files linked to a record of <paramref name="Model"/> that meets <paramref name="Filter"/> (any record, without one).</summary>
public sealed record SearchLink(string Model, FilterGroup? Filter = null);

/// <summary>What a search found, by target, in the request's order.</summary>
/// <param name="Groups">Each target's results.</param>
/// <param name="Provider">What answered: <c>Database</c> for the database search, or the search engine's kind (<c>OpenSearch</c>).</param>
/// <param name="Capabilities">What it can do, for the UI to show only that.</param>
/// <param name="Notice">Something to tell the person searching: that the search engine couldn't answer, so the database search did.</param>
public sealed record SearchResult(IReadOnlyList<SearchGroup> Groups, string Provider, SearchCapabilities Capabilities, string? Notice = null);

/// <summary>One target's results.</summary>
/// <param name="Model">The model, or <c>Files</c>.</param>
/// <param name="Kind"><see cref="SearchKinds.Records"/> or <see cref="SearchKinds.Files"/>.</param>
/// <param name="Source">The External Data Source the model reads; <see langword="null"/> for the Project Database.</param>
/// <param name="TitleField">The field each hit's title is: the model's search settings' title, or the field that names its records.</param>
/// <param name="Total">How many match in all (up to what was read, when <paramref name="Truncated"/>).</param>
/// <param name="Truncated">Whether there may be more than <paramref name="Total"/>: a criterion was checked on the first <see cref="Querying.QueryRunner.MaxRows"/> rows only.</param>
/// <param name="Hits">This page of them.</param>
/// <param name="Facets">From a search engine (SR5): each facet field's values among everything that matched, and how many have each.</param>
public sealed record SearchGroup(string Model, string Kind, string? Source, string TitleField, long Total, bool Truncated, IReadOnlyList<SearchHit> Hits,
    IReadOnlyList<SearchFacet>? Facets = null);

/// <summary>A facet: a field's values among a search's results, the most common first.</summary>
/// <param name="Field">The field, as a criterion names it (a dataset's by its data values).</param>
public sealed record SearchFacet(string Field, IReadOnlyList<SearchFacetCount> Values);

/// <summary>A value of a facet's field, and how many results have it.</summary>
public sealed record SearchFacetCount(string Value, long Count);

/// <summary>A piece of a highlighted passage: text, and whether it's what matched.</summary>
public sealed record SearchHighlightPart(string Text, bool Match);

/// <summary>A record or file a search found.</summary>
/// <param name="Id">Its id; <see langword="null"/> for an External Data Source's model, whose keys are its own fields.</param>
/// <param name="Title">What it's called, by its group's title field.</param>
/// <param name="Values">Its fields, by name. A file's tags are a list and its metadata an object.</param>
/// <param name="Score">How well it matched, from a search engine; <see langword="null"/> from the database.</param>
/// <param name="Highlight">From a search engine (SR5): the passage of its text that matched, in pieces.</param>
public sealed record SearchHit(string? Id, string? Title, IReadOnlyDictionary<string, object?> Values, double? Score = null,
    IReadOnlyList<SearchHighlightPart>? Highlight = null);

/// <summary>What a search provider can do (Search-Plan, "Capabilities"): the UI shows only that.</summary>
/// <param name="Relevance">Results come in order of how well they match.</param>
/// <param name="Fuzzy">Misspelled words still match.</param>
/// <param name="FacetCounts">Each criterion's choices come with how many results have it.</param>
/// <param name="Highlights">Results show the text that matched.</param>
/// <param name="Contents">Files are matched by what's in them.</param>
public sealed record SearchCapabilities(bool Relevance, bool Fuzzy, bool FacetCounts, bool Highlights, bool Contents)
{
    /// <summary>The database search's: none of them.</summary>
    public static SearchCapabilities None { get; } = new(false, false, false, false, false);
}

/// <summary>What a search group holds.</summary>
public static class SearchKinds
{
    /// <summary>A model's records.</summary>
    public const string Records = "Records";

    /// <summary>The files.</summary>
    public const string Files = "Files";
}

/// <summary>Who's searching, as model access and the File Category grants see them.</summary>
/// <param name="Role">Their role; <see langword="null"/> for a service key, which isn't limited.</param>
/// <param name="User">The Gears user whose groups count; <see langword="null"/> for none.</param>
public sealed record SearchCaller(ProjectRole? Role, Key? User);

/// <summary>
/// A target as the search service has worked it out, for a provider to run: the model, what its
/// text matches, its title field, and the caller's checks.
/// </summary>
/// <param name="Target">The target as it was asked for.</param>
/// <param name="Source">The External Data Source; <see langword="null"/> for the Project Database.</param>
/// <param name="Kind"><see cref="SearchKinds.Records"/> or <see cref="SearchKinds.Files"/>.</param>
/// <param name="TextFields">The fields the text matches.</param>
/// <param name="TitleField">The field each hit's title is.</param>
public sealed record SearchPlan(SearchTarget Target, string? Source, string Kind, IReadOnlyList<string> TextFields, string TitleField);

/// <summary>
/// Runs a search on one target (Search-Plan, "One request, two providers"): the database search
/// (<see cref="DatabaseSearchProvider"/>), and later a search engine.
/// </summary>
public interface ISearchProvider
{
    /// <summary>What answered, as a result names it.</summary>
    string Name { get; }

    /// <summary>What it can do.</summary>
    SearchCapabilities Capabilities { get; }

    /// <summary>One target's results: its page of hits, and how many match.</summary>
    Task<SearchGroup> SearchAsync(SearchScope scope, SearchPlan plan, string? text, int skip, int take, CancellationToken token = default);
}

/// <summary>Where a search runs, and who for.</summary>
/// <param name="Project">The project.</param>
/// <param name="Environment">Its environment.</param>
/// <param name="Caller">Who's searching.</param>
/// <param name="MayRead">Refuses unless the caller may search the models named (model access, <c>Read | Search</c>).</param>
/// <param name="LimitFiles">Narrows a query's reads of the files to those the caller may see (the File Category grants).</param>
public sealed record SearchScope(GearsProject Project, EnvironmentSlug Environment, SearchCaller Caller,
    Func<IReadOnlyList<string>, Task> MayRead, Func<QueryModel, Task> LimitFiles);

/// <summary>What someone may search in an environment (Search-Plan SR2): each model, and the fields its criteria take.</summary>
/// <param name="Models">The Project Database's models (by name), then External Data Sources' (by source, then name), then the files.</param>
public sealed record SearchSchema(IReadOnlyList<SearchSchemaModel> Models);

/// <summary>A model the search form offers.</summary>
/// <param name="Name">The model's name, or <c>Files</c>.</param>
/// <param name="Label">What the form calls it.</param>
/// <param name="Kind"><see cref="SearchKinds.Records"/> or <see cref="SearchKinds.Files"/>.</param>
/// <param name="Source">The External Data Source it reads; <see langword="null"/> for the Project Database.</param>
/// <param name="TitleField">The field each result's title is.</param>
/// <param name="Fields">The fields a criterion can name, in the model's order.</param>
/// <param name="Linkable">For the files: the models whose records they can be found by (those the caller may search).</param>
/// <param name="Capabilities">What its search can do now: the search engine's once it answers for the model (SR5), the database's otherwise.</param>
/// <param name="Facets">The fields a search engine counts the values of: the model's search settings' facets; the files' type, tags and storage.</param>
public sealed record SearchSchemaModel(string Name, string Label, string Kind, string? Source, string TitleField, IReadOnlyList<SearchField> Fields,
    IReadOnlyList<string>? Linkable = null, SearchCapabilities? Capabilities = null, IReadOnlyList<string>? Facets = null);

/// <summary>A field a search criterion can name, with the comparisons that suit its type.</summary>
/// <param name="Name">The field, as a criterion names it (<c>StatusId</c>, <c>Tags</c>; for metadata, <c>Metadata</c>, which a criterion names as <c>Metadata.{property}</c>).</param>
/// <param name="Label">What the form calls it.</param>
/// <param name="Type">Its type, which decides the value's input.</param>
/// <param name="Operators">The comparisons it takes.</param>
/// <param name="Choices">The values to choose from: a dataset's (by data value), or the file types.</param>
/// <param name="Special"><see cref="SearchFieldKinds.Tags"/> or <see cref="SearchFieldKinds.Metadata"/> for the files' own; <see langword="null"/> for a field.</param>
public sealed record SearchField(string Name, string Label, QueryFieldType Type, IReadOnlyList<FilterOperator> Operators,
    IReadOnlyList<Pages.PageDataChoice>? Choices = null, string? Special = null);

/// <summary>The files' fields that aren't plain fields.</summary>
public static class SearchFieldKinds
{
    /// <summary>The tags: a criterion is on one tag.</summary>
    public const string Tags = "tags";

    /// <summary>The metadata: a criterion names a property (<c>Metadata.{property}</c>) and compares its value as text.</summary>
    public const string Metadata = "metadata";
}
