using System.Collections.Concurrent;
using Gears.Licensing;
using Gears.Modeling;
using Gears.Projects;
using Gears.Records;
using Gears.Views;
using Gears.Workspaces;

namespace Gears.Search;

/// <summary>A model's search settings, where they differ from the defaults.</summary>
public sealed class SearchModelSettings
{
    /// <summary><see langword="false"/> leaves the model out of search; <see langword="null"/> or <see langword="true"/> keeps it in.</summary>
    public bool? Searchable { get; set; }

    /// <summary>The fields the text matches; <see langword="null"/> for every text field.</summary>
    public List<string>? Fields { get; set; }

    /// <summary>The fields offered as facets (SR2); <see langword="null"/> for none chosen.</summary>
    public List<string>? Facets { get; set; }

    /// <summary>The field a result's title is; <see langword="null"/> for the field that names its records.</summary>
    public string? Title { get; set; }
}

/// <summary><c>.gears/search.json</c>: the models whose search settings aren't the defaults, by name.</summary>
public sealed class SearchSettingsFile
{
    /// <summary>The settings by model name.</summary>
    public SortedDictionary<string, SearchModelSettings> Models { get; set; } = new(StringComparer.Ordinal);

    /// <summary>A model's settings; the defaults for one that isn't here.</summary>
    public SearchModelSettings For(string model) => Models.GetValueOrDefault(model) ?? new();
}

/// <summary>
/// The search settings (Search-Plan, decision 4): every Project Database model is searchable by
/// default, over its text fields, as every one is in the API; <c>.gears/search.json</c> keeps only
/// the models that differ, and is promoted with the environment like <c>.gears/model-access.json</c>.
/// The database search uses them, and the search pipeline's read nodes start from them (decision 11).
/// </summary>
public static class SearchSettings
{
    /// <summary>The file, beside the API Builder's.</summary>
    public const string Path = ".gears/search.json";

    /// <summary>The file's settings; the defaults when it's missing.</summary>
    /// <exception cref="GearsException">It isn't valid JSON (<see cref="GearsError.Validation"/>).</exception>
    public static SearchSettingsFile Parse(string? json) => AppBuilderRules.Parse<SearchSettingsFile>(json, Path);

    /// <summary>The file in a working copy.</summary>
    public static SearchSettingsFile Read(string root)
    {
        var file = System.IO.Path.Combine(root, Path);
        return Parse(File.Exists(file) ? File.ReadAllText(file) : null);
    }

    /// <summary>Writes the file to a working copy; with no models left in it, removes it.</summary>
    public static void Write(string root, SearchSettingsFile settings)
    {
        var file = System.IO.Path.Combine(root, Path);
        if (settings.Models.Count == 0)
        {
            if (File.Exists(file))
                File.Delete(file);
            return;
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, AppBuilderRules.Serialize(settings));
    }

