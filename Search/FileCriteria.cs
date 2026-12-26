using System.Text.Json;
using Gears.Data;
using Gears.Data.Query;

namespace Gears.Search;

/// <summary>
/// The files' search criteria on their tags and metadata (Search-Plan SR1). Gears.Data keeps a
/// file's tags as a JSON array and its metadata as a JSON object, each as text
/// (<see cref="StorageTags"/>, <see cref="StorageMetadata"/>), so the database can only match them
/// with <c>contains</c>. Each criterion becomes a match on the JSON as it's written: a tag with
/// its quotes (<c>"invoice"</c>, so <c>inv</c> doesn't match <c>invoice</c>), a property with its
/// name (<c>"source.pdf.author":"Jane"</c>). Quotes inside a value are always escaped there, so a
/// quote is always a delimiter. What can't be matched exactly that way (a property's value that
/// contains, doesn't contain or ends with something) is narrowed in the database and then
/// checked in memory (<see cref="Refinement"/>).
/// </summary>
public static class FileCriteria
{
    /// <summary>The files' tags, as a criterion names them.</summary>
    public const string Tags = nameof(FileRecord.Tags);

    /// <summary>The files' metadata, as a field holds it.</summary>
    public const string Metadata = nameof(FileRecord.Metadata);

    /// <summary>What a criterion on a metadata property starts with: <c>Metadata.source.pdf.author</c>.</summary>
    public const string MetadataPrefix = Metadata + ".";

    // As Gears.Data's StorageTagsConverter and StorageMetadataConverter write them.
    private static readonly JsonSerializerOptions Stored = new(JsonSerializerDefaults.General);

