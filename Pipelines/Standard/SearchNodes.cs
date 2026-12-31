using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Gears.Data;
using Gears.Connectors;
using Gears.Pipelines.Data;
using Gears.Search;

namespace Gears.Pipelines.Standard;

/// <summary>
/// The state an item carries through the search pipeline (Search-Plan SR3):
/// <list type="bullet">
/// <item><c>kind</c>: <c>record</c> or <c>file</c>;</item>
/// <item><c>model</c> and <c>id</c>: the record's (only <c>id</c> for a file);</item>
/// <item><c>change</c>: <c>changed</c> or <c>deleted</c>;</item>
/// <item><c>mode</c>: <c>changes</c>, or <c>rebuild</c> for a run that builds the indexes anew;</item>
/// <item><c>attempts</c>: how many times it's been tried before;</item>
/// <item><c>op</c> and <c>document</c>: what the read nodes found: <c>upsert</c> with the document, or <c>remove</c>;</item>
/// <item><c>index</c>: where the index node wrote it (its alias, the physical index, the engine), for Finish rebuild.</item>
/// </list>
/// </summary>
public static class SearchItems
{
    public const string Kind = "kind", Model = "model", Id = "id", Change = "change", Mode = "mode", Attempts = "attempts", Op = "op", Document = "document",
        Index = "index";

    public const string Changes = "changes", Rebuild = "rebuild", Upsert = "upsert", Remove = "remove";

    /// <summary>The output records leave Take search changes by.</summary>
    public const string RecordsOutput = "Records";

    /// <summary>The output files leave Take search changes by.</summary>
    public const string FilesOutput = "Files";

    /// <summary>A record's item.</summary>
    public static WorkState Record(string model, string id, string change, string mode, int attempts = 0) => WorkState.Of(new JsonObject
    {
        [Kind] = SearchChangeKinds.Record, [Model] = model, [Id] = id, [Change] = change, [Mode] = mode, [Attempts] = attempts
    });

    /// <summary>A file's item.</summary>
    public static WorkState File(string id, string mode, int attempts = 0) => WorkState.Of(new JsonObject
    {
        [Kind] = SearchChangeKinds.File, [Id] = id, [Change] = SearchChangeKinds.Changed, [Mode] = mode, [Attempts] = attempts
    });

    public static string? Text(JsonObject values, string name) => values[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static int Number(JsonObject values, string name) => values[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    /// <summary>A model by its class name, or by its API route's name (<c>order-line</c>), as the app's API names it: case and '-' or '_' aside.</summary>
    public static GearsModel? FindModel(GearsModels models, string name)
        => models.Find(name) ?? models.All.FirstOrDefault(m => Normal(m.Name) == Normal(name));

    private static string Normal(string name) => name.Replace("-", "").Replace("_", "").ToLowerInvariant();

    /// <summary>The environment's file store as a data source of its catalog's records; null where there's none.</summary>
    internal static IFileStore? Open(FileStoreFiles? files) => files?.OpenStore();

    internal static IDataSource<IFileStorage, Key> Records(IFileStore store)
        => store as IDataSource<IFileStorage, Key> ?? throw new InvalidOperationException($"{store.GetType().Name} doesn't keep its file records as a data source.");
}

/// <summary>The Search changes trigger's settings.</summary>
public sealed class SearchChangesSettings
{
    [Range(10, 3600)]
    [Display(Name = "Every (seconds)", Description = "How often the Gears server looks for changes; a run starts only when there are some.")]
    public int Seconds { get; set; } = 30;
}

/// <summary>
/// Timers &amp; Triggers: a run of the search pipeline when records or files changed (Search-Plan
/// SR3, decision 12). The Gears server looks every so many seconds, and starts a run in the
/// environment's Worker only when the search change queue has changes or the catalog has new
/// events, and the last run is done.
/// </summary>
[NodeType("Search changes", Key = "SearchChangesTrigger", Category = "Triggers", Kind = NodeKind.Trigger, Usage = NodeUsage.Pipeline,
    Description = "Starts a run of the search pipeline when records or files changed: the server looks every so many seconds.")]
public sealed class SearchChangesTriggerNode : Node<SearchChangesSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => Task.FromResult(Success());
}

/// <summary>What Take search changes takes.</summary>
public enum SearchTakeMode
{
    /// <summary>The changes since the last run: the queue's, and the catalog's new events.</summary>
    Changes,
    /// <summary>Every searchable record and every file, into new indexes that Finish rebuild switches to.</summary>
    Rebuild
}

/// <summary>The Take search changes node's settings.</summary>
public sealed class TakeSearchChangesSettings
{
    [Display(Name = "Take", Description = "The changes since the last run, or everything, to build the indexes anew.")]
    public SearchTakeMode Mode { get; set; } = SearchTakeMode.Changes;

