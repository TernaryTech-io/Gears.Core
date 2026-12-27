# Gears.Core

The domain library behind Gears, a self-hosted low-code builder for data-driven applications.

Gears.Core holds what Gears does, without the web server, Studio or CLI around it. It has two main uses:

- **In a project's Worker.** The background Worker of a generated Gears project references this package
  to run the project's pipelines.
- **In your own nodes and connectors.** Reference it to add node types to the pipeline canvas, or to
  connect Gears to another system.

> Gears.Core is early and actively evolving, so APIs may change. It targets `net10.0`.

## Writing a node type

A node type is a class with `[NodeType]`. Its settings class is what the Studio's inspector shows, and
its constructor can take services.

```csharp
using Gears.Pipelines;

public sealed class GreetingSettings
{
    /// <summary>The value holding the name to greet.</summary>
    public string From { get; set; } = "name";

    /// <summary>The value the greeting goes in.</summary>
    public string Into { get; set; } = "greeting";
}

[NodeType("Greeting", Key = "Greeting", Category = "Examples", Kind = NodeKind.Transform,
    Description = "Puts a greeting for a value into another.")]
public sealed class GreetingNode : Node<GreetingSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        var name = context.State.Values[Settings.From]?.ToString();
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(Failure($"The item has no {Settings.From} to greet."));

        context.State.Values[Settings.Into] = $"Hello, {name}!";
        return Task.FromResult(Success());
    }
}
```

- `Node<TSettings>` handles one item at a time. Use `SetNode<TSettings>` to handle several at once.
- To register services for your nodes, add a class that implements `IGearsNodeServices`.

## Writing a connector

A connector is a node project that covers everything Gears needs to work with one outside system. Mark
its assembly:

```csharp
using Gears.Connectors;

[assembly: GearsConnector("Dropbox", Icon = "brand-dropbox", DocsUrl = "https://www.dropbox.com/developers")]
```

Gears then finds the connector's node types, credential shapes, options and capabilities in the
assembly. Capabilities are storage (`IStorageCapability`), databases (`IDatabaseCapability`) and search
(`ISearchCapability`). `Gears.Connectors.Testing` has a test kit for running a connector against a fake
service.

## Hosting the Gears services

`AddGearsCore` registers the Gears database, licensing and the domain services:

```csharp
using Gears;
using Gears.Data;

services.AddGearsCore(configuration);

// Once the service provider is built: creates the database, and any missing tables and columns.
app.GetRequiredService<GearsDatabaseBuilder>().EnsureCreated();
```

The host also has to register an `ISecretProtector`, which encrypts stored secrets. The database comes
from configuration:

```json
{
  "TernaryData": {
    "DataSources": {
      "Gears": {
        "Provider": "Sqlite",
        "ConnectionString": "Data Source=data/gears.db",
        "Mode": "NewDatabase"
      }
    }
  }
}
```

Gears can keep its own database in PostgreSQL, SQL Server, MySQL, MongoDB, LiteDB or SQLite. Licensing
is configured under `Gears:Licensing`.

## What's inside

| Area | Namespaces |
| --- | --- |
| Pipelines, their standard nodes and work stores | `Gears.Pipelines`, `Gears.Automation` |
| Connectors, credentials and OAuth 2 | `Gears.Connectors`, `Gears.Vault` |
| Models, schema import and queries | `Gears.Modeling`, `Gears.Querying`, `Gears.Converters`, `Gears.Expressions` |
| Pages, views, APIs and their documentation | `Gears.Pages`, `Gears.Views`, `Gears.ApiBuilder`, `Gears.ApiDocs` |
| Files, storages and search | `Gears.Files`, `Gears.Search` |
| Projects, workspaces and running apps | `Gears.Projects`, `Gears.Workspaces`, `Gears.Hosting`, `Gears.Sharing` |
| Users, setup, mail and licensing | `Gears.Users`, `Gears.Setup`, `Gears.Mail`, `Gears.Licensing` |
| The Studio's AI features | `Gears.Ai` |

Data access and code generation come from
[Gears.Framework](https://github.com/TernaryTech-io/Gears.Framework).

## Building from source

```bash
dotnet build
dotnet test --project tests/Gears.Core.Tests
dotnet test --project tests/Gears.Pipelines.Tests
```

- **Whole projects:** the tests that make and build real projects are skipped until `bash eng/test-feed.sh` has
  downloaded the Gears packages they need. The pipelines don't run them.
- **Databases:** tests against other databases are skipped until their environment variable is set; each says which.
- **The Studio:** three of its test files have to match what Gears.Core gives. They're checked when the Studio is at
  `../Gears/src/Studio`, or where `GEARS_STUDIO` says. After a change, `GEARS_UPDATE_FIXTURES=1` writes them again.
- **Templates:** projects are made from the Gears.Templates package at `GearsTemplatesVersion`. To test changes to
  them, add `-p:GearsTemplatesPath=<folder>/content`.

The versions of Gears.Framework and its providers are set by `GearsFrameworkVersion` in
`Directory.Packages.props`.

## License

[Mozilla Public License 2.0](https://github.com/TernaryTech-io/Gears.Core/blob/main/LICENSE).
Dependencies keep their own licenses. In particular, the Snowflake provider depends on the third-party,
LGPL-3.0 `EFCore.Snowflake` package.
