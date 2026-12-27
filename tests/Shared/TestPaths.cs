using System.Reflection;

namespace Gears.Core.Tests;

/// <summary>The folders the tests use, which the test projects record when they're built.</summary>
internal static class TestPaths
{
    /// <summary>This repository.</summary>
    public static string Repository { get; } = Path.GetFullPath(Built("Repository"));

    /// <summary>The templates projects are made from: the Gears.Templates package's (GearsTemplatesVersion), or GearsTemplatesPath's.</summary>
    public static string Templates => Path.GetFullPath(Built("Templates"));

    /// <summary>
    /// A folder of Gears packages, for the tests that build whole projects: <c>GEARS_PACKAGE_FEED</c>,
    /// or <c>artifacts/feed</c> (eng/test-feed.sh fills it). Without one, those tests are skipped.
    /// </summary>
    public static string PackageFeed => Environment.GetEnvironmentVariable("GEARS_PACKAGE_FEED") is { Length: > 0 } feed
        ? feed : Path.Combine(Repository, "artifacts", "feed");

    private static string Built(string key) => typeof(TestPaths).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == key).Value!;
}
