namespace Gears.Core.Tests;

/// <summary>
/// The files the Studio's own tests read that have to match what Gears.Core gives. The Studio is
/// another repository: <c>GEARS_STUDIO</c> names its folder, or it's found at <c>Gears/src/Studio</c>
/// beside this one. Without it these checks are skipped. Set <c>GEARS_UPDATE_FIXTURES=1</c> to write
/// the files again after a change here.
/// </summary>
internal static class StudioFixture
{
    /// <summary>Checks that the Studio's file <paramref name="path"/> has <paramref name="content"/>, or writes it.</summary>
    public static void Check(string path, string content)
    {
        var studio = Environment.GetEnvironmentVariable("GEARS_STUDIO") is { Length: > 0 } given
            ? given : Path.Combine(TestPaths.Repository, "..", "Gears", "src", "Studio");
        Assert.SkipUnless(File.Exists(Path.Combine(studio, "package.json")), "No Studio beside this repository: set GEARS_STUDIO to its folder.");
        var file = Path.Combine(studio, path);
        if (Environment.GetEnvironmentVariable("GEARS_UPDATE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        Assert.True(File.Exists(file) && File.ReadAllText(file).ReplaceLineEndings("\n") == content.ReplaceLineEndings("\n"),
            $"The Studio's {path} is out of date: run this test with GEARS_UPDATE_FIXTURES=1.");
    }
}
