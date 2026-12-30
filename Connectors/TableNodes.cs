using System.Globalization;
using System.Text.Json.Nodes;
using Gears.Data.Tables;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;
using Expr = Gears.Expressions.Expressions;

namespace Gears.Connectors;

/// <summary>
/// What nodes over an API's tables share (a spreadsheet's sheets): reading rows onto the item,
/// adding, changing and deleting them, on any <see cref="ITableClient"/>. A connector's node opens
/// the client, names the table, and calls one of the actions.
/// </summary>
/// <param name="options">How the run is going: an Execute step reads, and changes nothing.</param>
public abstract class TableNode<TSettings>(NodeRunOptions? options) : Node<TSettings> where TSettings : class, new()
{
    /// <summary>The value a row's number goes by on the item, unless a column has that name.</summary>
    public const string RowNumber = "rowNumber";

    // Rows are addressed by number, so this process's writes to one table take turns.
    private static readonly TableReads Turns = new(TimeSpan.Zero);

    /// <summary>Whether it's an Execute step, which changes nothing.</summary>
    protected bool DryRun => options?.DryRun == true;

    /// <summary>What the node does. An exception <see cref="Refused"/> knows becomes the node's failure.</summary>
    protected abstract Task<NodeResult> RunTableAsync(NodeContext context);

    /// <summary>Whether an exception is the service saying no: its message is for people, and trying again won't help.</summary>
    protected abstract bool Refused(Exception e);

    /// <inheritdoc/>
    public sealed override async Task<NodeResult> RunAsync(NodeContext context)
    {
        try
        {
            return await RunTableAsync(context);
        }
        catch (Exception e) when (e is TableActionException or OAuth2Exception or Expressions.ExpressionException || Refused(e))
        {
            return Failure(e.Message);
        }
    }

    /// <summary>A setting's text with its <c>{{ }}</c> worked out for the item.</summary>
    protected static string Render(NodeContext context, string? text)
        => string.IsNullOrWhiteSpace(text) ? "" : ValuePaths.Text(text, Correction.NamesOf(context.State)).Trim();

    /// <summary>
    /// Columns and their values for the item, by column name. What's typed in is what it looks like:
    /// 5 is a number, 007 is text, 2026-03-01 is a date.
    /// </summary>
    protected static Dictionary<string, object?> Values(NodeContext context, IEnumerable<NamedValue> pairs)
    {
        var names = Correction.NamesOf(context.State);
        Dictionary<string, object?> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pairs.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
            values[pair.Name.Trim()] = Expr.Has(pair.Value) ? ToCell(ValuePaths.Evaluate(pair.Value, names)) : Typed(pair.Value);
        return values;
    }

    /// <summary>What a node writes: rows by column name, and whether the node named the columns.</summary>
    /// <param name="Items">The rows.</param>
    /// <param name="Named">
    /// Whether the columns were named in the node, so one the table doesn't have is a mistake. An
    /// item's own values, or a list's, are written to the columns there are.
    /// </param>
    protected sealed record TableRows(List<Dictionary<string, object?>> Items, bool Named)
    {
        /// <summary>The rows with only a table's columns, unless they were named.</summary>
        /// <exception cref="TableActionException">A row has none of the columns.</exception>
        public List<Dictionary<string, object?>> For(string table, TableData data)
        {
            if (data.Columns.Count == 0)
                throw new TableActionException($"{table} has no columns yet: put their names in its header row.");
            if (Named)
                return Items;
            List<Dictionary<string, object?>> rows = [.. Items.Select(r => r.Where(v => Known(data, v.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase))];
            return rows.All(r => r.Count > 0) ? rows
                : throw new TableActionException($"None of the values are columns of {table}. It has {string.Join(", ", data.Columns)}.");
        }
    }

    /// <summary>
    /// The rows a node writes: the list <paramref name="rows"/> gives (one the item holds, such as
    /// another node's rows), or one row of <paramref name="pairs"/>' values, or, with neither, one of
    /// the item's own values.
    /// </summary>
    /// <exception cref="TableActionException"><paramref name="rows"/> isn't a list of objects.</exception>
    protected static TableRows Rows(NodeContext context, string? rows, IReadOnlyList<NamedValue> pairs)
    {
        if (string.IsNullOrWhiteSpace(rows))
            return pairs.Any(p => !string.IsNullOrWhiteSpace(p.Name)) ? new([Values(context, pairs)], true) : new([Row(context.State.Values)], false);
        // A value's name (rows) or an expression ({{ rows }}).
        var given = Expr.Has(rows) ? ValuePaths.Evaluate(rows, Correction.NamesOf(context.State)) : ValuePaths.Get(context.State.Values, rows);
        if (given is not JsonArray list || list.Any(r => r is not JsonObject))
            throw new TableActionException($"Rows needs a list of rows, each with its values by column: {rows} isn't one.");
        return new([.. list.Select(r => Row((JsonObject)r!))], false);
    }

