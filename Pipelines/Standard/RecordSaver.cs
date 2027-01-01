using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>A record to save, and how: what a record node's settings say.</summary>
/// <param name="Model">The model it's a record of.</param>
/// <param name="Mode">Whether it's created, changed, or whichever its key says.</param>
/// <param name="Match">How a change finds the record.</param>
/// <param name="As">The value the saved record goes in; <c>record</c> when it's empty.</param>
internal sealed record RecordSave(string? Model, ImportMode Mode, ImportMatch Match, string? As)
{
    /// <summary>The record's values, for a new one (true) or one that's there; or why there are none.</summary>
    public required Func<GearsModel, bool, (JsonObject? Values, string? Problem)> Values { get; init; }

    /// <summary>The property that finds the record.</summary>
    public string? KeyProperty { get; init; }

    /// <summary>The key's value, given its property and the record's values; or why there's none.</summary>
    public required Func<GearsModelProperty, JsonObject, (JsonNode? Value, string? Problem)> KeyValue { get; init; }

    /// <summary>
    /// What Create Record and its kin do and Import didn't: the record must meet its model's rules
    /// (a new one all of them, a changed one those of the values set), and an Upsert that finds none by
    /// its key creates one with that key (or, matching on <c>Id</c>, when the Id is empty).
    /// </summary>
    public bool Strict { get; init; }
}

