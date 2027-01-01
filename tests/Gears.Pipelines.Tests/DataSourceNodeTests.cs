using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using Gears.Data;
using Gears.Data.Sqlite;
using Gears.Converters;
using Gears.Modeling;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;

namespace Gears.Pipelines.Tests;

/// <summary>The states that reached a node, by the output they came by.</summary>
public sealed class KeptStates
{
    public ConcurrentQueue<(string Model, JsonObject Values, JsonObject? Fields, SourceRef? Source)> States { get; } = [];
}

public sealed class KeepSettings
{
    public string Model { get; set; } = string.Empty;
}

[NodeType("Keep states")]
public sealed class KeepStates(KeptStates kept) : Node<KeepSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        kept.States.Enqueue((Settings.Model, (JsonObject)context.State.Values.DeepClone(), context.State.Fields.Count == 0 ? null : JsonFields(context.State),
            context.Source));
        return Task.FromResult(Success());
    }

    private static JsonObject JsonFields(WorkState state)
        => new(state.Fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)JsonValue.Create($"{f.Value.Status}: {f.Value.Message}"))));
}

/// <summary>Files in memory, as an environment's File Storage would have them.</summary>
public sealed class MemoryFiles : IGearsFiles
{
    public Dictionary<GearsFile, byte[]> Files { get; } = [];

    public GearsFile Add(string name, byte[] content, string? source = null)
    {
        var file = new GearsFile(Guid.NewGuid().ToString("N"), name, content.Length, DateTime.UtcNow.AddSeconds(Files.Count), source);
        Files[file] = content;
        return file;
    }

    public GearsFile? DataSourceFile(string source) => Files.Keys.Where(f => f.DataSource == source).OrderByDescending(f => f.UploadedAt).FirstOrDefault();
    public GearsFile? Named(string name) => Files.Keys.Where(f => string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.UploadedAt).FirstOrDefault();
    public Stream Open(GearsFile file) => new MemoryStream(Files[file]);
}

