using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

        string result = EnsureEmbedded();

        Assert.Equal(AssetRoot, Path.GetDirectoryName(result));
        string version = Path.GetFileName(result);
        Assert.Equal(32, version.Length);
        Assert.Contains("v=" + version, WebShellEnvironment.GetIndexPageUri().Query);
        Assert.True(File.Exists(Path.Combine(result, "index.html")));
        Assert.True(Directory.EnumerateFiles(Path.Combine(result, "assets")).Any());
        Assert.Equal("served by an older build", File.ReadAllText(legacyIndex));
        Assert.Equal(result, EnsureEmbedded());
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

        string second = Ensure("aaaa", () => throw new InvalidOperationException("A complete version folder must not be extracted again."));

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
    public async Task EnsureWebAssets_WaitsForAnotherProcessPublishingTheSameBuildAndKeepsItsBundle()
    {
        using var publishing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        IEnumerable<WebShellEnvironment.WebAsset> SlowAssets()
        {
            publishing.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return Assets(("index.html", "first"), ("assets/app.js", "first"))();
        }

        Task<string> first = Task.Run(() => Ensure("aaaa", SlowAssets));
        Assert.True(publishing.Wait(TimeSpan.FromSeconds(30)));
        bool secondExtracted = false;
        Task<string> second = Task.Run(() => Ensure("aaaa", () =>
        {
            secondExtracted = true;
            return Assets(("index.html", "second"))();
        }));

        // The second process must wait while the first publishes.
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(300))));
        release.Set();

        string firstFolder = await first;
        Assert.Equal(firstFolder, await second);
        Assert.False(secondExtracted);
        Assert.Equal("first", File.ReadAllText(Path.Combine(firstFolder, "index.html")));
        Assert.Equal("first", File.ReadAllText(Path.Combine(firstFolder, "assets", "app.js")));
    }

    [Fact]
    public void EnsureWebAssets_RemovesDebrisLeftByACrashedExtraction()
    {
        string staging = Path.Combine(AssetRoot, ".staging-crashed");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "index.html"), "half written");

        string result = Ensure("aaaa", Assets(("index.html", "whole")));

        Assert.False(Directory.Exists(staging));
        Assert.Equal("whole", File.ReadAllText(Path.Combine(result, "index.html")));
    }

    [Fact]
    public void EnsureWebAssets_PrunesOnlyLongUnusedVersions()
    {
        string unused = Ensure("old0", Assets(("index.html", "old")), Now.AddDays(-31));
        string recent = Ensure("rcnt", Assets(("index.html", "recent")), Now.AddDays(-29));

        string current = Ensure("cur0", Assets(("index.html", "current")));

        Assert.False(Directory.Exists(unused));
        Assert.False(File.Exists(Path.Combine(AssetRoot, "old0.lease")));
        Assert.True(Directory.Exists(recent));
        Assert.True(File.Exists(Path.Combine(current, "index.html")));
    }

    [Fact]
    public void EnsureWebAssets_NeverPrunesAVersionAnotherProcessStillLeases()
    {
        using (WebShellEnvironment.WebAssetLease open = WebShellEnvironment.LeaseWebAssets(AssetRoot, "old0", Assets(("index.html", "old")), Now.AddDays(-60)))
        {
            Ensure("cur0", Assets(("index.html", "current")));

            Assert.Equal("old", File.ReadAllText(Path.Combine(open.Folder, "index.html")));
            Assert.True(File.Exists(Path.Combine(open.Folder, ".complete")));
        }

        Ensure("cur0", Assets(("index.html", "current")));

        Assert.False(Directory.Exists(Path.Combine(AssetRoot, "old0")));
    }

    [Fact]
    public void EnsureWebAssets_MarksTheCurrentVersionAsUsedSoItSurvivesPruning()
    {
        string folder = Ensure("aaaa", Assets(("index.html", "a")), Now.AddDays(-60));
        Ensure("aaaa", Assets(("index.html", "a")), Now);

        Ensure("bbbb", Assets(("index.html", "b")), Now.AddDays(1));

        Assert.True(Directory.Exists(folder));
    }

    private string EnsureEmbedded()
    {
        using WebShellEnvironment.WebAssetLease lease = WebShellEnvironment.LeaseEmbeddedWebAssets(baseFolder);
        return lease.Folder;
    }

    /// <summary>Publishes and leases a version the way a shell opening and later closing does.</summary>
    private string Ensure(string version, Func<IEnumerable<WebShellEnvironment.WebAsset>> assets, DateTime? nowUtc = null)
    {
        using WebShellEnvironment.WebAssetLease lease = WebShellEnvironment.LeaseWebAssets(AssetRoot, version, assets, nowUtc ?? Now);
        return lease.Folder;
    }

    private static Func<IEnumerable<WebShellEnvironment.WebAsset>> Assets(params (string Path, string Content)[] files) =>
        () => files.Select(file => new WebShellEnvironment.WebAsset(
            file.Path.Replace('/', Path.DirectorySeparatorChar),
            () => new MemoryStream(Encoding.UTF8.GetBytes(file.Content))));
}
