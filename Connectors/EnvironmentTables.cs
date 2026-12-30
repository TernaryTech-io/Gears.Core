using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Gears.Data.Tables;
using Gears.Querying;
using Gears.Records;
using Gears.Workspaces;

namespace Gears.Connectors;

/// <summary>
/// API data sources' tables on the Gears server: opened with the environment's connectors and
/// Vault, as <see cref="DatabaseResolver"/> resolves a database's connection. Each environment
/// keeps what it read for a few seconds (<see cref="TableReads"/>), shared by the Query Builder,
/// pages, the API and the nodes the server runs.
/// </summary>
/// <remarks>
/// The server runs its own connectors only. A project's own table connector works in its app and its
/// Worker, but the server can't open it.
/// </remarks>
public sealed class EnvironmentTables(ProjectConnectors connectors)
{
    private readonly ConcurrentDictionary<string, TableReads> _reads = new(StringComparer.Ordinal);

    /// <summary>What an environment read a moment ago.</summary>
    public TableReads Reads(GearsProject project, EnvironmentSlug slug) => _reads.GetOrAdd($"{project.Id}\n{slug}", _ => new TableReads());

    /// <summary>Forgets what an environment read: its app may have written to the tables.</summary>
    public void Forget(GearsProject project, EnvironmentSlug slug)
    {
        if (_reads.TryGetValue($"{project.Id}\n{slug}", out var reads))
            reads.Forget();
    }

    /// <summary>The tables a resolved connection is for. Each call opens them, and closes them after it.</summary>
    /// <param name="project">The project.</param>
    /// <param name="slug">The environment.</param>
    /// <param name="connection">The connection (<see cref="TableConnection"/>).</param>
    public ITableClient Client(GearsProject project, EnvironmentSlug slug, string connection) => new Tables(connectors, project, slug, connection);

    /// <summary>A table's rows: what the environment read a moment ago, or read now.</summary>
    /// <exception cref="GearsException">It couldn't be read.</exception>
    public Task<TableData> ReadAsync(GearsProject project, EnvironmentSlug slug, string connection, string table, CancellationToken token = default)
        => Reads(project, slug).ReadAsync(Client(project, slug, connection), connection, table, token);

    /// <summary>Opens the tables and lists them, changing nothing.</summary>
    /// <exception cref="GearsException">They couldn't be reached, or refused the credential.</exception>
    public async Task<ConnectionTest> TestAsync(GearsProject project, EnvironmentSlug slug, string connection, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(QueryRunner.TestTimeout);
        var watch = Stopwatch.StartNew();
        try
        {
            var tables = await Client(project, slug, connection).ListAsync(timeout.Token);
            return new ConnectionTest(null, $"{tables.Count} table{(tables.Count == 1 ? "" : "s")}", watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new GearsException(GearsError.Validation, $"{Name(project, slug, connection)}: no answer in {QueryRunner.TestTimeout.TotalSeconds:0} seconds.");
        }
    }

    private string Name(GearsProject project, EnvironmentSlug slug, string connection)
        => TableConnection.Read(connection) is { } read ? connectors.ServerRegistry(project, slug).DatabaseKind(read.Kind)?.Name ?? read.Kind : "The API";

    private sealed class Tables(ProjectConnectors connectors, GearsProject project, EnvironmentSlug slug, string connection) : ITableClient
    {
        public Task<IReadOnlyList<TableInfo>> ListAsync(CancellationToken token = default) => RunAsync(c => c.ListAsync(token));

        public Task<TableData> ReadAsync(string table, CancellationToken token = default) => RunAsync(c => c.ReadAsync(table, token));

        public Task<IReadOnlyList<long>> AppendAsync(string table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken token = default)
            => RunAsync(c => c.AppendAsync(table, rows, token));

        public Task UpdateAsync(string table, IReadOnlyList<TableRow> rows, CancellationToken token = default)
            => RunAsync(async c => { await c.UpdateAsync(table, rows, token); return true; });

        public Task DeleteAsync(string table, IReadOnlyList<long> rows, CancellationToken token = default)
            => RunAsync(async c => { await c.DeleteAsync(table, rows, token); return true; });

        private async Task<T> RunAsync<T>(Func<ITableClient, Task<T>> call)
        {
            var registry = connectors.ServerRegistry(project, slug);
            if (TableConnection.Read(connection) is { } read && registry.DatabaseKind(read.Kind) is null)
                throw new GearsException(GearsError.Validation,
                    $"{read.Kind} is a project's own connector: its tables are read by the app and its Worker. Gears' server can't open them, so it can't list or query them here.");
            await using var services = connectors.Services(project, slug);
            var client = registry.OpenTables(connection, services);
            try
            {
                return await call(client);
            }
            // What the service refused, or a connection that failed: the connector's message says which.
            catch (Exception e) when (e is not (GearsException or OperationCanceledException))
            {
                var name = TableConnection.Read(connection) is { } known ? registry.DatabaseKind(known.Kind)?.Name ?? known.Kind : "The API";
                throw new GearsException(GearsError.Validation, $"{name}: {e.GetBaseException().Message}", e);
            }
            finally
            {
                (client as IDisposable)?.Dispose();
            }
        }
    }
}
