using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Gears.Modeling;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>The Data Source node's settings.</summary>
public sealed class DataSourceSettings
{
    [Required, Picks(SettingPicks.DataSource, Kinds = "Csv,Xlsx")]
    [Display(Name = "Data source", Description = "An External Data Source: a CSV file or a workbook.")]
    public string? Source { get; set; }

    [Picks(SettingPicks.SourceModels, Of = nameof(Source))]
    [Display(Name = "Models", Description = "Each gets an output of its own, which its records leave by.")]
    public List<string> Models { get; set; } = [];

    [Picks(SettingPicks.File)]
    [Display(Name = "File", Description = "A file in the environment's File Storage, by name. Without one, the data source's own file there; a run can name one too (its start value file).")]
    public string? File { get; set; }
}

/// <summary>
/// What <see cref="ExtractTableNode"/> replaced, kept so saved pipelines still run. It reads an External Data Source's file (a CSV file or a workbook) from the environment's
/// File Storage, typed by its models and their Converters, and sends a work item per row out of the
/// output named for its model. A model added to the Project Database (Add to the Project Database)
/// has its rows stored there first, as the source records the items point to; a row with values
/// that couldn't be read isn't stored: its item carries the values as they were, with a field
/// result needing review for each.
/// </summary>
[NodeType("Data Source", Key = "DataSource", Category = "Extract", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline, ExecuteStep = true, ReplacedBy = "Extract Table",
    Description = "Reads a CSV file or a workbook from File Storage: a work item per row, out of an output per model.")]
[OutputsFrom(nameof(DataSourceSettings.Models))]
public sealed class DataSourceNode(GearsDefinitions definitions, GearsModels models, IGearsFiles files) : Node<DataSourceSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        if (definitions.DataSource(Settings.Source ?? string.Empty) is not { } source)
            return Task.FromResult(Failure($"There's no data source {Settings.Source} in this build."));
        if (source.Kind is not (DataSourceKind.Csv or DataSourceKind.Xlsx))
            return Task.FromResult(Failure($"{source.Name} isn't a file: Extract Table reads databases and APIs."));
        var all = source.Model is { } one ? [one] : source.Models ?? [];
        var names = Settings.Models.Count > 0 ? Settings.Models : all.Count == 1 ? [all[0].Name] : [];
        if (names.Count == 0)
            return Task.FromResult(Failure($"Pick which of {source.Name}'s models to read."));
        List<RecordModel> picked = [];
        foreach (var name in names)
        {
            if (definitions.ModelOf(source, name) is not { } model)
                return Task.FromResult(Failure($"{source.Name} has no model {name} in this build."));
            picked.Add(model);
        }

        var (file, problem) = TableReader.FileOf(context, files, source, Settings.File);
        if (file is null)
            return Task.FromResult(Failure(problem!));

        var reader = new TableReader(definitions, models);
        var read = new JsonObject { ["file"] = file.FileName };
        using var content = files.Open(file);
        try
        {
            if (source.Kind == DataSourceKind.Csv)
                read[picked[0].Name] = reader.Csv(context, source, picked[0], content);
            else
            {
                using var workbook = SourceRows.OpenWorkbook(content);
                foreach (var model in picked)
                {
                    var (counts, missing) = reader.Sheet(context, source, model, workbook, file);
                    if (counts is null)
                        return Task.FromResult(Failure(missing!));
                    read[model.Name] = counts;
                }
            }
        }
        catch (Exception e) when (TableReader.Unreadable(e))
        {
            return Task.FromResult(Failure($"{file.FileName} can't be read as {source.Name}: {e.Message}"));
        }
        context.State.Set("read", read);
        return Task.FromResult(Success());
    }
}
