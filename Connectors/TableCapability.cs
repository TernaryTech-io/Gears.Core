using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Gears.Data;
using Gears.Data.Tables;

namespace Gears.Connectors;

/// <summary>
/// A <b>capability</b>: tables behind an API that isn't a database (a spreadsheet's sheets). Its
/// External Data Source is read and written through the <see cref="ITableClient"/> it opens,
/// rather than on a connection string for one of the database providers.
/// </summary>
public interface ITableCapability : IDatabaseCapability
{
    /// <summary>Opens the tables. The client is disposed after use if it's <see cref="IDisposable"/>.</summary>
    /// <param name="settings">Where they are, read into <see cref="IDatabaseCapability.SettingsType"/>.</param>
    /// <param name="credentials">What to sign in with, read into <see cref="IDatabaseCapability.CredentialsType"/>; null when it needs none.</param>
    /// <param name="services">The services it can use.</param>
    ITableClient Open(object settings, object? credentials, IServiceProvider services);
}

/// <summary>A table capability whose settings are <typeparamref name="TSettings"/> and that signs in with <typeparamref name="TCredentials"/>.</summary>
public abstract class TableCapability<TSettings, TCredentials> : ITableCapability
    where TSettings : class, new()
    where TCredentials : class
{
    /// <inheritdoc/>
    public abstract string Kind { get; }

    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public virtual string? Description => null;

    /// <summary>Always <see cref="DataSourceProvider.Api"/>: there's no database to connect to.</summary>
    public DataSourceProvider Provider => DataSourceProvider.Api;

    /// <inheritdoc/>
    public Type SettingsType => typeof(TSettings);

    /// <inheritdoc/>
    public Type? CredentialsType => typeof(TCredentials);

    /// <inheritdoc/>
    public ITableClient Open(object settings, object? credentials, IServiceProvider services)
        => Open((TSettings)settings, (TCredentials)(credentials ?? throw new ArgumentNullException(nameof(credentials))), services);

    /// <inheritdoc cref="ITableCapability.Open"/>
    public abstract ITableClient Open(TSettings settings, TCredentials credentials, IServiceProvider services);

    /// <summary>Not used: <see cref="ConnectorRegistry.ResolveDatabaseAsync"/> writes these a <see cref="TableConnection"/>.</summary>
    Task<ResolvedConnection> IDatabaseCapability.ConnectAsync(object settings, object? credentials, IServiceProvider services, CancellationToken token)
        => throw new NotSupportedException($"{Name} has no connection string: its tables are opened.");
}

/// <summary>
/// What an API data source has for a connection string: the connector's kind, its settings, and the
/// name of the credential it signs in with. The credential itself is read from the Vault each time
/// the tables are opened, so no secret is in it.
/// </summary>
public static class TableConnection
{
    /// <summary>The JSON property naming the credential.</summary>
    public const string CredentialProperty = "$credential";

    /// <summary>The connection for a kind's settings and credential.</summary>
    public static string Write(string kind, JsonObject settings, string? credential)
    {
        var json = (JsonObject)settings.DeepClone();
        json.Remove(CredentialProperty);
        if (!string.IsNullOrWhiteSpace(credential))
            json[CredentialProperty] = credential.Trim();
        return DatabaseLocation.Write(kind, json);
    }

    /// <summary>A connection's kind, settings and credential; null when it isn't one.</summary>
    public static (string Kind, JsonObject Settings, string? Credential)? Read(string? connection)
    {
        if (DatabaseLocation.Read(connection) is not { } location)
            return null;
        var credential = location.Settings[CredentialProperty]?.ToString();
        location.Settings.Remove(CredentialProperty);
        return (location.Kind, location.Settings, credential);
    }
}

/// <summary>
/// Opens API data sources' tables (<see cref="ITableClientFactory"/>) with the connectors a host
/// has: the app's, the Worker's, and the server's when it runs a node.
/// </summary>
/// <param name="services">The host's services: <see cref="IConnectorCredentials"/> reads the credential, and connectors use the rest.</param>
/// <param name="registry">The host's connectors.</param>
public sealed class ConnectorTables(IServiceProvider services, ConnectorRegistry registry) : ITableClientFactory
{
    /// <inheritdoc/>
    public ITableClient Open(string connectionString) => new Tables(() => registry.OpenTables(connectionString, services));

    /// <summary>
    /// The tables, opened for each call and closed after it: a credential changed in the Vault is
    /// used by the next call, and no connection is left open between them.
    /// </summary>
    private sealed class Tables(Func<ITableClient> open) : ITableClient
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
            var client = open();
            try
            {
                return await call(client);
            }
            finally
            {
                (client as IDisposable)?.Dispose();
            }
        }
    }
}

/// <summary>Registers what opens API data sources' tables.</summary>
public static class ConnectorTablesExtensions
{
    /// <summary>
    /// Registers <see cref="ConnectorTables"/>. The generated registration of an API data source
    /// calls it (<see cref="Modeling.DatabaseCode"/>).
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="registry">The host's connectors; the <see cref="ConnectorRegistry"/> in the services without it, or the shipped ones.</param>
    public static IServiceCollection AddConnectorTables(this IServiceCollection services, Func<ConnectorRegistry>? registry = null)
    {
        services.TryAddSingleton<ITableClientFactory>(sp => new ConnectorTables(sp,
            registry?.Invoke() ?? sp.GetService<ConnectorRegistry>() ?? ShippedConnectors.Registry()));
        return services;
    }
}