/// <summary>
/// Saves an item's record, for the record nodes. Every save is recorded in lineage: where the
/// item's source record went, so a later run (Find by Lineage) updates that record, and a rerun of
/// a Create updates the record this run made for it rather than making another. A change keeps the
/// record's values before, so a rollback restores them. The saved record (with its Id) goes in a
/// value, and the item points to it from then on. The write starts the environment's Record changed workflows. An
/// Execute step writes nothing: a created record gets a made-up Id.
/// </summary>
internal sealed class RecordSaver(GearsModels models)
{
    public async Task<NodeResult> SaveAsync(NodeContext context, RecordSave save)
    {
        // Where this item's source record was saved before, for Find by Lineage.
        IReadOnlyList<SourceRef> previous = save.Mode != ImportMode.Create && save.Match == ImportMatch.Lineage
            ? await context.PreviousImportsAsync() : [];
        // A rerun: what this run wrote for the source record before, so Create updates it rather than making it twice.
        IReadOnlyList<LineageEntry> earlier = models.DryRun ? [] : await context.EarlierImportsInRunAsync();
        // A database busy with other writers (SQLite's "database is locked", a deadlock) is tried again, a little later.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return Run(context, save, previous, earlier);
            }
            catch (Exception e) when (Transient(e))
            {
                if (attempt == MaxTries)
                    return NodeResult.Failure($"The {save.Model} couldn't be saved: {e.GetBaseException().Message} (tried {MaxTries} times).");
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(50, 150) * attempt), context.Cancellation);
            }
        }
    }

    /// <summary>How many times a save is tried while the database is busy.</summary>
    public const int MaxTries = 8;

    private static bool Transient(Exception e) => e.GetBaseException() is System.Data.Common.DbException { IsTransient: true }
        || e.GetBaseException().Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase);

    private NodeResult Run(NodeContext context, RecordSave save, IReadOnlyList<SourceRef> previous, IReadOnlyList<LineageEntry> earlier)
    {
        if (string.IsNullOrWhiteSpace(save.Model))
            return NodeResult.Failure("Pick the model the record is saved in.");
        if (models.Find(save.Model) is not { } model)
            return NodeResult.Failure($"There's no model {save.Model} in this build.");
        if (model.IsShape)
            return NodeResult.Failure($"{model.Name} is a shape: it isn't stored. Pick a Project Database model.");

        // Its values, a dataset key given by the dataset's value (StatusId "Approved") as its record's key.
        (JsonObject? Values, string? Problem) ValuesFor(bool created)
        {
            var (given, problem) = save.Values(model, created);
            return given is null ? (null, problem) : (models.WithDatasetKeys(model, given), null);
        }

        try
        {
            var (values, problem) = ValuesFor(save.Mode == ImportMode.Create);
            if (values is null)
                return NodeResult.Failure(problem!);

            IRecord? existing = null;
            // For an Upsert by a key that finds none: what the new record's key is.
            (GearsModelProperty Property, JsonNode Value)? newKey = null;
            if (save.Mode == ImportMode.Create)
            {
                if (earlier.LastOrDefault(e => string.Equals(e.TargetType, model.Name, StringComparison.OrdinalIgnoreCase)) is { } wrote)
                    existing = models.Fetch(model, new Key(wrote.TargetId!));
            }
            else if (save.Match == ImportMatch.Lineage)
            {
                if (context.Source is null)
                {
                    if (save.Mode == ImportMode.Update)
                        return NodeResult.Failure($"The item has no source record, so lineage can't find the {model.Name} it was saved as.");
                }
                else
                {
                    var saves = previous.Where(p => string.Equals(p.Type, model.Name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Id)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (saves.Count > 1)
                        return NodeResult.Failure($"{context.Source.Type} {context.Source.Id} was saved as {saves.Count} {model.Name} records before: lineage should find one.");
                    if (saves.Count == 1)
                    {
                        try
                        {
                            existing = models.Fetch(model, new Key(saves[0]));
                        }
                        catch (InvalidOperationException) when (models.DryRun)
                        {
                            ValuePaths.Set(context.State.Values, AsName(save), values.DeepClone());
                            return NodeResult.Success($"Not saved: an Execute step doesn't read the Project Database. A run updates the {model.Name} {saves[0]}.");
                        }
                    }
                    if (existing is null && save.Mode == ImportMode.Update)
                        return NodeResult.Failure(saves.Count == 1
                            ? $"{context.Source.Type} {context.Source.Id} was saved as {model.Name} {saves[0]}, which is gone."
                            : $"{context.Source.Type} {context.Source.Id} hasn't been saved as a {model.Name} before.");
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(save.KeyProperty) || model.Property(save.KeyProperty) is not { } key)
                    return NodeResult.Failure(string.IsNullOrWhiteSpace(save.KeyProperty) ? $"{save.Mode} needs a key: the property that finds the record."
                        : $"{model.Name} has no property {save.KeyProperty}.");
                var (value, wrong) = save.KeyValue(key, values);
                if (wrong is not null)
                    return NodeResult.Failure(wrong);
                var byId = save.Strict && key.Name == nameof(IRecord.Id);
                if (value is null || save.Strict && Shown(value).Trim().Length == 0)
                {
                    // An Upsert with no Id is a new record's; no other key may be left out, or each run would make another.
                    if (!byId || save.Mode == ImportMode.Update)
                        return NodeResult.Failure(save.Strict ? $"The key is empty, so there's no {key.Name} to find the {model.Name} by."
                            : $"The item has no {key.Name} to find the {model.Name} by.");
                }
                else
                {
                    IReadOnlyList<IRecord> matches;
                    try
                    {
                        if (!byId)
                            matches = models.FindBy(model, key.Name, value);
                        else if (Key.TryParse(Shown(value).Trim(), out var id))
                            matches = models.Fetch(model, id) is { } one ? [one] : [];
                        else
                            return NodeResult.Failure($"{Shown(value)} isn't a {model.Name}'s Id. Match on another property to find it by that.");
                    }
                    catch (InvalidOperationException) when (models.DryRun)
                    {
                        // An Execute step has no Project Database to look in.
                        ValuePaths.Set(context.State.Values, AsName(save), values.DeepClone());
                        return NodeResult.Success($"Not saved: an Execute step doesn't read the Project Database. A run {(save.Mode == ImportMode.Update ? "updates" : "updates or creates")} the {model.Name} whose {key.Name} is {Shown(value)}.");
                    }
                    if (matches.Count > 1)
                        return NodeResult.Failure($"{matches.Count} {model.Name} records have {key.Name} {Shown(value)}: the key should find one.");
                    existing = matches.FirstOrDefault();
                    if (existing is null && save.Mode == ImportMode.Update)
                        return NodeResult.Failure($"No {model.Name} has {key.Name} {Shown(value)}.");
                    // The database gives new records their Ids, so one that isn't there can't be made with it: another would be made each time.
                    if (existing is null && byId)
                        return NodeResult.Failure($"No {model.Name} has the Id {Shown(value)}. An Upsert creates a record when the Id is empty; match on another property to create one with its key.");
                    if (existing is null && save.Strict)
                        newKey = (key, value);
                }
            }

            IRecord saved;
            bool created;
            JsonObject? before = null;
            if (existing is null)
            {
                if (save.Mode != ImportMode.Create)
                {
                    (values, problem) = ValuesFor(created: true);
                    if (values is null)
                        return NodeResult.Failure(problem!);
                }
                // The key that found none is the new record's, unless a field gives it another.
                if (newKey is { } given && !values.Any(v => string.Equals(v.Key, given.Property.Name, StringComparison.OrdinalIgnoreCase)))
                    (values = (JsonObject)values.DeepClone())[given.Property.Name] = given.Value.DeepClone();
                var record = (IRecord)models.New(model, values);
                if (save.Strict && Broken(model, record, _ => true) is { } broken)
                    return NodeResult.Failure($"The {model.Name} can't be created: {broken}");
                saved = models.Insert(model, [record])[0];
                created = true;
            }
            else
            {
                // Its values before, kept with the lineage so a rollback can restore them (decision 37).
                before = GearsModels.ToJson(model, existing);
                GearsModels.Set(model, existing, values);
                if (save.Strict && Broken(model, existing, name => values.Any(v => string.Equals(v.Key, name, StringComparison.OrdinalIgnoreCase))) is { } broken)
                    return NodeResult.Failure($"The {model.Name} can't be updated: {broken}");
                saved = models.Update(model, [existing])[0];
                created = false;
            }

            ValuePaths.Set(context.State.Values, AsName(save), GearsModels.ToJson(model, saved));
            var target = new SourceRef(model.Name, saved.Id.ToString());
            // Written earlier in this run (by a try a rerun replaced): what the run first did to it stands, for a rollback.
            var made = created;
            if (earlier.FirstOrDefault(e => string.Equals(e.TargetType, target.Type, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.TargetId, target.Id, StringComparison.OrdinalIgnoreCase)) is { } first)
            {
                made = first.TargetCreated;
                before = first.Before is { } json ? JsonNode.Parse(json) as JsonObject : null;
            }
            // Lineage: where the item's source record went (none for a dry run's made-up record).
            if (!models.DryRun)
                context.RecordImport(target, made, made ? null : before);
            context.HandOff(target);
            return NodeResult.Success(models.DryRun
                ? $"Not saved: an Execute step writes nothing. A run {(created ? "creates" : "updates")} this {model.Name}."
                : $"{(created ? "Created" : "Updated")} {model.Name} {saved.Id}.");
        }
        catch (JsonException e)
        {
            return NodeResult.Failure(e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException && !Transient(e))
        {
            return NodeResult.Failure($"The {model.Name} couldn't be saved: {e.GetBaseException().Message}");
        }
    }

    private static string AsName(RecordSave save) => string.IsNullOrWhiteSpace(save.As) ? "record" : save.As.Trim();

    /// <summary>The rules (the model's own: required, lengths, ranges, patterns) a record's values don't meet, of the properties <paramref name="checks"/> says; null when it meets them.</summary>
    private static string? Broken(GearsModel model, object record, Func<string, bool> checks)
    {
        List<string> problems = [];
        foreach (var property in model.Properties.Where(p => p.Name != nameof(IRecord.Id) && !GearsModels.IsRelation(p.Type) && checks(p.Name)))
        {
            // An empty key is none.
            var value = property.Info.GetValue(record) is var held && held is Key { IsNull: true } ? null : held;
            foreach (var rule in property.Info.GetCustomAttributes(typeof(ValidationAttribute), true).Cast<ValidationAttribute>())
                if (rule.GetValidationResult(value, new ValidationContext(record) { MemberName = property.Name, DisplayName = property.Name }) is { } broken)
                {
                    problems.Add(rule is RequiredAttribute ? $"{property.Name} is required." : broken.ErrorMessage ?? $"{property.Name} doesn't meet its rules.");
                    break;
                }
        }
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    private static string Shown(JsonNode value) => value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
}