    /// <summary>The settings without what's the default: a model kept in, over every text field, with no facets, titled as its records are named.</summary>
    public static SearchSettingsFile Clean(SearchSettingsFile settings)
    {
        var clean = new SearchSettingsFile();
        foreach (var (model, own) in settings.Models)
        {
            var kept = new SearchModelSettings
            {
                Searchable = own.Searchable == false ? false : null,
                Fields = own.Fields is { Count: > 0 } fields ? [.. fields.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal)] : null,
                Facets = own.Facets is { Count: > 0 } facets ? [.. facets.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal)] : null,
                Title = string.IsNullOrWhiteSpace(own.Title) ? null : own.Title.Trim()
            };
            if (kept.Fields is { Count: 0 })
                kept.Fields = null;
            if (kept.Facets is { Count: 0 })
                kept.Facets = null;
            if (kept.Searchable is not null || kept.Fields is not null || kept.Facets is not null || kept.Title is not null)
                clean.Models[model] = kept;
        }
        return clean;
    }

    /// <summary>
    /// The fields a facet can count (Search-Plan SR5): a model's text, yes or no and whole-number
    /// fields, and its datasets' keys, which count by the datasets' values.
    /// </summary>
    public static List<string> FacetableFields(ModelDocument document, RecordModel model)
        => [.. model.Properties.Where(p => p.Name.Length > 0 && !p.Array && !p.Missing
                && p.Type is PropertyType.String or PropertyType.Bool or PropertyType.Int or PropertyType.Long).Select(p => p.Name),
            .. ModelMapper.ForeignKeysOf(document, model).Where(k => !k.Kept && document.Datasets.Any(d => d.Name == k.Target)).Select(k => k.Name)];

    /// <summary>What's wrong with the settings: models there aren't, and fields a model doesn't have (searchable fields must be text).</summary>
    public static List<string> Validate(SearchSettingsFile settings, ModelDocument document)
    {
        List<string> issues = [];
        foreach (var (name, own) in settings.Models)
        {
            if (document.Models.FirstOrDefault(m => m.Name == name && !m.Embedded) is not { } model)
            {
                issues.Add($"There's no model {name}.");
                continue;
            }
            bool Has(string field) => model.Properties.Any(p => p.Name == field);
            foreach (var field in own.Fields ?? [])
                if (model.Properties.FirstOrDefault(p => p.Name == field) is not { } property)
                    issues.Add($"{name} has no field {field}.");
                else if (property.Type != PropertyType.String || property.Array)
                    issues.Add($"{name}.{field} isn't text: the text a search types matches text fields.");
            var facetable = FacetableFields(document, model);
            foreach (var facet in (own.Facets ?? []).Where(f => !facetable.Contains(f)))
                issues.Add(Has(facet) || ModelMapper.ForeignKeysOf(document, model).Any(k => k.Name == facet)
                    ? $"{name}.{facet} can't be a facet: a facet counts a text, yes or no, or whole number field, or a dataset."
                    : $"{name} has no field {facet} to offer as a facet.");
            if (own.Title is { } title && !Has(title))
                issues.Add($"{name} has no field {title} to title its results.");
        }
        return issues;
    }

    /// <summary>What a save did, for the commit message ("Invoice: left out of search").</summary>
    public static List<string> Describe(SearchSettingsFile before, SearchSettingsFile after)
    {
        static string Of(SearchModelSettings? s) => s is null ? "" : AppBuilderRules.Serialize(s);
        List<string> lines = [];
        foreach (var model in before.Models.Keys.Union(after.Models.Keys).Order(StringComparer.Ordinal))
        {
            var was = before.Models.GetValueOrDefault(model);
            var now = after.Models.GetValueOrDefault(model);
            if (Of(was) == Of(now))
                continue;
            if (now is null)
                lines.Add($"{model}: searched as by default");
            else if (now.Searchable == false)
                lines.Add($"{model}: left out of search");
            else
            {
                List<string> parts = [];
                if (now.Fields is { } fields) parts.Add($"text in {string.Join(", ", fields)}");
                if (now.Title is { } title) parts.Add($"titled by {title}");
                if (now.Facets is { } facets) parts.Add($"facets {string.Join(", ", facets)}");
                lines.Add($"{model}: {(parts.Count > 0 ? string.Join("; ", parts) : "searched as by default")}");
            }
        }
        return lines;
    }

    /// <summary>Moves renamed models' settings to their new names, in a working copy (a model save). Returns whether the file changed.</summary>
    /// <param name="renames">Each renamed model's new name, and the name it had.</param>
    public static bool Rename(string root, IReadOnlyDictionary<string, string>? renames)
    {
        if (renames is null || renames.Count == 0)
            return false;
        var settings = Read(root);
        var changed = false;
        foreach (var (name, was) in renames)
            if (settings.Models.Remove(was, out var saved))
            {
                settings.Models[name] = saved;
                changed = true;
            }
        if (changed)
            Write(root, settings);
        return changed;
    }
}

/// <summary>The search settings at a commit, with what the Model Builder offers for each model.</summary>
/// <param name="Commit">The commit they were read at; <see langword="null"/> before the project has a repository.</param>
/// <param name="Models">Each model a search can name: its text fields (what the text matches by default), and the field that names its records.</param>
public sealed record SearchSettingsState(string? Commit, SearchSettingsFile Settings, IReadOnlyList<SearchSettingsModel> Models);

/// <summary>A model as search settings see it.</summary>
/// <param name="TextFields">Its text fields: the text matches every one, unless the settings choose some.</param>
/// <param name="Fields">Every field it has, for a title or a facet.</param>
/// <param name="DefaultTitle">The field that names its records: a result's title unless the settings choose another.</param>
/// <param name="Facetable">The fields a facet can count (<see cref="SearchSettings.FacetableFields"/>).</param>
public sealed record SearchSettingsModel(string Name, string? Source, IReadOnlyList<string> TextFields, IReadOnlyList<string> Fields, string DefaultTitle,
    IReadOnlyList<string>? Facetable = null);

