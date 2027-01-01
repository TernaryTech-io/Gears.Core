using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Gears.Data;
using Gears.Data.Sqlite;
using Gears.Modeling;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;

namespace Gears.Pipelines.Tests;

/// <summary>A Project Database copy of <see cref="TestCustomer"/> (Add to the Project Database).</summary>
public class TestCustomerRecord : RecordBase, ITestShop
{
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public string? AccountNumber { get; set; }

    public decimal? Balance { get; set; }
}

/// <summary>
/// Automation A4, step 2b: the External Database node. A database's table (here the test shop's
/// customers stand in for another application's) is read a page at a time, filtered as the Query
/// Builder filters; its records go out of the output named for the model, pointing to the
/// database's records, or stored in the model's Project Database copy and pointing there.
/// </summary>
public sealed class ExternalDatabaseNodeTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"gears_database_{Guid.NewGuid():N}.db");
    private ServiceProvider _services = null!;
    private readonly KeptStates _kept = new();

    private static readonly NodeTypeRegistry Types = NodeTypeRegistry.FromAssemblies(typeof(ExternalDatabaseNode).Assembly, typeof(KeepStates).Assembly);

    private static GearsDefinitions Definitions(string? copy) => new()
    {
        DataSources =
        [
            new DataSourceOptions("Shop Database", null, DataSourceKind.Database, null, null, null, Models:
            [
                new RecordModel { Name = nameof(TestCustomer), ProjectModel = copy, Properties = [new PropertyModel { Name = "Name" }, new PropertyModel { Name = "Balance", Type = PropertyType.Decimal }] }
            ], Database: new DatabaseConnection { Provider = DataSourceProvider.Sqlite, Secret = "Shop.ConnectionString", ReadOnly = true })
        ]
    };

    public ValueTask InitializeAsync()
    {
        var settings = new DatabaseSettings { Provider = DataSourceProvider.Sqlite, ConnectionString = $"Data Source={_file}" };
        var services = new ServiceCollection().AddLogging();
        services.UseSqliteDataSource(typeof(ITestShop), settings);
        services.AddSingleton(_kept).AddSingleton(sp => new GearsModels(sp, [typeof(ITestShop)], []));
        _services = services.BuildServiceProvider();
        var config = ITernaryData.GetDynamicConfiguraton(typeof(ITestShop), DataSourceProvider.Sqlite);
        Assert.True(((IDataSourceBuilder)_services.GetRequiredService(config.BuilderType!)).UpdateTables().IsSuccess);

        // The "other application's" rows: 2,500 customers, so the reads take several pages.
        var models = _services.GetRequiredService<GearsModels>();
        var customer = models.Get(nameof(TestCustomer));
        models.Insert(customer, [.. Enumerable.Range(1, 2500).Select(i => (IRecord)models.New(customer,
            new JsonObject { ["name"] = $"Customer {i:0000}", ["accountNumber"] = $"A-{i}", ["balance"] = i % 100 })) ]);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            try { File.Delete(_file + suffix); } catch (IOException) { }
    }

    private async Task<IReadOnlyList<NodeCount>> RunAsync(GearsDefinitions definitions, JsonObject settings)
    {
        var pipeline = new PipelineDefinition
        {
            Name = $"db-{Guid.NewGuid():N}"[..16],
            Nodes =
            [
                new NodeDefinition { Id = "read", Type = "ExternalDatabase", Settings = settings },
                new NodeDefinition { Id = "keep", Type = "KeepStates", Settings = new JsonObject { ["model"] = nameof(TestCustomer) } }
            ],
            Connections = [new NodeConnection { From = "read", Output = nameof(TestCustomer), To = "keep" }]
        };
        Assert.Empty(PipelineChecks.Check(pipeline, Types));
        var scope = new ServiceCollection().AddSingleton(definitions).AddSingleton(_kept)
            .AddSingleton(_services.GetRequiredService<GearsModels>()).BuildServiceProvider();
        var runtime = new PipelineRuntime(new InMemoryWorkStore(), Types, [pipeline], scope);
        var run = await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of([]), null)]);
        var worker = runtime.Worker(new WorkerSettings { BatchSize = 500 });
        while (await worker.RunOnceAsync() > 0) { }
        return await runtime.Store.GetNodeCountsAsync(run.Id);
    }

    private static JsonObject Filtered(string field, string op, string value) => new()
    {
        ["source"] = "Shop Database",
        ["models"] = new JsonArray(nameof(TestCustomer)),
        ["filters"] = new JsonObject
        {
            [nameof(TestCustomer)] = new JsonObject
            {
                ["kind"] = "group", ["logic"] = "And",
                ["children"] = new JsonArray(new JsonObject { ["kind"] = "condition", ["field"] = field, ["operator"] = op, ["value"] = value })
            }
        }
    };

    [Fact]
    public async Task A_tables_records_are_read_in_pages_filtered_and_point_to_the_database()
    {
        var counts = await RunAsync(Definitions(null), Filtered("Balance", "GreaterThanOrEqual", "90"));
        Assert.Equal(1, counts.Where(c => c.NodeId == "read" && c.Status == WorkStatus.Done).Sum(c => c.Count));
        var states = _kept.States.ToList();
        Assert.Equal(250, states.Count); // balances 90 to 99, 25 of each
        Assert.All(states, s => Assert.True((decimal)s.Values["Balance"]! >= 90));
        Assert.All(states, s => Assert.Equal(nameof(TestCustomer), s.Source!.Type));
        Assert.Equal(250, states.Select(s => s.Source!.Id).Distinct().Count());

        // Unfiltered: every record, across three pages.
        _kept.States.Clear();
        await RunAsync(Definitions(null), new JsonObject { ["source"] = "Shop Database", ["models"] = new JsonArray(nameof(TestCustomer)) });
        Assert.Equal(2500, _kept.States.Count);
    }

    [Fact]
    public async Task With_a_project_copy_the_records_are_stored_there_first()
    {
        await RunAsync(Definitions(nameof(TestCustomerRecord)), Filtered("Name", "StartsWith", "Customer 000"));
        var states = _kept.States.ToList();
        Assert.Equal(9, states.Count); // Customer 0001 to 0009
        var models = _services.GetRequiredService<GearsModels>();
        var copy = models.Get(nameof(TestCustomerRecord));
        Assert.All(states, s => Assert.Equal(nameof(TestCustomerRecord), s.Source!.Type));
        var stored = (TestCustomerRecord)Assert.Single(models.FindBy(copy, "Name", "Customer 0007"));
        Assert.Equal(("A-7", 7m), (stored.AccountNumber, stored.Balance));
        Assert.Equal(stored.Id.ToString(), states.Single(s => (string?)s.Values["Name"] == "Customer 0007").Source!.Id);
    }

    [Fact]
    public async Task The_External_API_node_reads_a_sheets_rows()
    {
        var sheets = new Gears.Core.Tests.MemorySheets { Sheets = { ["Leads"] = [["Full Name", "Budget"], ["Ann", 10m], ["Bob", 250m], ["Cy", "lots"]] } };
        var services = new ServiceCollection().AddLogging().AddSingleton<Gears.Data.Tables.ITableClientFactory>(sheets);
        Gears.Data.Tables.ApiDataSourceExtensions.UseApiDataSource<ITestSheets>(services, new DatabaseSettings { ConnectionString = "{\"$database\":\"sheets\"}" });
        var definitions = new GearsDefinitions
        {
            DataSources = [new DataSourceOptions("Lead Sheets", null, DataSourceKind.Database, null, null, null, Models:
                [new RecordModel { Name = nameof(TestLead), Properties = [new PropertyModel { Name = "FullName" }, new PropertyModel { Name = "Budget", Type = PropertyType.Decimal }] }],
                Database: new DatabaseConnection { Provider = DataSourceProvider.Api, Connector = "sheets", Secret = "LeadSheets.Connection" })]
        };
        await using var scope = services.AddSingleton(definitions).AddSingleton(_kept)
            .AddSingleton(sp => new GearsModels(sp, [typeof(ITestSheets)], [])).BuildServiceProvider();
        var settings = Filtered("Budget", "GreaterThan", "100");
        settings["source"] = "Lead Sheets";
        settings["models"] = new JsonArray(nameof(TestLead));
        settings["filters"] = new JsonObject { [nameof(TestLead)] = settings["filters"]![nameof(TestCustomer)]!.DeepClone() };
        var pipeline = new PipelineDefinition
        {
            Name = "leads",
            Nodes =
            [
                new NodeDefinition { Id = "read", Type = "ExternalApi", Settings = settings },
                new NodeDefinition { Id = "keep", Type = "KeepStates", Settings = new JsonObject { ["model"] = nameof(TestLead) } }
            ],
            Connections = [new NodeConnection { From = "read", Output = nameof(TestLead), To = "keep" }]
        };
        Assert.Empty(PipelineChecks.Check(pipeline, Types));
        var runtime = new PipelineRuntime(new InMemoryWorkStore(), Types, [pipeline], scope);
        await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of([]), null)]);
        var worker = runtime.Worker(new WorkerSettings { BatchSize = 500 });
        while (await worker.RunOnceAsync() > 0) { }

        var lead = Assert.Single(_kept.States);
        Assert.Equal("Bob", (string?)lead.Values["FullName"]);
        Assert.Equal((nameof(TestLead), "3"), (lead.Source!.Type, lead.Source.Id));
    }

    [Fact]
    public async Task A_filter_that_doesnt_fit_fails_the_run_at_the_node()
    {
        var counts = await RunAsync(Definitions(null), Filtered("Nowhere", "Equals", "x"));
        Assert.Equal(1, counts.Where(c => c.NodeId == "read" && c.Status == WorkStatus.Failed).Sum(c => c.Count));
        Assert.Empty(_kept.States);
    }

    private async Task<IReadOnlyList<WorkItem>> ReadTableAsync(GearsDefinitions definitions, IServiceCollection services, JsonObject settings)
    {
        var pipeline = new PipelineDefinition
        {
            Name = $"table-{Guid.NewGuid():N}"[..16],
            Nodes = [new NodeDefinition { Id = "read", Type = "ExtractTable", Settings = settings }, new NodeDefinition { Id = "keep", Type = "KeepStates" }],
            Connections = [new NodeConnection { From = "read", Output = "Records", To = "keep" }]
        };
        Assert.Empty(PipelineChecks.Check(pipeline, Types));
        // No File Storage: a database's or an API's tables are read without it.
        var runtime = new PipelineRuntime(new InMemoryWorkStore(), Types, [pipeline], services.AddSingleton(definitions).AddSingleton(_kept).BuildServiceProvider());
        var run = await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of([]), null)]);
        var worker = runtime.Worker(new WorkerSettings { BatchSize = 500 });
        while (await worker.RunOnceAsync() > 0) { }
        return await runtime.Store.GetRunItemsAsync(run.Id);
    }

    [Theory]
    [InlineData(700, null, 2500)] // four pages, the last a part of one
    [InlineData(500, null, 2500)] // exactly five
    [InlineData(700, 1000, 1000)] // stops inside the second page
    [InlineData(1000, 10, 10)]
    public async Task Extract_Table_reads_a_databases_table_in_batches_and_up_to_Max_rows(int batch, int? most, int rows)
    {
        var settings = new JsonObject { ["source"] = "Shop Database", ["model"] = nameof(TestCustomer), ["batchSize"] = batch };
        if (most is not null)
            (settings["readAllRows"], settings["maxRows"]) = (false, most);
        var services = new ServiceCollection().AddSingleton(_services.GetRequiredService<GearsModels>());
        await ReadTableAsync(Definitions(null), services, settings);
        var states = _kept.States.ToList();
        Assert.Equal((rows, rows), (states.Count, states.Select(s => (string?)s.Values["Name"]).Distinct().Count()));
        Assert.All(states, s => Assert.Equal(nameof(TestCustomer), s.Source!.Type));
    }

    [Fact]
    public async Task Extract_Table_filters_in_the_database_and_Max_rows_counts_what_matches()
    {
        static JsonObject Settings(string field, string value, int? most = null)
        {
            var settings = new JsonObject { ["source"] = "Shop Database", ["model"] = nameof(TestCustomer), ["batchSize"] = 100, ["filter"] = Filtered(field, "GreaterThanOrEqual", value)["filters"]![nameof(TestCustomer)]!.DeepClone() };
            if (most is not null)
                (settings["readAllRows"], settings["maxRows"]) = (false, most);
            return settings;
        }
        IServiceCollection Services() => new ServiceCollection().AddSingleton(_services.GetRequiredService<GearsModels>());

        // Balances 90 to 99, 25 of each; the value is worked out on the item.
        foreach (var (most, rows) in new (int?, int)[] { (null, 250), (120, 120) })
        {
            _kept.States.Clear();
            await ReadTableAsync(Definitions(null), Services(), Settings("Balance", "{{ 45 * 2 }}", most));
            Assert.Equal(rows, _kept.States.Count);
            Assert.All(_kept.States, s => Assert.True((decimal)s.Values["Balance"]! >= 90));
        }

        _kept.States.Clear();
        var item = Assert.Single(await ReadTableAsync(Definitions(null), Services(), Settings("Nowhere", "1")));
        Assert.StartsWith("The filter doesn't fit TestCustomer: ", item.Message);
        Assert.Empty(_kept.States);
    }

    [Fact]
    public async Task Extract_Table_stores_a_databases_rows_in_its_project_copy_first()
    {
        var services = new ServiceCollection().AddSingleton(_services.GetRequiredService<GearsModels>());
        await ReadTableAsync(Definitions(nameof(TestCustomerRecord)), services,
            new JsonObject { ["source"] = "Shop Database", ["batchSize"] = 4, ["readAllRows"] = false, ["maxRows"] = 10 });
        var models = _services.GetRequiredService<GearsModels>();
        Assert.Equal(10, models.Query(models.Get(nameof(TestCustomerRecord))).Count());
        Assert.Equal(10, _kept.States.Count(s => s.Source!.Type == nameof(TestCustomerRecord)));
    }

    [Fact]
    public async Task Extract_Table_reads_an_APIs_table()
    {
        var sheets = new Gears.Core.Tests.MemorySheets { Sheets = { ["Leads"] = [["Full Name", "Budget"], ["Ann", 10m], ["Bob", 250m], ["Cy", 30m]] } };
        var services = new ServiceCollection().AddLogging().AddSingleton<Gears.Data.Tables.ITableClientFactory>(sheets);
        Gears.Data.Tables.ApiDataSourceExtensions.UseApiDataSource<ITestSheets>(services, new DatabaseSettings { ConnectionString = "{\"$database\":\"sheets\"}" });
        services.AddSingleton(sp => new GearsModels(sp, [typeof(ITestSheets)], []));
        var definitions = new GearsDefinitions
        {
            DataSources = [new DataSourceOptions("Lead Sheets", null, DataSourceKind.Database, null, null, null, Models:
                [new RecordModel { Name = nameof(TestLead), Properties = [new PropertyModel { Name = "FullName" }, new PropertyModel { Name = "Budget", Type = PropertyType.Decimal }] }],
                Database: new DatabaseConnection { Provider = DataSourceProvider.Api, Connector = "sheets", Secret = "LeadSheets.Connection" })]
        };
        await ReadTableAsync(definitions, services, new JsonObject { ["source"] = "Lead Sheets", ["model"] = nameof(TestLead), ["batchSize"] = 2 });
        Assert.Equal(["Ann", "Bob", "Cy"], _kept.States.Select(s => (string?)s.Values["FullName"]).Order());
    }

    [Fact]
    public async Task Extract_Table_says_when_its_database_isnt_connected()
    {
        // The model is in the build; nothing registered its connection.
        var services = new ServiceCollection().AddSingleton(sp => new GearsModels(sp, [typeof(ITestShop)], []));
        var items = await ReadTableAsync(Definitions(null), services, new JsonObject { ["source"] = "Shop Database", ["model"] = nameof(TestCustomer) });
        var item = Assert.Single(items);
        Assert.Equal("Shop Database isn't connected in this environment: its Vault secret Shop.ConnectionString has no connection string.", item.Message);
    }
}
