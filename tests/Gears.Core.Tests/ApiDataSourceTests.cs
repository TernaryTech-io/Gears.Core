using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Gears.Connectors;
using Gears.Core.Tests.Sample;
using Gears.Data;
using Gears.Data.Query;
using Gears.Data.Tables;
using Gears.Modeling;
using Gears.Modeling.Import;
using Gears.Querying;

namespace Gears.Core.Tests.Sample
{
    public sealed class SampleSheetsSettings
    {
        [Required, Display(Name = "Spreadsheet")]
        public string Spreadsheet { get; set; } = "";
    }

    /// <summary>A table kind of the sample connector's: spreadsheets kept in memory.</summary>
    public sealed class SampleSheetsCapability : TableCapability<SampleSheetsSettings, SampleCredentials>
    {
        public static Dictionary<string, MemorySheets> Spreadsheets { get; } = [];
        public static SampleCredentials? LastCredentials { get; private set; }

        public override string Kind => "sample-sheets";
        public override string Name => "Sample sheets";

        public override ITableClient Open(SampleSheetsSettings settings, SampleCredentials credentials, IServiceProvider services)
        {
            LastCredentials = credentials;
            return Spreadsheets.GetValueOrDefault(settings.Spreadsheet) ?? throw new InvalidOperationException($"There's no spreadsheet {settings.Spreadsheet}.");
        }
    }
}

namespace Gears.Core.Tests
{
    /// <summary>
    /// API data sources: a connector's tables opened, read into models, queried in memory and
    /// checked again, and the code the app and the Worker get for them.
    /// </summary>
    public sealed class ApiDataSourceTests
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        private static ConnectorRegistry Registry => ConnectorRegistry.FromAssemblies(typeof(SampleCredentials).Assembly);

        private static ServiceProvider Vault() => new ServiceCollection()
            .AddSingleton<IConnectorCredentials>(new Credentials()).BuildServiceProvider();

        private sealed class Credentials : IConnectorCredentials
        {
            public TCredentials Get<TCredentials>(string name) where TCredentials : class => (TCredentials)Get(name, typeof(TCredentials));

            public object Get(string name, Type shape) => name == "acme" ? new SampleCredentials { Account = "acme", Secret = "hidden" }
                : throw new GearsException(GearsError.NotFound, $"No credential {name}.");
        }

        private static MemorySheets Shop() => new()
        {
            Sheets =
            {
                ["Orders"] =
                [
                    ["Order ID", "Customer", "Total", "Placed", "Version"],
                    ["A1", "Ann", 10m, new DateTime(2026, 1, 5), "x"],
                    ["A2", "Bob", 20.5m, new DateTime(2026, 2, 5), null],
                    ["A3", "ann", "n/a", null, null]
                ],
                ["Customers"] = [["Name", "City"], ["Ann", "Oslo"], ["Bob", "Rome"]],
                ["Empty"] = [[]],
                ["New"] = [["Title"]]
            }
        };

        [Fact]
        public async Task A_connection_names_its_connector_and_credential_and_holds_no_secret()
        {
            await using var services = Vault();
            SampleSheetsCapability.Spreadsheets["one"] = Shop();
            var resolved = await Registry.ResolveDatabaseAsync("sample-sheets", new JsonObject { ["spreadsheet"] = "one" }, "acme", services, Token);

            Assert.Null(resolved.ExpiresAt);
            Assert.DoesNotContain("hidden", resolved.ConnectionString);
            var (kind, settings, credential) = TableConnection.Read(resolved.ConnectionString)!.Value;
            Assert.Equal(("sample-sheets", "one", "acme"), (kind, settings["spreadsheet"]!.GetValue<string>(), credential));
            Assert.False(settings.ContainsKey(TableConnection.CredentialProperty));

            var tables = new ConnectorTables(services, Registry).Open(resolved.ConnectionString);
            Assert.Equal(4, (await tables.ListAsync(Token)).Count);
            Assert.Equal("hidden", SampleSheetsCapability.LastCredentials!.Secret);

            Assert.Contains("Spreadsheet", (await Assert.ThrowsAsync<GearsException>(
                () => Registry.ResolveDatabaseAsync("sample-sheets", [], "acme", services, Token))).Message);
            Assert.Contains("credential", (await Assert.ThrowsAsync<GearsException>(
                () => Registry.ResolveDatabaseAsync("sample-sheets", new JsonObject { ["spreadsheet"] = "one" }, null, services, Token))).Message);
            Assert.Contains("isn't an API data source's", Assert.Throws<GearsException>(() => Registry.OpenTables("Host=db", services)).Message);
            Assert.Contains("is a database", Assert.Throws<GearsException>(
                () => Registry.OpenTables(TableConnection.Write("sample-db", new JsonObject { ["database"] = "x" }, "acme"), services)).Message);
        }

