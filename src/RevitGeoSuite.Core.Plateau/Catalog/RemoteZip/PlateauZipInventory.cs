using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RevitGeoSuite.Core.Plateau.Schema;

namespace RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;

/// <summary>ZIP contents for one mesh code: supported themes, member count and compressed member bytes.</summary>
public sealed class PlateauZipMeshCoverage
{
    public PlateauZipMeshCoverage(string meshId, IReadOnlyList<string> themes, int fileCount, long compressedBytes)
    {
        MeshId = meshId;
        Themes = themes;
        FileCount = fileCount;
        CompressedBytes = compressedBytes;
    }

    public string MeshId { get; }
    public IReadOnlyList<string> Themes { get; }
    public int FileCount { get; }
    public long CompressedBytes { get; }
}

/// <summary>One archive member and the package-relative path it is written to.</summary>
internal sealed class PlateauZipMember
{
    public PlateauZipMember(RemoteZipEntry entry, string relativePath)
    {
        Entry = entry;
        RelativePath = relativePath;
    }

    public RemoteZipEntry Entry { get; }

    /// <summary>Forward-slash path below the package root, with the archive's single wrapper folder removed.</summary>
    public string RelativePath { get; }
}

/// <summary>
/// What a PLATEAU CityGML ZIP actually holds, from its Central Directory. A member counts for a mesh only when it
/// is a <c>.gml</c> file under <c>udx/&lt;theme&gt;/</c> of a supported theme, its file name starts with a 6- or 8-digit
/// mesh code followed by the same theme, and the folder scanner would read the same mesh from that name. Nothing
/// here comes from municipality borders, and a 6-digit parent and its 8-digit children are separate codes.
/// </summary>
internal sealed class PlateauZipInventory
{
    /// <summary>Themes the PLATEAU folder scanner and importer read, with their folder aliases.</summary>
    private static readonly Dictionary<string, string> SupportedThemes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bldg"] = "bldg",
        ["brid"] = "brid",
        ["brdg"] = "brid",
        ["tran"] = "tran",
        ["veg"] = "veg",
        ["dem"] = "dem",
        ["relief"] = "dem",
        ["luse"] = "luse"
    };

    private static readonly Regex MemberFileName = new Regex(@"^(\d{8}|\d{6})_([A-Za-z]+)_[^/]*\.gml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MeshIdPattern = new Regex(@"^(\d{8}|\d{6})$", RegexOptions.CultureInvariant);

    /// <summary>Largest codelist member copied with a grid download (16 MiB, the Rust codelist limit).</summary>
    internal const long MaxCodelistBytes = 16L * 1024 * 1024;

    private readonly Dictionary<string, List<(PlateauZipMember Member, string Theme)>> byMesh;

    private PlateauZipInventory(
        Dictionary<string, List<(PlateauZipMember Member, string Theme)>> byMesh,
        IReadOnlyList<PlateauZipMember> codelists)
    {
        this.byMesh = byMesh;
        Codelists = codelists;
        Meshes = byMesh
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new PlateauZipMeshCoverage(
                pair.Key,
                pair.Value.Select(item => item.Theme).Distinct(StringComparer.Ordinal).OrderBy(theme => theme, StringComparer.Ordinal).ToArray(),
                pair.Value.Count,
                pair.Value.Sum(item => item.Member.Entry.CompressedSize)))
            .ToArray();
    }

    public IReadOnlyList<PlateauZipMeshCoverage> Meshes { get; }

    /// <summary><c>codelists/**.xml</c> members, copied with every grid download so attribute codes still resolve.</summary>
    public IReadOnlyList<PlateauZipMember> Codelists { get; }

    public static bool IsMeshId(string? value) => value is not null && MeshIdPattern.IsMatch(value);

    public static PlateauZipInventory Build(IReadOnlyList<RemoteZipEntry> entries)
    {
        string? wrapper = DetectWrapper(entries);
        var byMesh = new Dictionary<string, List<(PlateauZipMember, string)>>(StringComparer.Ordinal);
        var codelists = new List<PlateauZipMember>();
        var claimed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (RemoteZipEntry entry in entries)
        {
            if (entry.IsDirectory) continue;
            string? relative = RelativePath(entry.Name, wrapper);
            if (relative is null) continue;
            string[] segments = relative.Split('/');

            bool isCodelist = segments.Length >= 2
                && segments[0].Equals("codelists", StringComparison.OrdinalIgnoreCase)
                && segments[segments.Length - 1].EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
            string? mesh = null;
            string? theme = null;
            if (!isCodelist && !TryClassify(segments, out mesh, out theme)) continue;

            if (!IsSafe(segments))
            {
                throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The ZIP lists an unsafe member path '{entry.Name}', so its grids can't be downloaded.");
            }

            if (claimed.TryGetValue(relative, out string? other))
            {
                throw new RemoteZipException(RemoteZipFailure.Corrupt,
                    $"The ZIP lists '{other}' and '{entry.Name}' for the same file path, so its grids can't be downloaded without guessing which one is meant.");
            }

            claimed.Add(relative, entry.Name);
            if (entry.IsEncrypted || !entry.IsSupportedMethod)
            {
                throw new RemoteZipException(RemoteZipFailure.Unsupported,
                    $"ZIP member '{entry.Name}' is encrypted or uses compression method {entry.Method}, so its grids can't be downloaded.");
            }

            PlateauZipMember member = new PlateauZipMember(entry, relative);
            if (isCodelist)
            {
                if (entry.UncompressedSize > MaxCodelistBytes)
                {
                    throw new RemoteZipException(RemoteZipFailure.LimitExceeded, $"Codelist '{entry.Name}' is larger than {MaxCodelistBytes:N0} bytes.");
                }

                codelists.Add(member);
                continue;
            }

            if (!byMesh.TryGetValue(mesh!, out var list))
            {
                list = new List<(PlateauZipMember, string)>();
                byMesh.Add(mesh!, list);
            }

            list.Add((member, theme!));
        }

        return new PlateauZipInventory(byMesh, codelists);
    }

    /// <summary>Every counted member of the given meshes, in archive order of mesh then member.</summary>
    public IReadOnlyList<PlateauZipMember> MembersFor(IEnumerable<string> meshIds)
        => meshIds.SelectMany(mesh => byMesh.TryGetValue(mesh, out var list) ? list.Select(item => item.Member) : Enumerable.Empty<PlateauZipMember>()).ToArray();

    public bool Contains(string meshId) => byMesh.ContainsKey(meshId);

    private static bool TryClassify(string[] segments, out string? mesh, out string? theme)
    {
        mesh = null;
        theme = null;
        if (segments.Length < 3 || !segments[0].Equals("udx", StringComparison.OrdinalIgnoreCase)) return false;
        if (!SupportedThemes.TryGetValue(segments[1], out string? folderTheme)) return false;

        string fileName = segments[segments.Length - 1];
        Match match = MemberFileName.Match(fileName);
        if (!match.Success) return false;
        if (!SupportedThemes.TryGetValue(match.Groups[2].Value, out string? nameTheme) || nameTheme != folderTheme) return false;

        // The scanner reads the mesh from the file name, preferring an 8-digit code anywhere in it.
        string code = match.Groups[1].Value;
        if (!string.Equals(PlateauSchemaHelper.TryExtractTileIdFromPath(fileName), code, StringComparison.Ordinal)) return false;

        mesh = code;
        theme = folderTheme;
        return true;
    }

    private static string? RelativePath(string name, string? wrapper)
    {
        if (name.Length == 0) return null;
        if (wrapper is null) return name;
        return name.StartsWith(wrapper + "/", StringComparison.Ordinal) ? name.Substring(wrapper.Length + 1) : null;
    }

    private static bool IsSafe(string[] segments)
    {
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == ".." || segment.Trim().Length != segment.Length
                || segment.EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }

            foreach (char c in segment)
            {
                if (c < 0x20 || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || c == '\uFFFD')
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The single top-level folder every entry shares, when it wraps the package. Mirrors
    /// <see cref="CityGmlPackageDownloader.DetectWrapper"/>, with names compared exactly.
    /// </summary>
    internal static string? DetectWrapper(IReadOnlyList<RemoteZipEntry> entries)
    {
        string? only = null;
        foreach (RemoteZipEntry entry in entries)
        {
            string name = entry.Name;
            if (name.Length == 0) continue;
            int slash = name.IndexOf('/');
            if (slash <= 0) return null;
            string top = name.Substring(0, slash);
            if (only is null)
            {
                only = top;
            }
            else if (!string.Equals(only, top, StringComparison.Ordinal))
            {
                return null;
            }
        }

        if (only is null) return null;
        return only.Equals("udx", StringComparison.OrdinalIgnoreCase) || only.Equals("codelists", StringComparison.OrdinalIgnoreCase)
            || only.Equals("schemas", StringComparison.OrdinalIgnoreCase) || only.Equals("metadata", StringComparison.OrdinalIgnoreCase)
            || only.Equals("specification", StringComparison.OrdinalIgnoreCase)
            ? null
            : only;
    }
}
