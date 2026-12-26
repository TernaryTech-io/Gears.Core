using System.Collections.Concurrent;
using Gears.Data;
using Gears.Licensing;
using Gears.Modeling;
using Gears.Projects;
using Gears.Records;
using Gears.Views;
using Gears.Workspaces;

namespace Gears.ApiBuilder;

/// <summary>What a User Group may do with a model's records.</summary>
public sealed class ModelGrant
{
    /// <summary>Add records.</summary>
    public bool Create { get; set; }

    /// <summary>Read records (fetch, list, query, related; pages' data).</summary>
    public bool Read { get; set; }

    /// <summary>Change records.</summary>
    public bool Update { get; set; }

    /// <summary>Delete records.</summary>
    public bool Delete { get; set; }

    /// <summary>
    /// Search records (Search-Plan SR1, decision 10); <see langword="null"/> follows
    /// <see cref="Read"/>, so grants made before search search as they read. It needs Read too.
    /// </summary>
    public bool? Search { get; set; }

    /// <summary>Whether it grants searching: <see cref="Search"/>, or <see cref="Read"/> where it isn't set; never without Read.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Searches => Read && (Search ?? true);

    /// <summary>Whether it grants <paramref name="operation"/> (a single one).</summary>
    public bool Allows(ApiOperation operation) => operation switch
    {
        ApiOperation.Create => Create,
        ApiOperation.Read => Read,
        ApiOperation.Update => Update,
        ApiOperation.Delete => Delete,
        ApiOperation.Search => Searches,
        _ => true
    };

    /// <summary>Whether it grants anything.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Any => Create || Read || Update || Delete || Search == true;
}

/// <summary>
/// <c>.gears/model-access.json</c>: the models limited to User Groups or roles, by model name,
/// then group name (or role), with what each may do.
/// </summary>
public sealed class ModelAccessFile
{
    /// <summary>The grants to User Groups, by model name, then group name.</summary>
    public SortedDictionary<string, SortedDictionary<string, ModelGrant>> Models { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The grants to roles (Search-Plan SR1, decision 10), by model name, then role: Viewer or
    /// Editor, as File Category grants name them. A role grant is the role's exactly: a grant to
    /// Viewer doesn't reach Editors. <see langword="null"/> for none, so files without any read as before.
    /// </summary>
    public SortedDictionary<string, SortedDictionary<string, ModelGrant>>? Roles { get; set; }

    /// <summary>Whether any model is limited, to groups or to roles.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Limited => Models.Count > 0 || Roles is { Count: > 0 };
}

/// <summary>
/// Model access per User Group (File-Storage-Plan S6a step 4; decided 2026-11-24): a model with no
/// grants works by roles alone. One with grants is narrowed for anyone below Builder: they need a
/// group granting each operation, and their role must still allow it (a Viewer never writes).
/// Builders and up, and service keys, aren't limited. Groups match by name, case aside, in each
/// environment by its own groups, so the file promotes as it is. Grants can name a role too
/// (Viewer or Editor), for everyone with it (Search-Plan SR1, decision 10), and Search is a fifth
/// operation, which needs Read.
/// </summary>
public static class ModelAccess
{
    /// <summary>The file, beside the API Builder's.</summary>
    public const string Path = ".gears/model-access.json";

    /// <summary>The file's grants; none when it's missing.</summary>
    /// <exception cref="GearsException">It isn't valid JSON (<see cref="GearsError.Validation"/>).</exception>
    public static ModelAccessFile Parse(string? json) => Clean(AppBuilderRules.Parse<ModelAccessFile>(json, Path));

    /// <summary>The file in a working copy.</summary>
    public static ModelAccessFile Read(string root)
    {
        var file = System.IO.Path.Combine(root, Path);
        return Parse(File.Exists(file) ? File.ReadAllText(file) : null);
    }

    /// <summary>The file in a working copy and a stamp of it, as <see cref="ApiSettings.ReadSaved"/>.</summary>
    public static (ModelAccessFile Access, string Stamp) ReadSaved(string root)
    {
        var info = new FileInfo(System.IO.Path.Combine(root, Path));
        return info.Exists ? (Parse(File.ReadAllText(info.FullName)), $"{info.LastWriteTimeUtc.Ticks}:{info.Length}") : (new(), "none");
    }

    /// <summary>Writes the file to a working copy; with no model limited, removes it.</summary>
    public static void Write(string root, ModelAccessFile access)
    {
        var file = System.IO.Path.Combine(root, Path);
        access = Clean(access);
        if (!access.Limited)
        {
            if (File.Exists(file))
                File.Delete(file);
            return;
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, AppBuilderRules.Serialize(access));
    }

    /// <summary>The roles a grant can name: those below Builder, which grants limit.</summary>
    public static readonly IReadOnlyList<ProjectRole> GrantableRoles = [ProjectRole.Viewer, ProjectRole.Editor];

