using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Connectors;
using Gears.Pipelines.Data;

namespace Gears.Search;

/// <summary>The two indexes an environment has in a search engine (Search-Plan SR3).</summary>
public static class SearchIndexKinds
{
    /// <summary>Every searchable model's records.</summary>
    public const string Records = "records";

    /// <summary>The files.</summary>
    public const string Files = "files";
}

/// <summary>
/// The search indexes' names (Search-Plan, "Index names"): an environment's indexes are reached by
/// their aliases, <c>{prefix}-{project}-{environment}-records</c> and <c>-files</c>; each alias
/// points to a physical index named after it and the run that built it, so a rebuild writes a new
/// one and switches the alias with no window of empty results.
/// </summary>
public static class SearchIndexNames
{
    /// <summary>
    /// Which engine an index is on, as its state keeps it (SR6): the kind and the credential
    /// (<c>Elasticsearch:es-prod</c>). Another credential may be another cluster, so it's another engine.
    /// </summary>
    public static string EngineOf(string? kind, string? credential) => $"{kind}:{credential}";

    /// <summary>The alias of an environment's index of a kind, in the lower case engines want.</summary>
    public static string Alias(string? prefix, string? project, string? environment, string kind)
        => string.Join('-', new[] { prefix, project, environment, kind }.Select(Part).Where(p => p.Length > 0));

    /// <summary>A physical index of an alias, for the run that builds it.</summary>
    public static string Physical(string alias, Guid run) => $"{alias}-{run:N}"[..(alias.Length + 13)];

    private static string Part(string? text)
    {
        var builder = new StringBuilder();
        foreach (var c in (text ?? "").Trim().ToLowerInvariant())
            builder.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        return builder.ToString().Trim('_');
    }
}

/// <summary>
/// What the search pipeline sends (Search-Plan SR3): each searchable model's records and the files
/// as documents, and the indexes' fields. A record's values are kept under its model
/// (<c>values.Invoice.Vendor</c>), so two models' fields of one name never clash; its searchable
/// text is also kept together (<c>text</c>), for a search across every model. A file's tags,
/// metadata and links are kept as such, and its file type, by which the File Category grants narrow
/// a search.
/// </summary>
public static class SearchDocuments
{
    /// <summary>The fields every record document has.</summary>
    public static readonly IReadOnlyDictionary<string, SearchFieldKind> RecordFields = new Dictionary<string, SearchFieldKind>
    {
        ["kind"] = SearchFieldKind.Keyword, ["model"] = SearchFieldKind.Keyword, ["id"] = SearchFieldKind.Keyword,
        ["title"] = SearchFieldKind.Text, ["text"] = SearchFieldKind.Text
    };

    /// <summary>The files index's fields.</summary>
    public static readonly SearchMapping FilesMapping = Mapping(new Dictionary<string, SearchFieldKind>
    {
        ["kind"] = SearchFieldKind.Keyword, ["id"] = SearchFieldKind.Keyword, ["title"] = SearchFieldKind.Text, ["text"] = SearchFieldKind.Text,
        ["name"] = SearchFieldKind.Text, ["path"] = SearchFieldKind.Text, ["mimeType"] = SearchFieldKind.Keyword, ["size"] = SearchFieldKind.Integer,
        ["storage"] = SearchFieldKind.Keyword, ["fileType"] = SearchFieldKind.Keyword, ["tags"] = SearchFieldKind.Keyword,
        ["metadata"] = SearchFieldKind.Flattened, ["links.model"] = SearchFieldKind.Keyword, ["links.id"] = SearchFieldKind.Keyword,
        ["links.title"] = SearchFieldKind.Text, ["uploadedAt"] = SearchFieldKind.Date, ["uploadedBy"] = SearchFieldKind.Keyword
    });

    /// <summary>
    /// The models whose records are searchable (decision 4): every stored one but the External Data
    /// Sources', unless the search settings leave it out, and only those named when <paramref name="only"/> names some.
    /// </summary>
    public static IReadOnlyList<GearsModel> Searchable(GearsModels models, GearsDefinitions definitions, IReadOnlyCollection<string>? only = null)
    {
        var external = definitions.DataSources.SelectMany(s => (s.Models ?? []).Append(s.Model)).OfType<Modeling.RecordModel>().Select(m => m.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. models.All.Where(m => !m.IsShape && !external.Contains(m.Name) && definitions.Search.For(m.Name).Searchable != false
                && (only is not { Count: > 0 } || only.Contains(m.Name, StringComparer.OrdinalIgnoreCase)))
            .OrderBy(m => m.Name, StringComparer.Ordinal)];
    }

    /// <summary>The records index's fields: every record's own, then each searchable model's values.</summary>
    public static SearchMapping RecordsMapping(IEnumerable<GearsModel> models)
    {
        var fields = new Dictionary<string, SearchFieldKind>(RecordFields);
        foreach (var model in models)
            foreach (var property in ValueProperties(model))
                fields[$"values.{model.Name}.{property.Name}"] = KindOf(property.Type);
        return Mapping(fields);
    }

