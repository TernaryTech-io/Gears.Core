using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Data.Query;
using Gears.Expressions;
using Gears.Pipelines.Data;
using Gears.Querying;
using Gears.Search;

namespace Gears.Pipelines.Standard;

/// <summary>A criterion of a file search, as the search form writes it: its values may be <c>{{ }}</c> on the item.</summary>
public sealed class FileSearchCriterion
{
    /// <summary>The field: <c>FileName</c>, <c>Tags</c>, <c>Metadata</c>; for a linked record, one of its model's.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>The comparison.</summary>
    public FilterOperator Operator { get; set; }

    /// <summary>The value, for a comparison with one.</summary>
    public string? Value { get; set; }

    /// <summary>The values, for between (two), is any of and is none of.</summary>
    public List<string>? Values { get; set; }

    /// <summary>For <c>Metadata</c>: the property compared.</summary>
    public string? Property { get; set; }
}

/// <summary>Files linked to a record of a model that meets some criteria.</summary>
public sealed class FileSearchLink
{
    /// <summary>The record's model.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>What the record must meet; none for any record.</summary>
    public List<FileSearchCriterion> Criteria { get; set; } = [];
}

/// <summary>The order a file search's results come in.</summary>
public sealed class FileSearchSort
{
    /// <summary>The field.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>Whether the highest, or the latest, comes first.</summary>
    public bool Descending { get; set; }
}

/// <summary>What a file search looks for: the search form, as it's filled in.</summary>
public sealed class FileSearchForm
{
    /// <summary>Words each file must have in its name, path, type or tags.</summary>
    public string? Text { get; set; }

    /// <summary>What each file must meet: all of them.</summary>
    public List<FileSearchCriterion> Criteria { get; set; } = [];

    /// <summary>The records each file must be linked to.</summary>
    public List<FileSearchLink> Linked { get; set; } = [];

    /// <summary>The order; the best matches first (with a search engine) when there's none.</summary>
    public FileSearchSort? Sort { get; set; }
}

/// <summary>The File search node's settings.</summary>
public sealed class FileSearchSettings
{
    [Picks(SettingPicks.FileSearch)]
    [Display(Name = "Search", Description = """What to find, as the File Explorer's search has it. As JSON: { "text": "words", "criteria": [{ "field": "FileName", "operator": "Contains", "value": "{{ body.number }}" }], "linked": [{ "model": "Customer", "criteria": [] }], "sort": { "field": "UploadedAt", "descending": true } }. The fields are FileName, FileType, Tags, Metadata (with its "property"), MimeType, Size, Path, Storage, UploadedAt and UploadedBy; Between, In and NotIn take "values", a list. A blank value fails the step.""")]
    public FileSearchForm Search { get; set; } = new();

    [Display(Name = "Most files", Description = "The most files in the results, up to 1,000.")]
    public int Limit { get; set; } = FileSearchNode.DefaultLimit;

    [Display(Name = "Keep the incoming values", Description = "Adds count and results to the item's values. Turned off, the item has only those two.")]
    public bool KeepOthers { get; set; }

    [Display(Name = "Send each file on", Description = "Also sends each file found out of Files as an item of its own, as List files does, for the steps that move, copy or change files.")]
    public bool EachFile { get; set; }
}

/// <summary>
/// Storage: searches the files as the File Explorer does (<see cref="IGearsFileSearch"/>: the
/// environment's search engine first, then the database), with values worked out on the item, and
/// gives the list of what it found: <c>count</c>, and <c>results</c> with each file's id, name,
/// size, storage and MIME type. Never a file's content: Get file finds one by its id. A value
/// that's blank fails the step, as leaving its criterion out would find files it was meant to keep out.
/// With Send each file on, each file also leaves by Files as an item of its own. In a pipeline the
/// Worker searches (<see cref="WorkerFileSearch"/>).
/// </summary>
[NodeType("File search", Key = "FileSearch", Category = "Storage", Kind = NodeKind.Core,
    Description = "Searches the files as the File Explorer does, and gives the list of those found: count, and results with each one's id, name, size, storage and mimeType. It finds files of every category, whoever started the run.")]
[Outputs(FilesOutput)]
public sealed class FileSearchNode(IGearsFileSearch? search = null, IGearsStorages? storages = null) : Node<FileSearchSettings>
{
    /// <summary>The output each file's own item leaves by, as List files'.</summary>
    public const string FilesOutput = ListFilesNode.FilesOutput;