    /// <summary>
    /// The grants without those that grant nothing, or models left with none; a Search that
    /// follows Read isn't kept, and a role is named as the role is (<c>Viewer</c>).
    /// </summary>
    public static ModelAccessFile Clean(ModelAccessFile access)
    {
        static SortedDictionary<string, SortedDictionary<string, ModelGrant>> Kept(SortedDictionary<string, SortedDictionary<string, ModelGrant>> models,
            Func<string, string> name)
        {
            var clean = new SortedDictionary<string, SortedDictionary<string, ModelGrant>>(StringComparer.Ordinal);
            foreach (var (model, grantees) in models)
            {
                var kept = new SortedDictionary<string, ModelGrant>(StringComparer.Ordinal);
                foreach (var (grantee, grant) in grantees)
                    if (grant is { Any: true })
                        kept[name(grantee)] = new ModelGrant
                        {
                            Create = grant.Create, Read = grant.Read, Update = grant.Update, Delete = grant.Delete,
                            // Kept only where it differs from Read: off beside Read, or on without it (which Validate refuses).
                            Search = grant.Search is { } search && search != grant.Read ? search : null
                        };
                if (kept.Count > 0)
                    clean[model] = kept;
            }
            return clean;
        }
        var roles = access.Roles is null ? [] : Kept(access.Roles, r => Enum.TryParse<ProjectRole>(r, ignoreCase: true, out var role) && GrantableRoles.Contains(role) ? role.ToString() : r);
        return new ModelAccessFile { Models = Kept(access.Models, g => g), Roles = roles.Count > 0 ? roles : null };
    }

    /// <summary>
    /// What's wrong with the grants: models there aren't, names that aren't groups' names, roles
    /// a grant can't name, and Search without Read.
    /// </summary>
    /// <param name="models">The models there are (the API Builder's list: models, datasets and External Data Sources' models).</param>
    public static List<string> Validate(ModelAccessFile access, IReadOnlyCollection<string> models)
    {
        List<string> issues = [];
        foreach (var (model, groups) in access.Models)
        {
            if (!models.Contains(model, StringComparer.Ordinal))
                issues.Add($"There's no model {model}.");
            foreach (var group in groups.Keys.Where(g => !GroupService.IsName(g)))
                issues.Add($"{model}'s group \"{group}\" isn't a group's name.");
            foreach (var (group, _) in groups.Where(g => g.Value is { Search: true, Read: false }))
                issues.Add($"{model}: {group} can't Search without Read: searching needs Read too.");
        }
        foreach (var (model, roles) in access.Roles ?? [])
        {
            if (!models.Contains(model, StringComparer.Ordinal))
                issues.Add($"There's no model {model}.");
            foreach (var role in roles.Keys.Where(r => !(Enum.TryParse<ProjectRole>(r, ignoreCase: true, out var named) && GrantableRoles.Contains(named))))
                issues.Add($"{model}'s role \"{role}\" isn't a role a grant can name: Viewer or Editor (Builders and up aren't limited).");
            foreach (var (role, _) in roles.Where(r => r.Value is { Search: true, Read: false }))
                issues.Add($"{model}: every {role} can't Search without Read: searching needs Read too.");
        }
        return [.. issues.Distinct()];
    }

    /// <summary>
    /// Whether someone may do <paramref name="operation"/> (one or more) with <paramref name="model"/>'s
    /// records, as far as grants go: their role is checked beside this. A model with grants (to
    /// groups or roles) needs, for each operation, a grant to one of their groups or to their role.
    /// The model's name matches as routes do, case and '-' or '_' aside.
    /// </summary>
    /// <param name="role">Their role; <see langword="null"/> for a service key, which isn't limited.</param>
    /// <param name="groups">Their User Groups in the environment.</param>
    public static bool Allows(ModelAccessFile access, string model, ApiOperation operation, ProjectRole? role, IReadOnlyCollection<string> groups)
    {
        if (role is null or >= ProjectRole.Builder)
            return true;
        var byGroup = GrantsOf(access, model);
        var byRole = RoleGrantsOf(access, model);
        if (byGroup is not { Count: > 0 } && byRole is not { Count: > 0 })
            return true;
        var named = role.Value.ToString();
        List<ModelGrant> mine =
        [
            .. byGroup?.Where(g => groups.Contains(g.Key, StringComparer.OrdinalIgnoreCase)).Select(g => g.Value) ?? [],
            .. byRole?.Where(r => string.Equals(r.Key, named, StringComparison.OrdinalIgnoreCase)).Select(r => r.Value) ?? []
        ];
        return Enum.GetValues<ApiOperation>().Where(o => o != ApiOperation.None && operation.HasFlag(o)).All(o => mine.Any(g => g.Allows(o)));
    }

