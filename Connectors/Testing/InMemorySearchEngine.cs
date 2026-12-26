using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Gears.Connectors.Testing;

/// <summary>
/// A search engine kept in memory (Search-Plan SR3), for tests: its indexes, their documents and
/// mappings, and its aliases, as OpenSearch keeps them. <see cref="Down"/> makes every call fail,
/// as an engine that can't be reached does. It searches simply: words split on spaces, the last as a
/// prefix, fuzzily one letter off; it counts facets and marks the matched words of a highlighted field.
/// </summary>
public sealed class InMemorySearchEngine : ISearchEngine
{
    private readonly ConcurrentDictionary<string, Index> _indexes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    private sealed class Index(SearchMapping mapping)
    {
        public SearchMapping Mapping { get; } = mapping;
        public ConcurrentDictionary<string, JsonObject> Documents { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>While true, every call fails as an unreachable engine's would.</summary>
    public bool Down { get; set; }

    /// <inheritdoc/>
    /// <remarks>Turned off, it's an engine like Elasticsearch: the database answers a pattern on metadata (it still matches them itself).</remarks>
    public bool PatternsInFlattened { get; set; } = true;

    /// <summary>How many bulk requests it took.</summary>
    public int Bulks { get; private set; }

    /// <summary>An index's (or alias's) documents, by id; none when there's no such index.</summary>
    public IReadOnlyDictionary<string, JsonObject> Documents(string index)
        => Find(index) is { } found ? new Dictionary<string, JsonObject>(found.Documents) : new Dictionary<string, JsonObject>();

    /// <summary>An index's (or alias's) mapping; null when there's no such index.</summary>
    public SearchMapping? Mapping(string index) => Find(index)?.Mapping;

    /// <inheritdoc/>
    public Task EnsureIndexAsync(string index, SearchMapping mapping, CancellationToken token = default)
    {
        Check();
        lock (_lock)
            if (!_aliases.ContainsKey(index))
                _indexes.TryAdd(index, new Index(mapping));
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<SearchBulkResult> BulkAsync(string index, IReadOnlyList<SearchDocument> upserts, IReadOnlyList<string> removals, CancellationToken token = default)
    {
        Check();
        Bulks++;
        var target = Find(index);
        if (target is null)
        {
            var failed = upserts.Select(u => u.Id).ToDictionary(id => id, _ => $"There's no index {index}.");
            return Task.FromResult(new SearchBulkResult(failed));
        }
        foreach (var document in upserts)
            target.Documents[document.Id] = (JsonObject)document.Fields.DeepClone();
        foreach (var id in removals)
            target.Documents.TryRemove(id, out _);
        return Task.FromResult(SearchBulkResult.Ok);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> AliasTargetsAsync(string alias, CancellationToken token = default)
    {
        Check();
        return Task.FromResult<IReadOnlyList<string>>(_aliases.TryGetValue(alias, out var to) ? [to] : []);
    }

    /// <inheritdoc/>
    public Task SwitchAliasAsync(string alias, string index, CancellationToken token = default)
    {
        Check();
        lock (_lock)
        {
            if (!_indexes.ContainsKey(index))
                throw new InvalidOperationException($"There's no index {index} to point {alias} at.");
            // An index of the alias's own name gives way to the alias, as OpenSearch would refuse otherwise.
            _indexes.TryRemove(alias, out _);
            _aliases[alias] = index;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> IndexesAsync(string prefix, CancellationToken token = default)
    {
        Check();
        return Task.FromResult<IReadOnlyList<string>>([.. _indexes.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
    }

    /// <inheritdoc/>
    public Task DeleteIndexAsync(string index, CancellationToken token = default)
    {
        Check();
        lock (_lock)
        {
            _indexes.TryRemove(index, out _);
            foreach (var (alias, to) in _aliases.Where(a => a.Value == index).ToList())
                _aliases.TryRemove(alias, out _);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<long> CountAsync(string index, CancellationToken token = default)
    {
        Check();
        return Task.FromResult((long)(Find(index)?.Documents.Count ?? 0));
    }

    /// <inheritdoc/>
    public Task<SearchEngineResult> SearchAsync(string index, SearchEngineQuery query, CancellationToken token = default)
    {
        Check();
        Searches++;
        var found = (Find(index)?.Documents ?? new ConcurrentDictionary<string, JsonObject>())
            .Select(d => (Id: d.Key, Source: d.Value, Score: query.Query is null ? 1d : Score(query.Query, d.Value)))
            .Where(d => d.Score > 0)
            .ToList();
        IEnumerable<(string Id, JsonObject Source, double Score)> ordered = query.Sort is { Count: > 0 } sort
            ? sort.Aggregate((IOrderedEnumerable<(string Id, JsonObject Source, double Score)>?)null, (o, s) =>
                o is null ? (s.Descending ? found.OrderByDescending(d => Text(d.Source, s.Field), StringComparer.OrdinalIgnoreCase) : found.OrderBy(d => Text(d.Source, s.Field), StringComparer.OrdinalIgnoreCase))
                    : s.Descending ? o.ThenByDescending(d => Text(d.Source, s.Field), StringComparer.OrdinalIgnoreCase) : o.ThenBy(d => Text(d.Source, s.Field), StringComparer.OrdinalIgnoreCase))!
            : found.OrderByDescending(d => d.Score).ThenBy(d => d.Id, StringComparer.Ordinal);
        var matches = query.Query is null ? [] : Matches(query.Query).ToList();
        var hits = ordered.Skip(query.From).Take(query.Size).Select(d => new SearchEngineHit(d.Id, d.Score, (JsonObject)d.Source.DeepClone(),
            query.Highlight is { Count: > 0 } fields && matches.Count > 0 ? Highlights(d.Source, fields, matches) : null)).ToList();
        Dictionary<string, IReadOnlyList<SearchFacetBucket>>? facets = null;
        if (query.Facets is { Count: > 0 } asked)
            facets = asked.ToDictionary(f => f.Name, f => (IReadOnlyList<SearchFacetBucket>)[.. found
                .SelectMany(d => Values(d.Source, f.Field).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal))
                .GroupBy(v => v, StringComparer.Ordinal).Select(g => new SearchFacetBucket(g.Key, g.Count()))
                .OrderByDescending(b => b.Count).ThenBy(b => b.Value, StringComparer.Ordinal).Take(f.Size)]);
        return Task.FromResult(new SearchEngineResult(found.Count, hits, facets));
    }

    /// <inheritdoc/>
    public Task<string> DescribeAsync(CancellationToken token = default)
    {
        Check();
        return Task.FromResult("In memory");
    }

    /// <summary>How many searches it answered.</summary>
    public int Searches { get; private set; }

    // A clause's score on a document: 0 when it doesn't match; matched words count, the rest is 1.
    private static double Score(SearchClause clause, JsonObject document) => clause switch
    {
        MatchClause m => MatchScore(m, document),
        TermsClause t => Values(document, t.Field).Any(v => t.Values.Any(w => string.Equals(v, w, t.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) ? 1 : 0,
        RangeClause r => Values(document, r.Field).Any(v => InRange(v, r)) ? 1 : 0,
        ExistsClause e => Values(document, e.Field).Any(v => v.Length > 0) ? 1 : 0,
        PatternClause p => Values(document, p.Field).Any(v => Like(v, p.Pattern)) ? 1 : 0,
        BoolClause b => BoolScore(b, document),
        _ => 0
    };

    private static double BoolScore(BoolClause b, JsonObject document)
    {
        double score = 0;
        foreach (var must in b.Must ?? [])
        {
            var s = Score(must, document);
            if (s <= 0) return 0;
            score += s;
        }
        if ((b.MustNot ?? []).Any(n => Score(n, document) > 0))
            return 0;
        if (b.Should is { Count: > 0 } should)
        {
            var best = should.Select(c => Score(c, document)).Where(s => s > 0).ToList();
            if (best.Count == 0) return 0;
            score += best.Sum();
        }
        return Math.Max(score, 1);
    }

    private static double MatchScore(MatchClause m, JsonObject document)
    {
        var words = m.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var text = string.Join(' ', m.Fields.SelectMany(f => Values(document, f))).ToLowerInvariant();
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        double score = 0;
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i].ToLowerInvariant();
            // Each word whole, the last as a prefix; fuzzily, one letter off (counting less).
            if (tokens.Any(t => Matched(t, word, i == words.Length - 1, false)))
                score += 1;
            else if (m.Fuzzy && tokens.Any(t => Matched(t, word, false, true)))
                score += 0.5;
            else
                return 0;
        }
        return score;
    }

    private static bool Matched(string token, string word, bool last, bool fuzzy)
        => token == word || (last && token.StartsWith(word, StringComparison.Ordinal)) || (fuzzy && word.Length > 3 && OneOff(token, word));

    /// <summary>The match clauses of a query, for its highlights.</summary>
    private static IEnumerable<MatchClause> Matches(SearchClause clause) => clause switch
    {
        MatchClause m => [m],
        BoolClause b => (b.Must ?? []).Concat(b.Should ?? []).SelectMany(Matches),
        _ => []
    };

    /// <summary>Each highlighted field's text with the words that matched marked, when one did.</summary>
    private static IReadOnlyList<string>? Highlights(JsonObject document, IReadOnlyList<string> fields, List<MatchClause> matches)
    {
        List<string> passages = [];
        foreach (var field in fields)
            foreach (var text in Values(document, field))
            {
                var marked = false;
                var tokens = text.Split(' ').Select(token =>
                {
                    var lower = token.ToLowerInvariant();
                    var hit = matches.Any(m =>
                    {
                        var words = m.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        return m.Fields.Contains(field) && words.Select((w, i) => Matched(lower, w.ToLowerInvariant(), i == words.Length - 1, m.Fuzzy)).Any(x => x);
                    });
                    marked |= hit;
                    return hit ? SearchHighlights.Start + token + SearchHighlights.End : token;
                }).ToList();
                if (marked)
                    passages.Add(string.Join(' ', tokens));
            }
        return passages.Count > 0 ? passages : null;
    }

    private static bool OneOff(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1) return false;
        int i = 0, j = 0, edits = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (a.Length > b.Length) i++; else if (b.Length > a.Length) j++; else { i++; j++; }
        }
        return edits + (a.Length - i) + (b.Length - j) <= 1;
    }

    private static bool InRange(string value, RangeClause r)
    {
        int Compare(string bound) => decimal.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var a)
            && decimal.TryParse(bound, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b)
            ? a.CompareTo(b) : string.CompareOrdinal(value, bound);
        return (r.Gt is null || Compare(r.Gt) > 0) && (r.Gte is null || Compare(r.Gte) >= 0) && (r.Lt is null || Compare(r.Lt) < 0) && (r.Lte is null || Compare(r.Lte) <= 0);
    }

    private static bool Like(string value, string pattern)
        => System.Text.RegularExpressions.Regex.IsMatch(value, "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*") + "$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>A path's values in a document: through objects and arrays (<c>links.title</c>); <c>.keyword</c> is the value itself.</summary>
    private static IEnumerable<string> Values(JsonNode? node, string path)
    {
        var parts = path.EndsWith(".keyword", StringComparison.Ordinal) ? path[..^".keyword".Length].Split('.') : path.Split('.');
        IEnumerable<JsonNode?> at = [node];
        // A metadata key holds dots of its own: once an object has no part, what's left is the key.
        for (var i = 0; i < parts.Length; i++)
        {
            var rest = string.Join('.', parts[i..]);
            at = at.SelectMany(n => n switch
            {
                JsonArray array => (IEnumerable<JsonNode?>)array,
                _ => [n]
            }).Select(n => n is JsonObject o ? (o.ContainsKey(parts[i]) ? o[parts[i]] : o.ContainsKey(rest) ? o[rest] : null) : null).ToList();
            if (at.Any(n => n is JsonValue) && at.All(n => n is JsonValue or null) && at.Any(n => n is not null) && i < parts.Length - 1 && !at.Any(n => n is JsonObject or JsonArray))
                break;
        }
        return at.SelectMany(n => n is JsonArray array ? (IEnumerable<JsonNode?>)array : [n]).OfType<JsonValue>().Select(v => v.ToString());
    }

    private static string Text(JsonObject document, string path) => Values(document, path).FirstOrDefault() ?? "";

    private Index? Find(string name)
        => _indexes.TryGetValue(_aliases.TryGetValue(name, out var to) ? to : name, out var index) ? index : null;

    private void Check()
    {
        if (Down)
            throw new HttpRequestException("The search engine can't be reached.");
    }
}
