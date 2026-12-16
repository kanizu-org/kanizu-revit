using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace RevitGeoSuite.SharedUI.Shell;

public static class WebShellEnvironment
{
    public const string HostName = "ui.revitgeosuite.local";
    private const string WebDistResourcePrefix = "RevitGeoSuite.SharedUI.Resources.Web.dist.";
    private static readonly Lazy<string> AssetVersion = new Lazy<string>(ComputeCurrentAssetVersion);

    public static string GetUserDataFolder(string? baseFolder = null)
    {
        string rootFolder = ResolveRootFolder(baseFolder);
        return Path.Combine(rootFolder, "RevitGeoSuite", "WebView2");
    }

    /// <summary>
    /// Root of the extracted web assets. Each build extracts into its own subfolder named after its asset
    /// hash, so Revit 2024 and 2027 (or two installed builds) never replace files the other is serving.
    /// Builds before this layout used <c>RevitGeoSuite\WebShell</c> and wipe that whole folder on update,
    /// so the versioned folders live beside it rather than inside it.
    /// </summary>
    public static string GetWebAssetFolder(string? baseFolder = null)
    {
        string rootFolder = ResolveRootFolder(baseFolder);
        return Path.Combine(rootFolder, "RevitGeoSuite", "WebAssets");
    }

    public static Uri GetIndexPageUri(string route = "")
    {
        string version = Uri.EscapeDataString(AssetVersion.Value);
        string query = string.IsNullOrEmpty(version) ? "" : $"?v={version}";
        string fragment = string.IsNullOrEmpty(route) ? "" : $"#{route}";
        return new Uri($"https://{HostName}/index.html{query}{fragment}", UriKind.Absolute);
    }