    /// <summary>The model's group grants, by the name a route or a query gives.</summary>
    public static IReadOnlyDictionary<string, ModelGrant>? GrantsOf(ModelAccessFile access, string model)
    {
        var name = Normal(model);
        return access.Models.FirstOrDefault(m => Normal(m.Key) == name).Value;
    }

    /// <summary>The model's role grants, by the name a route or a query gives.</summary>
    public static IReadOnlyDictionary<string, ModelGrant>? RoleGrantsOf(ModelAccessFile access, string model)
    {
        var name = Normal(model);
        return access.Roles?.FirstOrDefault(m => Normal(m.Key) == name).Value;
    }

    /// <summary>Moves renamed models' grants to their new names, in a working copy (a model save). Returns whether the file changed.</summary>
    /// <param name="renames">Each renamed model's new name, and the name it had.</param>
    public static bool Rename(string root, IReadOnlyDictionary<string, string>? renames)
    {
        if (renames is null || renames.Count == 0)
            return false;
        var access = Read(root);
        var changed = false;
        foreach (var (name, was) in renames)
        {
            if (access.Models.Remove(was, out var grants))
            {
                access.Models[name] = grants;
                changed = true;
            }
            if (access.Roles is { } roles && roles.Remove(was, out var byRole))
            {
                roles[name] = byRole;
                changed = true;
            }
        }
        if (changed)
            Write(root, access);
        return changed;
    }

    /// <summary>What a save did, for the commit message ("Order: Finance can Read, Update"; "Order: every Viewer can Read").</summary>
    public static List<string> Describe(ModelAccessFile before, ModelAccessFile after)
    {
        // Search is named only where it differs from Read.
        static string Ops(ModelGrant g) => string.Join(", ", new[] { (g.Create, "Create"), (g.Read, "Read"), (g.Update, "Update"), (g.Delete, "Delete") }
            .Where(o => o.Item1).Select(o => o.Item2)) + (g.Read && !g.Searches ? " (not Search)" : "");
        SortedDictionary<string, ModelGrant> Grants(ModelAccessFile file, string model)
        {
            var all = new SortedDictionary<string, ModelGrant>(StringComparer.Ordinal);
            foreach (var (group, grant) in file.Models.GetValueOrDefault(model) ?? [])
                all[group] = grant;
            foreach (var (role, grant) in file.Roles?.GetValueOrDefault(model) ?? [])
                all[$"every {role}"] = grant;
            return all;
        }
        List<string> lines = [];
        foreach (var model in before.Models.Keys.Union(after.Models.Keys).Union(before.Roles?.Keys ?? Enumerable.Empty<string>()).Union(after.Roles?.Keys ?? Enumerable.Empty<string>()).Order(StringComparer.Ordinal))
        {
            var was = Grants(before, model);
            var now = Grants(after, model);
            if (now.Count == 0)
            {
                lines.Add($"{model}: open to every role again");
                continue;
            }
            foreach (var grantee in was.Keys.Union(now.Keys).Order(StringComparer.Ordinal))
            {
                var a = was.GetValueOrDefault(grantee);
                var b = now.GetValueOrDefault(grantee);
                if (b is null)
                    lines.Add($"{model}: {grantee} no longer has access");
                else if (a is null || Ops(a) != Ops(b))
                    lines.Add($"{model}: {grantee} can {Ops(b)}");
            }
        }
        return lines;
    }