    /// <summary>The most files in the results when the setting isn't changed.</summary>
    public const int DefaultLimit = 100;

    /// <summary>The most files the setting can ask for: what the database search checks some criteria on.</summary>
    public const int MaxLimit = QueryRunner.MaxRows;

    /// <summary>A value that can't be searched by, and why.</summary>
    private sealed class ValueException(string message) : Exception(message);

    public override async Task<NodeResult> RunAsync(NodeContext context)
    {
        // The Gears server's search (a workflow, an Execute step), or the Worker's own.
        if ((search ?? WorkerFileSearch.In(context.Services)) is not { } files)
            return Failure("The files can't be searched from here.");
        if (Settings.Limit is < 1 or > MaxLimit)
            return Failure($"Most files is 1 to {MaxLimit:N0}.");
        var names = Correction.NamesOf(context.State);
        string? text;
        SearchTarget target;
        try
        {
            text = TextOf(names);
            target = new SearchTarget(QuerySchema.FilesSource, Filter(Settings.Search.Criteria, null, names),
                [.. Settings.Search.Linked.Select(l => new SearchLink(l.Model, Filter(l.Criteria, l.Model, names)))],
                Settings.Search.Sort is { Field.Length: > 0 } sort ? [new QuerySort(sort.Field, sort.Descending)] : null);
        }
        catch (ValueException e)
        {
            return Failure(e.Message);
        }
        if (text is null && target.Filter is null && target.Linked!.Count == 0)
            return Failure("There's nothing to search for: give it text, or a criterion.");

        try
        {
            // All at once: pages of equal matches come in no certain order, so one read after another could miss some.
            var result = await files.SearchAsync(new SearchRequest(text, [target], 0, Settings.Limit), context.Cancellation);
            var found = result.Groups[0];
            if (found.Kind != SearchKinds.Files)
                return Failure("The project has a model named Files, so its files can't be searched.");
            if (Settings.EachFile && await SendAsync(found.Hits, context) is { } problem)
                return Failure(problem);
            if (!Settings.KeepOthers)
            {
                context.State.Values.Clear();
                context.State.Shape = null;
            }
            ValuePaths.Set(context.State.Values, "count", found.Hits.Count);
            ValuePaths.Set(context.State.Values, "results", new JsonArray([.. found.Hits.Select(Result)]));
            return Success(Said(result, found));
        }
        catch (Exception e) when (e is GearsException or FileStorageException)
        {
            return Failure(e.Message);
        }
    }

    /// <summary>Sends each file found on as List files does, read from the catalog; one deleted since is left out. Why it can't, or null.</summary>
    private async Task<string?> SendAsync(IReadOnlyList<SearchHit> hits, NodeContext context)
    {
        if (hits.Count == 0)
            return null;
        var (opened, problem) = await StorageItems.OpenAsync(storages, null, context);
        if (opened is null)
            return problem;
        Dictionary<string, string?> folders = [];
        List<JsonObject> found = [];
        foreach (var hit in hits)
        {
            if (!Key.TryParse(hit.Id, out var key) || await opened.Catalog.GetFileAsync(key, context.Cancellation) is not { IsDeleted: false } file)
                continue;
            var parent = file.ParentFolderId?.ToString() ?? "";
            if (!folders.TryGetValue(parent, out var folder))
                folders[parent] = folder = await FileItems.PathOfAsync(opened.Catalog, file.ParentFolderId, context.Cancellation);
            found.Add(new JsonObject { ["file"] = FileItems.Write(file, folder) });
        }
        foreach (var item in found)
            context.Emit(WorkState.Of(item), FilesOutput);
        return null;
    }

    /// <summary>What the step says: how many, what answered, and whether there are more.</summary>
    private string Said(SearchResult result, SearchGroup found)
    {
        var count = found.Hits.Count;
        List<string> said = [$"{(count == 1 ? "1 file" : $"{count:N0} files")} found by {(result.Provider == "Database" ? "the database search" : result.Provider)}."];
        if (found.Total > count)
            said.Add($"{found.Total:N0} match: Most files is {Settings.Limit:N0}.");
        if (found.Truncated)
            said.Add($"There may be more: only the first {QueryRunner.MaxRows:N0} files that might match were checked.");
        if (result.Notice is { } notice)
            said.Add(notice);
        return string.Join(' ', said);
    }

