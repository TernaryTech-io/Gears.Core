using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>What Import does with a record.</summary>
public enum ImportMode
{
    /// <summary>Creates a new record.</summary>
    Create,
    /// <summary>Changes the record its key finds; none is a Failure.</summary>
    Update,
    /// <summary>Changes the record its key finds, or creates one.</summary>
    Upsert
}

/// <summary>How Update and Upsert find the record.</summary>
public enum ImportMatch
{
    /// <summary>By a property, such as Number: the record whose Number is the item's.</summary>
    Key,
    /// <summary>By lineage: the record this item's source record was saved as before, in any run.</summary>
    Lineage
}

/// <summary>The Import node's settings (the Create Record, Update Record and Upsert Record nodes' before them).</summary>
public sealed class ImportSettings
{
    [Required, Picks(SettingPicks.Model)]
    [Display(Name = "Model", Description = "The Project Database model the record is saved in.")]
    public string? Model { get; set; }

    [Display(Name = "Action")]
    public ImportMode Mode { get; set; } = ImportMode.Create;

    [ShownWhen(nameof(Mode), ImportMode.Update, ImportMode.Upsert)]
    [Display(Name = "Find by", Description = "Key: the record whose key property is the item's. Lineage: the record this item's source record was saved as before, so a rerun updates rather than makes another.")]
    public ImportMatch Match { get; set; } = ImportMatch.Key;

    [Picks(SettingPicks.Property, Of = nameof(Model)), ShownWhen(nameof(Match), ImportMatch.Key)]
    [Display(Name = "Key", Description = "The property that finds the record, such as Number: the record whose Number is the item's.")]
    public string? Key { get; set; }

    [Display(Name = "From", Description = "The value holding the record's values, such as body for a web hook's; empty for the item's own values. Names match the model's properties, ignoring case.")]
    public string? From { get; set; }

    [Display(Name = "Into", Description = "The value the saved record goes in, with its Id.")]
    public string Into { get; set; } = "record";
}

/// <summary>
/// Load: saves the item's values as a record of a Project Database model, creating it, or
/// changing the one its key or its lineage finds (<see cref="RecordSaver"/>). Create Record, Update
/// Record and Upsert Record replaced it: it isn't offered any more, and saved flows still run it.
/// </summary>
[NodeType("Import", Key = "Import", Category = "Load", Kind = NodeKind.Core, ReplacedBy = "Create Record, Update Record and Upsert Record",
    Description = "Saves the item as a record: creates it, or updates the one its key or lineage finds.")]
public sealed class ImportNode(GearsModels models) : Node<ImportSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => new RecordSaver(models).SaveAsync(context, new RecordSave(Settings.Model, Settings.Mode, Settings.Match, Settings.Into)
    {
        Values = (_, _) => string.IsNullOrWhiteSpace(Settings.From) ? (context.State.Values, null)
            : ValuePaths.Get(context.State.Values, Settings.From) is JsonObject found ? (found, null)
            : (null, $"The item has no values in {Settings.From.Trim()} to save."),
        // The record whose key is the item's own.
        KeyProperty = Settings.Key,
        KeyValue = (key, values) => (values.FirstOrDefault(p => string.Equals(p.Key, key.Name, StringComparison.OrdinalIgnoreCase)).Value, null)
    });
}
