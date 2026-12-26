using System.Text.Json.Nodes;

namespace Gears.Connectors;

/// <summary>A document in a search index: its id there, and its fields.</summary>
/// <param name="Id">Its id in the index: <c>{Model}:{id}</c> for a record, the file's id for a file.</param>
/// <param name="Fields">What's indexed, as JSON.</param>
public sealed record SearchDocument(string Id, JsonObject Fields);

/// <summary>How an index keeps a field.</summary>
public enum SearchFieldKind
{
    /// <summary>Text matched by its words, kept whole beside for sorting and exact matches.</summary>
    Text,
    /// <summary>A value matched whole: a model's name, a tag, a status.</summary>
    Keyword,
    /// <summary>A whole number.</summary>
    Integer,
    /// <summary>A number with a fraction.</summary>
    Decimal,
    /// <summary>A date, or a date and time.</summary>
    Date,
    /// <summary>Yes or no.</summary>
    Boolean,
    /// <summary>An object of text values matched by key and value, without a field per key (a file's metadata).</summary>
    Flattened
}

/// <summary>An index's fields: each by its path (<c>values.Invoice.Vendor</c>) and how it's kept.</summary>
/// <param name="Fields">The fields, by path.</param>
/// <param name="Version">A short hash of the fields: an index made with another version needs rebuilding.</param>
public sealed record SearchMapping(IReadOnlyDictionary<string, SearchFieldKind> Fields, string Version);

/// <summary>What a bulk write couldn't do: the documents that failed, by id, and why.</summary>
public sealed record SearchBulkResult(IReadOnlyDictionary<string, string> Failed)
{
    /// <summary>Everything was written.</summary>
    public static SearchBulkResult Ok { get; } = new(new Dictionary<string, string>());
}

/// <summary>
/// A part of a search engine query (Search-Plan SR4): what the Gears server's search builds from a
/// request, and each engine writes in its own language. Fields are named by their paths, as the
/// mapping has them (<c>values.Invoice.Vendor</c>); a text field's whole value is its
/// <c>{path}.keyword</c>.
/// </summary>
public abstract record SearchClause;

/// <summary>Every word of the text in one of the fields, the last one as a prefix (as it's typed); with <paramref name="Fuzzy"/>, misspelled words too.</summary>
public sealed record MatchClause(string Text, IReadOnlyList<string> Fields, bool Fuzzy = false) : SearchClause;

/// <summary>A field holding one of the values exactly (case aside when <paramref name="CaseInsensitive"/>).</summary>
public sealed record TermsClause(string Field, IReadOnlyList<string> Values, bool CaseInsensitive = false) : SearchClause;

/// <summary>A field within a range: each bound, as invariant text, or null for none.</summary>
public sealed record RangeClause(string Field, string? Gt = null, string? Gte = null, string? Lt = null, string? Lte = null) : SearchClause;

/// <summary>A field with a value.</summary>
public sealed record ExistsClause(string Field) : SearchClause;

/// <summary>A field matching a pattern, <c>*</c> for any text (<c>*acme*</c>), case aside.</summary>
public sealed record PatternClause(string Field, string Pattern) : SearchClause;

/// <summary>Clauses combined: all of <paramref name="Must"/>, none of <paramref name="MustNot"/>, and at least one of <paramref name="Should"/> when there are some.</summary>
public sealed record BoolClause(IReadOnlyList<SearchClause>? Must = null, IReadOnlyList<SearchClause>? MustNot = null, IReadOnlyList<SearchClause>? Should = null) : SearchClause;

/// <summary>A field to sort by.</summary>
public sealed record SearchSort(string Field, bool Descending = false);

/// <summary>A field to count the values of across everything a search matches (Search-Plan SR5, facets): its most common <paramref name="Size"/>.</summary>
/// <param name="Name">What the result calls it.</param>
/// <param name="Field">The field's path; a text field's whole values are its <c>.keyword</c>.</param>
public sealed record SearchFacetRequest(string Name, string Field, int Size = 20);

/// <summary>
/// A search of one index: what must match (all documents when null), the page, and the order (by
/// how well they match when none); with the values to count (<paramref name="Facets"/>) and the
/// fields whose matched text to give back (<paramref name="Highlight"/>).
/// </summary>
public sealed record SearchEngineQuery(SearchClause? Query, int From, int Size, IReadOnlyList<SearchSort>? Sort = null,
    IReadOnlyList<SearchFacetRequest>? Facets = null, IReadOnlyList<string>? Highlight = null);

/// <summary>
/// A document a search found: its id, how well it matched, and its fields; with the passages of the
/// highlighted fields that matched, each match between <see cref="SearchHighlights.Start"/> and <see cref="SearchHighlights.End"/>.
/// </summary>
public sealed record SearchEngineHit(string Id, double? Score, JsonObject Source, IReadOnlyList<string>? Highlights = null);

/// <summary>A value of a counted field, and how many matching documents have it.</summary>
public sealed record SearchFacetBucket(string Value, long Count);

/// <summary>What a search found: how many match in all, this page, and each counted field's values (by its request's name).</summary>
public sealed record SearchEngineResult(long Total, IReadOnlyList<SearchEngineHit> Hits, IReadOnlyDictionary<string, IReadOnlyList<SearchFacetBucket>>? Facets = null);

