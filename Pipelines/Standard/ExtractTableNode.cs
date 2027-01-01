using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Gears.Data;
using Gears.Data.Query;
using Gears.Modeling;
using Gears.Pipelines.Data;
using Gears.Querying;

namespace Gears.Pipelines.Standard;

/// <summary>The Extract Table node's settings.</summary>
public sealed class ExtractTableSettings
{
    [Required, Picks(SettingPicks.DataSource)]
    [Display(Name = "Data source", Description = "An External Data Source: a CSV file, a workbook, a database or an API.")]
    public string? Source { get; set; }

    [Required, Picks(SettingPicks.SourceModels, Of = nameof(Source))]
    [Display(Name = "Model", Description = "The one table, view or sheet to read. Use a step for each.")]
    public string? Model { get; set; }

    [Picks(SettingPicks.File, Of = nameof(Source))]
    [Display(Name = "File", Description = "A file in the environment's File Storage, by name. Without one, the data source's own file there; a run can name one too (its start value file).")]
    public string? File { get; set; }

    [Picks(SettingPicks.Filter, Of = nameof(Model))]
    [Display(Name = "Filter", Description = "Which rows to read; every one otherwise. A value can be {{ }} on the item, such as {{ addDays(today, -30) }}.")]
    public FilterGroup? Filter { get; set; }

    [Range(1, ExtractTableNode.MaxBatch)]
    [Display(Name = "Batch size", Description = "How many rows are read and stored at a time, up to 10,000.")]
    public int BatchSize { get; set; } = 1000;

    [Display(Name = "Read all rows", Description = "Turned off, it stops at a number of rows: to try a pipeline on part of a large table.")]
    public bool ReadAllRows { get; set; } = true;

    [Range(1, int.MaxValue), ShownWhen(nameof(ReadAllRows), false)]
    [Display(Name = "Max rows", Description = "The most rows to read, from the first. With a filter, the rows that match it.")]
    public int MaxRows { get; set; } = 1000;
}

/// <summary>
/// Extract: reads one table of an External Data Source, whatever its kind: a CSV file or a
/// workbook's sheet from the environment's File Storage, or a table or view of a database or an
/// API through its connection (the environment's Vault holds it). It sends a work item per row
/// out of Records, and the item that started it out of Success with what was read (<c>read</c>).
/// A model added to the Project Database has its rows stored there first, as the source records
/// the items point to. A file's row with values that couldn't be read isn't stored: its item
/// carries them as they were, each needing review, and one a filter can't judge for it goes on too
/// rather than being dropped unseen.
/// </summary>
[NodeType("Extract Table", Key = "ExtractTable", Category = "Extract", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline, ExecuteStep = true,
    Description = "Reads one table of an External Data Source (a CSV file, a workbook, a database or an API): a work item per row, out of Records.")]
[Outputs(RecordsOutput)]
public sealed class ExtractTableNode(GearsDefinitions definitions, GearsModels models, IGearsFiles? files = null) : Node<ExtractTableSettings>
{
    /// <summary>The output each row leaves by.</summary>
    public const string RecordsOutput = "Records";

    /// <summary>The most rows read and stored at a time.</summary>
    public const int MaxBatch = 10_000;

    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        if (definitions.DataSource(Settings.Source ?? string.Empty) is not { } source)
            return Task.FromResult(Failure(string.IsNullOrWhiteSpace(Settings.Source) ? "Pick the data source to read." : $"There's no data source {Settings.Source} in this build."));
        IReadOnlyList<RecordModel> all = source.Model is { } one ? [one] : source.Models ?? [];
        var name = Settings.Model is { Length: > 0 } picked ? picked : all.Count == 1 ? all[0].Name : null;
        if (name is null)
            return Task.FromResult(Failure($"Pick which of {source.Name}'s models to read."));
        if (definitions.ModelOf(source, name) is not { } model)
            return Task.FromResult(Failure($"{source.Name} has no model {name} in this build."));
        if (Settings.BatchSize is < 1 or > MaxBatch)
            return Task.FromResult(Failure($"Batch size is {Settings.BatchSize}: it must be from 1 to {MaxBatch:N0}."));
        if (!Settings.ReadAllRows && Settings.MaxRows < 1)
            return Task.FromResult(Failure($"Max rows is {Settings.MaxRows}: it must be at least 1. Turn on Read all rows to read them all."));

        var (filter, problem) = ItemInputs.Filter(context.State, Settings.Filter);
        if (problem is not null)
            return Task.FromResult(Failure(problem));

        var reader = new TableReader(definitions, models, RecordsOutput, Settings.BatchSize, Settings.ReadAllRows ? null : Settings.MaxRows, filter);
        JsonObject? read;
        try
        {
            (read, problem) = source.Kind is DataSourceKind.Csv or DataSourceKind.Xlsx
                ? files is null ? (null, "There's no File Storage here to read a file from.") : reader.File(context, files, source, model, Settings.File)
                : reader.Table(context, source, model);
        }
        catch (QueryException e)
        {
            return Task.FromResult(Failure($"The filter doesn't fit {model.Name}: {e.Message}"));
        }
        if (problem is not null)
            return Task.FromResult(Failure(problem));
        context.State.Set("read", read);
        return Task.FromResult(Success());
    }
}