    private static string Normal(string name)
    {
        var dot = name.LastIndexOf('.');
        return (dot >= 0 ? name[(dot + 1)..] : name).Replace("-", "").Replace("_", "").ToLowerInvariant();
    }
}

/// <summary>The models' group grants at a commit.</summary>
/// <param name="Commit">The commit they were read at; <see langword="null"/> before the project has a repository.</param>
/// <param name="Models">Every model there is (the API Builder's list), for the Model Builder to offer.</param>
public sealed record ModelAccessState(string? Commit, ModelAccessFile Access, IReadOnlyList<string> Models);

/// <summary>
/// <see cref="ModelAccess"/>'s storage and checks. Like the API Builder's file, a save commits to
/// Development without a build, and environments get it when promoted. Development follows the
/// latest save; another environment its applied commit.
/// </summary>
public sealed class ModelAccessService(ProjectWorkspace workspace, BuildQueue queue, EnvironmentService environments, LicenseService licenses, ModelService models,
    GroupService groups)
{
    private readonly ConcurrentDictionary<(Key Project, EnvironmentSlug Environment), (string Stamp, ModelAccessFile Access)> _read = new();

    /// <summary>The grants at the head of Development.</summary>
    public async Task<ModelAccessState> GetAsync(GearsProject project, CancellationToken token = default)
    {
        var names = Names((await models.ReadAsync(project, token)).Document);
        if (!workspace.Exists(project))
            return new ModelAccessState(null, new(), names);
        using (await queue.LockAsync(project, TimeSpan.FromSeconds(30)))
            return new ModelAccessState(await workspace.HeadAsync(project, token), ModelAccess.Read(workspace.Root(project)), names);
    }

    /// <summary>Saves the grants, all of them.</summary>
    /// <exception cref="GearsException">A model isn't the project's, or a group's name isn't one (<see cref="GearsError.Validation"/>).</exception>
    public async Task<ModelAccessState> SaveAsync(GearsProject project, GearsUser user, ModelAccessFile access, CancellationToken token = default)
    {
        licenses.EnsureWritable();
        if (!workspace.Exists(project))
            throw new GearsException(GearsError.Conflict, "The project has no repository yet. Save its model first.");
        var names = Names((await models.ReadAsync(project, token)).Document);
        var next = ModelAccess.Clean(access);
        if (ModelAccess.Validate(next, names) is { Count: > 0 } issues)
            throw new GearsException(GearsError.Validation, string.Join(" ", issues));
        using (await queue.LockAsync(project, TimeSpan.FromSeconds(30)))
        {
            var root = workspace.Root(project);
            var head = await workspace.HeadAsync(project, token);
            var lines = ModelAccess.Describe(ModelAccess.Read(root), next);
            if (lines.Count == 0)
                return new ModelAccessState(head, next, names);
            ModelAccess.Write(root, next);
            var title = lines.Count == 1 ? $"Model access: {lines[0]}" : "Save the models' access";
            var commit = await workspace.CommitAsync(project, user, lines.Count == 1 ? title : $"{title}\n\n{string.Join("\n", lines.Select(l => $"- {l}"))}", null, token);
            // Like the API Builder's file, it needs no build or database change.
            if (commit != head && environments.Info(project, EnvironmentSlug.Development).AppliedCommit == head)
                environments.MarkApplied(project, EnvironmentSlug.Development, commit);
            return new ModelAccessState(commit, next, names);
        }
    }

    /// <summary>The grants an environment has: Development's latest save, or another's applied commit (none before it's deployed).</summary>
    public async Task<ModelAccessFile> InAsync(GearsProject project, EnvironmentSlug environment, CancellationToken token = default)
    {
        if (environment.IsDevelopment)
        {
            if (!workspace.Exists(project))
                return new();
            var root = workspace.Root(project);
            var stamp = new FileInfo(Path.Combine(root, ModelAccess.Path)) is { Exists: true } info ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "none";
            if (_read.TryGetValue((project.Id, environment), out var cached) && cached.Stamp == stamp)
                return cached.Access;
            var saved = ModelAccess.ReadSaved(root);
            _read[(project.Id, environment)] = (saved.Stamp, saved.Access);
            return saved.Access;
        }
        if (environments.Info(project, environment).AppliedCommit is not { } commit)
            return new();
        if (_read.TryGetValue((project.Id, environment), out var at) && at.Stamp == commit)
            return at.Access;
        var bytes = await workspace.ReadBytesAtAsync(project, commit, ModelAccess.Path, token);
        var access = ModelAccess.Parse(bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes));
        _read[(project.Id, environment)] = (commit, access);
        return access;
    }

    /// <summary>
    /// Refuses <paramref name="operation"/> on any of <paramref name="names"/> unless the caller's
    /// groups in the environment allow it (<see cref="ModelAccess.Allows"/>).
    /// </summary>
    /// <param name="role">The caller's role; <see langword="null"/> for a service key.</param>
    /// <param name="user">The Gears user whose groups count; <see langword="null"/> for none.</param>
    /// <exception cref="GearsException">They aren't allowed (<see cref="GearsError.Forbidden"/>).</exception>
    public async Task EnsureAsync(GearsProject project, EnvironmentSlug environment, IEnumerable<string> names, ApiOperation operation, ProjectRole? role, Key? user,
        CancellationToken token = default)
    {
        if (role is null or >= ProjectRole.Builder)
            return;
        var access = await InAsync(project, environment, token);
        if (!access.Limited)
            return;
        var mine = user is { } id ? groups.GroupsOf(project.Id, environment, id) : [];
        foreach (var name in names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal))
            if (!ModelAccess.Allows(access, name, operation, role, mine))
            {
                var what = string.Join(" or ", Enum.GetValues<ApiOperation>().Where(o => o != ApiOperation.None && operation.HasFlag(o)));
                throw new GearsException(GearsError.Forbidden, $"Your groups and role don't allow {what} on {name} in {environment}.");
            }
    }

    private static List<string> Names(ModelDocument document) => [.. ApiSettings.Endpoints(document, new()).Select(e => e.Model)];
}