    [Range(10, 10_000)]
    [Display(Name = "At most", Description = "The most changes, and the most file events, one run takes; the rest wait for the next.")]
    public int Batch { get; set; } = 500;
}

/// <summary>
/// Search: takes what the search indexes need (Search-Plan SR3). For changes, the search change
/// queue's records (a whole model's when a write didn't say which: each of its records) and files,
/// and the files the catalog's events name since the last run (the cursor kept with the files'
/// index state); for a rebuild, every searchable record and every file that isn't deleted. Each
/// leaves as an item of its own, records by Records and files by Files. What it takes leaves the
/// queue: the work store keeps the items, and what can't be indexed is queued again.
/// </summary>
[NodeType("Take search changes", Key = "TakeSearchChanges", Category = "Search", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline,
    Description = "Takes the records and files that changed since the last run, or every one for a rebuild: an item each.")]
[Outputs(SearchItems.RecordsOutput, SearchItems.FilesOutput)]
public sealed class TakeSearchChangesNode(ISearchQueue? queue = null, GearsModels? models = null, GearsDefinitions? definitions = null,
    FileStoreFiles? files = null, NodeRunOptions? options = null, TimeProvider? clock = null) : Node<TakeSearchChangesSettings>
{
    /// <summary>
    /// How far behind now the events taken stop: one written a moment late (a long transaction,
    /// another writer's clock) still comes after the cursor. Later than that, the nightly rebuild has it.
    /// </summary>
    public static readonly TimeSpan Lag = TimeSpan.FromSeconds(5);

    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        if (queue is null || models is null || definitions is null)
            return Task.FromResult(Failure("The search change queue can't be reached from here: the search pipeline runs in the Worker."));
        if (options?.DryRun == true)
            return Task.FromResult(Success("Nothing taken: an Execute step takes nothing."));
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        return Task.FromResult(Settings.Mode == SearchTakeMode.Rebuild ? Rebuild(context, now) : Changes(context, now));
    }

    private NodeResult Changes(NodeContext context, DateTime now)
    {
        int records = 0, filesSent = 0;
        var batch = Math.Max(1, Settings.Batch);
        var taken = queue!.Take(batch, TimeSpan.FromMinutes(15), $"run:{context.RunId}", now);
        // Each file once a run, however many changes name it.
        HashSet<string> sent = new(StringComparer.Ordinal);
        void SendFile(string file, int attempts = 0)
        {
            if (!sent.Add(file))
                return;
            context.Emit(SearchItems.File(file, SearchItems.Changes, attempts), SearchItems.FilesOutput);
            filesSent++;
        }
        foreach (var change in taken)
        {
            if (change.Kind == SearchChangeKinds.File && change.RecordId is { } file)
                SendFile(file, change.Attempts);
            else if (change.Change == SearchChangeKinds.Model || change.RecordId is null)
                // A write that didn't say which records: every one of the model's, read again.
                foreach (var id in RecordIds(change.Model))
                {
                    context.Emit(SearchItems.Record(SearchItems.FindModel(models!, change.Model)!.Name, id, SearchChangeKinds.Changed, SearchItems.Changes, change.Attempts), SearchItems.RecordsOutput);
                    records++;
                }
            else
            {
                var name = SearchItems.FindModel(models!, change.Model)?.Name ?? change.Model;
                context.Emit(SearchItems.Record(name, change.RecordId, change.Change, SearchItems.Changes, change.Attempts), SearchItems.RecordsOutput);
                records++;
                // The files linked to it keep its title: they're sent again too.
                foreach (var linked in LinkedFiles(name, change.RecordId))
                    SendFile(linked);
            }
        }
        queue.Done([.. taken.Select(t => t.Id!)]);
        foreach (var file in FileEvents(context, now, batch))
            SendFile(file);
        return Success(records + filesSent == 0 ? "Nothing changed." : $"{records:N0} records and {filesSent:N0} files to index.");
    }

