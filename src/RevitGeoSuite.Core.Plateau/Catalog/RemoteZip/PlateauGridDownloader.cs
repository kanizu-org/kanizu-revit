using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;

/// <summary>The one archive a grid inspection or download is about, and where its grid package goes.</summary>
public sealed class PlateauGridArchive
{
    public PlateauGridArchive(string url, string code, string? year, string? areaName, string? destinationFolder)
    {
        Url = url ?? string.Empty;
        Code = (code ?? string.Empty).Trim();
        Year = string.IsNullOrWhiteSpace(year) ? null : year!.Trim();
        AreaName = string.IsNullOrWhiteSpace(areaName) ? null : areaName!.Trim();
        DestinationFolder = string.IsNullOrWhiteSpace(destinationFolder) ? null : destinationFolder!.Trim();
    }

    public string Url { get; }
    public string Code { get; }
    public string? Year { get; }
    public string? AreaName { get; }

    /// <summary>Operator-chosen root, or null for the disposable Kanizu cache.</summary>
    public string? DestinationFolder { get; }
}

public sealed class PlateauGridInspection
{
    public PlateauGridInspection(IReadOnlyList<PlateauZipMeshCoverage> meshes, string archiveStamp)
    {
        Meshes = meshes;
        ArchiveStamp = archiveStamp;
    }

    public IReadOnlyList<PlateauZipMeshCoverage> Meshes { get; }

    /// <summary>Opaque; binds the URL, code, year, area, destination, size, strong ETag and exact directory bytes.</summary>
    public string ArchiveStamp { get; }
}

/// <summary>A selection that can't be downloaded as asked. Raised before anything is written.</summary>
public sealed class PlateauGridSelectionException : InvalidOperationException
{
    public PlateauGridSelectionException(string message)
        : base(message)
    {
    }
}

/// <summary>Limits for grid selections, on top of <see cref="RemoteZipLimits"/>.</summary>
public sealed class PlateauGridLimits
{
    public int MaxListedMeshes { get; set; } = 10_000;
    public int MaxSelectedMeshes { get; set; } = 1_000;
    public int MaxSelectedMembers { get; set; } = 20_000;
    public long MaxSelectedCompressedBytes { get; set; } = 8L * 1024 * 1024 * 1024;
    public int MaxCodelists { get; set; } = 2_000;
    public RemoteZipLimits Zip { get; set; } = new RemoteZipLimits();
}

/// <summary>
/// Lists the mesh codes a PLATEAU CityGML ZIP actually holds and downloads the members of chosen meshes through byte
/// ranges into a new grid package. A grid package is always a newly published folder of its own, carries the
/// partial-package marker and never a full-package <c>.rgs-cache</c> marker, and is never written inside an existing
/// package. Nothing outside the package's own staging folder is ever deleted.
/// </summary>
public sealed class PlateauGridDownloader
{
    private const string StampPrefix = "pgz1-";
    private const string StagingPrefix = ".kanizu-grids-";
    private const string StagingSuffix = ".staging";

    private readonly IHttpRangeTransport transport;
    private readonly string defaultRoot;
    private readonly PlateauGridLimits limits;
    private readonly Func<DateTime> utcNow;

    public PlateauGridDownloader(IHttpRangeTransport transport, string? defaultRoot = null, PlateauGridLimits? limits = null, Func<DateTime>? utcNow = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.defaultRoot = string.IsNullOrWhiteSpace(defaultRoot) ? DefaultRoot() : defaultRoot!.Trim();
        this.limits = limits ?? new PlateauGridLimits();
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary><c>%LOCALAPPDATA%\Kanizu\cache\plateau-grids</c>: disposable, and apart from the desktop's complete packages in <c>cache\plateau</c>.</summary>
    public static string DefaultRoot()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kanizu", "cache", "plateau-grids");

    /// <summary>Validates and de-duplicates requested mesh codes. Throws before any request when the selection is unusable.</summary>
    public IReadOnlyList<string> NormalizeMeshIds(IEnumerable<string?>? meshIds)
    {
        List<string> result = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? raw in meshIds ?? Array.Empty<string?>())
        {
            string id = raw?.Trim() ?? string.Empty;
            if (!PlateauZipInventory.IsMeshId(id))
            {
                throw new PlateauGridSelectionException($"'{raw}' is not a 6- or 8-digit mesh code. Check grid coverage again and pick codes from the list.");
            }

            if (seen.Add(id)) result.Add(id);
        }

        if (result.Count == 0) throw new PlateauGridSelectionException("Select at least one grid to download.");
        if (result.Count > limits.MaxSelectedMeshes)
        {
            throw new PlateauGridSelectionException($"Select at most {limits.MaxSelectedMeshes} grids per download, or download the whole resource.");
        }

        return result;
    }

