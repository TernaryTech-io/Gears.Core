using System.Globalization;
using Gears.Data.Tables;

namespace Gears.Modeling.Import;

/// <summary>
/// Reads an API data source's tables (a spreadsheet's sheets) into models, as
/// <see cref="DatabaseSchemaReader"/> reads a database's. They declare no types or keys, so both
/// are worked out from the rows there are (<see cref="TableSchema"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A model per table, and a property per named column, keeping its name.</item>
/// <item>The key is the table's own id column when it has one whose values are all there and all
/// different; otherwise a <c>RowNumber</c> property holds each row's number.</item>
/// <item>Every other property is optional: anyone can empty a cell.</item>
/// </list>
/// </remarks>
public static class TableSchemaReader
{
    /// <summary>The key property of a table with no id column of its own.</summary>
    public const string RowNumberProperty = "RowNumber";

    /// <summary>The tables there are.</summary>
    /// <exception cref="GearsException">They couldn't be reached.</exception>
    public static async Task<IReadOnlyList<SchemaTable>> TablesAsync(ITableClient client, CancellationToken token = default)
        => [.. (await client.ListAsync(token)).Select(t => new SchemaTable(null, t.Name, false, t.Columns ?? 0, true, t.Comment))];

    /// <summary>Models for the tables named, named apart from <paramref name="taken"/>.</summary>
    /// <exception cref="GearsException">They couldn't be reached, or a table isn't there.</exception>
    public static async Task<ModelParseResult> ModelsAsync(ITableClient client, IReadOnlyList<SchemaTableName> tables, IEnumerable<string>? taken = null,
        CancellationToken token = default)
    {
        if (tables.Count == 0)
            throw new GearsException(GearsError.Validation, "Choose the tables to read.");
        var there = await client.ListAsync(token);
        HashSet<string> names = new(taken ?? [], StringComparer.OrdinalIgnoreCase);
        List<string> warnings = [];
        List<RecordModel> models = [];
        foreach (var wanted in tables.DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var table = Find(there, wanted.Name) ?? throw new GearsException(GearsError.Validation, $"There's no table {wanted.Name}.");
            var data = await client.ReadAsync(table.Name, token);
            if (data.Columns.Count == 0)
            {
                warnings.Add($"{table.Name} has no column names in its header row, so it's left out.");
                continue;
            }
            models.Add(Model(table, data, DatabaseSchemaReader.Unique(ModelImport.ModelName(table.Name, "Table"), names), null, warnings));
        }
        return new ModelParseResult(models, warnings);
    }

    /// <summary>
    /// Check again: the tables read and compared with the models, as
    /// <see cref="DatabaseSchemaReader.Check"/> compares a database's. A model keeps the key it has:
    /// the rows of a moment don't change what its records are told apart by.
    /// </summary>
    /// <exception cref="GearsException">They couldn't be reached.</exception>
    public static async Task<SchemaCheckResult> CheckAsync(ITableClient client, IReadOnlyList<RecordModel> models, CancellationToken token = default)
    {
        var there = await client.ListAsync(token);
        List<ModelChange> changes = [];
        List<string> warnings = [];
        var result = models.Select(DatabaseSchemaReader.Copy).ToList();
        foreach (var model in result)
        {
            if (Find(there, model.StoredName ?? "") is not { } table)
            {
                if (model.Missing)
                    warnings.Add($"{model.Name}: its table {model.StoredName ?? model.Name} is still missing. Remove the model once nothing uses it.");
                else
                    changes.Add(new(ChangeRisk.Risky, model.Name,
                        $"Its table {model.StoredName ?? model.Name} isn't there any more. The model is kept, marked missing, and isn't read; pages and the API that use it need a look, then remove it."));
                model.Missing = true;
                continue;
            }
            if (model.Missing)
            {
                model.Missing = false;
                changes.Add(new(ChangeRisk.Safe, model.Name, $"Its table {table.Name} is back."));
            }
            var data = await client.ReadAsync(table.Name, token);
            var key = model.Properties.FirstOrDefault(p => p.Key is not null)?.StoredName;
            var fresh = Model(table, data, model.Name, key, warnings);
            DatabaseSchemaReader.Merge(model, fresh, table.Name, changes, warnings);
        }
        return new SchemaCheckResult(result, changes, warnings);
    }

    /// <param name="table">The table.</param>
    /// <param name="data">Its rows.</param>
    /// <param name="name">The model's name.</param>
    /// <param name="keyColumn">The key's column when the model has one already; null to work it out.</param>
    /// <param name="warnings">What to tell the Builder.</param>
    private static RecordModel Model(TableInfo table, TableData data, string name, string? keyColumn, List<string> warnings)
    {
        var columns = TableSchema.Describe(data);
        var key = keyColumn is null ? TableSchema.KeyOf(table.Name, columns)
            : columns.FirstOrDefault(c => string.Equals(c.Name, keyColumn, StringComparison.OrdinalIgnoreCase));
        if (keyColumn is not null && key is { Unique: false })
            warnings.Add($"{name}: some rows have no {key.Name}, or the same one as another row. {key.Name} tells the records apart, so those can't be opened or changed.");
        if (data.Rows.Count == 0)
            warnings.Add($"{name}: {table.Name} has no rows yet, so its columns are read as text. Check again once it has some.");

        var model = new RecordModel { Name = name, StoredName = table.Name, Description = string.IsNullOrWhiteSpace(table.Comment) ? null : table.Comment.Trim() };
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);
        if (key is null)
        {
            taken.Add(RowNumberProperty);
            model.Properties.Add(new PropertyModel
            {
                Name = RowNumberProperty, StoredName = TableSchema.RowNumber, StoreType = "row number", Type = PropertyType.Int, Key = 0, Generated = KeyGenerated.Database,
                Label = "Row Number", Description = "The row's place in the table. It changes when rows above it are added or deleted."
            });
        }
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            var property = new PropertyModel
            {
                Name = DatabaseSchemaReader.PropertyName(column.Name, i, name, taken, warnings), StoredName = column.Name,
                Nullable = true, Position = model.Properties.Count
            };
            (property.Type, property.StoreType) = TypeOf(column, data);
            property.Label = ModelImport.Label(column.Name, property.Name);
            if (column == key)
                (property.Key, property.Generated, property.Nullable) = (0, KeyGenerated.None, false);
            model.Properties.Add(property);
        }
        return model;
    }

    private static (PropertyType Type, string Shown) TypeOf(TableColumn column, TableData data) => column.Type switch
    {
        TableValueType.Integer => (data.Rows.Select(r => r[column.Name]).Any(v => !TableSchema.IsEmpty(v)
            && Convert.ToDecimal(v, CultureInfo.InvariantCulture) is < int.MinValue or > int.MaxValue) ? PropertyType.Long : PropertyType.Int, "whole number"),
        TableValueType.Decimal => (PropertyType.Decimal, "number"),
        TableValueType.Boolean => (PropertyType.Bool, "yes/no"),
        TableValueType.Date => (PropertyType.Date, "date"),
        TableValueType.Time => (PropertyType.Time, "time"),
        TableValueType.DateTime => (PropertyType.DateTime, "date and time"),
        _ => (PropertyType.String, "text")
    };

    private static TableInfo? Find(IReadOnlyList<TableInfo> tables, string name)
        => tables.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
}
