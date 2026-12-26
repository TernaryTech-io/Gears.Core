using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gears.Connectors;

/// <summary>
/// The REST calls OpenSearch and Elasticsearch share (Search-Plan SR4, SR6), for the subset Gears
/// uses: indexes with their mappings, bulk writes, aliases, counts and searches, and the query
/// clauses written as their query DSL. Gears' own client rather than either's, which no longer
/// work against each other's servers since they split. An engine overrides only where its
/// dialect differs (an object of text values is <c>flat_object</c> in OpenSearch, <c>flattened</c>
/// in Elasticsearch).
/// </summary>
public abstract class RestSearchEngine(HttpClient http) : ISearchEngine
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The client, with the engine's address and sign-in.</summary>
    protected HttpClient Http { get; } = http;

    /// <summary>What the engine's name is in messages (<c>OpenSearch</c>).</summary>
    protected abstract string EngineName { get; }

    /// <summary>The mapping type of an object of text values matched by key: <c>flat_object</c>, <c>flattened</c>.</summary>
    protected abstract string FlattenedType { get; }

    /// <inheritdoc cref="ISearchEngine.PatternsInFlattened"/>
    public virtual bool PatternsInFlattened => true;

    /// <inheritdoc/>
    public async Task<string> DescribeAsync(CancellationToken token = default)
    {
        var root = await SendAsync(HttpMethod.Get, "/", null, token) as JsonObject;
        var version = root?["version"]?["number"]?.ToString() ?? "?";
        var distribution = root?["version"]?["distribution"]?.ToString();
        return $"{(string.IsNullOrEmpty(distribution) ? EngineName : Capitalized(distribution))} {version}";
    }

    /// <summary>
    /// What the engine's root says it is: its distribution (<c>opensearch</c>; none from
    /// Elasticsearch, whose root doesn't say), and its version (<c>3.10.1</c>).
    /// </summary>
    public async Task<(string? Distribution, Version? Version)> AboutAsync(CancellationToken token = default)
    {
        var root = await RootAsync(token);
        return (root.Distribution, root.Version);
    }

    /// <summary>
    /// What the engine's root says it is, with Elasticsearch's own signs: the
    /// <c>X-Elastic-Product</c> header it answers every request with (<c>Elasticsearch</c>), and its
    /// build flavor (<c>default</c>, or <c>serverless</c>).
    /// </summary>
    public async Task<SearchEngineRoot> RootAsync(CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        var response = await Http.SendAsync(request, token);
        var product = response.Headers.TryGetValues("X-Elastic-Product", out var values) ? values.FirstOrDefault() : null;
        var root = await ReadAsync(response, token) as JsonObject;
        var text = root?["version"]?["number"]?.ToString()?.Split('-')[0];
        var distribution = root?["version"]?["distribution"]?.ToString();
        var flavor = root?["version"]?["build_flavor"]?.ToString();
        return new SearchEngineRoot(string.IsNullOrEmpty(distribution) ? null : distribution, Version.TryParse(text, out var version) ? version : null,
            string.IsNullOrEmpty(product) ? null : product, string.IsNullOrEmpty(flavor) ? null : flavor);
    }

    /// <inheritdoc/>
    public async Task EnsureIndexAsync(string index, SearchMapping mapping, CancellationToken token = default)
    {
        if (await ExistsAsync(index, token))
            return;
        var body = new JsonObject
        {
            // One shard; a replica once there's a second node to keep it on.
            ["settings"] = new JsonObject { ["number_of_shards"] = 1, ["auto_expand_replicas"] = "0-1" },
            ["mappings"] = new JsonObject { ["_meta"] = new JsonObject { ["gearsMapping"] = mapping.Version }, ["properties"] = Properties(mapping) }
        };
        try
        {
            await SendAsync(HttpMethod.Put, $"/{Escape(index)}", body, token);
        }
        catch (SearchEngineException e) when (e.Type == "resource_already_exists_exception")
        {
            // Another writer made it meanwhile.
        }
    }

    /// <summary>The mapping's properties: each path's parts as objects, its last part the field.</summary>
    public JsonObject Properties(SearchMapping mapping)
    {
        var root = new JsonObject();
        foreach (var (path, kind) in mapping.Fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var parts = path.Split('.');
            var at = root;
            foreach (var part in parts[..^1])
            {
                if (at[part] is not JsonObject child)
                    at[part] = child = new JsonObject { ["properties"] = new JsonObject() };
                at = (JsonObject)child["properties"]!;
            }
            at[parts[^1]] = Field(kind);
        }
        return root;
    }

    /// <summary>How a field of a kind is mapped.</summary>
    protected virtual JsonObject Field(SearchFieldKind kind) => kind switch
    {
        SearchFieldKind.Text => new JsonObject
        {
            ["type"] = "text",
            ["fields"] = new JsonObject { ["keyword"] = new JsonObject { ["type"] = "keyword", ["ignore_above"] = 512 } }
        },
        SearchFieldKind.Keyword => new JsonObject { ["type"] = "keyword", ["ignore_above"] = 1024 },
        SearchFieldKind.Integer => new JsonObject { ["type"] = "long" },
        SearchFieldKind.Decimal => new JsonObject { ["type"] = "double" },
        SearchFieldKind.Date => new JsonObject { ["type"] = "date" },
        SearchFieldKind.Boolean => new JsonObject { ["type"] = "boolean" },
        SearchFieldKind.Flattened => new JsonObject { ["type"] = FlattenedType },
        _ => new JsonObject { ["type"] = "keyword" }
    };

    /// <inheritdoc/>
    public async Task<SearchBulkResult> BulkAsync(string index, IReadOnlyList<SearchDocument> upserts, IReadOnlyList<string> removals, CancellationToken token = default)
    {
        if (upserts.Count == 0 && removals.Count == 0)
            return SearchBulkResult.Ok;
        var body = new StringBuilder();
        foreach (var document in upserts)
        {
            body.Append(new JsonObject { ["index"] = new JsonObject { ["_index"] = index, ["_id"] = document.Id } }.ToJsonString()).Append('\n');
            body.Append(document.Fields.ToJsonString()).Append('\n');
        }
        foreach (var id in removals)
            body.Append(new JsonObject { ["delete"] = new JsonObject { ["_index"] = index, ["_id"] = id } }.ToJsonString()).Append('\n');
        using var request = new HttpRequestMessage(HttpMethod.Post, "/_bulk") { Content = new StringContent(body.ToString(), Encoding.UTF8) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
        var answer = await ReadAsync(await Http.SendAsync(request, token), token) as JsonObject;
        Dictionary<string, string> failed = [];
        if (answer?["errors"]?.GetValue<bool>() == true)
            foreach (var item in answer["items"]?.AsArray() ?? [])
                if (item is JsonObject wrapper && wrapper.FirstOrDefault().Value is JsonObject result && result["error"] is JsonNode error
                    && !(wrapper.ContainsKey("delete") && result["status"]?.GetValue<int>() == 404))
                    failed[result["_id"]?.ToString() ?? ""] = error["reason"]?.ToString() ?? error.ToJsonString();
        return failed.Count == 0 ? SearchBulkResult.Ok : new SearchBulkResult(failed);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> AliasTargetsAsync(string alias, CancellationToken token = default)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, $"/_alias/{Escape(alias)}", null, token) is JsonObject found ? [.. found.Select(p => p.Key).Order(StringComparer.Ordinal)] : [];
        }
        catch (SearchEngineException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return [];
        }
    }

    /// <inheritdoc/>
    public async Task SwitchAliasAsync(string alias, string index, CancellationToken token = default)
    {
        var actions = new JsonArray();
        foreach (var old in (await AliasTargetsAsync(alias, token)).Where(i => i != index))
            actions.Add(new JsonObject { ["remove"] = new JsonObject { ["index"] = old, ["alias"] = alias } });
        actions.Add(new JsonObject { ["add"] = new JsonObject { ["index"] = index, ["alias"] = alias } });
        await SendAsync(HttpMethod.Post, "/_aliases", new JsonObject { ["actions"] = actions }, token);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> IndexesAsync(string prefix, CancellationToken token = default)
    {
        var listed = await SendAsync(HttpMethod.Get, $"/_cat/indices/{Escape(prefix)}*?format=json&h=index", null, token) as JsonArray;
        return [.. (listed ?? []).Select(i => i?["index"]?.ToString()).OfType<string>().Order(StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    public async Task DeleteIndexAsync(string index, CancellationToken token = default)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"/{Escape(index)}", null, token);
        }
        catch (SearchEngineException e) when (e.Status == HttpStatusCode.NotFound)
        {
        }
    }

    /// <inheritdoc/>
    public async Task<long> CountAsync(string index, CancellationToken token = default)
    {
        try
        {
            return (await SendAsync(HttpMethod.Get, $"/{Escape(index)}/_count", null, token))?["count"]?.GetValue<long>() ?? 0;
        }
        catch (SearchEngineException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return 0;
        }
    }

    /// <inheritdoc/>
    public async Task<SearchEngineResult> SearchAsync(string index, SearchEngineQuery query, CancellationToken token = default)
    {
        var body = new JsonObject
        {
            ["from"] = query.From, ["size"] = query.Size, ["track_total_hits"] = true,
            ["query"] = query.Query is null ? new JsonObject { ["match_all"] = new JsonObject() } : Clause(query.Query)
        };
        if (query.Sort is { Count: > 0 } sort)
            body["sort"] = new JsonArray([.. sort.Select(s => (JsonNode?)new JsonObject
            {
                [s.Field] = new JsonObject { ["order"] = s.Descending ? "desc" : "asc", ["missing"] = "_last", ["unmapped_type"] = "keyword" }
            })]);
        if (query.Facets is { Count: > 0 } facets)
        {
            var aggs = new JsonObject();
            foreach (var facet in facets)
                aggs[facet.Name] = new JsonObject { ["terms"] = new JsonObject { ["field"] = facet.Field, ["size"] = facet.Size } };
            body["aggs"] = aggs;
        }
        if (query.Highlight is { Count: > 0 } highlight)
        {
            var fields = new JsonObject();
            foreach (var field in highlight)
                fields[field] = new JsonObject { ["number_of_fragments"] = 1, ["fragment_size"] = 160, ["no_match_size"] = 0 };
            body["highlight"] = new JsonObject
            {
                ["pre_tags"] = new JsonArray(SearchHighlights.Start), ["post_tags"] = new JsonArray(SearchHighlights.End), ["encoder"] = "default", ["fields"] = fields
            };
        }
        var answer = await SendAsync(HttpMethod.Post, $"/{Escape(index)}/_search", body, token);
        var hits = answer?["hits"];
        var total = hits?["total"] is JsonObject t ? t["value"]?.GetValue<long>() ?? 0 : hits?["total"]?.GetValue<long>() ?? 0;
        Dictionary<string, IReadOnlyList<SearchFacetBucket>>? counted = null;
        if (answer?["aggregations"] is JsonObject aggregations)
        {
            counted = [];
            foreach (var (name, aggregation) in aggregations)
                counted[name] = [.. (aggregation?["buckets"]?.AsArray() ?? []).OfType<JsonObject>().Select(b => new SearchFacetBucket(
                    (b["key_as_string"] ?? b["key"])?.ToString() ?? "", b["doc_count"]?.GetValue<long>() ?? 0))];
        }
        return new SearchEngineResult(total, [.. (hits?["hits"]?.AsArray() ?? []).OfType<JsonObject>().Select(h => new SearchEngineHit(
            h["_id"]?.ToString() ?? "", h["_score"] is JsonValue score && score.TryGetValue<double>(out var s) ? s : null,
            h["_source"] as JsonObject ?? [],
            h["highlight"] is JsonObject marked ? [.. marked.SelectMany(f => f.Value?.AsArray() ?? []).Select(p => p?.ToString() ?? "").Where(p => p.Length > 0)] : null))],
            counted);
    }

    /// <summary>A clause in the query DSL.</summary>
    public virtual JsonObject Clause(SearchClause clause) => clause switch
    {
        // Fuzzily: as typed (the last word as a prefix) first, or with each word a letter or two off;
        // a prefix query isn't fuzzy, so the misspelled last word is the second's.
        MatchClause { Fuzzy: true } m => new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["should"] = new JsonArray(new JsonObject { ["bool"] = new JsonObject { ["must"] = Clause(m with { Fuzzy = false }), ["boost"] = 2 } }, Fuzzily(m)),
                ["minimum_should_match"] = 1
            }
        },
        MatchClause m when m.Fields.Count == 1 => new JsonObject
        {
            ["match_bool_prefix"] = new JsonObject
            {
                [m.Fields[0]] = new JsonObject { ["query"] = m.Text, ["operator"] = "and" }
            }
        },
        MatchClause m => new JsonObject
        {
            // Each word in one of the fields: as one field, every word must be in it.
            ["multi_match"] = new JsonObject
            {
                ["query"] = m.Text, ["fields"] = new JsonArray([.. m.Fields.Select(f => (JsonNode?)f)]), ["type"] = "bool_prefix", ["operator"] = "and"
            }
        },
        TermsClause { Values.Count: 1, CaseInsensitive: true } t => new JsonObject
        {
            ["term"] = new JsonObject { [t.Field] = new JsonObject { ["value"] = t.Values[0], ["case_insensitive"] = true } }
        },
        TermsClause { CaseInsensitive: true } t => new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["should"] = new JsonArray([.. t.Values.Select(v => (JsonNode?)new JsonObject
                {
                    ["term"] = new JsonObject { [t.Field] = new JsonObject { ["value"] = v, ["case_insensitive"] = true } }
                })]),
                ["minimum_should_match"] = 1
            }
        },
        TermsClause t => new JsonObject { ["terms"] = new JsonObject { [t.Field] = new JsonArray([.. t.Values.Select(v => (JsonNode?)v)]) } },
        RangeClause r => new JsonObject { ["range"] = new JsonObject { [r.Field] = Bounds(r) } },
        ExistsClause e => new JsonObject { ["exists"] = new JsonObject { ["field"] = e.Field } },
        PatternClause p => new JsonObject { ["wildcard"] = new JsonObject { [p.Field] = new JsonObject { ["value"] = p.Pattern, ["case_insensitive"] = true } } },
        BoolClause b => new JsonObject
        {
            ["bool"] = Bool(b)
        },
        _ => throw new NotSupportedException($"{clause.GetType().Name} isn't a clause {EngineName} takes.")
    };

    private JsonObject Bool(BoolClause b)
    {
        var body = new JsonObject();
        if (b.Must is { Count: > 0 } must) body["must"] = new JsonArray([.. must.Select(c => (JsonNode?)Clause(c))]);
        if (b.MustNot is { Count: > 0 } not) body["must_not"] = new JsonArray([.. not.Select(c => (JsonNode?)Clause(c))]);
        if (b.Should is { Count: > 0 } should)
        {
            body["should"] = new JsonArray([.. should.Select(c => (JsonNode?)Clause(c))]);
            body["minimum_should_match"] = 1;
        }
        return body;
    }

    /// <summary>Every word, each as typed or a letter or two off (AUTO: none for short words), in one of the fields.</summary>
    private static JsonObject Fuzzily(MatchClause m) => m.Fields.Count == 1
        ? new JsonObject { ["match"] = new JsonObject { [m.Fields[0]] = new JsonObject { ["query"] = m.Text, ["operator"] = "and", ["fuzziness"] = "AUTO" } } }
        : new JsonObject
        {
            ["multi_match"] = new JsonObject
            {
                ["query"] = m.Text, ["fields"] = new JsonArray([.. m.Fields.Select(f => (JsonNode?)f)]), ["type"] = "best_fields", ["operator"] = "and", ["fuzziness"] = "AUTO"
            }
        };

    private static JsonObject Bounds(RangeClause r)
    {
        var bounds = new JsonObject();
        if (r.Gt is not null) bounds["gt"] = r.Gt;
        if (r.Gte is not null) bounds["gte"] = r.Gte;
        if (r.Lt is not null) bounds["lt"] = r.Lt;
        if (r.Lte is not null) bounds["lte"] = r.Lte;
        return bounds;
    }

    private async Task<bool> ExistsAsync(string index, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"/{Escape(index)}");
        using var response = await Http.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode)
            throw new SearchEngineException(response.StatusCode, null, $"{EngineName} answered {(int)response.StatusCode} for {index}.");
        return true;
    }

    /// <summary>Sends a request with a JSON body (or none), and reads its answer; throws <see cref="SearchEngineException"/> for an error.</summary>
    protected async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(Json), Encoding.UTF8, "application/json");
        return await ReadAsync(await Http.SendAsync(request, token), token);
    }

    private async Task<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(token);
            JsonNode? node = null;
            try { node = text.Length == 0 ? null : JsonNode.Parse(text); } catch (JsonException) { }
            if (response.IsSuccessStatusCode)
                return node;
            var error = node?["error"];
            var type = error is JsonObject o ? o["type"]?.ToString() : null;
            var reason = error is JsonObject r ? r["reason"]?.ToString() : error?.ToString();
            throw new SearchEngineException(response.StatusCode, type,
                $"{EngineName} answered {(int)response.StatusCode}{(reason is null ? "" : $": {reason}")}");
        }
    }

    private static string Escape(string name) => Uri.EscapeDataString(name).Replace("%2A", "*");

    private static string Capitalized(string text) => text.ToLowerInvariant() switch
    {
        "opensearch" => "OpenSearch",
        "elasticsearch" => "Elasticsearch",
        _ => text
    };
}

