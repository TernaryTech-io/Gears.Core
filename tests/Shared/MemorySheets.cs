using Gears.Data.Tables;

namespace Gears.Core.Tests;

/// <summary>A spreadsheet in memory: sheets with their header in row 1, that count how often they're read.</summary>
public sealed class MemorySheets : ITableClient, ITableClientFactory
{
    public Dictionary<string, List<object?[]>> Sheets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Reads { get; private set; }

    public ITableClient Open(string connectionString) => this;

    public Task<IReadOnlyList<TableInfo>> ListAsync(CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<TableInfo>>([.. Sheets.Select(s => new TableInfo(s.Key, s.Value[0].Length))]);

    public Task<TableData> ReadAsync(string table, CancellationToken token = default)
    {
        Reads++;
        var rows = Sheets[table];
        var header = TableSchema.Header(rows[0]);
        return Task.FromResult(new TableData([.. header.Select(h => h.Name)], [.. rows.Skip(1)
            .Select((r, i) => new TableRow(i + 2, header.ToDictionary(h => h.Name, h => r[h.Index], StringComparer.OrdinalIgnoreCase)))]));
    }

    public Task<IReadOnlyList<long>> AppendAsync(string table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken token = default)
    {
        List<long> numbers = [];
        foreach (var row in rows)
        {
            Sheets[table].Add([.. Sheets[table][0].Select(h => row.GetValueOrDefault((string)h!))]);
            numbers.Add(Sheets[table].Count);
        }
        return Task.FromResult<IReadOnlyList<long>>(numbers);
    }

    public Task UpdateAsync(string table, IReadOnlyList<TableRow> rows, CancellationToken token = default)
    {
        foreach (var row in rows)
            foreach (var (column, value) in row.Values)
                Sheets[table][(int)row.Number - 1][Array.IndexOf(Sheets[table][0], column)] = value;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string table, IReadOnlyList<long> rows, CancellationToken token = default)
    {
        foreach (var row in rows.OrderDescending())
            Sheets[table].RemoveAt((int)row - 1);
        return Task.CompletedTask;
    }
}
