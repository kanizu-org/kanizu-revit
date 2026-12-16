using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RevitGeoSuite.SharedUI.Shell;
using Xunit;

namespace RevitGeoSuite.SharedUI.Tests;

public sealed class WebShellEnvironmentTests : IDisposable
{
    private static readonly DateTime Now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private readonly string baseFolder = Path.Combine(
        Directory.GetCurrentDirectory(),
        "WebShellEnvironmentTests",
        Guid.NewGuid().ToString("N"));

    private string AssetRoot => WebShellEnvironment.GetWebAssetFolder(baseFolder);

    public void Dispose()
    {
        if (Directory.Exists(baseFolder))
        {
            Directory.Delete(baseFolder, recursive: true);
        }
    }

    [Fact]
    public void GetIndexPageUri_IncludesAssetVersionBeforeRouteFragment()
    {
        var uri = WebShellEnvironment.GetIndexPageUri("/georeference");

        Assert.Equal(WebShellEnvironment.HostName, uri.Host);
        Assert.Equal("/index.html", uri.AbsolutePath);
        Assert.Contains("v=", uri.Query);
        Assert.Equal("#/georeference", uri.Fragment);
    }

    [Fact]
    public void EnsureWebAssets_ExtractsTheEmbeddedBundleIntoItsOwnVersionFolder()
    {
        string legacyFolder = Path.Combine(baseFolder, "RevitGeoSuite", "WebShell");
        Directory.CreateDirectory(legacyFolder);
        string legacyIndex = Path.Combine(legacyFolder, "index.html");
        File.WriteAllText(legacyIndex, "served by an older build");

        string result = WebShellEnvironment.EnsureWebAssets(baseFolder);

        Assert.Equal(AssetRoot, Path.GetDirectoryName(result));
        string version = Path.GetFileName(result);
        Assert.Equal(32, version.Length);
        Assert.Contains("v=" + version, WebShellEnvironment.GetIndexPageUri().Query);
        Assert.True(File.Exists(Path.Combine(result, "index.html")));
        Assert.True(Directory.EnumerateFiles(Path.Combine(result, "assets")).Any());
        Assert.Equal("served by an older build", File.ReadAllText(legacyIndex));
        Assert.Equal(result, WebShellEnvironment.EnsureWebAssets(baseFolder));
    }

    [Fact]
    public void EnsureWebAssets_KeepsAnotherBuildsLiveAssetsWhenAddingItsOwn()
    {
        string revit2024 = Ensure("aaaa", Assets(("index.html", "2024"), ("assets/app-1.js", "one")));
        string revit2027 = Ensure("bbbb", Assets(("index.html", "2027"), ("assets/app-2.js", "two")));

        Assert.NotEqual(revit2024, revit2027);
        Assert.Equal("2024", File.ReadAllText(Path.Combine(revit2024, "index.html")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(revit2024, "assets", "app-1.js")));
        Assert.Equal("2027", File.ReadAllText(Path.Combine(revit2027, "index.html")));
        Assert.False(File.Exists(Path.Combine(revit2027, "assets", "app-1.js")));
    }

    [Fact]
    public void EnsureWebAssets_ReusesACompleteVersionFolderWithoutRewritingIt()
    {
        string first = Ensure("aaaa", Assets(("index.html", "first")));

        string second = WebShellEnvironment.EnsureWebAssets(
            AssetRoot,
            "aaaa",
            () => throw new InvalidOperationException("A complete version folder must not be extracted again."),
            Now);

        Assert.Equal(first, second);
        Assert.Equal("first", File.ReadAllText(Path.Combine(second, "index.html")));
    }

    [Fact]
    public void EnsureWebAssets_ReplacesAVersionFolderThatWasNeverCompleted()
    {
        string debris = Path.Combine(AssetRoot, "aaaa");
        Directory.CreateDirectory(debris);
        File.WriteAllText(Path.Combine(debris, "index.html"), "half written");
        File.WriteAllText(Path.Combine(debris, "stray.js"), "stray");

        string result = Ensure("aaaa", Assets(("index.html", "whole")));

        Assert.Equal("whole", File.ReadAllText(Path.Combine(result, "index.html")));
        Assert.False(File.Exists(Path.Combine(result, "stray.js")));
    }

    [Fact]
    public void EnsureWebAssets_UsesTheFolderAnotherProcessFinishedFirst()
    {
        string target = Path.Combine(AssetRoot, "aaaa");

        IEnumerable<WebShellEnvironment.WebAsset> RacedAssets()
        {
            // Another Revit process completes the same build while this one is still writing its copy.
            string winner = Path.Combine(AssetRoot, "winner-staging");
            Directory.CreateDirectory(winner);
            File.WriteAllText(Path.Combine(winner, "index.html"), "winner");
            File.WriteAllText(Path.Combine(winner, ".complete"), string.Empty);
            Directory.Move(winner, target);
            return Assets(("index.html", "loser"))();
        }

        string result = WebShellEnvironment.EnsureWebAssets(AssetRoot, "aaaa", RacedAssets, Now);

        Assert.Equal(target, result);
        Assert.Equal("winner", File.ReadAllText(Path.Combine(result, "index.html")));
        Assert.DoesNotContain(Directory.EnumerateDirectories(AssetRoot), path => Path.GetFileName(path).StartsWith(".staging-", StringComparison.Ordinal));
    }

    [Fact]
    public void EnsureWebAssets_PrunesOnlyLongUnusedVersionsAndAbandonedStaging()
    {
        string unused = Ensure("old0", Assets(("index.html", "old")), Now.AddDays(-31));
        string recent = Ensure("rcnt", Assets(("index.html", "recent")), Now.AddDays(-29));
        string abandoned = Path.Combine(AssetRoot, ".staging-abandoned");
        Directory.CreateDirectory(abandoned);
        Directory.SetLastWriteTimeUtc(abandoned, Now.AddDays(-2));
        string extracting = Path.Combine(AssetRoot, ".staging-in-progress");
        Directory.CreateDirectory(extracting);
        Directory.SetLastWriteTimeUtc(extracting, Now.AddHours(-1));

        string current = Ensure("cur0", Assets(("index.html", "current")));

        Assert.False(Directory.Exists(unused));
        Assert.False(Directory.Exists(abandoned));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(extracting));
        Assert.True(File.Exists(Path.Combine(current, "index.html")));
    }

    [Fact]
    public void EnsureWebAssets_MarksTheCurrentVersionAsUsedSoItSurvivesPruning()
    {
        string folder = Ensure("aaaa", Assets(("index.html", "a")), Now.AddDays(-60));
        Ensure("aaaa", Assets(("index.html", "a")), Now);

        Ensure("bbbb", Assets(("index.html", "b")), Now.AddDays(1));

        Assert.True(Directory.Exists(folder));
    }

    private string Ensure(string version, Func<IEnumerable<WebShellEnvironment.WebAsset>> assets, DateTime? nowUtc = null) =>
        WebShellEnvironment.EnsureWebAssets(AssetRoot, version, assets, nowUtc ?? Now);

    private static Func<IEnumerable<WebShellEnvironment.WebAsset>> Assets(params (string Path, string Content)[] files) =>
        () => files.Select(file => new WebShellEnvironment.WebAsset(
            file.Path.Replace('/', Path.DirectorySeparatorChar),
            () => new MemoryStream(Encoding.UTF8.GetBytes(file.Content))));
}
