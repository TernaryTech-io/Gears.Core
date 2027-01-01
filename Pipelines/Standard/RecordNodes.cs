using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Expressions;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>What a record node's input looks like (From Type).</summary>
public enum RecordSource
{
    /// <summary>A model's record: the Project Database's, or an External Data Source's.</summary>
    Model,
    /// <summary>A shape.</summary>
    Shape,
    /// <summary>A file of a file type, as File Storage's nodes and triggers send one: <c>file</c>, with its <c>fields</c>.</summary>
    [Display(Name = "File type")]
    FileType,
    /// <summary>JSON, as it's pasted into the node's sample data.</summary>
    [Display(Name = "JSON")]
    Json
}

/// <summary>What the record nodes' settings share: what comes in, the record it goes into, and what fills its properties.</summary>
/// <remarks>
/// From Type is for drawing the flow: it says what the input looks like, so the node's window can show a
/// sample and the fields' <c>{{ }}</c> can be completed and tried. A run reads the item itself.
/// </remarks>
public abstract class RecordSettings
{
    [Display(Order = 1, Name = "From Type", Description = "What comes in: it makes the sample on the left, which the fields below are written and tried with. A run reads what the step before sends.")]
    public RecordSource FromType { get; set; } = RecordSource.Json;

    [Picks(SettingPicks.AnyModel, Kinds = "Model,External"), ShownWhen(nameof(FromType), RecordSource.Model)]
    [Display(Order = 2, Name = "From model", Description = "A model of the project's, or of an external data source.")]
    public string? FromModel { get; set; }

    [Picks(SettingPicks.Shape), ShownWhen(nameof(FromType), RecordSource.Shape)]
    [Display(Order = 3, Name = "From shape")]
    public string? FromShape { get; set; }

    [Picks(SettingPicks.FileType), ShownWhen(nameof(FromType), RecordSource.FileType)]
    [Display(Order = 4, Name = "From file type", Description = "The item holds the file as file, and the type's own fields as file.fields.")]
    public string? FromFileType { get; set; }

    [Required, Picks(SettingPicks.Model)]
    [Display(Order = 5, Name = "Into Type", Description = "The record that's saved: any of the project's.")]
    public string? Into { get; set; }

    [Picks(SettingPicks.Fields, Of = nameof(Into))]
    [Display(Order = 8, Name = "Properties", Description = "What each property is set to: text, or {{ }} on the item's values. One left empty isn't set. As JSON: [{ \"name\": \"Title\", \"value\": \"{{ body.title }}\" }].")]
    public List<ValueAssignment> Values { get; set; } = [];
}

/// <summary>The Create Record node's settings.</summary>
public sealed class CreateRecordSettings : RecordSettings
{
    [Display(Order = 10, Name = "Save the result as", GroupName = "Options", Description = "The value the saved record goes in, with its Id, for the steps after this one.")]
    public string As { get; set; } = "record";
}

/// <summary>The Update Record and Upsert Record nodes' settings: Create Record's, and the key that finds the record.</summary>
public sealed class KeyedRecordSettings : RecordSettings
{
    [Picks(SettingPicks.Property, Of = nameof(Into)), ShownWhen(nameof(Match), ImportMatch.Key)]
    [Display(Order = 6, Name = "Match on", Description = "The property that finds the record: its Id, or another that only one record has, such as Number.")]
    public string KeyProperty { get; set; } = nameof(IRecord.Id);

    [Required, Picks(SettingPicks.Template), ShownWhen(nameof(Match), ImportMatch.Key)]
    [Display(Order = 7, Name = "Key", Description = "The value to match: text, or {{ }} on the item's values ({{ body.id }}).")]
    public string? Key { get; set; }

    [Display(Order = 9, Name = "Find by", GroupName = "Options", Description = "Key: the record whose property has the key's value. Lineage: the record this item's source record was saved as before, in any run.")]
    public ImportMatch Match { get; set; } = ImportMatch.Key;

    [Display(Order = 10, Name = "Save the result as", GroupName = "Options", Description = "The value the saved record goes in, with its Id, for the steps after this one.")]
    public string As { get; set; } = "record";
}

/// <summary>What the record nodes share: their properties' values, worked out on the item and read as their properties' types.</summary>
internal static class RecordFields
{
    public static async Task<NodeResult> SaveAsync(NodeContext context, GearsModels models, RecordSettings settings, ImportMode mode, string? @as,
        ImportMatch match = ImportMatch.Key, string? keyProperty = null, string? key = null)
    {
        // Worked out on the item as it came: the saved record goes into it after.
        List<string> missing = [];
        List<string> has = [.. context.State.Values.Select(v => v.Key)];
        var names = Correction.NamesOf(context.State, missing);
        var result = await new RecordSaver(models).SaveAsync(context, new RecordSave(settings.Into, mode, match, @as)
        {
            Strict = true,
            Values = (model, created) => ValuesOf(model, settings.Values, names, created),
            KeyProperty = keyProperty,
            KeyValue = (property, _) => Value(property, "The key", key, names)
        });
        if (missing.Count == 0)
            return result;
        var note = Correction.Missing(missing, has, "it's empty here");
        return result with { Message = result.Message is { } said ? $"{said} {note}" : note };
    }