/// <summary>
/// Automation A4, step 2: the Data Source node. A CSV External Data Source's rows are read with
/// their model's Converters, stored in the model's Project Database copy, and sent on from the
/// output named for the model; a row with a value that won't read isn't stored, and carries a
/// field result needing review. A workbook's models each get an output; the checks know them.
/// </summary>
public sealed class DataSourceNodeTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"gears_extract_{Guid.NewGuid():N}.db");
    private ServiceProvider _services = null!;
    private readonly MemoryFiles _files = new();
    private readonly KeptStates _kept = new();

    private static readonly NodeTypeRegistry Types = NodeTypeRegistry.FromAssemblies(typeof(DataSourceNode).Assembly, typeof(KeepStates).Assembly);

    private static readonly GearsDefinitions Definitions = new()
    {
        DataSources =
        [
            new DataSourceOptions("Customer List", null, DataSourceKind.Csv, new CsvSettings { Separator = ";" }, "customers.csv", new RecordModel
            {
                Name = "CustomerRow", ProjectModel = nameof(TestCustomer),
                Properties =
                [
                    new PropertyModel { Name = "Name", Type = PropertyType.String, Column = 0, Required = true },
                    new PropertyModel { Name = "AccountNumber", Type = PropertyType.String, Column = 1 },
                    new PropertyModel { Name = "Balance", Type = PropertyType.Decimal, Column = 2, Nullable = true },
                    new PropertyModel { Name = "Since", Type = PropertyType.Date, Column = 3, Nullable = true }
                ]
            }),
            new DataSourceOptions("Branch Book", null, DataSourceKind.Xlsx, null, "branches.xlsx", null, Xlsx: new XlsxSettings(), Models:
            [
                new RecordModel { Name = "Branch", Sheet = "Branches", Properties = [new PropertyModel { Name = "City", Type = PropertyType.String, Column = 0 }, new PropertyModel { Name = "Staff", Type = PropertyType.Int, Column = 1 }] },
                new RecordModel { Name = "Note", Sheet = "Notes", Properties = [new PropertyModel { Name = "Text", Type = PropertyType.String, Column = 0 }] }
            ])
        ],
        Converters = new ConvertersFile
        {
            Converters = [new ConverterDefinition { Name = "German money", Output = PropertyType.Decimal, Culture = "de-DE" }],
            Uses = [new ConverterUse("CustomerRow", "Balance", [new PropertyConversion { Converter = "German money", Source = "Customer List" }])]
        }
    };

    public ValueTask InitializeAsync()
    {
        var settings = new DatabaseSettings { Provider = DataSourceProvider.Sqlite, ConnectionString = $"Data Source={_file}" };
        var services = new ServiceCollection().AddLogging();
        services.UseSqliteDataSource(typeof(ITestShop), settings);
        services.AddSingleton(Definitions).AddSingleton<IGearsFiles>(_files).AddSingleton(_kept);
        services.AddSingleton(sp => new GearsModels(sp, [typeof(ITestShop)], []));
        _services = services.BuildServiceProvider();
        var config = ITernaryData.GetDynamicConfiguraton(typeof(ITestShop), DataSourceProvider.Sqlite);
        Assert.True(((IDataSourceBuilder)_services.GetRequiredService(config.BuilderType!)).UpdateTables().IsSuccess);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            try { File.Delete(_file + suffix); } catch (IOException) { }
    }

    private static PipelineDefinition Pipeline(string source, string[] models) => new()
    {
        Name = $"extract-{Guid.NewGuid():N}"[..20],
        Nodes =
        [
            new NodeDefinition { Id = "read", Type = "DataSource", Settings = new JsonObject { ["source"] = source, ["models"] = new JsonArray([.. models.Select(m => (JsonNode)m)]) } },
            .. models.Select(m => new NodeDefinition { Id = $"keep-{m}", Type = "KeepStates", Settings = new JsonObject { ["model"] = m } })
        ],
        Connections = [.. models.Select(m => new NodeConnection { From = "read", Output = m, To = $"keep-{m}" })]
    };

    private async Task<(WorkRun Run, IReadOnlyList<NodeCount> Counts)> RunAsync(PipelineDefinition pipeline, JsonObject? start = null)
    {
        var runtime = new PipelineRuntime(new InMemoryWorkStore(), Types, [pipeline], _services);
        var run = await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of(start ?? []), null)]);
        var worker = runtime.Worker(new WorkerSettings { BatchSize = 100 });
        while (await worker.RunOnceAsync() > 0) { }
        return ((await runtime.Store.GetRunAsync(run.Id))!, await runtime.Store.GetNodeCountsAsync(run.Id));
    }

    [Fact]
    public async Task A_csv_files_rows_are_converted_stored_and_sent_on_by_their_model()
    {
        _files.Add("customers.csv", Encoding.UTF8.GetBytes("Name;Account;Balance;Since\nAda;A-1;1.234,50;2026-01-31\nBob;B-2;lots;\nCy;C-3;;\n"), "Customer List");
        var pipeline = Pipeline("Customer List", ["CustomerRow"]);
        Assert.Empty(PipelineChecks.Check(pipeline, Types));

        var (run, _) = await RunAsync(pipeline);
        Assert.Equal(RunStatus.Completed, run.Status);
        var states = _kept.States.OrderBy(s => (string?)s.Values["Name"]).ToList();
        Assert.Equal(["Ada", "Bob", "Cy"], states.Select(s => (string?)s.Values["Name"]));

        // Ada and Cy were stored in TestCustomer, and their items point there.
        var models = _services.GetRequiredService<GearsModels>();
        var customer = models.Get(nameof(TestCustomer));
        var ada = (TestCustomer)Assert.Single(models.FindBy(customer, "Name", "Ada"));
        Assert.Equal((1234.5m, new DateOnly(2026, 1, 31)), (ada.Balance, ada.Since));
        Assert.Equal(new SourceRef(nameof(TestCustomer), ada.Id.ToString()), states[0].Source);
        Assert.Equal(1234.5m, (decimal?)states[0].Values["Balance"]);
        Assert.Single(models.FindBy(customer, "Name", "Cy"));

        // Bob's balance didn't read: kept as it was, needing review, and not stored.
        Assert.Equal("lots", (string?)states[1].Values["Balance"]);
        Assert.StartsWith("NeedsReview: German money couldn't read it", (string?)states[1].Fields!["Balance"]);
        Assert.Null(states[1].Source);
        Assert.Empty(models.FindBy(customer, "Name", "Bob"));

        // A run can name another file; one that isn't there fails the run's first item.
        _files.Add("march.csv", Encoding.UTF8.GetBytes("Name;Account;Balance;Since\nDee;D-4;5;\n"));
        _kept.States.Clear();
        await RunAsync(pipeline, new JsonObject { ["file"] = "march.csv" });
        Assert.Equal(["Dee"], _kept.States.Select(s => (string?)s.Values["Name"]));
        var (_, counts) = await RunAsync(pipeline, new JsonObject { ["file"] = "april.csv" });
        Assert.Equal(1, counts.Where(c => c.NodeId == "read" && c.Status == WorkStatus.Failed).Sum(c => c.Count));
    }

    [Fact]
    public async Task A_workbooks_models_each_leave_by_their_own_output()
    {
        using (var workbook = new XLWorkbook())
        {
            var branches = workbook.AddWorksheet("Branches");
            branches.Cell(1, 1).Value = "City"; branches.Cell(1, 2).Value = "Staff";
            branches.Cell(2, 1).Value = "Austin"; branches.Cell(2, 2).Value = 12;
            branches.Cell(3, 1).Value = "Boise"; branches.Cell(3, 2).Value = 4;
            var notes = workbook.AddWorksheet("Notes");
            notes.Cell(1, 1).Value = "Text";
            notes.Cell(2, 1).Value = "Opened in 2026";
            using var content = new MemoryStream();
            workbook.SaveAs(content);
            _files.Add("branches.xlsx", content.ToArray(), "Branch Book");
        }
        var pipeline = Pipeline("Branch Book", ["Branch", "Note"]);
        Assert.Empty(PipelineChecks.Check(pipeline, Types));
        pipeline.Connections.Add(new NodeConnection { From = "read", Output = "Nope", To = "keep-Note" });
        Assert.Contains(PipelineChecks.Check(pipeline, Types), i => i.Code == "output" && i.Message.Contains("Nope"));
        pipeline.Connections.RemoveAt(pipeline.Connections.Count - 1);

        await RunAsync(pipeline);
        Assert.Equal([("Branch", "Austin", 12), ("Branch", "Boise", 4)], _kept.States.Where(s => s.Model == "Branch")
            .Select(s => (s.Model, (string?)s.Values["City"], (int)s.Values["Staff"]!)).OrderBy(s => s.Item2));
        Assert.Equal(["Opened in 2026"], _kept.States.Where(s => s.Model == "Note").Select(s => (string?)s.Values["Text"]));
        Assert.All(_kept.States, s => Assert.Null(s.Source)); // no Project Database copy: nothing stored
    }

    private static PipelineDefinition TableOf(JsonObject settings) => new()
    {
        Name = $"table-{Guid.NewGuid():N}"[..20],
        Nodes =
        [
            new NodeDefinition { Id = "read", Type = "ExtractTable", Settings = settings },
            new NodeDefinition { Id = "keep", Type = "KeepStates", Settings = new JsonObject { ["model"] = "row" } },
            new NodeDefinition { Id = "done", Type = "KeepStates", Settings = new JsonObject { ["model"] = "done" } }
        ],
        Connections = [new NodeConnection { From = "read", Output = "Records", To = "keep" }, new NodeConnection { From = "read", To = "done" }]
    };

    private List<JsonObject> Kept(string model) => [.. _kept.States.Where(s => s.Model == model).Select(s => s.Values)];

    [Fact]
    public async Task Extract_Table_reads_a_csv_file_out_of_Records_in_batches_and_up_to_Max_rows()
    {
        // Five rows; the second's balance doesn't read.
        _files.Add("customers.csv", Encoding.UTF8.GetBytes("Name;Account;Balance;Since\nA1;1;1,5;\nA2;2;lots;\nA3;3;3;\nA4;4;4;\nA5;5;5;\n"), "Customer List");
        var models = _services.GetRequiredService<GearsModels>();
        var customer = models.Get(nameof(TestCustomer));

        // Batches of two, and the last, smaller one. The one table the source has is read without naming it.
        var pipeline = TableOf(new JsonObject { ["source"] = "Customer List", ["batchSize"] = 2 });
        Assert.Empty(PipelineChecks.Check(pipeline, Types));
        var (run, _) = await RunAsync(pipeline);
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(["A1", "A2", "A3", "A4", "A5"], Kept("row").Select(v => (string?)v["Name"]).Order());
        Assert.Equal(4, models.Query(customer).Count());
        Assert.Equal(nameof(TestCustomer), _kept.States.Single(s => (string?)s.Values["Name"] == "A1").Source!.Type);
        Assert.StartsWith("NeedsReview", (string?)_kept.States.Single(s => (string?)s.Values["Name"] == "A2").Fields!["Balance"]);
        // What started it goes on once, out of Success, with what was read.
        var read = Assert.Single(Kept("done"))["read"]!;
        Assert.Equal("""{"table":"CustomerRow","file":"customers.csv","rows":5,"stored":4,"needReview":1}""", read.ToJsonString());

        // Max rows counts while Read all rows is off, and only then.
        foreach (var (all, rows) in new[] { (false, 3), (true, 5) })
        {
            _kept.States.Clear();
            await RunAsync(TableOf(new JsonObject { ["source"] = "Customer List", ["model"] = "CustomerRow", ["batchSize"] = 2, ["readAllRows"] = all, ["maxRows"] = 3 }));
            Assert.Equal(rows, Kept("row").Count);
            Assert.Equal(rows, (int)Assert.Single(Kept("done"))["read"]!["rows"]!);
        }
    }

    /// <summary>One condition a line: a field, an operator, and its value or values.</summary>
    private static JsonObject Filter(string logic, params (string Field, string Operator, string[] Values)[] conditions) => new()
    {
        ["kind"] = "group", ["logic"] = logic,
        ["children"] = new JsonArray([.. conditions.Select(c => (JsonNode)(c.Operator is "In" or "Between"
            ? new JsonObject { ["kind"] = "condition", ["field"] = c.Field, ["operator"] = c.Operator, ["values"] = new JsonArray([.. c.Values.Select(v => (JsonNode)v)]) }
            : new JsonObject { ["kind"] = "condition", ["field"] = c.Field, ["operator"] = c.Operator, ["value"] = c.Values.FirstOrDefault() }))])
    };

    private async Task<(List<string?> Names, WorkItem Item)> FilteredAsync(JsonObject filter, JsonObject? start = null, int? most = null)
    {
        _kept.States.Clear();
        var settings = new JsonObject { ["source"] = "Customer List", ["model"] = "CustomerRow", ["batchSize"] = 2, ["filter"] = filter };
        if (most is not null)
            (settings["readAllRows"], settings["maxRows"]) = (false, most);
        var pipeline = TableOf(settings);
        Assert.Empty(PipelineChecks.Check(pipeline, Types));
        var runtime = new PipelineRuntime(new InMemoryWorkStore(), Types, [pipeline], _services);
        var run = await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of(start ?? []), null)]);
        var worker = runtime.Worker(new WorkerSettings { BatchSize = 100 });
        while (await worker.RunOnceAsync() > 0) { }
        return ([.. Kept("row").Select(v => (string?)v["Name"]).Order()], (await runtime.Store.GetRunItemsAsync(run.Id)).Single(i => i.NodeId == "read"));
    }

    [Fact]
    public async Task Extract_Table_filters_a_files_rows_by_their_converted_values()
    {
        // A2's balance doesn't read, so a filter on it can't judge the row.
        var old = DateTime.Today.AddDays(-90).ToString("yyyy-MM-dd");
        var recent = DateTime.Today.AddDays(-5).ToString("yyyy-MM-dd");
        _files.Add("customers.csv", Encoding.UTF8.GetBytes($"Name;Account;Balance;Since\nA1;1;1,5;{old}\nA2;2;lots;{old}\nA3;3;3;{recent}\nA4;4;40;{recent}\nA5;5;5;\n"), "Customer List");

        // The decimal the Converter gives is compared, not the file's text; A2 goes on, to be reviewed.
        Assert.Equal(["A2", "A3", "A4", "A5"], (await FilteredAsync(Filter("And", ("Balance", "GreaterThan", ["2.5"])))).Names);
        Assert.StartsWith("NeedsReview", (string?)_kept.States.Single(s => (string?)s.Values["Name"] == "A2").Fields!["Balance"]);
        // A filter on another property judges it as any other.
        Assert.Equal(["A4"], (await FilteredAsync(Filter("And", ("AccountNumber", "Equals", ["4"])))).Names);
        Assert.Equal(["A1", "A5"], (await FilteredAsync(Filter("Or", ("AccountNumber", "Equals", ["1"]), ("Name", "EndsWith", ["5"])))).Names);
        Assert.Equal(["A5"], (await FilteredAsync(Filter("And", ("Since", "IsEmpty", [])))).Names);
        // Max rows counts the ones that match, past the batches that have none.
        Assert.Equal(["A3", "A4"], (await FilteredAsync(Filter("And", ("Name", "In", ["A3", "A4", "A5"])), most: 2)).Names);
        // No conditions: every row.
        Assert.Equal(5, (await FilteredAsync(Filter("And"))).Names.Count);

        // Values worked out on the item, and dates.
        Assert.Equal(["A3", "A4"], (await FilteredAsync(Filter("And", ("Since", "GreaterThan", ["{{ addDays(today, -30) }}"])))).Names);
        Assert.Equal(["A4"], (await FilteredAsync(Filter("And", ("AccountNumber", "Equals", ["{{ order.account }}"])), new JsonObject { ["order"] = new JsonObject { ["account"] = "4" } })).Names);
        Assert.Equal(["A1", "A3"], (await FilteredAsync(Filter("And", ("Name", "In", ["{{ names }}"])), new JsonObject { ["names"] = new JsonArray("A1", "A3") })).Names);
        Assert.Equal(["A2", "A3", "A5"], (await FilteredAsync(Filter("And", ("Balance", "Between", ["{{ low }}", "5"])), new JsonObject { ["low"] = 2.5 })).Names);
    }

    [Theory]
    [InlineData("AccountNumber", "", "The filter on AccountNumber has nothing to compare with, so nothing was read. Give it a value, or remove it.")]
    [InlineData("AccountNumber", "{{ blank }}", "The filter on AccountNumber has nothing to compare with, so nothing was read. Give it a value, or remove it.")]
    [InlineData("AccountNumber", "{{ gone }}", "The item has no value named gone, so the filter on AccountNumber has nothing to compare with. It has blank, names.")]
    [InlineData("AccountNumber", "{{ names }}", "The filter on AccountNumber is given a list: compare it with is any of.")]
    [InlineData("AccountNumber", "{{ names. }}", "The filter on AccountNumber doesn't read: ")]
    [InlineData("Balance", "lots", "The filter doesn't fit CustomerRow: ")]
    [InlineData("Nowhere", "x", "The filter doesn't fit CustomerRow: ")]
    public async Task Extract_Table_reads_nothing_when_its_filter_cant_be_used(string field, string value, string problem)
    {
        _files.Add("customers.csv", Encoding.UTF8.GetBytes("Name;Account;Balance;Since\nA1;1;1,5;\n"), "Customer List");
        var (names, item) = await FilteredAsync(Filter("And", (field, "Equals", [value])), new JsonObject { ["blank"] = " ", ["names"] = new JsonArray("A1", "A3") });
        Assert.Empty(names);
        Assert.Equal(WorkStatus.Failed, item.Status);
        Assert.StartsWith(problem, item.Message);

        // A file without rows says so too, rather than once it has some.
        _files.Add("customers.csv", Encoding.UTF8.GetBytes("Name;Account;Balance;Since\n"), "Customer List");
        Assert.StartsWith(problem, (await FilteredAsync(Filter("And", (field, "Equals", [value])), new JsonObject { ["blank"] = " ", ["names"] = new JsonArray("A1", "A3") })).Item.Message);
    }

    [Fact]
    public async Task Extract_Table_reads_one_sheet_of_a_workbook()
    {
        using (var workbook = new XLWorkbook())
        {
            var branches = workbook.AddWorksheet("Branches");
            branches.Cell(1, 1).Value = "City"; branches.Cell(1, 2).Value = "Staff";
            branches.Cell(2, 1).Value = "Austin"; branches.Cell(2, 2).Value = 12;
            var notes = workbook.AddWorksheet("Notes");
            notes.Cell(1, 1).Value = "Text";
            notes.Cell(2, 1).Value = "Opened in 2026";
            using var content = new MemoryStream();
            workbook.SaveAs(content);
            _files.Add("branches.xlsx", content.ToArray(), "Branch Book");
        }
        await RunAsync(TableOf(new JsonObject { ["source"] = "Branch Book", ["model"] = "Note" }));
        Assert.Equal("Opened in 2026", (string?)Assert.Single(Kept("row"))["Text"]);
    }

    [Theory]
    [InlineData("""{ }""", "Pick the data source to read.")]
    [InlineData("""{ "source": "Gone" }""", "There's no data source Gone in this build.")]
    [InlineData("""{ "source": "Branch Book" }""", "Pick which of Branch Book's models to read.")]
    [InlineData("""{ "source": "Branch Book", "model": "Gone" }""", "Branch Book has no model Gone in this build.")]
    [InlineData("""{ "source": "Branch Book", "model": "Note" }""", "Branch Book has no file in this environment's File Storage. Upload one on its External Data Sources page.")]
    [InlineData("""{ "source": "Branch Book", "model": "Note", "file": "may.xlsx" }""", "There's no file may.xlsx in this environment's File Storage.")]
    [InlineData("""{ "source": "Branch Book", "model": "Note", "batchSize": 0 }""", "Batch size is 0: it must be from 1 to 10,000.")]
    [InlineData("""{ "source": "Branch Book", "model": "Note", "readAllRows": false, "maxRows": 0 }""", "Max rows is 0: it must be at least 1. Turn on Read all rows to read them all.")]
    public async Task Extract_Table_says_what_stops_it(string settings, string message)
    {
        var pipeline = TableOf((JsonObject)JsonNode.Parse(settings)!);
        var runtime = new PipelineRuntime(new InMemoryWorkStore(), Types, [pipeline], _services);
        var run = await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of([]), null)]);
        var worker = runtime.Worker(new WorkerSettings());
        while (await worker.RunOnceAsync() > 0) { }
        var item = Assert.Single(await runtime.Store.GetRunItemsAsync(run.Id));
        Assert.Equal((WorkStatus.Failed, message), (item.Status, item.Message));
    }

    [Fact]
    public void Extract_Table_picks_one_model_and_shows_Max_rows_while_Read_all_rows_is_off()
    {
        var types = Gears.Hosting.NodeCatalogs.Standard.ToDictionary(t => t.Key);
        var table = types["ExtractTable"];
        Assert.Equal(["source", "model", "file", "filter", "batchSize", "readAllRows", "maxRows"], table.Settings.Select(s => s.Name));
        var settings = table.Settings.ToDictionary(s => s.Name);
        Assert.Equal(("dataSource", null, "sourceModels", "source", "text"), (settings["source"].Picks, settings["source"].Kinds, settings["model"].Picks, settings["model"].Of, settings["model"].Type));
        Assert.Equal(("filter", "model"), (settings["filter"].Picks, settings["filter"].Of));
        Assert.Equal(("number", "1000", "boolean", "true"), (settings["batchSize"].Type, settings["batchSize"].Default!.ToJsonString(), settings["readAllRows"].Type, settings["readAllRows"].Default!.ToJsonString()));
        Assert.Equal(("readAllRows", "false"), (settings["maxRows"].When!.Setting, Assert.Single(settings["maxRows"].When!.Values)));
        Assert.Contains("Records", table.Outputs);

        // Extract nodes are for pipelines only, and Execute step still runs them. Data Source gave way to Extract Table.
        Assert.All(new[] { "Analyze", "DataSource", "ExternalApi", "ExternalDatabase", "ExtractTable" }, k => Assert.Equal(("Extract", "Pipeline", false), (types[k].Category, types[k].Usage, types[k].WorkerOnly)));
        Assert.Equal(["DataSource", "Import"], types.Values.Where(t => t.ReplacedBy is not null).Select(t => t.Key).Order());
        Assert.Equal("Extract Table", types["DataSource"].ReplacedBy);
    }
}