    public static async Task<CoreWebView2Environment> CreateAsync(string? baseFolder = null)
    {
        string userDataFolder = GetUserDataFolder(baseFolder);
        Directory.CreateDirectory(userDataFolder);

        return await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder,
            options: null);
    }

    /// <summary>
    /// Returns the folder holding this build's web assets, extracting them first when needed. A version
    /// folder is written once, under a staging name, and renamed into place complete; after that nothing
    /// changes it, so another Revit process may serve it at the same time.
    /// </summary>
    public static string EnsureWebAssets(string? baseFolder = null)
    {
        var assembly = typeof(WebShellEnvironment).Assembly;
        return EnsureWebAssets(GetWebAssetFolder(baseFolder), AssetVersion.Value, () => ExtractWebAssets(assembly), DateTime.UtcNow);
    }

    internal static string EnsureWebAssets(string assetRoot, string version, Func<IEnumerable<WebAsset>> assets, DateTime nowUtc)
    {
        Directory.CreateDirectory(assetRoot);
        string versionFolder = Path.Combine(assetRoot, version);

        if (!IsComplete(versionFolder))
        {
            if (Directory.Exists(versionFolder))
            {
                // Only a rename creates a version folder, and it carries its marker; one without is debris.
                Directory.Delete(versionFolder, recursive: true);
            }

            string staging = Path.Combine(assetRoot, StagingPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                WriteAssets(staging, assets());
                Directory.Move(staging, versionFolder);
            }
            catch (IOException) when (IsComplete(versionFolder))
            {
                // Another Revit process extracted the same build first.
            }
            finally
            {
                TryDeleteFolder(staging);
            }
        }

        // The marker's write time records when this build last opened the shell, for pruning.
        TrySetLastUsed(Path.Combine(versionFolder, CompleteMarker), nowUtc);
        PruneUnused(assetRoot, version, nowUtc);
        return versionFolder;
    }

    internal sealed class WebAsset
    {
        public WebAsset(string relativePath, Func<Stream> open)
        {
            RelativePath = relativePath;
            Open = open;
        }

        public string RelativePath { get; }

        public Func<Stream> Open { get; }
    }

    private const string CompleteMarker = ".complete";
    private const string StagingPrefix = ".staging-";
    private static readonly TimeSpan UnusedVersionLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan AbandonedStagingLifetime = TimeSpan.FromDays(1);

    /// <summary>File.Exists never throws, so a transient read error cannot make a live folder look like debris.</summary>
    private static bool IsComplete(string versionFolder) =>
        File.Exists(Path.Combine(versionFolder, CompleteMarker)) &&
        File.Exists(Path.Combine(versionFolder, "index.html"));

    private static void WriteAssets(string folder, IEnumerable<WebAsset> assets)
    {
        Directory.CreateDirectory(folder);
        foreach (WebAsset asset in assets)
        {
            string targetPath = Path.Combine(folder, asset.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using Stream source = asset.Open();
            using FileStream target = File.Create(targetPath);
            source.CopyTo(target);
        }

        File.WriteAllText(Path.Combine(folder, CompleteMarker), string.Empty);
    }

    /// <summary>
    /// Removes version folders no build has opened for <see cref="UnusedVersionLifetime"/> and staging folders
    /// a crashed extraction left behind. A folder another running Revit uses was touched when its shell opened.
    /// </summary>
    private static void PruneUnused(string assetRoot, string currentVersion, DateTime nowUtc)
    {
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(assetRoot))
            {
                string name = Path.GetFileName(folder);
                if (string.Equals(name, currentVersion, StringComparison.Ordinal))
                {
                    continue;
                }

                if (name.StartsWith(StagingPrefix, StringComparison.Ordinal))
                {
                    if (nowUtc - Directory.GetLastWriteTimeUtc(folder) > AbandonedStagingLifetime)
                    {
                        TryDeleteFolder(folder);
                    }

                    continue;
                }

                string marker = Path.Combine(folder, CompleteMarker);
                if (File.Exists(marker) && nowUtc - File.GetLastWriteTimeUtc(marker) > UnusedVersionLifetime)
                {
                    TryDeleteFolder(folder);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TrySetLastUsed(string marker, DateTime nowUtc)
    {
        try
        {
            File.SetLastWriteTimeUtc(marker, nowUtc);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static IEnumerable<WebAsset> ExtractWebAssets(Assembly assembly)
    {
        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(WebDistResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string relativePath = resourceName.Substring(WebDistResourcePrefix.Length);
            int lastDot = relativePath.LastIndexOf('.');
            if (lastDot < 0)
            {
                continue;
            }

            string extension = relativePath.Substring(lastDot);
            string pathWithoutExtension = relativePath.Substring(0, lastDot);
            string name = resourceName;
            yield return new WebAsset(
                pathWithoutExtension.Replace('.', Path.DirectorySeparatorChar) + extension,
                () => assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Missing embedded web asset {name}."));
        }
    }

    private static string ComputeCurrentAssetVersion()
    {
        var assembly = typeof(WebShellEnvironment).Assembly;
        return ComputeManifestHash(assembly.GetManifestResourceNames(), assembly);
    }

    /// <summary>Hex, so the hash is safe as a folder name; 128 bits is ample to tell builds apart.</summary>
    private static string ComputeManifestHash(string[] resourceNames, Assembly assembly)
    {
        var sb = new StringBuilder();
        Array.Sort(resourceNames, StringComparer.Ordinal);
        foreach (string name in resourceNames)
        {
            if (name.StartsWith(WebDistResourcePrefix, StringComparison.Ordinal))
            {
                sb.AppendLine(name);
                using Stream? stream = assembly.GetManifestResourceStream(name);
                if (stream != null)
                {
                    using var resourceSha256 = SHA256.Create();
                    sb.AppendLine(Convert.ToBase64String(resourceSha256.ComputeHash(stream)));
                }
            }
        }

        using var sha256 = SHA256.Create();
        byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        return BitConverter.ToString(hash, 0, 16).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static string ResolveRootFolder(string? baseFolder)
    {
        string rootFolder = string.IsNullOrWhiteSpace(baseFolder)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : baseFolder!;

        if (string.IsNullOrWhiteSpace(rootFolder))
        {
            rootFolder = Path.GetTempPath();
        }

        return rootFolder;
    }
}