/// <summary>How an engine marks the matches in a highlighted passage: characters no text has.</summary>
public static class SearchHighlights
{
    /// <summary>Before a match.</summary>
    public const string Start = "\u0002";

    /// <summary>After a match.</summary>
    public const string End = "\u0003";
}

/// <summary>
/// A search engine (Search-Plan SR3): an OpenSearch or Elasticsearch server, as a connector's
/// Search capability makes it for a credential. The search pipeline writes to it; the Gears server
/// queries it (SR4). Indexes are reached by their aliases, so a rebuild writes a new index and then
/// switches its alias over (<see cref="SwitchAliasAsync"/>).
/// </summary>
public interface ISearchEngine
{
    /// <summary>
    /// Whether a <see cref="PatternClause"/> works, case aside, on a key of an object of text values
    /// (<see cref="SearchFieldKind.Flattened"/>: the files' metadata). OpenSearch's does;
    /// Elasticsearch's <c>flattened</c> takes no wildcard there (SR6), so a search with one is the
    /// database's.
    /// </summary>
    bool PatternsInFlattened => true;

    /// <summary>Makes an index with these fields when there's none of that name (an alias's name counts); keeps one that's there.</summary>
    Task EnsureIndexAsync(string index, SearchMapping mapping, CancellationToken token = default);

    /// <summary>Writes documents (an upsert each) and removes others, by id, in one request; one missing for a removal isn't a failure.</summary>
    /// <param name="index">The index, or an alias of one.</param>
    Task<SearchBulkResult> BulkAsync(string index, IReadOnlyList<SearchDocument> upserts, IReadOnlyList<string> removals, CancellationToken token = default);

    /// <summary>The indexes an alias points to (none when there's no such alias).</summary>
    Task<IReadOnlyList<string>> AliasTargetsAsync(string alias, CancellationToken token = default);

    /// <summary>Points an alias at one index, and only that one, in one step.</summary>
    Task SwitchAliasAsync(string alias, string index, CancellationToken token = default);

    /// <summary>The indexes whose names start with a prefix.</summary>
    Task<IReadOnlyList<string>> IndexesAsync(string prefix, CancellationToken token = default);

    /// <summary>Removes an index; one that isn't there is fine.</summary>
    Task DeleteIndexAsync(string index, CancellationToken token = default);

    /// <summary>How many documents an index (or alias) has.</summary>
    Task<long> CountAsync(string index, CancellationToken token = default);

    /// <summary>Searches an index (or alias): the documents matching, best first unless the query sorts (Search-Plan SR4).</summary>
    Task<SearchEngineResult> SearchAsync(string index, SearchEngineQuery query, CancellationToken token = default);

    /// <summary>The engine's name and version, as it reports them (<c>OpenSearch 3.10.1</c>): its Test, and the Search card.</summary>
    Task<string> DescribeAsync(CancellationToken token = default);
}

/// <summary>
/// A <b>capability</b>: a kind of search engine (Search-Plan SR3, SR4), such as OpenSearch. Gears
/// finds the public, non-abstract classes implementing it in a connector's assembly, and makes them
/// with no arguments. Its credential holds where the engine is and how to sign in.
/// </summary>
public interface ISearchCapability
{
    /// <summary>The engine kind's key, unique among the kinds Gears knows (<c>OpenSearch</c>).</summary>
    string Kind { get; }

    /// <summary>What the Studio calls it.</summary>
    string Name { get; }

    /// <summary>What it's for.</summary>
    string? Description { get; }

    /// <summary>The settings class for what isn't in the credential, drawn as a form; <see cref="NoSearchSettings"/> for none.</summary>
    Type SettingsType { get; }

    /// <summary>The credentials shape: the engine's address and how to sign in.</summary>
    Type CredentialsType { get; }

    /// <summary>The engine, for its settings and credentials.</summary>
    /// <param name="settings">Read into <see cref="SettingsType"/>.</param>
    /// <param name="credentials">Read into <see cref="CredentialsType"/>.</param>
    /// <param name="services">The run's or the server's services (an HTTP client factory, logging).</param>
    ISearchEngine Create(object settings, object credentials, IServiceProvider services);
}

/// <summary>The settings of a search capability that needs none beyond its credential.</summary>
public sealed class NoSearchSettings;

/// <summary>A search capability whose settings are <typeparamref name="TSettings"/> and that signs in with <typeparamref name="TCredentials"/>.</summary>
public abstract class SearchCapability<TSettings, TCredentials> : ISearchCapability
    where TSettings : class, new()
    where TCredentials : class
{
    /// <inheritdoc/>
    public abstract string Kind { get; }

    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public virtual string? Description => null;

    /// <inheritdoc/>
    public Type SettingsType => typeof(TSettings);

    /// <inheritdoc/>
    public Type CredentialsType => typeof(TCredentials);

    /// <inheritdoc/>
    public ISearchEngine Create(object settings, object credentials, IServiceProvider services) => Create((TSettings)settings, (TCredentials)credentials, services);

    /// <summary>The engine, for its settings and credentials.</summary>
    protected abstract ISearchEngine Create(TSettings settings, TCredentials credentials, IServiceProvider services);
}
