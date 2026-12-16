using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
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

    /// <summary>True when a WebView2 runtime is installed, so the shell window can show its pages.</summary>
    public static bool IsRuntimeAvailable()
    {
        try
        {
            return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch (Exception)
        {
            return false;
        }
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
    /// changes it, so another Revit process may serve it at the same time. This process keeps a lease on
    /// the folder until it exits, so no other process prunes it while a shell may still load from it.
    /// </summary>
    public static string EnsureWebAssets(string? baseFolder = null)
    {
        WebAssetLease lease = LeaseEmbeddedWebAssets(baseFolder);
        if (!ReferenceEquals(HeldLeases.GetOrAdd(lease.Folder, lease), lease))
        {
            lease.Dispose();
        }

        return lease.Folder;
    }

    internal static WebAssetLease LeaseEmbeddedWebAssets(string? baseFolder)
    {
        var assembly = typeof(WebShellEnvironment).Assembly;
        return LeaseWebAssets(GetWebAssetFolder(baseFolder), AssetVersion.Value, () => ExtractWebAssets(assembly), DateTime.UtcNow);
    }

    /// <summary>
    /// Leases <paramref name="version"/>'s folder, publishing it first when it is missing or incomplete,
    /// then prunes other versions. Every step runs under the asset root's lock, so a process never sees
    /// another's half-published folder, and a lease and the prune that checks for it never interleave.
    /// </summary>
    internal static WebAssetLease LeaseWebAssets(string assetRoot, string version, Func<IEnumerable<WebAsset>> assets, DateTime nowUtc)
    {
        Directory.CreateDirectory(assetRoot);
        string versionFolder = Path.Combine(assetRoot, version);

        using FileStream rootLock = AcquireRootLock(assetRoot);
        var lease = new WebAssetLease(versionFolder, File.Open(LeasePath(assetRoot, version), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read));
        try
        {
            if (!IsComplete(versionFolder))
            {
                // Only a rename creates a version folder, and it carries its marker; one without is debris.
                TryDeleteFolder(versionFolder);
                string staging = Path.Combine(assetRoot, StagingPrefix + Guid.NewGuid().ToString("N"));
                try
                {
                    WriteAssets(staging, assets());
                    Directory.Move(staging, versionFolder);
                }
                finally
                {
                    TryDeleteFolder(staging);
                }
            }

            // The marker's write time records when this build last opened the shell, for pruning.
            TrySetLastUsed(Path.Combine(versionFolder, CompleteMarker), nowUtc);
            PruneUnused(assetRoot, nowUtc);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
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

    /// <summary>
    /// A shared, read-only handle on a version's lease file. Pruning needs the file exclusively, so it
    /// skips the version while any process holds a lease, however old the version's marker is.
    /// </summary>
    internal sealed class WebAssetLease : IDisposable
    {
        private readonly FileStream handle;

        public WebAssetLease(string folder, FileStream handle)
        {
            Folder = folder;
            this.handle = handle;
        }

        public string Folder { get; }

        public void Dispose() => handle.Dispose();
    }

    private const string CompleteMarker = ".complete";
    private const string StagingPrefix = ".staging-";
    private const string RootLockName = ".lock";
    private const string LeaseExtension = ".lease";
    private static readonly TimeSpan UnusedVersionLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan RootLockTimeout = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, WebAssetLease> HeldLeases = new ConcurrentDictionary<string, WebAssetLease>(StringComparer.OrdinalIgnoreCase);

    /// <summary>File.Exists never throws, so a transient read error cannot make a live folder look like debris.</summary>
    private static bool IsComplete(string versionFolder) =>
        File.Exists(Path.Combine(versionFolder, CompleteMarker)) &&
        File.Exists(Path.Combine(versionFolder, "index.html"));

    private static string LeasePath(string assetRoot, string version) => Path.Combine(assetRoot, version + LeaseExtension);

    /// <summary>
    /// Opens the asset root's lock file exclusively, waiting while another process holds it. The operating
    /// system closes the handle when its process exits, so a crashed holder cannot leave the lock taken.
    /// </summary>
    private static FileStream AcquireRootLock(string assetRoot)
    {
        string path = Path.Combine(assetRoot, RootLockName);
        DateTime deadline = DateTime.UtcNow + RootLockTimeout;
        while (true)
        {
            try
            {
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }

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
    /// Runs under the root lock. Removes staging folders, which only a crashed extraction leaves behind, and
    /// version folders no process leases and no build has opened for <see cref="UnusedVersionLifetime"/>.
    /// </summary>
    private static void PruneUnused(string assetRoot, DateTime nowUtc)
    {
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(assetRoot))
            {
                string name = Path.GetFileName(folder);
                if (name.StartsWith(StagingPrefix, StringComparison.Ordinal))
                {
                    TryDeleteFolder(folder);
                    continue;
                }

                string marker = Path.Combine(folder, CompleteMarker);
                if (!File.Exists(marker))
                {
                    continue;
                }

                string leasePath = LeasePath(assetRoot, name);
                FileStream exclusive;
                try
                {
                    exclusive = File.Open(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    // A running process holds a lease on this version.
                    continue;
                }

                using (exclusive)
                {
                    if (nowUtc - File.GetLastWriteTimeUtc(marker) <= UnusedVersionLifetime)
                    {
                        continue;
                    }

                    TryDeleteFolder(folder);
                }

                // Leases are only taken under the root lock this prune holds, so none can race this delete.
                TryDeleteFile(leasePath);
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

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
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