    /// <summary>A criterion on a metadata property checked in memory, on what the database narrowed.</summary>
    /// <param name="Name">The property's name.</param>
    /// <param name="Operator">Contains, does not contain, or ends with.</param>
    /// <param name="Value">What it's compared with.</param>
    public sealed record Refinement(string Name, FilterOperator Operator, string Value)
    {
        /// <summary>Whether a file's metadata (its stored JSON) meets it. A file without the property doesn't.</summary>
        public bool Matches(object? metadata)
        {
            if (Values(metadata) is not { } values)
                return false;
            var value = values.TryGetValue(Name, out var exact) ? exact
                : values.FirstOrDefault(v => string.Equals(v.Key, Name, StringComparison.OrdinalIgnoreCase)).Value;
            if (value is null)
                return false;
            return Operator switch
            {
                FilterOperator.Contains => value.Contains(Value, StringComparison.OrdinalIgnoreCase),
                FilterOperator.NotContains => !value.Contains(Value, StringComparison.OrdinalIgnoreCase),
                FilterOperator.EndsWith => value.EndsWith(Value, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }
    }

    /// <summary>
    /// The criteria for the database, with tags and metadata turned into matches on their JSON,
    /// and what's left to check in memory. Contains, does not contain and ends with on a property
    /// may only be top-level criteria (beside the others, not inside an "any of" group), where the
    /// check in memory can be made.
    /// </summary>
    /// <exception cref="GearsException">A comparison tags or metadata don't have, a missing value, or a check in memory inside an "any of" group (<see cref="GearsError.Validation"/>).</exception>
    public static (FilterGroup? Filter, List<Refinement> Refinements) Rewrite(FilterGroup? filter)
    {
        List<Refinement> refinements = [];
        if (filter is null)
            return (null, refinements);
        return ((FilterGroup)Node(filter, top: true, refinements), refinements);
    }

    /// <summary>A file's tags or metadata from their stored JSON, for a result: a list, an object; the value itself when it isn't JSON.</summary>
    public static object? Shown(string field, object? value)
    {
        if (value is not string json || json.Length == 0)
            return value;
        try
        {
            return field == Tags ? JsonSerializer.Deserialize<List<string>>(json, Stored) : JsonSerializer.Deserialize<Dictionary<string, string>>(json, Stored);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static Dictionary<string, string>? Values(object? metadata)
    {
        if (metadata is not string json || json.Length == 0)
            return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, Stored);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static FilterNode Node(FilterNode node, bool top, List<Refinement> refinements) => node switch
    {
        FilterGroup group => new FilterGroup
        {
            Logic = group.Logic,
            // Criteria stay top level through groups of "all of".
            Children = [.. group.Children.Select(c => Node(c, top && group.Logic == FilterLogic.And, refinements))]
        },
        FilterCondition { Field: Tags } tag => OnTags(tag),
        FilterCondition c when c.Field.StartsWith(MetadataPrefix, StringComparison.Ordinal) => OnMetadata(c, top, refinements),
        _ => node
    };

    private static FilterNode OnTags(FilterCondition c)
    {
        string Value() => c.Value?.Trim() is { Length: > 0 } v ? v : throw Missing("Tags");
        List<string> Several() => c.Values?.Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).ToList() is { Count: > 0 } values ? values : throw Missing("Tags");
        return c.Operator switch
        {
            FilterOperator.Equals => Has(Tags, Quoted(Value())),
            FilterOperator.NotEquals => HasNot(Tags, Quoted(Value())),
            FilterOperator.Contains => Has(Tags, Inner(Value())),
            FilterOperator.NotContains => HasNot(Tags, Inner(Value())),
            FilterOperator.In => Any([.. Several().Select(v => Has(Tags, Quoted(v)))]),
            FilterOperator.NotIn => All([.. Several().Select(v => HasNot(Tags, Quoted(v)))]),
            FilterOperator.IsEmpty => Any([new FilterCondition { Field = Tags, Operator = FilterOperator.IsEmpty }, new FilterCondition { Field = Tags, Operator = FilterOperator.Equals, Value = "[]" }]),
            FilterOperator.IsNotEmpty => All([new FilterCondition { Field = Tags, Operator = FilterOperator.IsNotEmpty }, new FilterCondition { Field = Tags, Operator = FilterOperator.NotEquals, Value = "[]" }]),
            _ => throw new GearsException(GearsError.Validation, $"Tags can't be compared with {c.Operator}: use is, is not, contains, is one of, is none of, or is empty.")
        };
    }

    private static FilterNode OnMetadata(FilterCondition c, bool top, List<Refinement> refinements)
    {
        var name = c.Field[MetadataPrefix.Length..];
        if (name.Trim().Length == 0)
            throw new GearsException(GearsError.Validation, "Name the metadata property to compare: Metadata.{name}.");
        string Value() => c.Value ?? throw Missing(c.Field);
        // "name": as it's written before the property's value.
        var key = Quoted(name) + ":";
        FilterNode Refined(FilterNode narrowed)
        {
            if (!top)
                throw new GearsException(GearsError.Validation,
                    $"{c.Field} {c.Operator} can't be inside an \"any of\" group: put it beside the other criteria.");
            refinements.Add(new Refinement(name, c.Operator, Value()));
            return narrowed;
        }
        return c.Operator switch
        {
            FilterOperator.Equals => Has(Metadata, key + Quoted(Value())),
            // Files without the property don't match, as with any field without a value.
            FilterOperator.NotEquals => All([Has(Metadata, key), HasNot(Metadata, key + Quoted(Value()))]),
            FilterOperator.StartsWith => Has(Metadata, key + "\"" + Inner(Value())),
            FilterOperator.IsNotEmpty => All([Has(Metadata, key), HasNot(Metadata, key + "\"\"")]),
            FilterOperator.IsEmpty => Any([new FilterCondition { Field = Metadata, Operator = FilterOperator.IsEmpty }, HasNot(Metadata, key), Has(Metadata, key + "\"\"")]),
            FilterOperator.Contains => Refined(All([Has(Metadata, key), Has(Metadata, Inner(Value()))])),
            FilterOperator.NotContains or FilterOperator.EndsWith => Refined(Has(Metadata, key)),
            _ => throw new GearsException(GearsError.Validation,
                $"Metadata can't be compared with {c.Operator}: use is, is not, contains, does not contain, starts with, ends with, or is empty.")
        };
    }

    private static string Quoted(string text) => JsonSerializer.Serialize(text, Stored);

    private static string Inner(string text) => Quoted(text)[1..^1];

    private static FilterCondition Has(string field, string text) => new() { Field = field, Operator = FilterOperator.Contains, Value = text };

    private static FilterCondition HasNot(string field, string text) => new() { Field = field, Operator = FilterOperator.NotContains, Value = text };

    private static FilterGroup Any(List<FilterNode> children) => new() { Logic = FilterLogic.Or, Children = children };

    private static FilterGroup All(List<FilterNode> children) => new() { Logic = FilterLogic.And, Children = children };

    private static GearsException Missing(string field) => new(GearsError.Validation, $"Give {field} a value to compare with.");
}