        [Fact]
        public void The_catalog_says_which_kinds_are_apis()
        {
            var kinds = ConnectorCatalog.Describe(Registry).Single(c => c.Key == "sample-service").Databases!;
            Assert.True(kinds.Single(k => k.Kind == "sample-sheets").Api);
            Assert.Equal(DataSourceProvider.Api, kinds.Single(k => k.Kind == "sample-sheets").Provider);
            Assert.False(kinds.Single(k => k.Kind == "sample-db").Api);
        }

        [Fact]
        public async Task Only_the_tables_chosen_become_models_with_types_from_their_rows()
        {
            var shop = Shop();
            Assert.Equal([("Orders", 5), ("Customers", 2), ("Empty", 0), ("New", 1)],
                (await TableSchemaReader.TablesAsync(shop, Token)).Select(t => (t.Name, t.Columns)));

            var read = await TableSchemaReader.ModelsAsync(shop, [new(null, "Orders"), new(null, "customers"), new(null, "Empty"), new(null, "New")], ["Customer"], Token);
            Assert.Equal(["Order", "Customer2", "New"], read.Models.Select(m => m.Name));

            // An id column whose values are all there and all different is the key; a built-in name is changed.
            var order = read.Models[0];
            Assert.Equal("Orders", order.StoredName);
            Assert.Equal(["OrderID", "Customer", "Total", "Placed", "VersionValue"], order.Properties.Select(p => p.Name));
            Assert.Equal((0, KeyGenerated.None, false, PropertyType.String), (order.Properties[0].Key, order.Properties[0].Generated!.Value, order.Properties[0].Nullable, order.Properties[0].Type));
            // One cell of text makes a column text.
            Assert.Equal([PropertyType.String, PropertyType.String, PropertyType.Date, PropertyType.String], order.Properties.Skip(1).Select(p => p.Type));
            Assert.All(order.Properties.Skip(1), p => Assert.True(p.Nullable && p.Key is null));

            // Without one, rows are known by their numbers, which nobody fills in.
            var row = read.Models[1].Properties[0];
            Assert.Equal((TableSchemaReader.RowNumberProperty, TableSchema.RowNumber, 0), (row.Name, row.StoredName, row.Key));
            Assert.True(DatabaseCode.MadeByDatabase(read.Models[1], row));

            Assert.Contains(read.Warnings, w => w.StartsWith("Empty has no column names"));
            Assert.Contains(read.Warnings, w => w.StartsWith("New: New has no rows yet"));
            await Assert.ThrowsAsync<GearsException>(() => TableSchemaReader.ModelsAsync(shop, [new(null, "Nowhere")], null, Token));
        }

        [Fact]
        public async Task Check_again_finds_new_and_missing_columns_and_keeps_the_key()
        {
            var shop = Shop();
            var models = (await TableSchemaReader.ModelsAsync(shop, [new(null, "Orders"), new(null, "Customers")], null, Token)).Models;
            Assert.Empty((await TableSchemaReader.CheckAsync(shop, models, Token)).Changes);

            shop.Sheets["Orders"][0][1] = "Client";
            shop.Sheets["Orders"][2][0] = "A1";
            // Customers get an id column: their rows are still told apart as the model does.
            shop.Sheets["Customers"] = [["Id", "Name", "City"], ["1", "Ann", "Oslo"], ["2", "Bob", "Rome"]];
            var check = await TableSchemaReader.CheckAsync(shop, models, Token);
            var order = check.Models[0];
            Assert.True(order.Properties.Single(p => p.StoredName == "Customer").Missing);
            Assert.False(order.Properties.Single(p => p.StoredName == "Client").Missing);
            Assert.Equal("Order ID", order.Properties.Single(p => p.Key is not null).StoredName);
            Assert.Contains(check.Warnings, w => w.Contains("Order ID tells the records apart"));
            Assert.Equal(TableSchema.RowNumber, check.Models[1].Properties.Single(p => p.Key is not null).StoredName);

            shop.Sheets.Remove("Customers");
            var gone = await TableSchemaReader.CheckAsync(shop, check.Models, Token);
            Assert.True(gone.Models[1].Missing);
            Assert.Contains(gone.Changes, c => c.Description.Contains("Customers isn't there any more"));
        }

