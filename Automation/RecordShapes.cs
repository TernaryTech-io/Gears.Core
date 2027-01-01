using System.Text.Json.Nodes;
using Gears.Modeling;
using Gears.Pipelines;

namespace Gears.Automation;

/// <summary>A value a record holds, as a flow sets it: a property, or a relation's key.</summary>
/// <param name="Name">Its name (<c>Title</c>, <c>CustomerId</c>).</param>
/// <param name="Type">Its type: a <see cref="PropertyType"/>, or <c>Key</c> for a relation's key.</param>
/// <param name="Array">Whether it's a list of them.</param>
/// <param name="Required">Whether a new record must be given it (not when it has a default).</param>
/// <param name="MaxLength">Text's longest length.</param>
/// <param name="Description">What the Model Builder says of it.</param>
/// <param name="Target">For a key: the model (or dataset) whose record it's the key of.</param>
/// <param name="Values">For a dataset's key: its values, each of which is taken as its record's key.</param>
public sealed record RecordField(string Name, string Type, bool Array, bool Required, int? MaxLength, string? Description, string? Target = null, IReadOnlyList<string>? Values = null);

/// <summary>A model, shape or file type as the record nodes lay it out, and sample items of it.</summary>
/// <param name="Name">Its name.</param>
/// <param name="FileType">Whether it's a file type.</param>
/// <param name="Fields">What a record of it holds, in the Model Builder's order; its Id isn't one.</param>
/// <param name="Items">Sample items, as JSON: a record's values, or for a file type the file with its fields, as File Storage's nodes and triggers send one.</param>
public sealed record RecordShape(string Name, bool FileType, IReadOnlyList<RecordField> Fields, IReadOnlyList<JsonObject> Items);

/// <summary>What the Create, Update and Upsert Record nodes' window needs of a model: what Into Type's properties are, and From Type's sample.</summary>
public static class RecordShapes
{
    /// <exception cref="GearsException">There's no model, file type or shape by the name.</exception>
    public static RecordShape Of(ModelDocument document, string name, int count, int seed)
    {
        var model = document.Models.FirstOrDefault(m => string.Equals(m.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new GearsException(GearsError.Validation, $"There's no model, file type or shape {name.Trim()}.");
        var records = new TestRecords(document, seed, sourceKeys: true).Make(model, count);
        return new(model.Name, model.FileType, FieldsOf(document, model),
            model.FileType ? [.. records.Select((r, i) => new JsonObject { ["file"] = TriggerItems.FileItem(i + 1, model, r) })] : records);
    }

    private static List<RecordField> FieldsOf(ModelDocument document, RecordModel model)
    {
        var keys = ModelMapper.ForeignKeysOf(document, model).DistinctBy(k => k.Name).ToList();
        RecordField Key(RecordKey key, bool required, string? description)
            => new(key.Name, "Key", false, required, null, description, key.Target, document.Datasets.FirstOrDefault(d => d.Name == key.Target)?.Values.Select(v => v.Value).ToList());
        List<RecordField> fields = [.. model.Properties.Where(p => p.Name != "Id").Select(p => keys.FirstOrDefault(k => k.Name == p.Name) is { } key
            ? Key(key, p.Required, p.Description)
            : new RecordField(p.Name, p.Type.ToString(), p.Array, p.Required && p.Default is null, p.MaxLength, p.Description))];
        // The keys a relation gives its record, which its properties don't list.
        fields.AddRange(keys.Where(k => !model.Properties.Any(p => p.Name == k.Name)).Select(k => Key(k, false, null)));
        return fields;
    }
}
