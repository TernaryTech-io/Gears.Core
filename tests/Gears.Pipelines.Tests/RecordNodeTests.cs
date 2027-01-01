using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Gears.Automation;
using Gears.Data;
using Gears.Data.Sqlite;
using Gears.Modeling;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;

namespace Gears.Pipelines.Tests;

/// <summary>
/// The Create Record, Update Record and Upsert Record nodes: each property from text or an
/// expression on the item, the key an expression too; and what their window asks of a model.
/// </summary>
public sealed class RecordNodeTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"gears_record_{Guid.NewGuid():N}.db");
    private ServiceProvider _services = null!;

    private static readonly NodeTypeRegistry Types = NodeTypeRegistry.FromAssemblies(typeof(CreateRecordNode).Assembly, typeof(KeepStates).Assembly);

    public ValueTask InitializeAsync()
    {
        var settings = new DatabaseSettings { Provider = DataSourceProvider.Sqlite, ConnectionString = $"Data Source={_file}" };
        var services = new ServiceCollection().AddLogging();
        services.UseSqliteDataSource(typeof(ITestShop), settings);
        _services = services.BuildServiceProvider();
        var config = ITernaryData.GetDynamicConfiguraton(typeof(ITestShop), DataSourceProvider.Sqlite);
        var built = ((IDataSourceBuilder)_services.GetRequiredService(config.BuilderType!)).UpdateTables();
        Assert.True(built.IsSuccess, built.Message);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            try { File.Delete(_file + suffix); } catch (IOException) { }
    }

    private GearsModels Models(bool dryRun = false) => new(_services, [typeof(ITestShop)], [typeof(TestStatement)]) { DryRun = dryRun };

    private sealed record Ran(string Output, string? Message, JsonObject Values, SourceRef? Source);

    private static Task<Ran> RunAsync(GearsModels models, string type, JsonObject settings, string item, IWorkStore? store = null, SourceRef? source = null)
        => RunAsync(models, type, settings, (JsonObject)JsonNode.Parse(item)!, store, source);

    private static async Task<Ran> RunAsync(GearsModels models, string type, JsonObject settings, JsonObject item, IWorkStore? store = null, SourceRef? source = null)
    {
        string[] outputs = ["Success", "Failure"];
        var pipeline = new PipelineDefinition
        {
            Name = $"record-{Guid.NewGuid():N}"[..16],
            Nodes = [new NodeDefinition { Id = "save", Type = type, Settings = settings },
                .. outputs.Select(o => new NodeDefinition { Id = $"to-{o}", Type = "KeepStates", Settings = new JsonObject { ["model"] = o } })],
            Connections = [.. outputs.Select(o => new NodeConnection { From = "save", Output = o, To = $"to-{o}" })]
        };
        var kept = new KeptStates();
        var services = new ServiceCollection().AddSingleton(new GearsDefinitions()).AddSingleton(kept).AddSingleton(models).BuildServiceProvider();
        var runtime = new PipelineRuntime(store ?? new InMemoryWorkStore(), Types, [pipeline], services);
        var run = await runtime.StartAsync(pipeline.Name, [new WorkSeed(WorkState.Of(item), source)]);
        var worker = runtime.Worker(new WorkerSettings { BatchSize = 1 });
        while (await worker.RunOnceAsync() > 0) { }
        var (output, values, _, to) = Assert.Single(kept.States);
        return new Ran(output, (await runtime.Store.GetRunItemsAsync(run.Id)).Single(i => i.NodeId == "save").Message, values, to);
    }

    private static JsonObject Settings(string into, params (string Name, string Value)[] fields) => new()
    {
        ["into"] = into, ["values"] = new JsonArray([.. fields.Select(f => new JsonObject { ["name"] = f.Name, ["value"] = f.Value })])
    };

    private static JsonObject Keyed(JsonObject settings, string? property, string key)
    {
        if (property is not null)
            settings["keyProperty"] = property;
        settings["key"] = key;
        return settings;
    }

    private static TestCustomer Customer(GearsModels models, string account) => (TestCustomer)Assert.Single(models.FindBy(models.Get("TestCustomer"), "AccountNumber", account));

    [Fact]
    public async Task Create_record_sets_each_property_from_text_or_an_expression_on_the_item()
    {
        var models = Models();
        var ran = await RunAsync(models, "CreateRecord", Settings("TestCustomer", ("Name", "{{ body.first }} {{ body.last }}"), ("AccountNumber", "{{ body.number }}"), ("Balance", "{{ body.total * 2 }}"), ("Since", "2026-12-01")),
            """{ "body": { "first": "Ada", "last": "Lovelace", "number": 1207, "total": 6.25 } }""");

        // A number in a text property is its text; the item keeps its values, with the record beside them.
        var ada = Customer(models, "1207");
        Assert.Equal(("Ada Lovelace", 12.5m, new DateOnly(2026, 12, 1)), (ada.Name, ada.Balance, ada.Since));
        Assert.Equal(("Success", $"Created TestCustomer {ada.Id}."), (ran.Output, ran.Message));
        Assert.Equal((ada.Id.ToString(), "Ada"), ((string?)ran.Values["record"]!["Id"], (string?)ran.Values["body"]!["first"]));
        Assert.Equal(new SourceRef("TestCustomer", ada.Id.ToString()), ran.Source);

        // Its result by another name; a dataset's value is its record's key; empty text for a number is none.
        var statuses = models.Get("TestTicketStatus");
        var open = models.Insert(statuses, [(IRecord)models.New(statuses, new JsonObject { ["Value"] = "open" })])[0].Id;
        var ticket = Settings("TestTicket", ("Title", "Leak"), ("StatusId", "open"));
        ticket["as"] = "ticket";
        Assert.Equal(open.ToString(), (string?)(await RunAsync(models, "CreateRecord", ticket, "{}")).Values["ticket"]!["StatusId"]);
        await RunAsync(models, "CreateRecord", Settings("TestCustomer", ("Name", "Bob"), ("AccountNumber", "B-1"), ("Balance", "{{ amount }}")), """{ "amount": "" }""");
        Assert.Null(Customer(models, "B-1").Balance);
    }

    [Fact]
    public async Task Create_record_says_which_names_the_item_doesnt_have()
    {
        var ran = await RunAsync(Models(), "CreateRecord", Settings("TestCustomer", ("Name", "Ada"), ("AccountNumber", "{{ number }}")), """{ "body": {} }""");
        Assert.Equal("Success", ran.Output);
        Assert.EndsWith("The item has no value named number, so it's empty here. It has body.", ran.Message);
    }

    [Theory]
    [InlineData("CreateRecord", """{ }""", "Pick the model")]
    [InlineData("CreateRecord", """{ "into": "Nowhere" }""", "There's no model Nowhere in this build.")]
    [InlineData("CreateRecord", """{ "into": "TestStatement" }""", "TestStatement is a shape")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer" }""", "Nothing to save: fill in at least one of TestCustomer's properties.")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer", "values": [{ "name": "Nickname", "value": "A" }] }""", "TestCustomer has no property Nickname")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer", "values": [{ "name": "Id", "value": "A" }] }""", "Id can't be set here")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer", "values": [{ "name": "AccountNumber", "value": "A-1" }] }""", "The TestCustomer can't be created: Name is required.")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer", "values": [{ "name": "Name", "value": "{{ long }}" }] }""", "maximum length of '100'")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer", "values": [{ "name": "Name", "value": "{{ 1 + }}" }] }""", "Name's value doesn't read")]
    [InlineData("CreateRecord", """{ "into": "TestCustomer", "values": [{ "name": "Name", "value": "A" }, { "name": "Balance", "value": "lots" }] }""", "TestCustomer.Balance can't hold")]
    [InlineData("UpdateRecord", """{ "into": "TestCustomer", "key": "{{ id }}", "values": [{ "name": "Name", "value": "A" }] }""", "The key is empty")]
    [InlineData("UpdateRecord", """{ "into": "TestCustomer", "key": "seven", "values": [{ "name": "Name", "value": "A" }] }""", "seven isn't a TestCustomer's Id")]
    [InlineData("UpsertRecord", """{ "into": "TestCustomer", "keyProperty": "AccountNumber", "key": "{{ id }}", "values": [{ "name": "Name", "value": "A" }] }""", "The key is empty")]
    [InlineData("UpsertRecord", """{ "into": "TestCustomer", "keyProperty": "Nickname", "key": "A", "values": [{ "name": "Name", "value": "A" }] }""", "TestCustomer has no property Nickname.")]
    public async Task One_that_cant_be_saved_fails_and_says_why(string type, string settings, string reason)
    {
        var models = Models();
        var ran = await RunAsync(models, type, (JsonObject)JsonNode.Parse(settings)!, new JsonObject { ["long"] = new string('x', 101) });
        Assert.Equal("Failure", ran.Output);
        Assert.Contains(reason, ran.Message);
        Assert.Empty(models.Query(models.Get("TestCustomer")));
    }

    [Fact]
    public async Task Update_record_finds_it_by_its_key_and_sets_only_what_is_filled_in()
    {
        var models = Models();
        var customers = models.Get("TestCustomer");
        var ada = models.Insert(customers, [(IRecord)models.New(customers, new JsonObject { ["Name"] = "Ada", ["AccountNumber"] = "1207", ["Balance"] = 1 })])[0].Id;

        // By its Id, which it matches on when nothing else is said.
        var byId = await RunAsync(models, "UpdateRecord", Keyed(Settings("TestCustomer", ("Balance", "{{ amount }}"), ("Name", "")), null, "{{ body.id }}"),
            new JsonObject { ["amount"] = 50, ["body"] = new JsonObject { ["id"] = ada.ToString() } });
        Assert.Equal($"Updated TestCustomer {ada}.", byId.Message);
        Assert.Equal(("Ada", 50m), (Customer(models, "1207").Name, Customer(models, "1207").Balance));

        // By another property, its key worked out (and a number, where the property is text); an expression that gives nothing clears.
        var byNumber = await RunAsync(models, "UpdateRecord", Keyed(Settings("TestCustomer", ("Name", "Ada L."), ("Balance", "{{ body.amount }}")), "AccountNumber", "{{ body.number + 1 }}"), """{ "body": { "number": 1206 } }""");
        Assert.Equal("Success", byNumber.Output);
        Assert.Equal(("Ada L.", (decimal?)null), (Customer(models, "1207").Name, Customer(models, "1207").Balance));

        // None, and a rule one of the values set breaks: a Failure, and it's as it was.
        Assert.Equal("No TestCustomer has AccountNumber 99.", (await RunAsync(models, "UpdateRecord", Keyed(Settings("TestCustomer", ("Name", "Bob")), "AccountNumber", "99"), "{}")).Message);
        Assert.Equal("The TestCustomer can't be updated: Name is required.",
            (await RunAsync(models, "UpdateRecord", Keyed(Settings("TestCustomer", ("Name", "{{ body.name }}")), "AccountNumber", "1207"), """{ "body": {} }""")).Message);
        Assert.Equal("Ada L.", Assert.Single(models.Query(customers).Cast<TestCustomer>()).Name);
    }

    [Fact]
    public async Task Upsert_record_changes_the_one_its_key_finds_or_creates_one_with_that_key()
    {
        var models = Models();
        var customers = models.Get("TestCustomer");
        var byNumber = Keyed(Settings("TestCustomer", ("Name", "{{ name }}")), "AccountNumber", "{{ number }}");

        // None yet: the key is the new record's, so the next one finds it.
        Assert.StartsWith("Created", (await RunAsync(models, "UpsertRecord", byNumber, """{ "name": "Ada", "number": "A-1" }""")).Message);
        Assert.StartsWith("Updated", (await RunAsync(models, "UpsertRecord", byNumber, """{ "name": "Ada L.", "number": "A-1" }""")).Message);
        Assert.Equal("Ada L.", Customer(models, "A-1").Name);

        // By Id: none is a new record; one that isn't there is a Failure, as the database gives Ids.
        var byId = Keyed(Settings("TestCustomer", ("Name", "{{ name }}")), null, "{{ body.id }}");
        JsonObject Item(string name, string? key) => new() { ["name"] = name, ["body"] = new JsonObject { ["id"] = key } };
        Assert.StartsWith("No TestCustomer has the Id 0123456789abcdef01234567.", (await RunAsync(models, "UpsertRecord", byId, Item("Bob", "0123456789abcdef01234567"))).Message);
        Assert.StartsWith("Created", (await RunAsync(models, "UpsertRecord", byId, Item("Bob", ""))).Message);
        var id = models.FindBy(customers, "Name", "Bob")[0].Id;
        Assert.Equal($"Updated TestCustomer {id}.", (await RunAsync(models, "UpsertRecord", byId, Item("Bobby", id.ToString()))).Message);
        Assert.StartsWith("Created", (await RunAsync(models, "UpsertRecord", byId, Item("Cyd", null))).Message);
        Assert.Equal(["Ada L.", "Bobby", "Cyd"], models.Query(customers).Cast<TestCustomer>().Select(c => c.Name).Order());
    }

    [Fact]
    public async Task Upsert_record_by_lineage_follows_the_items_source_record()
    {
        var models = Models();
        var store = new InMemoryWorkStore();
        var settings = Settings("TestCustomer", ("Name", "{{ name }}"));
        settings["match"] = "lineage";
        var row = new SourceRef("Row", "1");
        Assert.StartsWith("Created", (await RunAsync(models, "UpsertRecord", settings.DeepClone().AsObject(), """{ "name": "Ada" }""", store, row)).Message);
        Assert.StartsWith("Updated", (await RunAsync(models, "UpsertRecord", settings.DeepClone().AsObject(), """{ "name": "Ada L." }""", store, row)).Message);
        Assert.Equal("Ada L.", Assert.Single(models.Query(models.Get("TestCustomer")).Cast<TestCustomer>()).Name);
    }

    [Fact]
    public async Task An_execute_step_writes_nothing()
    {
        var models = Models(dryRun: true);
        var ran = await RunAsync(models, "CreateRecord", Settings("TestCustomer", ("Name", "{{ name }}")), """{ "name": "Ada" }""");
        Assert.Equal("Not saved: an Execute step writes nothing. A run creates this TestCustomer.", ran.Message);
        Assert.NotNull((string?)ran.Values["record"]!["Id"]);
        Assert.Empty(Models().Query(models.Get("TestCustomer")));
    }

    [Fact]
    public void Import_is_kept_for_saved_flows_and_its_replacements_are_offered()
    {
        var import = Gears.Hosting.NodeCatalogs.Standard.Single(t => t.Key == "Import");
        Assert.Equal("Create Record, Update Record and Upsert Record", import.ReplacedBy);
        Assert.All(Gears.Hosting.NodeCatalogs.Standard.Where(t => t.Key is "CreateRecord" or "UpdateRecord" or "UpsertRecord"), t => Assert.Null(t.ReplacedBy));

        var create = Types.Find("CreateRecord")!.Settings;
        Assert.Equal(["fromType", "fromModel", "fromShape", "fromFileType", "into", "values"], create.Where(f => f.Group is null).Select(f => f.Name));
        Assert.Equal(["Model", "Shape", "File type", "JSON"], create[0].Options!.Zip(create[0].Labels!, (o, l) => l ?? char.ToUpperInvariant(o[0]) + o[1..]));
        Assert.Equal(("fields", "into"), (create.Single(f => f.Name == "values").Picks, create.Single(f => f.Name == "values").Of));
        Assert.Equal(["keyProperty", "key"], Types.Find("UpdateRecord")!.Settings.Where(f => f.Group is null).Select(f => f.Name).Except(create.Select(f => f.Name)));
    }

    [Fact]
    public void A_models_layout_has_its_relations_keys_and_samples_in_the_shape_items_come_in()
    {
        var document = new ModelDocument
        {
            Datasets = [new DatasetModel { Name = "Priority", Values = [new DatasetValue { Value = "low" }, new DatasetValue { Value = "high" }] }],
            Models =
            [
                new RecordModel { Name = "Customer", Properties = [new PropertyModel { Name = "Name", Type = PropertyType.String, Required = true, MaxLength = 80 }] },
                new RecordModel
                {
                    Name = "Comment",
                    Properties = [new PropertyModel { Name = "Text", Type = PropertyType.String, Required = true }, new PropertyModel { Name = "Kind", Type = PropertyType.Int, Required = true, Default = "1" }],
                    Relations = [new RelationModel { Name = "Customer", Kind = RelationKind.HasOne, Target = "Customer" }, new RelationModel { Name = "Priority", Kind = RelationKind.HasOne, Target = "Priority" }]
                },
                new RecordModel { Name = "Receipt", FileType = true, Properties = [new PropertyModel { Name = "Vendor", Type = PropertyType.String }] },
                new RecordModel { Name = "Account", Source = "Legacy", Properties = [new PropertyModel { Name = "Number", Type = PropertyType.Int, Key = 0 }, new PropertyModel { Name = "Owner", Type = PropertyType.String }] }
            ]
        };
        var comment = RecordShapes.Of(document, "comment", 2, 1);
        Assert.Equal([("Text", "String", true, null), ("Kind", "Int", false, null), ("CustomerId", "Key", false, "Customer"), ("PriorityId", "Key", false, "Priority")],
            comment.Fields.Select(f => (f.Name, f.Type, f.Required, f.Target)));
        Assert.Equal(["low", "high"], comment.Fields[3].Values!);
        Assert.Equal(2, comment.Items.Count);
        Assert.NotNull(comment.Items[0]["Text"]);

        var file = RecordShapes.Of(document, "Receipt", 1, 1);
        Assert.True(file.FileType);
        Assert.NotNull(file.Items[0]["file"]!["fields"]!["Vendor"]);
        // A row that was read has its table's key.
        Assert.NotNull(RecordShapes.Of(document, "Account", 1, 1).Items[0]["Number"]);
        Assert.Contains("There's no model", Assert.Throws<GearsException>(() => RecordShapes.Of(document, "Nowhere", 1, 1)).Message);
    }
}
