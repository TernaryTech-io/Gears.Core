using System.Collections.Concurrent;
using Gears.Data;

namespace Gears.Search;

/// <summary>What changed, as the search change queue says it.</summary>
public static class SearchChangeKinds
{
    /// <summary>A record of a model.</summary>
    public const string Record = "record";

    /// <summary>A file (one the search pipeline couldn't index the first time: files' changes come from the catalog's events).</summary>
    public const string File = "file";

    /// <summary>A record was made or changed: it's read again and sent.</summary>
    public const string Changed = "changed";

    /// <summary>A record was deleted: it's taken out of the index.</summary>
    public const string Deleted = "deleted";

    /// <summary>A model's records changed and which isn't known (a bulk write, an upsert): every one is read again.</summary>
    public const string Model = "model";
}

/// <summary>A change waiting in the search change queue (Search-Plan SR3).</summary>
/// <param name="Id">Its id in the queue; null for one being added.</param>
/// <param name="Kind"><see cref="SearchChangeKinds.Record"/> or <see cref="SearchChangeKinds.File"/>.</param>
/// <param name="Model">The record's model (empty for a file).</param>
/// <param name="RecordId">The record's (or file's) id; null when it's a whole model's (<see cref="SearchChangeKinds.Model"/>).</param>
/// <param name="Change"><see cref="SearchChangeKinds.Changed"/>, <see cref="SearchChangeKinds.Deleted"/> or <see cref="SearchChangeKinds.Model"/>.</param>
/// <param name="At">When it happened (UTC).</param>
/// <param name="Attempts">How many times it's been taken and failed.</param>
/// <param name="LastError">Why it failed last.</param>
public sealed record SearchChangeEntry(string? Id, string Kind, string Model, string? RecordId, string Change, DateTime At, int Attempts = 0, string? LastError = null)
{
    /// <summary>For one being added: not to be taken before then (a retry's wait); null for at once.</summary>
    public DateTime? NotBefore { get; init; }
}

/// <summary>
/// An index's state, kept beside the queue (Search-Plan SR3): which physical index its alias points
/// to, one being rebuilt, its mapping's version, the files' cursor in the catalog's events, and how
/// the last write went.
/// </summary>
/// <param name="Name">What it's the state of: <c>records</c>, <c>files</c>.</param>
public sealed record SearchStateEntry(string Name)
{
    /// <summary>The physical index the alias points to.</summary>
    public string? Index { get; init; }

    /// <summary>A physical index a rebuild is writing, until its alias is switched to it; changes go to both meanwhile.</summary>
    public string? Rebuilding { get; init; }

    /// <summary>The version of the mapping the index was made with.</summary>
    public string? Mapping { get; init; }

    /// <summary>When it was last rebuilt (UTC).</summary>
    public DateTime? BuiltAt { get; init; }

    /// <summary>For the files: the time of the last catalog event taken (UTC).</summary>
    public DateTime? Cursor { get; init; }

    /// <summary>How many documents it had at its last rebuild.</summary>
    public long? Documents { get; init; }

    /// <summary>Why the last write failed; null when it didn't.</summary>
    public string? LastError { get; init; }

    /// <summary>When it last changed (UTC).</summary>
    public DateTime? UpdatedAt { get; init; }

    /// <summary>
    /// The engine its index is on (<see cref="SearchIndexNames.EngineOf"/>: the kind and the
    /// credential): SR6. Null in a state from before it, which is taken as the engine's now.
    /// </summary>
    public string? Engine { get; init; }
}

/// <summary>
/// The search change queue (Search-Plan SR3), in the environment's Project Database beside the
/// vault: the records' changes since the search index was last written, which the search
/// pipeline's Take changes node takes in batches, by lease, so a change is never lost while the
/// engine is down. Files' changes come from the catalog's events instead; a file that failed is
/// queued here to try again.
/// </summary>
public interface ISearchQueue
{
    /// <summary>Adds changes.</summary>
    void Add(IReadOnlyCollection<SearchChangeEntry> changes);

    /// <summary>Takes up to <paramref name="max"/> changes not leased (or whose lease is over), oldest first, leasing them to <paramref name="by"/> until <paramref name="now"/> plus <paramref name="lease"/>.</summary>
    IReadOnlyList<SearchChangeEntry> Take(int max, TimeSpan lease, string by, DateTime now);

    /// <summary>Removes changes that were indexed.</summary>
    void Done(IReadOnlyCollection<string> ids);