    private static (JsonObject?, string?) ValuesOf(GearsModel model, IEnumerable<ValueAssignment> fields, Func<string, object?> names, bool created)
    {
        var values = new JsonObject();
        var any = false;
        foreach (var field in fields.Where(f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.Value)))
        {
            if (model.Property(field.Name.Trim()) is not { } property)
                return (null, $"{model.Name} has no property {field.Name.Trim()}: it may have been renamed or removed.");
            if (property.Name == nameof(IRecord.Id) || GearsModels.IsRelation(property.Type))
                return (null, $"{property.Name} can't be set here{(property.Name == nameof(IRecord.Id) ? ": a new record is given one" : ": set its key")}.");
            any = true;
            var (value, problem) = Value(property, $"{property.Name}'s value", field.Value, names);
            if (problem is not null)
                return (null, problem);
            // A new record's property with nothing for it keeps its default; a changed one's is cleared.
            if (value is null && created)
                continue;
            values[property.Name] = value;
        }
        return any ? (values, null) : (null, $"Nothing to save: fill in at least one of {model.Name}'s properties.");
    }

    /// <summary>
    /// A field's text worked out on the item, as its property takes it: a number or yes/no for a text
    /// property is its text; empty text for one that isn't text is no value; <c>true</c> and <c>false</c>
    /// typed for a yes/no are one. What else doesn't fit fails where it's set.
    /// </summary>
    private static (JsonNode? Value, string? Problem) Value(GearsModelProperty property, string what, string? text, Func<string, object?> names)
    {
        JsonNode? value;
        try
        {
            value = ValuePaths.Evaluate(text, names);
        }
        catch (ExpressionException e)
        {
            return (null, $"{what} doesn't read: {e.Message}");
        }
        var type = Nullable.GetUnderlyingType(property.Type) ?? property.Type;
        if (value is not JsonValue one)
            return (value, null);
        if (type == typeof(string))
            return (one.GetValueKind() == JsonValueKind.String ? one : JsonValue.Create(Expressions.Expressions.Display(Expressions.Expressions.Evaluate(text!, names))), null);
        if (one.GetValueKind() != JsonValueKind.String)
            return (one, null);
        var given = one.GetValue<string>().Trim();
        return given.Length == 0 ? (null, null)
            : type == typeof(bool) && bool.TryParse(given, out var yes) ? (JsonValue.Create(yes), null)
            // A number typed or sent as text; a list or a date reads its own.
            : type == typeof(decimal) && decimal.TryParse(given, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? (JsonValue.Create(number), null)
            : (one, null);
    }
}

/// <summary>
/// Load: creates a record in a Project Database model, each of its properties from text or an
/// expression on the item. A rerun updates the record it made rather than making another. How it's
/// saved, and what an Execute step does, is <see cref="RecordSaver"/>'s.
/// </summary>
[NodeType("Create Record", Key = "CreateRecord", Category = "Load", Kind = NodeKind.Core,
    Description = "Creates a record in the project, its properties from the item's values.")]
public sealed class CreateRecordNode(GearsModels models) : Node<CreateRecordSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => RecordFields.SaveAsync(context, models, Settings, ImportMode.Create, Settings.As);
}

/// <summary>Load: changes the record its key finds, setting only the properties filled in; finding none is a Failure.</summary>
[NodeType("Update Record", Key = "UpdateRecord", Category = "Load", Kind = NodeKind.Core,
    Description = "Changes the record its key finds: only the properties filled in. Finding none is a Failure.")]
public sealed class UpdateRecordNode(GearsModels models) : Node<KeyedRecordSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
        => RecordFields.SaveAsync(context, models, Settings, ImportMode.Update, Settings.As, Settings.Match, Settings.KeyProperty, Settings.Key);
}

/// <summary>Load: changes the record its key finds, or creates one with that key when there's none (matching on Id, when the Id is empty).</summary>
[NodeType("Upsert Record", Key = "UpsertRecord", Category = "Load", Kind = NodeKind.Core,
    Description = "Changes the record its key finds, or creates one with that key when there's none.")]
public sealed class UpsertRecordNode(GearsModels models) : Node<KeyedRecordSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
        => RecordFields.SaveAsync(context, models, Settings, ImportMode.Upsert, Settings.As, Settings.Match, Settings.KeyProperty, Settings.Key);
}