/// <summary>What an engine's root says it is.</summary>
/// <param name="Distribution">Its distribution (<c>opensearch</c>); none from Elasticsearch.</param>
/// <param name="Version">Its version, without a suffix (<c>9.6.0</c>).</param>
/// <param name="Product">Elasticsearch's <c>X-Elastic-Product</c> header (<c>Elasticsearch</c>); none from OpenSearch.</param>
/// <param name="Flavor">Elasticsearch's build flavor (<c>default</c>, <c>serverless</c>).</param>
public sealed record SearchEngineRoot(string? Distribution, Version? Version, string? Product, string? Flavor);

/// <summary>The addresses a search engine's credential may name (Search-Plan SR4, SR6).</summary>
public static class SearchEngineAddresses
{
    /// <summary>
    /// Whether an address may be used: HTTPS, or plain HTTP to this machine only (localhost, a
    /// loopback address, or Docker's host.docker.internal), for a cluster run for testing.
    /// </summary>
    public static bool Allowed(Uri address, out string? why)
    {
        why = null;
        if (address.Scheme == Uri.UriSchemeHttps)
            return true;
        if (address.Scheme == Uri.UriSchemeHttp && (address.IsLoopback || address.Host is "host.docker.internal"))
            return true;
        why = address.Scheme == Uri.UriSchemeHttp
            ? $"{address.Host} is reached over plain HTTP: use HTTPS. Plain HTTP is only for a cluster on this machine (localhost)."
            : $"{address} isn't an http or https address.";
        return false;
    }
}

/// <summary>An engine's answer that's an error: its status, its error type (<c>index_not_found_exception</c>), and why.</summary>
public sealed class SearchEngineException(HttpStatusCode status, string? type, string message) : HttpRequestException(message, null, status)
{
    /// <summary>The engine's error type.</summary>
    public string? Type { get; } = type;

    /// <summary>The answer's status.</summary>
    public HttpStatusCode Status { get; } = status;
}