    private static JsonObject Result(SearchHit hit)
    {
        JsonNode? Value(string field) => hit.Values.GetValueOrDefault(field) is { } value ? JsonSerializer.SerializeToNode(value) : null;
        return new JsonObject
        {
            ["id"] = hit.Id,
            ["name"] = Value(nameof(FileRecord.FileName)),
            ["size"] = Value(nameof(FileRecord.Size)),
            ["storage"] = FileItems.ShownName(hit.Values.GetValueOrDefault(nameof(FileRecord.Storage))?.ToString()),
            ["mimeType"] = Value(nameof(FileRecord.MimeType))
        };
    }

    // ---- The form's values, worked out on the item ----

    private string? TextOf(Func<string, object?> names)
    {
        if (string.IsNullOrWhiteSpace(Settings.Search.Text))
            return null;
        var values = Evaluate("Any text", Settings.Search.Text, names, list: false);
        return values[0];
    }

    /// <summary>The criteria as the search's filter, all of them; null for none.</summary>
    private static FilterGroup? Filter(List<FileSearchCriterion> criteria, string? model, Func<string, object?> names)
        => criteria.Count == 0 ? null : new FilterGroup { Logic = FilterLogic.And, Children = [.. criteria.Select(c => (FilterNode)Condition(c, model, names))] };

    private static FilterCondition Condition(FileSearchCriterion criterion, string? model, Func<string, object?> names)
    {
        var field = criterion.Field;
        var label = model is null ? LabelOf(field) : $"{model}'s {field}";
        if (string.IsNullOrWhiteSpace(field))
            throw new ValueException("A criterion has no field.");
        if (model is null && field == FileCriteria.Metadata)
        {
            if (string.IsNullOrWhiteSpace(criterion.Property))
                throw new ValueException("The Metadata criterion names no property.");
            field = FileCriteria.MetadataPrefix + criterion.Property.Trim();
            label = $"Metadata's {criterion.Property.Trim()}";
        }
        var condition = new FilterCondition { Field = field, Operator = criterion.Operator };
        switch (criterion.Operator)
        {
            case FilterOperator.IsEmpty or FilterOperator.IsNotEmpty:
                break;
            case FilterOperator.In or FilterOperator.NotIn:
                condition.Values = [.. (criterion.Values ?? []).SelectMany(v => Evaluate(label, v, names, list: true))];
                if (condition.Values.Count == 0)
                    throw Blank(label);
                break;
            case FilterOperator.Between:
                if (criterion.Values is not [var from, var to])
                    throw Blank(label);
                condition.Values = [.. Evaluate(label, from, names, list: false), .. Evaluate(label, to, names, list: false)];
                break;
            default:
                condition.Value = Evaluate(label, criterion.Value, names, list: false)[0];
                break;
        }
        return condition;
    }

    /// <summary>A value worked out on the item: one, or each of a list's when the comparison takes several. None is blank.</summary>
    private static List<string> Evaluate(string label, string? text, Func<string, object?> names, bool list)
    {
        JsonNode? value;
        try
        {
            value = ValuePaths.Evaluate(text, names);
        }
        catch (ExpressionException e)
        {
            throw new ValueException($"{label}'s value doesn't read: {e.Message}");
        }
        if (value is JsonArray && !list)
            throw new ValueException($"{label}'s value is a list: compare it with is any of.");
        var several = value is JsonArray items ? items.ToList() : [value];
        if (several.Any(v => v is JsonObject or JsonArray))
            throw new ValueException($"{label}'s value is an object, not a value to compare with.");
        List<string> values = [.. several.Select(v => Expressions.Expressions.Display(Expressions.Expressions.FromJson(v)).Trim())];
        return values.Count > 0 && values.All(v => v.Length > 0) ? values : throw Blank(label);
    }

    private static ValueException Blank(string label)
        => new($"{label} has no value to search by, so nothing was searched. Give it one, or remove it.");

    /// <summary>A field as the search form calls it.</summary>
    private static string LabelOf(string field) => field switch
    {
        nameof(FileRecord.FileName) => "Name",
        nameof(FileRecord.FileType) => "File type",
        nameof(FileRecord.MimeType) => "Content type",
        nameof(FileRecord.UploadedAt) => "Uploaded",
        nameof(FileRecord.UploadedBy) => "Uploaded by",
        _ => field
    };
}