    /// <summary>A model's properties that are values: not its relations (a record, a list of them).</summary>
    public static IEnumerable<GearsModelProperty> ValueProperties(GearsModel model)
        => model.Properties.Where(p => !GearsModels.IsRelation(p.Type));

    /// <summary>A model's text fields the search's text matches: its search settings' (as far as they're text), or every text field.</summary>
    public static IReadOnlyList<string> TextFields(GearsModel model, SearchModelSettings settings)
    {
        var text = ValueProperties(model).Where(p => p.Type == typeof(string)).Select(p => p.Name).ToList();
        return settings.Fields is { Count: > 0 } chosen ? [.. text.Where(t => chosen.Contains(t, StringComparer.OrdinalIgnoreCase))] : text;
    }

    /// <summary>
    /// The field a model's records are titled by: its search settings' title, or the one that names
    /// them (Name, Title, Number, Code or Label first, then the first required text, then any text), else Id.
    /// </summary>
    public static string TitleField(GearsModel model, SearchModelSettings settings)
    {
        if (settings.Title is { } title && model.Property(title) is { } chosen)
            return chosen.Name;
        var text = ValueProperties(model).Where(p => p.Type == typeof(string)).ToList();
        string[] preferred = ["Name", "Title", "Number", "Code", "Label"];
        return text.FirstOrDefault(p => preferred.Any(n => p.Name.EndsWith(n, StringComparison.Ordinal)))?.Name
            ?? text.FirstOrDefault(p => p.Required)?.Name
            ?? text.FirstOrDefault()?.Name
            ?? nameof(IRecord.Id);
    }

    /// <summary>A record's document id: <c>{Model}:{id}</c>.</summary>
    public static string RecordId(string model, string id) => $"{model}:{id}";

    /// <summary>A record as its document.</summary>
    public static SearchDocument Record(GearsModel model, object record, SearchModelSettings settings)
    {
        var all = GearsModels.ToJson(model, record);
        var values = new JsonObject();
        foreach (var property in ValueProperties(model))
            values[property.Name] = all[property.Name]?.DeepClone();
        var id = all[nameof(IRecord.Id)]?.ToString() ?? "";
        var title = all[TitleField(model, settings)]?.ToString();
        var text = string.Join(' ', TextFields(model, settings).Select(f => all[f]?.ToString()).Where(v => !string.IsNullOrWhiteSpace(v)));
        return new SearchDocument(RecordId(model.Name, id), new JsonObject
        {
            ["kind"] = "record", ["model"] = model.Name, ["id"] = id, ["title"] = title, ["text"] = text,
            ["values"] = new JsonObject { [model.Name] = values }
        });
    }

    /// <summary>A file's link, as its document keeps it: the record's model, id and title (its id when the record can't be read).</summary>
    public sealed record FileLinkTitle(string Model, string Id, string? Title);

    /// <summary>A file as its document: its name, path, type, tags, metadata, links and when and by whom it came.</summary>
    public static SearchDocument File(FileRecord file, IEnumerable<FileLinkTitle> links)
    {
        var linked = links.ToList();
        var metadata = new JsonObject();
        foreach (var (key, value) in file.Metadata.OrderBy(m => m.Key, StringComparer.Ordinal))
            metadata[key] = value;
        IEnumerable<string?> words = [file.FileName, file.Path, file.FileType, .. file.Tags, .. linked.Select(l => l.Title)];
        var text = string.Join(' ', words.Where(v => !string.IsNullOrWhiteSpace(v)));
        return new SearchDocument(file.Id.ToString(), new JsonObject
        {
            ["kind"] = "file", ["id"] = file.Id.ToString(), ["title"] = file.FileName, ["text"] = text,
            ["name"] = file.FileName, ["path"] = file.Path, ["mimeType"] = file.MimeType, ["size"] = file.Size,
            ["storage"] = string.IsNullOrEmpty(file.Storage) ? null : file.Storage, ["fileType"] = file.FileType,
            ["tags"] = new JsonArray([.. file.Tags.Select(t => (JsonNode?)t)]), ["metadata"] = metadata,
            ["links"] = new JsonArray([.. linked.Select(l => (JsonNode?)new JsonObject { ["model"] = l.Model, ["id"] = l.Id, ["title"] = l.Title ?? l.Id })]),
            ["uploadedAt"] = file.UploadedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O") : null,
            ["uploadedBy"] = file.UploadedBy
        });
    }

    /// <summary>How a property of a type is kept.</summary>
    public static SearchFieldKind KindOf(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string)) return SearchFieldKind.Text;
        if (t == typeof(int) || t == typeof(long) || t == typeof(short)) return SearchFieldKind.Integer;
        if (t == typeof(decimal) || t == typeof(double) || t == typeof(float)) return SearchFieldKind.Decimal;
        if (t == typeof(bool)) return SearchFieldKind.Boolean;
        if (t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(DateOnly)) return SearchFieldKind.Date;
        return SearchFieldKind.Keyword;
    }

    /// <summary>A mapping of fields, with its version: a short hash of them, in order.</summary>
    public static SearchMapping Mapping(IReadOnlyDictionary<string, SearchFieldKind> fields)
    {
        var text = string.Join('\n', fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}={f.Value}"));
        return new SearchMapping(fields, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12]);
    }
}