/// <summary>Reads a data source's models for the Extract nodes, and sends their rows on (<see cref="SourceRecords"/>).</summary>
/// <param name="definitions">The project's data sources and Converters.</param>
/// <param name="models">Its models.</param>
/// <param name="output">The output the rows leave by; each one's model's name when null.</param>
/// <param name="batchSize">How many are stored at a time.</param>
/// <param name="maxRows">The most to read of a model, of those the filter matches; every row when null.</param>
/// <param name="filter">Which of a model's rows to read; every one when null.</param>
internal sealed class TableReader(GearsDefinitions definitions, GearsModels models, string? output = null, int batchSize = SourceRecords.SaveEvery, int? maxRows = null,
    FilterGroup? filter = null)
{
    /// <summary>Reads one model's rows of a CSV file or a workbook: what was read, or why it couldn't be.</summary>
    public (JsonObject? Read, string? Problem) File(NodeContext context, IGearsFiles files, DataSourceOptions source, RecordModel model, string? named)
    {
        var (file, problem) = FileOf(context, files, source, named);
        if (file is null)
            return (null, problem);
        using var content = files.Open(file);
        try
        {
            JsonObject? counts;
            if (source.Kind == DataSourceKind.Csv)
                counts = Csv(context, source, model, content);
            else
            {
                using var workbook = SourceRows.OpenWorkbook(content);
                (counts, problem) = Sheet(context, source, model, workbook, file);
                if (counts is null)
                    return (null, problem);
            }
            counts.Insert(0, "table", model.Name);
            counts.Insert(1, "file", file.FileName);
            return (counts, null);
        }
        catch (Exception e) when (Unreadable(e))
        {
            return (null, $"{file.FileName} can't be read as {source.Name}: {e.Message}");
        }
    }

    /// <summary>The file a run reads: the one it's started with (<c>file</c>), the one <paramref name="named"/>, or the data source's own.</summary>
    public static (GearsFile? File, string? Problem) FileOf(NodeContext context, IGearsFiles files, DataSourceOptions source, string? named)
    {
        var name = context.State.Get<string>("file") is { Length: > 0 } given ? given : named;
        var file = name is { Length: > 0 } ? files.Named(name) : files.DataSourceFile(source.Name);
        return (file, file is not null ? null : name is { Length: > 0 }
            ? $"There's no file {name} in this environment's File Storage."
            : $"{source.Name} has no file in this environment's File Storage. Upload one on its External Data Sources page.");
    }

    /// <summary>Whether an exception says a file isn't what its data source says.</summary>
    public static bool Unreadable(Exception e) => e is InvalidOperationException or FormatException or ArgumentException or IndexOutOfRangeException
        or Gears.Data.Spreadsheet.SpreadsheetException;

    /// <summary>Reads a CSV file's rows and sends them on; returns its counts.</summary>
    public JsonObject Csv(NodeContext context, DataSourceOptions source, RecordModel model, Stream content)
    {
        using var reader = new StreamReader(content, detectEncodingFromByteOrderMarks: true);
        return Rows(context, source, model, properties => SourceRows.Csv(reader, source.Csv ?? new CsvSettings(), properties, context.Cancellation));
    }

    /// <summary>Reads a workbook's sheet and sends its rows on; returns its counts, or why it couldn't be read.</summary>
    public (JsonObject? Counts, string? Problem) Sheet(NodeContext context, DataSourceOptions source, RecordModel model, XLWorkbook workbook, GearsFile file)
    {
        if (model.Sheet is not { Length: > 0 } sheet || !workbook.TryGetWorksheet(sheet, out var worksheet))
            return (null, $"{file.FileName} has no sheet named {model.Sheet}, which {model.Name} reads.");
        var located = SourceRows.Locate(worksheet, source.Xlsx ?? new XlsxSettings());
        return (Rows(context, source, model, properties => SourceRows.Sheet(located, properties, context.Cancellation)), null);
    }

    private JsonObject Rows(NodeContext context, DataSourceOptions source, RecordModel model, Func<IReadOnlyList<SourceProperty>, IEnumerable<SourceRow>> rows)
    {
        var properties = SourceRows.Properties(model, p => definitions.ConvertersFor(model.Name, p.Name, source.Name));
        var copy = SourceRecords.CopyOf(models, model);
        var to = output ?? model.Name;
        int count = 0, stored = 0, problems = 0;
        List<ReadRecord> batch = [];
        foreach (var row in Limited(Matching(model, properties, rows(properties))))
        {
            count++;
            var values = Values(properties, row);
            if (row.Problems.Count > 0)
            {
                problems++;
                var state = WorkState.Of(values);
                foreach (var problem in row.Problems)
                {
                    state.Values[problem.Property] = problem.Value;
                    state.SetField(problem.Property, FieldResult.NeedsReview(problem.Message, $"{source.Name}, line {problem.Line}"));
                }
                context.Emit(state, to);
                continue;
            }
            batch.Add(new ReadRecord(values));
            if (batch.Count == batchSize)
                stored += SourceRecords.Send(context, models, to, copy, batch);
        }
        stored += SourceRecords.Send(context, models, to, copy, batch);
        return new JsonObject { ["rows"] = count, ["stored"] = stored, ["needReview"] = problems };
    }

    /// <summary>Reads one model's records through its data source's connection, a page at a time: what was read, or why it couldn't be.</summary>
    /// <exception cref="QueryException">The filter doesn't fit the model.</exception>
    public (JsonObject? Read, string? Problem) Table(NodeContext context, DataSourceOptions source, RecordModel model)
    {
        if (Connected(source, model, out var type) is { } problem)
            return (null, problem);
        var (rows, stored) = Records(context, model, type!, filter, Math.Min(batchSize, maxRows ?? batchSize));
        return (new JsonObject { ["table"] = model.Name, ["rows"] = rows, ["stored"] = stored, ["needReview"] = 0 }, null);
    }

    /// <summary>Why a data source's model can't be read through its connection; null when it can.</summary>
    public string? Connected(DataSourceOptions source, RecordModel model, out GearsModel? type)
    {
        type = models.Find(model.Name);
        if (type is null)
            return $"{source.Name} has no model {model.Name} in this build.";
        try
        {
            // Registered only when the environment's Vault gives it a connection string.
            models.Provider(type);
            return null;
        }
        catch (InvalidOperationException)
        {
            return $"{source.Name} isn't connected in this environment: its Vault secret {source.Database?.Secret} has no connection string{(source.Database?.Connector is { } kind ? $" or {kind} settings, or its connector couldn't resolve one" : "")}.";
        }
    }

    /// <summary>Reads a model's records, <paramref name="page"/> at a time, and sends them on; returns how many, and how many were stored.</summary>
    /// <exception cref="QueryException">The filter doesn't fit the model.</exception>
    public (int Count, int Stored) Records(NodeContext context, RecordModel model, GearsModel type, FilterGroup? filter, int page = 1000)
    {
        var copy = SourceRecords.CopyOf(models, model);
        var to = output ?? model.Name;
        int count = 0, stored = 0;
        List<ReadRecord> batch = [];
        foreach (var record in Limited(models.Query(type, filter, page)))
        {
            if (++count % 1000 == 0)
                context.Cancellation.ThrowIfCancellationRequested();
            var values = GearsModels.ToJson(type, record);
            var origin = record is IRecord { Id: { } id } && !id.IsNull ? new SourceRef(model.Name, id.ToString()) : null;
            batch.Add(new ReadRecord(values, origin));
            if (batch.Count == batchSize)
                stored += SourceRecords.Send(context, models, to, copy, batch);
        }
        stored += SourceRecords.Send(context, models, to, copy, batch);
        return (count, stored);
    }

    /// <summary>
    /// A file's rows that the filter matches, a batch at a time. A row whose value for a filtered
    /// property couldn't be read is kept: whether it matches isn't known, and it needs review anyway.
    /// </summary>
    /// <exception cref="QueryException">The filter doesn't fit the model.</exception>
    private IEnumerable<SourceRow> Matching(RecordModel model, IReadOnlyList<SourceProperty> properties, IEnumerable<SourceRow> rows)
    {
        if (filter is null)
            return rows;
        // Each row's place in its batch is a field too, so a match says which row it is.
        const string place = "$row";
        var schema = QuerySchema.ForFile(model);
        var numbered = schema with { Fields = [.. schema.Fields, new QueryField(place, place, QueryFieldType.Integer, false)] };
        var columns = properties.Select((p, i) => (p.Name, i)).ToDictionary(p => p.Name, p => p.i, StringComparer.OrdinalIgnoreCase);
        var used = Fields(filter).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var query = new QueryModel { Source = model.Name, Columns = [place], Filter = filter };
        // Checked before a row is read, so a file without rows says what's wrong too.
        MemoryQuery.Run(query, numbered, []);
        return rows.Chunk(batchSize).SelectMany(batch =>
        {
            var matches = MemoryQuery.Run(query, numbered,
                batch.Select((row, at) => (Func<string, object?>)(name => name == place ? at : columns.TryGetValue(name, out var column) ? row.Values[column] : null)))
                .Rows.Select(r => (int)r[0]!).ToHashSet();
            return batch.Where((row, at) => matches.Contains(at) || row.Problems.Any(p => used.Contains(p.Property)));
        });

        static IEnumerable<string> Fields(FilterGroup group)
            => group.Children.SelectMany(c => c switch { FilterCondition condition => [condition.Field], FilterGroup inner => Fields(inner), _ => Enumerable.Empty<string>() });
    }

    private IEnumerable<T> Limited<T>(IEnumerable<T> rows) => maxRows is { } most ? rows.Take(most) : rows;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static JsonObject Values(IReadOnlyList<SourceProperty> properties, SourceRow row)
    {
        var values = new JsonObject();
        for (var i = 0; i < properties.Count; i++)
            values[properties[i].Name] = row.Values[i] is { } value ? JsonSerializer.SerializeToNode(value, value.GetType(), Json) : null;
        return values;
    }
}
