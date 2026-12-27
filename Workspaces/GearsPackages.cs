using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gears.Workspaces;

/// <summary>
/// The version of each Gears package generated projects get. The packages are released on their own,
/// so each has its own version: the one the <c>gears-solution</c> template names (they're released
/// and tested together with it), or the one this Gears.Core has itself when that's later. A project
/// can't use an earlier one than its Gears.Core needs (NU1605).
/// </summary>
public sealed partial class GearsPackages
{
    /// <summary>The engine's package, this one.</summary>
    public const string Core = "Gears.Core";

    /// <summary>The framework's package: the data and code libraries.</summary>
    public const string Framework = "Gears.Framework";

    /// <summary>What the project file stamps the packages this Gears.Core was built with under, before the package's id.</summary>
    private const string MetadataPrefix = "GearsPackage:";

    /// <summary>The template's token for its <c>gearsDataVersion</c> parameter.</summary>
    private const string VersionToken = "GEARS_DATA_VERSION";

    private static readonly Dictionary<string, string> BuiltWith = Built();

    private readonly string? _every;
    private readonly Dictionary<string, string> _versions;

    private GearsPackages(string? every, Dictionary<string, string> versions)
    {
        _every = every;
        _versions = versions;
    }

    /// <summary>Every package at <paramref name="version"/>: a feed packed from source at one version.</summary>
    public static GearsPackages At(string version) => new(version, []);

    /// <summary>The versions for the templates in <paramref name="templatesPath"/>; without a solution template there, the ones this Gears.Core has.</summary>
    public static GearsPackages Of(string templatesPath)
    {
        var versions = new Dictionary<string, string>(BuiltWith, StringComparer.OrdinalIgnoreCase);
        var template = Path.Combine(templatesPath, "gears-solution");
        var props = Path.Combine(template, "Directory.Packages.props");
        if (File.Exists(props))
        {
            var given = DefaultVersion(Path.Combine(template, ".template.config", "template.json"));
            foreach (var (id, written) in Pins(File.ReadAllText(props)))
            {
                var version = written == VersionToken ? given : written;
                if (version is not null && (!versions.TryGetValue(id, out var built) || Sharing.PackageFeeds.Compare(version, built) > 0))
                    versions[id] = version;
            }
        }
        return new(null, versions);
    }

    /// <summary>The version of package <paramref name="id"/>, or <see langword="null"/> for one Gears doesn't put in projects.</summary>
    public string? Find(string id) => _every ?? _versions.GetValueOrDefault(id);

    /// <summary>The version of package <paramref name="id"/>.</summary>
    /// <exception cref="GearsException">Neither the template nor this Gears.Core names one.</exception>
    public string this[string id] => Find(id)
        ?? throw new GearsException(GearsError.Conflict,
            $"Gears doesn't know which version of {id} projects use: its solution template names none. Update the templates, or set Gears:Workspaces:GearsDataVersion.");

    /// <summary>
    /// <paramref name="props"/> (a <c>Directory.Packages.props</c>) with the Gears packages it pins at
    /// these versions, and the ones that moved. Connectors that aren't shipped with Gears keep theirs.
    /// </summary>
    public (string Props, IReadOnlyList<string> Moved) Pin(string props)
    {
        List<string> moved = [];
        var text = PackageVersion().Replace(props, m =>
        {
            var id = m.Groups["id"].Value;
            if (NodePackageFile.IsGearsConnectorPackage(id) || Find(id) is not { } version || version == m.Groups["version"].Value)
                return m.Value;
            moved.Add($"{id} {version}");
            return $"{m.Groups["start"].Value}{version}\"";
        });
        return (text, moved);
    }

    /// <summary>The version <paramref name="props"/> (a <c>Directory.Packages.props</c>) pins package <paramref name="id"/> at, if it does.</summary>
    public static string? Pinned(string props, string id)
        => Pins(props).FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Version;

    private static IEnumerable<(string Id, string Version)> Pins(string props)
        => PackageVersion().Matches(props).Select(m => (m.Groups["id"].Value, m.Groups["version"].Value));

    /// <summary>The template's own Gears.Core version: its <c>gearsDataVersion</c> parameter's default.</summary>
    private static string? DefaultVersion(string config)
    {
        if (!File.Exists(config))
            return null;
        using var json = JsonDocument.Parse(File.ReadAllText(config));
        return json.RootElement.TryGetProperty("symbols", out var symbols) && symbols.TryGetProperty("gearsDataVersion", out var symbol)
            && symbol.TryGetProperty("defaultValue", out var version) ? version.GetString() : null;
    }

    /// <summary>This Gears.Core's version, and the Gears packages it was built with (stamped by its project file).</summary>
    private static Dictionary<string, string> Built()
    {
        var assembly = typeof(GearsPackages).Assembly;
        var versions = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a => a.Key.StartsWith(MetadataPrefix, StringComparison.Ordinal) && !string.IsNullOrEmpty(a.Value))
            .ToDictionary(a => a.Key[MetadataPrefix.Length..], a => a.Value!, StringComparer.OrdinalIgnoreCase);
        // The build adds the commit after a +, which a package's version doesn't have.
        if (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] is { Length: > 0 } own)
            versions[Core] = own;
        return versions;
    }

    [GeneratedRegex(@"(?<start><PackageVersion\s+Include=""(?<id>Gears\.[^""]+)""\s+Version="")(?<version>[^""]*)""")]
    private static partial Regex PackageVersion();
}
