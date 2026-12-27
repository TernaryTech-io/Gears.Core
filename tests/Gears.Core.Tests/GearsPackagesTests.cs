using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gears.Data;
using Gears.Licensing;
using Gears.Sharing;
using Gears.Workspaces;
using Microsoft.Extensions.DependencyInjection;

namespace Gears.Core.Tests;

/// <summary>The versions of the Gears packages in the projects Gears makes: each package has its own.</summary>
public class GearsPackagesTests
{
    /// <summary>The version the template pins <paramref name="id"/> at.</summary>
    private static string InTemplate(string id)
    {
        var template = Path.Combine(TestPaths.Templates, "gears-solution");
        // Core's is the default of the template's gearsDataVersion.
        if (id == "Gears.Core")
            return (string)JsonNode.Parse(File.ReadAllText(Path.Combine(template, ".template.config", "template.json")))!["symbols"]!["gearsDataVersion"]!["defaultValue"]!;
        return Regex.Match(File.ReadAllText(Path.Combine(template, "Directory.Packages.props")), $"Include=\"{Regex.Escape(id)}\" Version=\"([^\"]+)\"").Groups[1].Value;
    }

    /// <summary>The version this Core was built with.</summary>
    private static string Built(string id) => GearsPackages.Of("none")[id];

    private static string Later(string a, string b) => PackageFeeds.Compare(a, b) >= 0 ? a : b;

    [Theory]
    [InlineData("0.2.0", "0.10.0", -1)]
    [InlineData("0.1.1-x.2", "0.1.1", -1)]
    [InlineData("0.1.1-x.2", "0.1.1-x.10", -1)]
    [InlineData("0.2.0", "0.1.1-x.10", 1)]
    [InlineData("1.0.0", "1.0.0+abc", 0)]
    public void Versions_order_as_nuget_does(string a, string b, int order)
        => Assert.Equal(order, Math.Sign(PackageFeeds.Compare(a, b)));

    [Fact]
    public void Each_package_has_its_own_version()
    {
        var packages = GearsPackages.Of(TestPaths.Templates);
        foreach (var id in new[] { "Gears.Framework", "Gears.Core", "Gears.Data.PgSql" })
            Assert.Equal(Later(InTemplate(id), Built(id)), packages[id]);
        // Core isn't built with a connector: only the template has its version.
        Assert.Equal(InTemplate("Gears.Connectors.Smb"), packages["Gears.Connectors.Smb"]);
        // Not in the template: the one Core was built with.
        Assert.Equal("", InTemplate("Gears.Data.DuckDb"));
        Assert.Equal(Built("Gears.Data.DuckDb"), packages["Gears.Data.DuckDb"]);

        Assert.Null(packages.Find("Gears.Data.Nope"));
        Assert.Throws<GearsException>(() => packages["Gears.Data.Nope"]);
        Assert.Equal("7.7.7", GearsPackages.At("7.7.7")["Gears.Connectors.S3"]);
    }

    [Fact]
    public void A_template_older_than_core_doesnt_pull_packages_below_what_core_needs()
    {
        var folder = Directory.CreateTempSubdirectory("gears-old-template-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "gears-solution"));
            File.WriteAllText(Path.Combine(folder, "gears-solution", "Directory.Packages.props"), """
                <Project>
                  <ItemGroup>
                    <PackageVersion Include="Gears.Framework" Version="0.0.1" />
                    <PackageVersion Include="Gears.Connectors.S3" Version="0.0.1" />
                  </ItemGroup>
                </Project>
                """);
            var packages = GearsPackages.Of(folder);
            Assert.Equal(Built("Gears.Framework"), packages["Gears.Framework"]);
            Assert.Equal("0.0.1", packages["Gears.Connectors.S3"]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Pinning_leaves_connectors_that_arent_shipped()
    {
        var packages = GearsPackages.Of(TestPaths.Templates);
        const string props = """<PackageVersion Include="Gears.Connectors.Box" Version="0.0.5" /><PackageVersion Include="Gears.Core" Version="0.0.1" /><PackageVersion Include="Other" Version="1" />""";
        var (text, moved) = packages.Pin(props);
        Assert.Equal(props.Replace("0.0.1", packages["Gears.Core"]), text);
        Assert.Equal([$"Gears.Core {packages["Gears.Core"]}"], moved);
    }

    /// <summary>A project the server makes builds, and so does one from before the packages were renamed, once it's updated.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_project_builds_from_the_released_packages(bool renamed)
    {
        Assert.SkipUnless(Directory.Exists(TestPaths.PackageFeed), "No package feed: run eng/test-feed.sh (or set GEARS_PACKAGE_FEED).");
        var token = TestContext.Current.CancellationToken;
        using var host = new GearsHost(Edition.Enterprise);
        var admin = await host.ActivateAsync();
        var project = host.Projects.Create(admin, "Online Shop", null, DataSourceProvider.Sqlite);
        var workspace = host.Services.GetRequiredService<ProjectWorkspace>();
        await workspace.EnsureCreatedAsync(project, admin, null, token);
        var root = workspace.Root(project);
        var props = Path.Combine(root, "Directory.Packages.props");
        var framework = GearsPackages.Of(TestPaths.Templates)["Gears.Framework"];
        Assert.Contains($"\"Gears.Framework\" Version=\"{framework}\"", File.ReadAllText(props));

        if (renamed)
        {
            var projects = Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories);
            File.WriteAllText(props, Regex.Replace(File.ReadAllText(props), "(Include=\"Gears[^\"]*\" Version=\")[^\"]*", "${1}0.1.0"));
            foreach (var file in projects.Append(props))
                File.WriteAllText(file, File.ReadAllText(file).Replace("Gears.Framework", "Gears.Data.Core"));
            Assert.Equal("0.1.0", workspace.GearsDataVersions(project).Pinned);

            workspace.RefreshInfrastructure(project);
            Assert.Contains($"Gears.Framework {framework}", workspace.UpdatePackages(project));
            foreach (var file in projects.Append(props))
                Assert.DoesNotContain("Gears.Data.Core", File.ReadAllText(file));
        }
        Assert.Null(workspace.UpdatePackages(project));
        Assert.Equal((framework, framework), workspace.GearsDataVersions(project));

        var start = new ProcessStartInfo("dotnet", ["build", "-nologo", "-v", "q", "-nodeReuse:false", "-maxCpuCount:2"])
        {
            WorkingDirectory = root, RedirectStandardOutput = true
        };
        using var build = Process.Start(start)!;
        var output = await build.StandardOutput.ReadToEndAsync(token);
        await build.WaitForExitAsync(token);
        Assert.True(build.ExitCode == 0, output);
    }
}