    /// <summary>Puts a change back after it failed, not to be taken before <paramref name="notBefore"/>.</summary>
    void Retry(string id, string error, DateTime notBefore);

    /// <summary>Whether a change could be taken at <paramref name="now"/>.</summary>
    bool HasPending(DateTime now);

    /// <summary>An index's state; null before it has one.</summary>
    SearchStateEntry? State(string name);

    /// <summary>Saves an index's state.</summary>
    void Save(SearchStateEntry state);
}

/// <summary>How long a change waits after it failed: a minute, doubling with each attempt, at most an hour.</summary>
public static class SearchRetry
{
    /// <summary>The wait after <paramref name="attempts"/> failures.</summary>
    public static TimeSpan After(int attempts) => TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Max(0, attempts - 1))));
}

/// <summary>A queued change, as the Project Database keeps it (<c>gears_search_changes</c>).</summary>
public abstract class SearchChangeRecord : RecordBase
{
    public const string TableName = "gears_search_changes";

    public string Kind { get; set; } = SearchChangeKinds.Record;
    public string Model { get; set; } = string.Empty;
    public string? RecordId { get; set; }
    public string Change { get; set; } = SearchChangeKinds.Changed;
    public DateTime At { get; set; }
    public int Attempts { get; set; }
    public DateTime? LeasedUntil { get; set; }
    public string? LeasedBy { get; set; }
    public string? LastError { get; set; }
}

/// <summary>An index's state, as the Project Database keeps it (<c>gears_search_state</c>).</summary>
public abstract class SearchStateRecord : RecordBase
{
    public const string TableName = "gears_search_state";

    public string Name { get; set; } = string.Empty;
    public string? Index { get; set; }
    public string? Rebuilding { get; set; }
    public string? Mapping { get; set; }
    public DateTime? BuiltAt { get; set; }
    public DateTime? Cursor { get; set; }
    public long? Documents { get; set; }
    public string? LastError { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? Engine { get; set; }
}

/// <summary>
/// The search change queue on a data source provider: the Worker's (its vault's provider, with
/// the record classes of its own assembly, as Gears.Data needs them).
/// </summary>
public sealed class ProviderSearchQueue<TCategory, TChange, TState>(IDataSourceProvider<TCategory, Key> provider) : ISearchQueue
    where TCategory : IRecord
    where TChange : SearchChangeRecord, TCategory, new()
    where TState : SearchStateRecord, TCategory, new()
{
    /// <inheritdoc/>
    public void Add(IReadOnlyCollection<SearchChangeEntry> changes)
    {
        if (changes.Count > 0)
            provider.Insert(changes.Select(SearchQueueRows.Row<TChange>).ToList());
    }

    /// <inheritdoc/>
    public IReadOnlyList<SearchChangeEntry> Take(int max, TimeSpan lease, string by, DateTime now)
    {
        var taken = provider.Find<TChange>(q => q.Where(c => c.LeasedUntil == null || c.LeasedUntil < now).OrderBy(c => c.At).Take(max).ToList()).ToList();
        foreach (var change in taken)
        {
            change.LeasedUntil = now + lease;
            change.LeasedBy = by;
        }
        if (taken.Count > 0)
            provider.Update(taken);
        return [.. taken.Select(SearchQueueRows.Entry)];
    }

    /// <inheritdoc/>
    public void Done(IReadOnlyCollection<string> ids)
    {
        var keys = ids.Select(id => Key.TryParse(id, out var key) ? key : null).OfType<Key>().ToList();
        if (keys.Count > 0)
            provider.Delete<TChange>(keys);
    }

    /// <inheritdoc/>
    public void Retry(string id, string error, DateTime notBefore)
    {
        if (!Key.TryParse(id, out var key) || provider.Find<TChange>(q => q.Where(c => c.Id == key).ToList()).FirstOrDefault() is not { } change)
            return;
        change.Attempts++;
        change.LastError = SearchQueueRows.Short(error);
        change.LeasedUntil = notBefore;
        change.LeasedBy = null;
        provider.Update(change);
    }

    /// <inheritdoc/>
    public bool HasPending(DateTime now) => provider.Find<TChange>(q => q.Where(c => c.LeasedUntil == null || c.LeasedUntil < now).Take(1).ToList()).Any();

    /// <inheritdoc/>
    public SearchStateEntry? State(string name)
        => provider.Find<TState>(q => q.Where(s => s.Name == name).ToList()).FirstOrDefault() is { } row ? SearchQueueRows.State(row) : null;

    /// <inheritdoc/>
    public void Save(SearchStateEntry state)
    {
        var row = provider.Find<TState>(q => q.Where(s => s.Name == state.Name).ToList()).FirstOrDefault();
        if (row is null)
            provider.Insert(SearchQueueRows.Write(new TState(), state));
        else
            provider.Update(SearchQueueRows.Write(row, state));
    }
}

/// <summary>The queue's rows and entries, each to the other.</summary>
public static class SearchQueueRows
{
    /// <summary>The longest error kept.</summary>
    public const int MaxError = 1000;