    /// <summary>The files the catalog's events name after the cursor (up to <see cref="Lag"/> ago), which moves on to the last event's time; the first run starts it at now.</summary>
    private List<string> FileEvents(NodeContext context, DateTime now, int batch)
    {
        using var store = SearchItems.Open(files);
        if (store is null)
            return [];
        var state = queue!.State(SearchIndexKinds.Files) ?? new SearchStateEntry(SearchIndexKinds.Files);
        if (state.Cursor is not { } cursor)
        {
            // A pipeline that's new indexes the files by a rebuild; from now on, their changes.
            queue.Save(state with { Cursor = now });
            return [];
        }
        var until = now - Lag;
        var events = SearchItems.Records(store).Query<FileEvent>(q => q.Where(e => e.At > cursor && e.At <= until).OrderBy(e => e.At).Take(batch).ToList()).ToList();
        if (events.Count == 0)
            return [];
        var last = DateTime.SpecifyKind(events.Max(e => e.At), DateTimeKind.Utc);
        if (last > cursor)
            queue.Save(state with { Cursor = last });
        return [.. events.Select(e => e.FileId.ToString()).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The files linked to a record, by id.</summary>
    private List<string> LinkedFiles(string model, string id)
    {
        using var store = SearchItems.Open(files);
        if (store is null)
            return [];
        return [.. SearchItems.Records(store).Query<FileLink>(q => q.Where(l => l.RecordType == model && l.RecordKey == id).ToList())
            .Select(l => l.FileId.ToString()).Distinct(StringComparer.Ordinal)];
    }

    private NodeResult Rebuild(NodeContext context, DateTime now)
    {
        // What's queued is in what a rebuild sends.
        for (var taken = queue!.Take(Settings.Batch, TimeSpan.FromMinutes(15), $"run:{context.RunId}", now); taken.Count > 0;
             taken = queue.Take(Settings.Batch, TimeSpan.FromMinutes(15), $"run:{context.RunId}", now))
            queue.Done([.. taken.Select(t => t.Id!)]);
        var records = 0;
        foreach (var model in SearchDocuments.Searchable(models!, definitions!))
            foreach (var id in RecordIds(model.Name))
            {
                context.Emit(SearchItems.Record(model.Name, id, SearchChangeKinds.Changed, SearchItems.Rebuild), SearchItems.RecordsOutput);
                records++;
            }
        var fileCount = 0;
        using (var store = SearchItems.Open(files))
            if (store is not null)
            {
                var source = SearchItems.Records(store);
                const int page = 1000;
                for (var skip = 0; ; skip += page)
                {
                    var ids = source.Query<FileRecord>(q => q.Where(f => f.DeletedAt == null).OrderBy(f => f.Id).Skip(skip).Take(page).ToList()).Select(f => f.Id.ToString()).ToList();
                    foreach (var id in ids)
                        context.Emit(SearchItems.File(id, SearchItems.Rebuild), SearchItems.FilesOutput);
                    fileCount += ids.Count;
                    if (ids.Count < page)
                        break;
                }
                // Changes from here on are the next runs': the cursor starts at the rebuild.
                var state = queue.State(SearchIndexKinds.Files) ?? new SearchStateEntry(SearchIndexKinds.Files);
                queue.Save(state with { Cursor = now });
            }
        return Success($"Rebuilding: {records:N0} records and {fileCount:N0} files.");
    }

    private IEnumerable<string> RecordIds(string modelName)
    {
        if (SearchItems.FindModel(models!, modelName) is not { IsShape: false } model)
            yield break;
        foreach (var record in models.Query(model))
            if (record is IRecord { Id: { } id } && !id.IsNull)
                yield return id.ToString();
    }
}

/// <summary>The Read records for search node's settings.</summary>
public sealed class ReadRecordsForSearchSettings
{
    [Picks(SettingPicks.Model)]
    [Display(Name = "Models", Description = "Which models' records can be found by search. None ticked: every model the search settings leave searchable. "
        + "A record of a model that isn't ticked is taken out of the index.")]
    public List<string> Models { get; set; } = [];
}

/// <summary>
/// Search: reads a record fresh for its search document (Search-Plan SR3): its values, its title
/// and its searchable text, as the search settings say. One that's gone, deleted, of a model left
/// out of search or not among the node's models is to be taken out of the index instead.
/// </summary>
[NodeType("Read records for search", Key = "ReadRecordsForSearch", Category = "Search", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline,
    Description = "Turns each changed record into its search document (its values, title and text) and passes it on to Index for search. "
        + "A record that's deleted, or of a model that isn't searched, is passed on to be taken out of the index.")]
public sealed class ReadRecordsForSearchNode(GearsModels? models = null, GearsDefinitions? definitions = null) : Node<ReadRecordsForSearchSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        if (models is null || definitions is null)
            return Task.FromResult(Failure("The models can't be reached from here: the search pipeline runs in the Worker."));
        var values = context.State.Values;
        if (SearchItems.Text(values, SearchItems.Kind) != SearchChangeKinds.Record || SearchItems.Text(values, SearchItems.Model) is not { Length: > 0 } name
            || SearchItems.Text(values, SearchItems.Id) is not { Length: > 0 } id)
            return Task.FromResult(Failure("The item isn't a record's: it comes from Take search changes, by Records."));
        var model = SearchDocuments.Searchable(models, definitions, Settings.Models).FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        object? record = null;
        if (model is not null && SearchItems.Text(values, SearchItems.Change) != SearchChangeKinds.Deleted && Key.TryParse(id, out var key))
            record = models.Fetch(model, key);
        if (record is null)
        {
            context.State.Set(SearchItems.Op, SearchItems.Remove);
            context.State.Set(SearchItems.Document, new JsonObject { ["id"] = SearchDocuments.RecordId(model?.Name ?? name, id) });
            return Task.FromResult(Success(model is null ? $"{name} isn't searched: it's taken out." : "Gone: it's taken out."));
        }
        var document = SearchDocuments.Record(model!, record, definitions.Search.For(model!.Name));
        context.State.Set(SearchItems.Op, SearchItems.Upsert);
        context.State.Set(SearchItems.Document, new JsonObject { ["id"] = document.Id, ["fields"] = document.Fields });
        return Task.FromResult(Success(document.Fields["title"]?.ToString()));
    }
}