/// <summary>
/// The search settings an environment has: Development's latest save (its working copy), or
/// another environment's applied commit (none before it's deployed), read once per change. A
/// save commits to Development without a build, as the API Builder's settings do, and the other
/// environments get it when promoted.
/// </summary>
public sealed class SearchSettingsService(ProjectWorkspace workspace, EnvironmentService environments, BuildQueue queue, LicenseService licenses, ModelService models)
{
    /// <summary>The settings at the head of Development, with each model's fields.</summary>
    public async Task<SearchSettingsState> GetAsync(GearsProject project, CancellationToken token = default)
    {
        var document = (await models.ReadAsync(project, token)).Document;
        if (!workspace.Exists(project))
            return new SearchSettingsState(null, new(), Describe(document));
        using (await queue.LockAsync(project, TimeSpan.FromSeconds(30)))
            return new SearchSettingsState(await workspace.HeadAsync(project, token), SearchSettings.Read(workspace.Root(project)), Describe(document));
    }

    /// <summary>Saves the settings, all of them; only what differs from the defaults is kept.</summary>
    /// <exception cref="GearsException">A model or field isn't the project's (<see cref="GearsError.Validation"/>); no repository yet (conflict).</exception>
    public async Task<SearchSettingsState> SaveAsync(GearsProject project, GearsUser user, SearchSettingsFile settings, CancellationToken token = default)
    {
        licenses.EnsureWritable();
        if (!workspace.Exists(project))
            throw new GearsException(GearsError.Conflict, "The project has no repository yet. Save its model first.");
        var document = (await models.ReadAsync(project, token)).Document;
        var next = SearchSettings.Clean(settings);
        if (SearchSettings.Validate(next, document) is { Count: > 0 } issues)
            throw new GearsException(GearsError.Validation, string.Join(" ", issues));
        using (await queue.LockAsync(project, TimeSpan.FromSeconds(30)))
        {
            var root = workspace.Root(project);
            var head = await workspace.HeadAsync(project, token);
            var lines = SearchSettings.Describe(SearchSettings.Read(root), next);
            if (lines.Count == 0)
                return new SearchSettingsState(head, next, Describe(document));
            SearchSettings.Write(root, next);
            var title = lines.Count == 1 ? $"Search: {lines[0]}" : "Save the search settings";
            var commit = await workspace.CommitAsync(project, user, lines.Count == 1 ? title : $"{title}\n\n{string.Join("\n", lines.Select(l => $"- {l}"))}", null, token);
            // Like the API Builder's file, it needs no build or database change.
            if (commit != head && environments.Info(project, EnvironmentSlug.Development).AppliedCommit == head)
                environments.MarkApplied(project, EnvironmentSlug.Development, commit);
            return new SearchSettingsState(commit, next, Describe(document));
        }
    }

    private static List<SearchSettingsModel> Describe(ModelDocument document)
        => [.. document.Models.Where(m => m.Name.Length > 0 && !m.Embedded)
            .OrderBy(m => m.Source is null ? 0 : 1).ThenBy(m => m.Source, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => new SearchSettingsModel(m.Name, m.Source,
                [.. m.Properties.Where(p => p.Name.Length > 0 && p.Type == PropertyType.String && !p.Array && !p.Missing).Select(p => p.Name)],
                [.. m.Properties.Where(p => p.Name.Length > 0 && !p.Array && !p.Missing).Select(p => p.Name)],
                Pages.PageDataService.DisplayOf(m), SearchSettings.FacetableFields(document, m)))];

    private readonly ConcurrentDictionary<(Gears.Data.Key Project, EnvironmentSlug Environment), (string Stamp, SearchSettingsFile Settings)> _read = new();

    /// <summary>The settings in <paramref name="environment"/>.</summary>
    public async Task<SearchSettingsFile> InAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token = default)
    {
        if (environment.IsDevelopment)
        {
            if (!workspace.Exists(project))
                return new();
            var root = workspace.Root(project);
            var info = new FileInfo(System.IO.Path.Combine(root, SearchSettings.Path));
            var stamp = info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "none";
            if (_read.TryGetValue((project.Id, environment), out var cached) && cached.Stamp == stamp)
                return cached.Settings;
            var read = info.Exists ? SearchSettings.Parse(File.ReadAllText(info.FullName)) : new();
            _read[(project.Id, environment)] = (stamp, read);
            return read;
        }
        if (environments.Info(project, environment).AppliedCommit is not { } commit)
            return new();
        if (_read.TryGetValue((project.Id, environment), out var at) && at.Stamp == commit)
            return at.Settings;
        var bytes = await workspace.ReadBytesAtAsync(project, commit, SearchSettings.Path, token);
        var settings = SearchSettings.Parse(bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes));
        _read[(project.Id, environment)] = (commit, settings);
        return settings;
    }
}