    public static T Row<T>(SearchChangeEntry entry) where T : SearchChangeRecord, new() => new()
    {
        Kind = entry.Kind, Model = entry.Model, RecordId = entry.RecordId, Change = entry.Change,
        At = DateTime.SpecifyKind(entry.At, DateTimeKind.Utc), Attempts = entry.Attempts, LastError = entry.LastError, LeasedUntil = entry.NotBefore
    };

    public static SearchChangeEntry Entry(SearchChangeRecord row)
        => new(row.Id.ToString(), row.Kind, row.Model, row.RecordId, row.Change, DateTime.SpecifyKind(row.At, DateTimeKind.Utc), row.Attempts, row.LastError);

    public static SearchStateEntry State(SearchStateRecord row) => new(row.Name)
    {
        Index = row.Index, Rebuilding = row.Rebuilding, Mapping = row.Mapping, BuiltAt = Utc(row.BuiltAt), Cursor = Utc(row.Cursor),
        Documents = row.Documents, LastError = row.LastError, UpdatedAt = Utc(row.UpdatedAt), Engine = row.Engine
    };

    public static T Write<T>(T row, SearchStateEntry state) where T : SearchStateRecord
    {
        row.Name = state.Name;
        row.Index = state.Index;
        row.Rebuilding = state.Rebuilding;
        row.Mapping = state.Mapping;
        row.BuiltAt = state.BuiltAt;
        row.Cursor = state.Cursor;
        row.Documents = state.Documents;
        row.LastError = state.LastError is { } error ? Short(error) : null;
        row.UpdatedAt = state.UpdatedAt ?? DateTime.UtcNow;
        row.Engine = state.Engine;
        return row;
    }

    public static string Short(string text) => text.Length <= MaxError ? text : text[..MaxError];

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}

/// <summary>The search change queue in memory, for tests.</summary>
public sealed class InMemorySearchQueue : ISearchQueue
{
    private readonly ConcurrentDictionary<string, (SearchChangeEntry Entry, DateTime? LeasedUntil)> _changes = new();
    private readonly ConcurrentDictionary<string, SearchStateEntry> _states = new();
    private int _next;

    /// <summary>Every change in it, leased or not.</summary>
    public IReadOnlyList<SearchChangeEntry> All => [.. _changes.Values.Select(c => c.Entry).OrderBy(e => e.At)];

    /// <inheritdoc/>
    public void Add(IReadOnlyCollection<SearchChangeEntry> changes)
    {
        foreach (var change in changes)
        {
            var id = $"c{Interlocked.Increment(ref _next)}";
            _changes[id] = (change with { Id = id, NotBefore = null }, change.NotBefore);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<SearchChangeEntry> Take(int max, TimeSpan lease, string by, DateTime now)
    {
        lock (_changes)
        {
            var taken = _changes.Values.Where(c => c.LeasedUntil is null || c.LeasedUntil < now).OrderBy(c => c.Entry.At).Take(max).Select(c => c.Entry).ToList();
            foreach (var entry in taken)
                _changes[entry.Id!] = (entry, now + lease);
            return taken;
        }
    }

    /// <inheritdoc/>
    public void Done(IReadOnlyCollection<string> ids)
    {
        foreach (var id in ids)
            _changes.TryRemove(id, out _);
    }

    /// <inheritdoc/>
    public void Retry(string id, string error, DateTime notBefore)
    {
        if (_changes.TryGetValue(id, out var change))
            _changes[id] = (change.Entry with { Attempts = change.Entry.Attempts + 1, LastError = error }, notBefore);
    }

    /// <inheritdoc/>
    public bool HasPending(DateTime now) => _changes.Values.Any(c => c.LeasedUntil is null || c.LeasedUntil < now);

    /// <inheritdoc/>
    public SearchStateEntry? State(string name) => _states.GetValueOrDefault(name);

    /// <inheritdoc/>
    public void Save(SearchStateEntry state) => _states[state.Name] = state with { UpdatedAt = DateTime.UtcNow };
}