/// <summary>The Read files for search node's settings.</summary>
public sealed class ReadFilesForSearchSettings
{
    [Picks(SettingPicks.FileType)]
    [Display(Name = "File types", Description = "Which file types' files can be found by search. None ticked: every file, of any type or none. "
        + "A file of a type that isn't ticked is taken out of the index.")]
    public List<string> FileTypes { get; set; } = [];

    [Picks(SettingPicks.Storage)]
    [Display(Name = "Storages", Description = "Which storages' files can be found by search. None ticked: every storage's. "
        + "A file in a storage that isn't ticked is taken out of the index.")]
    public List<string> Storages { get; set; } = [];
}

/// <summary>
/// Search: reads a file fresh for its search document (Search-Plan SR3): its name, path, type,
/// tags, metadata, and the records it's linked to with their titles. One that's purged, deleted,
/// Missing, or not among the node's file types or storages is to be taken out of the index instead.
/// </summary>
[NodeType("Read files for search", Key = "ReadFilesForSearch", Category = "Search", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline,
    Description = "Turns each changed file into its search document (its name, path, type, tags, metadata and linked records) and passes it on to Index for search. "
        + "A file that's deleted, missing, or not among the file types and storages ticked is passed on to be taken out of the index.")]
public sealed class ReadFilesForSearchNode(FileStoreFiles? files = null, GearsModels? models = null, GearsDefinitions? definitions = null) : Node<ReadFilesForSearchSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        using var store = SearchItems.Open(files);
        if (store is null)
            return Task.FromResult(Failure("The file store can't be reached from here: the search pipeline runs in the Worker."));
        var values = context.State.Values;
        if (SearchItems.Text(values, SearchItems.Kind) != SearchChangeKinds.File || SearchItems.Text(values, SearchItems.Id) is not { Length: > 0 } id)
            return Task.FromResult(Failure("The item isn't a file's: it comes from Take search changes, by Files."));
        var source = SearchItems.Records(store);
        var file = Key.TryParse(id, out var key) ? source.Query<FileRecord>(q => q.Where(f => f.Id == key).ToList()).FirstOrDefault() : null;
        string? why = file is null ? "Purged" : file.DeletedAt is not null ? "Deleted" : file.Status.HasFlag(StorageStatus.Missing) ? "Missing"
            : Settings.FileTypes is { Count: > 0 } types && !types.Contains(FileTypeOf(file), StringComparer.OrdinalIgnoreCase) ? "Not among the file types"
            : Settings.Storages is { Count: > 0 } storages && !storages.Contains(file.Storage ?? "", StringComparer.OrdinalIgnoreCase) ? "Not among the storages"
            : null;
        if (why is not null)
        {
            context.State.Set(SearchItems.Op, SearchItems.Remove);
            context.State.Set(SearchItems.Document, new JsonObject { ["id"] = id });
            return Task.FromResult(Success($"{why}: it's taken out."));
        }
        var links = source.Query<FileLink>(q => q.Where(l => l.FileId == key).ToList()).Select(l => new SearchDocuments.FileLinkTitle(l.RecordType, l.RecordKey, TitleOf(l)));
        var document = SearchDocuments.File(file!, links);
        context.State.Set(SearchItems.Op, SearchItems.Upsert);
        context.State.Set(SearchItems.Document, new JsonObject { ["id"] = document.Id, ["fields"] = document.Fields });
        return Task.FromResult(Success(file!.FileName));
    }

    /// <summary>A file's type as the File types setting names it: Unclassified for one with none.</summary>
    private static string FileTypeOf(FileRecord file)
        => string.IsNullOrWhiteSpace(file.FileType) ? DbFileTypeAttribute.Unclassified : file.FileType.Trim();

    /// <summary>A linked record's title, by its model's title field; null when it can't be read.</summary>
    private string? TitleOf(FileLink link)
    {
        if (models?.Find(link.RecordType) is not { IsShape: false } model || !Key.TryParse(link.RecordKey, out var key))
            return null;
        try
        {
            return models.Fetch(model, key) is { } record
                ? GearsModels.ToJson(model, record)[SearchDocuments.TitleField(model, definitions?.Search.For(model.Name) ?? new())]?.ToString()
                : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}

/// <summary>The Index for search node's settings: the engine, as the Gears server also reads them to search (SR4).</summary>
public sealed class IndexForSearchSettings
{
    [Required, Picks(SettingPicks.SearchEngine)]
    [Display(Name = "Engine", Description = "The search engine the records and files are sent to, and searched in. Changing it (and the credential), then rebuilding, moves the environment to the other engine.")]
    public string? Engine { get; set; }

    [Required, Picks(SettingPicks.Credential, Of = nameof(Engine), Kinds = Automation.AutomationTemplates.SearchEngineCredentials)]
    [Display(Name = "Credential", Description = "The Vault credential with the engine's address and how to sign in: each environment's own.")]
    public string? Credential { get; set; }

    [Display(Name = "Index prefix", Description = "What the environment's indexes are named with: {prefix}-{project}-{environment}-records and -files.")]
    public string Prefix { get; set; } = "gears";
}

/// <summary>
/// Search: writes what the read nodes found to the search engine (Search-Plan SR3), a batch at a
/// time: upserts and removals, to the indexes' aliases (made with their fields the first time).
/// In a rebuild, to new indexes named after the run, which Finish rebuild switches the aliases to;
/// meanwhile a change run writes to both. A document the engine refuses fails its item, and so does
/// every item when the engine can't be reached; each is queued again, to be tried after a wait.
/// </summary>
[NodeType("Index for search", Key = "IndexForSearch", Category = "Search", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline, Gather = NodeGather.Batch,
    Description = "Writes the records and files read to the search engine, a batch at a time.")]
public sealed class IndexForSearchNode(ConnectorRegistry? registry = null, ISearchQueue? queue = null, GearsModels? models = null,
    GearsDefinitions? definitions = null, IConfiguration? configuration = null, NodeRunOptions? options = null, TimeProvider? clock = null)
    : SetNode<IndexForSearchSettings>
{
    public override async Task RunAsync(SetContext context)
    {
        if (registry is null || queue is null)
        {
            Fail(context.Items, "The search engine can't be reached from here: the search pipeline runs in the Worker.");
            return;
        }
        if (options?.DryRun == true)
        {
            foreach (var item in context.Items)
                item.Result = NodeResult.Success("Not written: an Execute step writes nothing.");
            return;
        }
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        ISearchEngine engine;
        try
        {
            engine = registry.CreateSearchEngine(Settings.Engine ?? "", null, Settings.Credential, context.Services);
        }
        catch (Exception e) when (e is GearsException or InvalidOperationException)
        {
            Fail(context.Items, e.Message);
            return;
        }
        foreach (var group in context.Items.GroupBy(i => (Kind: SearchItems.Text(i.State.Values, SearchItems.Kind), Mode: SearchItems.Text(i.State.Values, SearchItems.Mode))))
        {
            var kind = group.Key.Kind == SearchChangeKinds.File ? SearchIndexKinds.Files : SearchIndexKinds.Records;
            var items = group.ToList();
            var alias = SearchIndexNames.Alias(Settings.Prefix, configuration?["Gears:Project"], configuration?["Gears:Environment"], kind);
            var mapping = kind == SearchIndexKinds.Files ? SearchDocuments.FilesMapping
                : SearchDocuments.RecordsMapping(models is null || definitions is null ? [] : SearchDocuments.Searchable(models, definitions));
            try
            {
                var targets = await TargetsAsync(engine, kind, alias, mapping, group.Key.Mode == SearchItems.Rebuild, context.RunId,
                    SearchIndexNames.EngineOf(Settings.Engine, Settings.Credential), context.Cancellation);
                List<SearchDocument> upserts = [];
                List<string> removals = [];
                foreach (var item in items)
                {
                    if (item.State.Values[SearchItems.Document] is not JsonObject document || SearchItems.Text(document, "id") is not { Length: > 0 } id)
                    {
                        item.Result = NodeResult.Failure("The item has nothing to index: it comes from Read records for search or Read files for search.");
                        continue;
                    }
                    if (SearchItems.Text(item.State.Values, SearchItems.Op) == SearchItems.Upsert && document["fields"] is JsonObject fields)
                        upserts.Add(new SearchDocument(id, fields));
                    else
                        removals.Add(id);
                }
                Dictionary<string, string> failed = [];
                foreach (var target in targets)
                    foreach (var (id, why) in (await engine.BulkAsync(target, upserts, removals, context.Cancellation)).Failed)
                        failed.TryAdd(id, why);
                foreach (var item in items.Where(i => i.Result.Outcome != NodeOutcome.Failure))
                {
                    var document = (JsonObject)item.State.Values[SearchItems.Document]!;
                    var id = SearchItems.Text(document, "id")!;
                    if (failed.TryGetValue(id, out var why))
                        Requeue(item, why, now);
                    else
                    {
                        // What Finish rebuild needs, and no more: the document's done with.
                        item.State.Set(SearchItems.Document, (JsonNode?)null);
                        item.State.Set(SearchItems.Index, new JsonObject
                        {
                            ["kind"] = kind, ["alias"] = alias, ["target"] = targets[0], ["engine"] = Settings.Engine, ["credential"] = Settings.Credential
                        });
                        item.Result = NodeResult.Success(targets.Count > 1 ? $"Written to {alias} and the index being rebuilt." : $"Written to {targets[0]}.");
                    }
                }
                Save(kind, state => state with { LastError = failed.Count == 0 ? null : $"{failed.Count:N0} documents weren't written: {failed.First().Value}" });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The engine can't be reached, or refused the request: every item waits, queued again.
                foreach (var item in items.Where(i => i.Result.Outcome != NodeOutcome.Failure))
                    Requeue(item, e.Message, now);
                Save(kind, state => state with { LastError = e.Message });
            }
        }
    }

    /// <summary>
    /// Where a batch of a kind goes: a rebuild's to the run's new index (made, and remembered as
    /// being rebuilt); a change's to the alias (made with its first index when there's none), and
    /// to an index being rebuilt too.
    /// </summary>
    /// <remarks>
    /// SR6: when the state says the index was built on another engine (Index for search's Engine or
    /// credential changed), or that it was built and this engine has no alias for it (it's on
    /// another, or was deleted), the changes are written here, but it isn't searched (the
    /// database answers) until a rebuild on this engine is finished.
    /// </remarks>
    private async Task<List<string>> TargetsAsync(ISearchEngine engine, string kind, string alias, SearchMapping mapping, bool rebuild, Guid run,
        string on, CancellationToken token)
    {
        var state = queue!.State(kind) ?? new SearchStateEntry(kind);
        if (rebuild)
        {
            var physical = SearchIndexNames.Physical(alias, run);
            await engine.EnsureIndexAsync(physical, mapping, token);
            if (state.Rebuilding != physical)
                queue.Save(state with { Rebuilding = physical, Mapping = mapping.Version });
            return [physical];
        }
        var elsewhere = state.Engine is { } built && !string.Equals(built, on, StringComparison.Ordinal);
        string? first = null;
        if ((await engine.AliasTargetsAsync(alias, token)).Count == 0)
        {
            // The first write here: the alias's first index, named after this run.
            first = SearchIndexNames.Physical(alias, run);
            await engine.EnsureIndexAsync(first, mapping, token);
            await engine.SwitchAliasAsync(alias, first, token);
        }
        if (first is not null || elsewhere)
        {
            // Never built anywhere: this first index is it. Built before, elsewhere: not until a rebuild here.
            var fresh = first is not null && state.Index is null && state.Engine is null;
            // A rebuild going on here keeps its index; one on the other engine is forgotten.
            var rebuilding = state.Rebuilding is { } r && (await engine.IndexesAsync(r, token)).Contains(r, StringComparer.Ordinal) ? r : null;
            state = state with
            {
                Index = fresh ? first : null, Engine = on, Mapping = mapping.Version, BuiltAt = fresh ? DateTime.UtcNow : null,
                Documents = fresh ? state.Documents : null, Rebuilding = rebuilding
            };
            queue.Save(state);
        }
        else if (state.Engine is null)
        {
            queue.Save(state = state with { Engine = on });
        }
        return state.Rebuilding is { } going ? [alias, going] : [alias];
    }

    private void Requeue(SetItem item, string why, DateTime now)
    {
        var values = item.State.Values;
        var attempts = SearchItems.Number(values, SearchItems.Attempts) + 1;
        var file = SearchItems.Text(values, SearchItems.Kind) == SearchChangeKinds.File;
        var id = SearchItems.Text(values, SearchItems.Id);
        // A rebuild's too: what it missed is written once its alias is switched.
        if (id is not null)
            queue!.Add([new SearchChangeEntry(null, file ? SearchChangeKinds.File : SearchChangeKinds.Record, file ? "" : SearchItems.Text(values, SearchItems.Model) ?? "",
                id, SearchItems.Text(values, SearchItems.Change) ?? SearchChangeKinds.Changed, now, attempts, SearchQueueRows.Short(why))
            { NotBefore = now + SearchRetry.After(attempts) }]);
        item.Result = NodeResult.Failure($"Not written: {why} It's tried again in {SearchRetry.After(attempts).TotalMinutes:0} minutes.");
    }

    private void Save(string kind, Func<SearchStateEntry, SearchStateEntry> change)
        => queue!.Save(change(queue.State(kind) ?? new SearchStateEntry(kind)));

    private static void Fail(IEnumerable<SetItem> items, string why)
    {
        foreach (var item in items)
            item.Result = NodeResult.Failure(why);
    }
}

/// <summary>
/// Search: once a rebuild's every item is written (a barrier), points each index's alias at the
/// index the rebuild wrote, in one step, and removes the indexes the alias pointed to before
/// (Search-Plan SR3). Changes from then on go to the new index alone. A change run's items go on
/// as they came.
/// </summary>
[NodeType("Finish rebuild", Key = "FinishSearchRebuild", Category = "Search", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline, Gather = NodeGather.Run,
    Description = "After a rebuild's last write, switches the search indexes to the ones it built, and removes the old ones.")]
public sealed class FinishSearchRebuildNode(ConnectorRegistry? registry = null, ISearchQueue? queue = null, NodeRunOptions? options = null) : SetNode<NoSettings>
{
    public override async Task RunAsync(SetContext context)
    {
        var rebuilt = context.Items
            .Where(i => SearchItems.Text(i.State.Values, SearchItems.Mode) == SearchItems.Rebuild && i.State.Values[SearchItems.Index] is JsonObject)
            .GroupBy(i => ((JsonObject)i.State.Values[SearchItems.Index]!).ToJsonString())
            .ToList();
        if (rebuilt.Count == 0 || options?.DryRun == true)
            return;
        if (registry is null || queue is null)
        {
            foreach (var item in rebuilt.SelectMany(g => g))
                item.Result = NodeResult.Failure("The search engine can't be reached from here: the search pipeline runs in the Worker.");
            return;
        }
        foreach (var group in rebuilt)
        {
            var index = (JsonObject)group.First().State.Values[SearchItems.Index]!;
            string kind = SearchItems.Text(index, "kind")!, alias = SearchItems.Text(index, "alias")!, target = SearchItems.Text(index, "target")!;
            try
            {
                var engine = registry.CreateSearchEngine(SearchItems.Text(index, "engine") ?? "", null, SearchItems.Text(index, "credential"), context.Services);
                var before = await engine.AliasTargetsAsync(alias, context.Cancellation);
                await engine.SwitchAliasAsync(alias, target, context.Cancellation);
                // The indexes it pointed to before, and any other an earlier rebuild left behind.
                foreach (var old in (await engine.IndexesAsync($"{alias}-", context.Cancellation)).Concat(before).Distinct().Where(i => i != target))
                    await engine.DeleteIndexAsync(old, context.Cancellation);
                var state = queue.State(kind) ?? new SearchStateEntry(kind);
                queue.Save(state with
                {
                    Index = target, Rebuilding = null, BuiltAt = DateTime.UtcNow, Documents = await engine.CountAsync(alias, context.Cancellation), LastError = null,
                    Engine = SearchIndexNames.EngineOf(SearchItems.Text(index, "engine"), SearchItems.Text(index, "credential"))
                });
                foreach (var item in group)
                    item.Result = NodeResult.Success($"{alias} is {target} now.");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                foreach (var item in group)
                    item.Result = NodeResult.Failure($"{alias} couldn't be switched to {target}: {e.Message}");
            }
        }
    }
}