    // The item's own values as a row: what a cell can hold, without the row's number a Get rows put there.
    private static Dictionary<string, object?> Row(JsonObject values)
        => values.Where(v => v.Value is null or JsonValue && !string.Equals(v.Key, RowNumber, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(v => v.Key, v => ToCell(v.Value), StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the rows whose columns have the values in <paramref name="where"/> onto the item.</summary>
    protected static async Task<NodeResult> GetRowsAsync(NodeContext context, ITableClient client, string table, IReadOnlyList<NamedValue> where, int limit, string into)
    {
        var data = await client.ReadAsync(table, context.Cancellation);
        var found = Matching(data, Values(context, where)).ToList();
        var rows = new JsonArray([.. found.Take(Math.Max(1, limit)).Select(r => ToJson(data, r))]);
        context.State.Set(into, rows);
        return Success($"{Count(rows.Count)} from {table}{(found.Count > rows.Count ? $", of {found.Count:N0}" : "")}.");
    }

    /// <summary>Adds rows at the end.</summary>
    protected async Task<NodeResult> AppendAsync(NodeContext context, ITableClient client, string connection, string table, TableRows rows)
    {
        if (rows.Items.Count == 0)
            return Success("There were no rows to add.");
        // Named columns are checked by the client; the others need to know what columns there are.
        var items = rows.Named && !DryRun ? rows.Items : rows.For(table, await client.ReadAsync(table, context.Cancellation));
        if (DryRun)
            return Success($"{Count(items.Count)} would be added to {table} (an Execute step adds nothing).");
        await Turns.WriteAsync(connection, table, () => client.AppendAsync(table, items, context.Cancellation), context.Cancellation);
        return Success($"Added {Count(items.Count)} to {table}.");
    }

    /// <summary>
    /// Changes the rows whose <paramref name="match"/> column has a row's value there; with
    /// <paramref name="append"/>, adds the rows that match none.
    /// </summary>
    protected async Task<NodeResult> UpdateAsync(NodeContext context, ITableClient client, string connection, string table, TableRows written,
        string match, bool append)
    {
        if (match.Length == 0)
            throw new TableActionException("Name the column to match rows by.");
        if (written.Items.Any(r => !r.TryGetValue(match, out var v) || TableSchema.IsEmpty(v)))
            throw new TableActionException($"There's no value for {match}, the column to match rows by.");
        async Task<(int Changed, int Added)> Write()
        {
            var data = await client.ReadAsync(table, context.Cancellation);
            CheckColumns(data, table, [match]);
            var rows = written.For(table, data);
            CheckColumns(data, table, rows.SelectMany(r => r.Keys));
            Dictionary<long, Dictionary<string, object?>> changes = [];
            List<Dictionary<string, object?>> added = [];
            foreach (var row in rows)
            {
                var found = Matching(data, new() { [match] = row[match] }).ToList();
                foreach (var there in found)
                    foreach (var (column, value) in row.Where(v => !string.Equals(v.Key, match, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!changes.TryGetValue(there.Number, out var cells))
                            changes[there.Number] = cells = new(StringComparer.OrdinalIgnoreCase);
                        cells[column] = value;
                    }
                if (found.Count > 0)
                    continue;
                // Two rows with one new value are one row: the later one's values.
                if (added.FirstOrDefault(a => Same(a[match], row[match])) is { } same)
                    foreach (var (column, value) in row)
                        same[column] = value;
                else
                    added.Add(new(row, StringComparer.OrdinalIgnoreCase));
            }
            if (DryRun)
                return (changes.Count, append ? added.Count : 0);
            if (changes.Count > 0)
                await client.UpdateAsync(table, [.. changes.Select(c => new TableRow(c.Key, c.Value))], context.Cancellation);
            if (append && added.Count > 0)
                await client.AppendAsync(table, added, context.Cancellation);
            return (changes.Count, append ? added.Count : 0);
        }
        var (changed, new_) = DryRun ? await Write() : await Turns.WriteAsync(connection, table, Write, context.Cancellation);
        var done = $"{Count(changed)} {(DryRun ? "would be changed" : "changed")}{(append ? $", {new_:N0} {(DryRun ? "would be added" : "added")}" : "")} in {table}";
        return Success(DryRun ? $"{done} (an Execute step changes nothing)." : $"{done}.");
    }

    /// <summary>Deletes the rows whose columns have the values in <paramref name="where"/>, or whose number is <paramref name="number"/>.</summary>
    protected async Task<NodeResult> DeleteAsync(NodeContext context, ITableClient client, string connection, string table, IReadOnlyList<NamedValue> where, string number)
    {
        var match = Values(context, where);
        if (match.Count == 0 && number.Length == 0)
            throw new TableActionException("Say which rows to delete: by a column's value, or by a row's number.");
        long row = 0;
        if (number.Length > 0 && (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out row) || row < 1))
            throw new TableActionException($"{number} isn't a row's number.");
        // An empty value would delete every row without one: more likely the item is missing it than that it's meant.
        if (match.FirstOrDefault(m => TableSchema.IsEmpty(m.Value)).Key is { } empty)
            throw new TableActionException($"There's no value for {empty} to match, so nothing was deleted.");
        async Task<int> Write()
        {
            var data = await client.ReadAsync(table, context.Cancellation);
            List<long> rows = [.. Matching(data, match).Where(r => row == 0 || r.Number == row).Select(r => r.Number)];
            if (rows.Count > 0 && !DryRun)
                await client.DeleteAsync(table, rows, context.Cancellation);
            return rows.Count;
        }
        var count = DryRun ? await Write() : await Turns.WriteAsync(connection, table, Write, context.Cancellation);
        return Success(DryRun ? $"{Count(count)} would be deleted from {table} (an Execute step deletes nothing)." : $"Deleted {Count(count)} from {table}.");
    }

    /// <summary>"1 row", "2 rows".</summary>
    protected static string Count(int rows) => $"{rows:N0} row{(rows == 1 ? "" : "s")}";

    /// <summary>A row as JSON: its values by column, and its number.</summary>
    private static JsonObject ToJson(TableData data, TableRow row)
    {
        var json = new JsonObject();
        foreach (var column in data.Columns)
            json[column] = FromCell(row[column]);
        if (!Known(data, RowNumber))
            json[RowNumber] = row.Number;
        return json;
    }

    private static IEnumerable<TableRow> Matching(TableData data, Dictionary<string, object?> values)
    {
        CheckColumns(data, null, values.Keys);
        return data.Rows.Where(r => values.All(v => Same(r[v.Key], v.Value)));
    }

    private static bool Known(TableData data, string column) => data.Columns.Contains(column, StringComparer.OrdinalIgnoreCase);

    private static void CheckColumns(TableData data, string? table, IEnumerable<string> columns)
    {
        var missing = columns.Where(c => !Known(data, c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (missing.Count > 0)
            throw new TableActionException($"{(table is null ? "The table" : table)} has no column {string.Join(", ", missing)}. It has {string.Join(", ", data.Columns)}.");
    }

    // Compared as people read them: 7 and "7", a date and its ISO text, text ignoring case.
    private static bool Same(object? cell, object? value)
        => string.Equals(TableSchema.IsEmpty(cell) ? "" : TableValues.Text(cell!).Trim(), TableSchema.IsEmpty(value) ? "" : TableValues.Text(value!).Trim(),
            StringComparison.OrdinalIgnoreCase);

    private static object? Typed(string? text)
    {
        var typed = text?.Trim();
        return string.IsNullOrEmpty(typed) ? null
            : bool.TryParse(typed, out var flag) ? flag
            : decimal.TryParse(typed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                && number.ToString(CultureInfo.InvariantCulture) == typed ? number
            : Date(typed) ?? typed;
    }

    // JSON has no dates: one in ISO form is one, so it's written as a date and not as text.
    private static object? Date(string text)
        => text.Length is >= 10 and <= 33 && text[4] == '-' && text[7] == '-' && DateTime.TryParseExact(text,
            ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK", "yyyy-MM-ddTHH:mm:ssK"],
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ? DateTime.SpecifyKind(date, DateTimeKind.Unspecified) : null;

    private static object? ToCell(JsonNode? node) => Expr.FromJson(node) switch
    {
        null => null,
        string text => Date(text) ?? text,
        bool or decimal or double or DateTime => Expr.FromJson(node),
        int or long or float => Convert.ToDecimal(Expr.FromJson(node), CultureInfo.InvariantCulture),
        _ => node!.ToJsonString()
    };

    private static JsonNode? FromCell(object? value) => value switch
    {
        null => null,
        bool flag => flag,
        decimal number => number,
        double number => number,
        int or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        _ => TableValues.Text(value)
    };
}

/// <summary>What a table node's settings ask for can't be done. The message is for people.</summary>
public sealed class TableActionException(string message) : Exception(message);