    public async Task<PlateauGridInspection> InspectAsync(PlateauGridArchive archive, CancellationToken cancellationToken)
    {
        Uri url = ParseUrl(archive);
        ResolveRoot(archive);
        RemoteZipArchive zip = await new RemoteZipReader(transport, limits.Zip).OpenAsync(url, cancellationToken).ConfigureAwait(false);
        PlateauZipInventory inventory = PlateauZipInventory.Build(zip.Entries);
        if (inventory.Meshes.Count > limits.MaxListedMeshes)
        {
            throw new RemoteZipException(RemoteZipFailure.LimitExceeded,
                $"The ZIP holds {inventory.Meshes.Count} mesh codes, more than the {limits.MaxListedMeshes} a grid list can show. Download the whole resource instead.");
        }

        return new PlateauGridInspection(inventory.Meshes, Stamp(archive, zip));
    }

    /// <summary>
    /// Downloads every counted member of <paramref name="meshIds"/> plus the archive's codelists into a new grid package.
    /// The archive is read again first and must still match <paramref name="archiveStamp"/>; otherwise nothing is written.
    /// </summary>
    public async Task<CityGmlPackageDownloadResult> DownloadAsync(
        PlateauGridArchive archive,
        IReadOnlyList<string> meshIds,
        string archiveStamp,
        IProgress<CityGmlPackageDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> meshes = NormalizeMeshIds(meshIds);
        if (string.IsNullOrWhiteSpace(archiveStamp) || !archiveStamp.StartsWith(StampPrefix, StringComparison.Ordinal))
        {
            throw new PlateauGridSelectionException("The grid selection has no valid archive stamp. Check grid coverage again.");
        }

        Uri url = ParseUrl(archive);
        string root = ResolveRoot(archive);
        progress?.Report(new CityGmlPackageDownloadProgress(0, 1, "Checking the ZIP directory", 0));

        RemoteZipReader reader = new RemoteZipReader(transport, limits.Zip);
        RemoteZipArchive zip = await reader.OpenAsync(url, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(Stamp(archive, zip), archiveStamp, StringComparison.Ordinal))
        {
            throw new PlateauGridSelectionException(
                "The ZIP, its download location or the chosen area changed since grid coverage was checked, so nothing was downloaded. Check grid coverage again.");
        }

        PlateauZipInventory inventory = PlateauZipInventory.Build(zip.Entries);
        string[] missing = meshes.Where(mesh => !inventory.Contains(mesh)).ToArray();
        if (missing.Length > 0)
        {
            throw new PlateauGridSelectionException($"The ZIP has no supported files for {string.Join(", ", missing)}. Check grid coverage again.");
        }

        List<PlateauZipMember> members = inventory.MembersFor(meshes).ToList();
        if (inventory.Codelists.Count > limits.MaxCodelists)
        {
            throw new RemoteZipException(RemoteZipFailure.LimitExceeded, $"The ZIP holds {inventory.Codelists.Count} codelists, more than the {limits.MaxCodelists} limit.");
        }

        long gridBytes = members.Sum(member => member.Entry.CompressedSize);
        if (members.Count > limits.MaxSelectedMembers || gridBytes > limits.MaxSelectedCompressedBytes)
        {
            throw new PlateauGridSelectionException(string.Format(CultureInfo.InvariantCulture,
                "These grids hold {0:N0} files and {1:N0} compressed bytes, more than one grid download allows ({2:N0} files, {3:N0} bytes). Select fewer grids or download the whole resource.",
                members.Count, gridBytes, limits.MaxSelectedMembers, limits.MaxSelectedCompressedBytes));
        }

        foreach (PlateauZipMember member in members.Concat(inventory.Codelists))
        {
            if (member.Entry.CompressedSize > limits.Zip.MaxMemberBytes || member.Entry.UncompressedSize > limits.Zip.MaxMemberBytes)
            {
                throw new RemoteZipException(RemoteZipFailure.LimitExceeded, $"ZIP member '{member.Entry.Name}' is larger than the {limits.Zip.MaxMemberBytes:N0}-byte member limit.");
            }
        }

        members.AddRange(inventory.Codelists);
        cancellationToken.ThrowIfCancellationRequested();
        return await WritePackageAsync(archive, root, reader, zip, meshes, members, archiveStamp, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CityGmlPackageDownloadResult> WritePackageAsync(
        PlateauGridArchive archive,
        string root,
        RemoteZipReader reader,
        RemoteZipArchive zip,
        IReadOnlyList<string> meshes,
        IReadOnlyList<PlateauZipMember> members,
        string archiveStamp,
        IProgress<CityGmlPackageDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(root);
        string token = Guid.NewGuid().ToString("N").Substring(0, 12);
        DateTime now = utcNow();
        string label = SanitizeName(CityGmlPackageDownloader.BuildFolderLabel(archive.Code, archive.Year, archive.AreaName));
        string finalPath = Path.Combine(root, $"{label} grids {now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{token}");
        string staging = Path.Combine(root, StagingPrefix + token + StagingSuffix);
        if (Directory.Exists(staging) || File.Exists(staging) || Directory.Exists(finalPath) || File.Exists(finalPath))
        {
            throw new IOException("A folder for this grid download already exists, so nothing was written. Try again.");
        }

        Directory.CreateDirectory(staging);
        string stagingFull = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool published = false;
        try
        {
            PlateauPartialPackageInfo info = new PlateauPartialPackageInfo
            {
                SourceUrl = archive.Url,
                Code = archive.Code,
                Year = archive.Year,
                ArchiveStamp = archiveStamp,
                ArchiveBytes = zip.TotalSize,
                ArchiveETag = zip.ETag,
                DownloadedUtc = now.ToString("o", CultureInfo.InvariantCulture),
                MeshIds = meshes.ToList(),
                Files = members.Select(member => new PlateauPartialPackageFile
                {
                    Path = member.RelativePath,
                    Bytes = member.Entry.UncompressedSize,
                    Crc32 = member.Entry.Crc32.ToString("x8", CultureInfo.InvariantCulture)
                }).ToList()
            };
            // A crash can leave the staging directory behind. Even its first GML file
            // must be recognized as partial if the directory is later scanned.
            PlateauPartialPackage.Write(staging, info);

            string scratchPath = Path.Combine(staging, ".member.part");
            using (FileStream scratch = new FileStream(scratchPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                for (int i = 0; i < members.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PlateauZipMember member = members[i];
                    progress?.Report(new CityGmlPackageDownloadProgress(i, members.Count, member.RelativePath, 0));

                    string target = Path.GetFullPath(Path.Combine(staging, member.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    if (!target.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new RemoteZipException(RemoteZipFailure.Corrupt, $"ZIP member '{member.Entry.Name}' would be written outside its package.");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (FileStream output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await reader.ExtractAsync(zip, member.Entry, scratch, output, cancellationToken).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }
                }
            }

            File.Delete(scratchPath);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, finalPath);
            published = true;
        }
        finally
        {
            if (!published) DeleteStaging(staging);
        }

        progress?.Report(new CityGmlPackageDownloadProgress(members.Count, members.Count, string.Empty, 1));
        int gmlCount = members.Count(member => member.RelativePath.EndsWith(".gml", StringComparison.OrdinalIgnoreCase));
        int codelistCount = members.Count - gmlCount;
        List<string> warnings = new List<string>
        {
            string.Format(CultureInfo.InvariantCulture,
                "This is a partial package with {0} of the ZIP's grids ({1}) in its own folder. Imports from it add or refresh only these grids and never remove other geometry or replace the ground.",
                meshes.Count, string.Join(", ", meshes))
        };
        if (codelistCount > 0)
        {
            warnings.Add(string.Format(CultureInfo.InvariantCulture, "{0} codelist file(s) were included so attribute codes resolve.", codelistCount));
        }

        return new CityGmlPackageDownloadResult(finalPath, gmlCount, warnings);
    }

    /// <summary>
    /// Root of the grid package: the operator's folder or the Kanizu cache. Refused when it is inside, or is, an existing
    /// full or grid package, so a grid download never mixes into another package.
    /// </summary>
    private string ResolveRoot(PlateauGridArchive archive)
    {
        if (archive.DestinationFolder is null) return defaultRoot;
        string root;
        try
        {
            root = Path.GetFullPath(archive.DestinationFolder);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            throw new PlateauGridSelectionException($"'{archive.DestinationFolder}' is not a usable folder: {ex.Message}");
        }

        for (DirectoryInfo? dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "udx"))
                || Directory.Exists(Path.Combine(dir.FullName, ".rgs-cache"))
                || File.Exists(Path.Combine(dir.FullName, PlateauPartialPackage.MarkerFileName)))
            {
                throw new PlateauGridSelectionException(
                    $"'{root}' is inside the PLATEAU package '{dir.FullName}'. Choose a download folder outside existing packages for grid downloads.");
            }
        }

        return root;
    }

    private static Uri ParseUrl(PlateauGridArchive archive)
    {
        if (!Uri.TryCreate(archive.Url, UriKind.Absolute, out Uri? url)
            || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new PlateauGridSelectionException($"Unsupported download URL '{archive.Url}'. Only remote HTTPS dataset URLs are allowed.");
        }

        if (archive.Code.Length == 0) throw new PlateauGridSelectionException("A municipality code is required.");
        return url;
    }

    private string Stamp(PlateauGridArchive archive, RemoteZipArchive zip)
    {
        string destination = archive.DestinationFolder is null ? string.Empty : SafeFullPath(archive.DestinationFolder);
        StringBuilder text = new StringBuilder()
            .Append("kanizu-plateau-grid-stamp/1\n")
            .Append(archive.Url).Append('\n')
            .Append(archive.Code).Append('\n')
            .Append(archive.Year ?? string.Empty).Append('\n')
            .Append(archive.AreaName ?? string.Empty).Append('\n')
            .Append(destination).Append('\n')
            .Append(zip.TotalSize.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append(zip.ETag).Append('\n')
            .Append(zip.Directory.Offset.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(zip.Directory.Size.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(zip.Directory.Entries.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append(zip.DirectoryDigest);
        using SHA256 sha = SHA256.Create();
        return StampPrefix + RemoteZipReader.ToHex(sha.ComputeHash(new UTF8Encoding(false).GetBytes(text.ToString())));
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            return path;
        }
    }

    private static void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string SanitizeName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        }

        return new string(chars).Trim().TrimEnd('.');
    }
}