        private static DataSourceOptions Source(IReadOnlyList<RecordModel> models, bool readOnly = true, string? connector = "sample-sheets")
            => new("Shop Sheets", null, DataSourceKind.Database, null, null, null, Models: [.. models],
                Database: new DatabaseConnection { Provider = DataSourceProvider.Api, ReadOnly = readOnly, Secret = "ShopSheets.Connection", Connector = connector, Credential = "acme" });

        [Fact]
        public async Task Queries_run_over_the_rows_in_memory()
        {
            var shop = Shop();
            shop.Sheets["Orders"][3][2] = null;
            var models = (await TableSchemaReader.ModelsAsync(shop, [new(null, "Orders"), new(null, "Customers")], null, Token)).Models;
            var source = Source(models);
            async Task<QueryResult> Run(QueryModel query)
                => await QueryRunner.RunTablesAsync(DatabaseReads.Translate(source, query), table => shop.ReadAsync(table, Token));

            var query = new QueryModel
            {
                Source = "Order", Columns = ["OrderID", "Total", "Placed"], Sort = [new QuerySort("Total", true)],
                Filter = new FilterGroup { Children = [new FilterCondition { Field = "Placed", Operator = FilterOperator.GreaterThan, Value = "2026-01-01" }] }
            };
            var translated = DatabaseReads.Translate(source, query);
            Assert.Equal(QueryDialect.Memory, translated.Dialect);
            Assert.Contains("\"Order ID\"", translated.Text);
            var result = await Run(query);
            Assert.Equal(2, result.Total);
            Assert.Equal(["A2", 20.5m, new DateOnly(2026, 2, 5)], result.Rows[0]);

            // A row's number is a value like any other.
            Assert.Equal([[2L, "Ann"], [3L, "Bob"]], (await Run(new QueryModel { Source = "Customer", Columns = ["RowNumber", "Name"] })).Rows);

            // What someone typed that isn't a number is an empty value, not an error.
            shop.Sheets["Orders"][3][2] = "n/a";
            Assert.Null((await Run(new QueryModel { Source = "Order", Columns = ["Total"] })).Rows[2][0]);
        }

        [Fact]
        public async Task An_api_data_source_needs_its_connector()
        {
            var models = (await TableSchemaReader.ModelsAsync(Shop(), [new(null, "Orders"), new(null, "Customers")], null, Token)).Models;
            ModelDocument Document(string? connector)
            {
                var document = new ModelDocument { DataSources = [new() { Name = "Shop Sheets", Kind = DataSourceKind.Database, Database = Source([], connector: connector).Database }] };
                foreach (var model in models)
                {
                    model.Source = "Shop Sheets";
                    document.Models.Add(model);
                }
                return document;
            }
            Assert.Empty(ModelMapper.Validate(Document("sample-sheets"), DataSourceProvider.Sqlite));
            Assert.Contains(ModelMapper.Validate(Document(null), DataSourceProvider.Sqlite), i => i.Path == "dataSources[0].database.connector");
        }

        [Fact]
        public async Task Its_code_opens_the_tables_with_the_hosts_connectors()
        {
            var source = Source((await TableSchemaReader.ModelsAsync(Shop(), [new(null, "Customers")], null, Token)).Models, readOnly: false);
            // The framework has the provider: there's no package to add.
            Assert.Empty(DatabaseCode.ExtraProviders([source], DataSourceProvider.PgSql));

            var api = DatabaseCode.Registration("Shop", [source]);
            Assert.Contains("using Gears.Connectors;", api);
            Assert.Contains("using Gears.Data.Tables;", api);
            Assert.Contains("services.AddConnectorTables(() => GearsStorage.Registry);", api);
            Assert.Contains("services.UseApiDataSource(typeof(IShopSheets), shopSheets);", api);
            var worker = DatabaseCode.WorkerRegistration("Shop", [source]);
            Assert.Contains("services.AddConnectorTables();", worker);
            Assert.DoesNotContain("Gears.Data.Api", api + worker);

            var code = Gears.Code.CSharpGenerator.Generate(DatabaseCode.Spec("Shop.Models", [source])).GetValueOrThrow().Sources;
            var customer = code.Single(f => f.Path == "Customer.g.cs").Content;
            Assert.Contains("[DbColumn(\"$row\")]", customer);
            Assert.DoesNotContain("TypeName", customer);
            Assert.Contains(": ApiDataSource<ShopSheetsDb, IShopSheets>", code.Single(f => f.Path == "ShopSheetsDb.g.cs").Content);
        }
    }
}
