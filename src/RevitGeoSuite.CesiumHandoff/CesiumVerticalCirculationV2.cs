using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Verticals.Handover;

namespace RevitGeoSuite.CesiumHandoff;

/// <summary>What a destination already holds of one model's vertical-circulation handovers.</summary>
public enum CesiumVerticalCirculationHeadState
{
    /// <summary>No published handover of the model: the next one starts at seq 1.</summary>
    None,

    /// <summary>The latest published handover is <see cref="CesiumVerticalCirculationHead.Path"/>.</summary>
    Found,

    /// <summary>The history cannot be read or is forked; nothing may be chained to it.</summary>
    Invalid,
}

/// <summary>The latest handover a destination holds for one model, by <c>seq</c>.</summary>
public sealed class CesiumVerticalCirculationHead
{
    private CesiumVerticalCirculationHead(CesiumVerticalCirculationHeadState state, string? path, ulong seq, string? handoverId, string? reason)
    {
        State = state;
        Path = path;
        Seq = seq;
        HandoverId = handoverId;
        Reason = reason;
    }

    public CesiumVerticalCirculationHeadState State { get; }

    /// <summary>Full path of the latest published document when <see cref="State"/> is Found.</summary>
    public string? Path { get; }

    public ulong Seq { get; }

    public string? HandoverId { get; }

    /// <summary>Why the history cannot be used when <see cref="State"/> is Invalid.</summary>
    public string? Reason { get; }

    public static CesiumVerticalCirculationHead None { get; } = new(CesiumVerticalCirculationHeadState.None, null, 0, null, null);

    public static CesiumVerticalCirculationHead Found(string path, ulong seq, string handoverId) =>
        new(CesiumVerticalCirculationHeadState.Found, path, seq, handoverId, null);

    public static CesiumVerticalCirculationHead Invalid(string reason) =>
        new(CesiumVerticalCirculationHeadState.Invalid, null, 0, null, reason);
}

/// <summary>
/// A staged <c>vertical_circulation.v2.json</c> for <see cref="CesiumPackageLayoutBuilder.WriteManifest"/>
/// to declare, with the way to read the destination's latest handover again just before the manifest is
/// written, so a handover another sender published in between is noticed.
/// </summary>
public sealed class CesiumVerticalCirculationV2Input
{
    public CesiumVerticalCirculationV2Input(string path, Func<CesiumVerticalCirculationHead> currentHead)
    {
        Path = string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("A path is required.", nameof(path)) : path;
        CurrentHead = currentHead ?? throw new ArgumentNullException(nameof(currentHead));
    }

    /// <summary>Absolute or package-relative path of the staged document, inside <c>gis/</c>.</summary>
    public string Path { get; }

    public Func<CesiumVerticalCirculationHead> CurrentHead { get; }
}

/// <summary>
/// The package side of Revit's <c>kanizu.vertical-circulation</c> v2 handover: finds the last handover
/// a destination published for a model, chains a freshly exported one to it, and decides whether a
/// manifest may name it in <c>gis.verticalCirculationV2</c>.
/// </summary>
public static class CesiumVerticalCirculationV2
{
    public const string FileName = "vertical_circulation.v2.json";

    public const string PackagePath = "gis/" + FileName;

    private const string SchemaName = "kanizu.vertical-circulation";

    private const string SourceRevit = "revit";

    /// <summary>
    /// The latest handover of <paramref name="modelId"/> among the published versions of a station folder
    /// (<c>revit/&lt;model&gt;/&lt;version&gt;/</c>) and the station's lineage record, whichever has the
    /// higher seq. Versions without a readable manifest are skipped as Kanizu skips them. The history is
    /// Invalid when a version declares a handover it cannot back, the record cannot be read, two handovers
    /// with one seq differ in id or parent, a handover does not continue the one with the seq below it, or an
    /// unrecorded head does not match its manifest's <c>contentHash</c>.
    /// </summary>
    public static CesiumVerticalCirculationHead FindStationHead(string stationFolder, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return CesiumVerticalCirculationHead.Invalid("the model has no model id");
        }

        string model = modelId!.Trim();
        var published = new List<KnownHandover>();
        string? problem = ReadRecord(CesiumVerticalCirculationDestination.StationFolder(stationFolder), model, out KnownHandover? record)
            ?? ReadStationHandovers(stationFolder, model, published);
        return problem != null ? CesiumVerticalCirculationHead.Invalid(problem) : Combine(published, record);
    }

    private static string? ReadStationHandovers(string stationFolder, string modelId, List<KnownHandover> published)
    {
        string revit = Path.Combine(Path.GetFullPath(stationFolder), CesiumStationFolder.RevitDirectoryName);
        if (!Directory.Exists(revit))
        {
            return null;
        }

        string idPart = modelId.Replace("-", string.Empty);
        idPart = (idPart.Length > 8 ? idPart.Substring(0, 8) : idPart).ToLowerInvariant();
        try
        {
            IEnumerable<string> versions = Directory.EnumerateDirectories(revit)
                .Where(model =>
                {
                    string name = Path.GetFileName(model).ToLowerInvariant();
                    return !name.StartsWith(".", StringComparison.Ordinal)
                        && (name == idPart || name.EndsWith("-" + idPart, StringComparison.Ordinal));
                })
                .SelectMany(Directory.EnumerateDirectories)
                .Where(version => !Path.GetFileName(version).StartsWith(".", StringComparison.Ordinal));
            foreach (string version in versions)
            {
                string? problem = ReadPublished(version, modelId, published);
                if (problem != null)
                {
                    return problem;
                }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return $"the station folder '{stationFolder}' cannot be read ({ex.Message})";
        }

        return null;
    }

    /// <summary>
    /// The later of the handover the package at <paramref name="packageRoot"/> declares, when that package
    /// is of <paramref name="modelId"/>, and the destination's lineage record of the model, which outlives
    /// packages of other models and packages that declared none. None when neither exists; Invalid on the
    /// same contradictions as <see cref="FindStationHead"/>.
    /// </summary>
    public static CesiumVerticalCirculationHead FindPackageHead(string packageRoot, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return CesiumVerticalCirculationHead.Invalid("the model has no model id");
        }

        string model = modelId!.Trim();
        string root = Path.GetFullPath(packageRoot);
        var published = new List<KnownHandover>();
        string? problem = ReadRecord(CesiumVerticalCirculationDestination.InPlace(packageRoot), model, out KnownHandover? record);
        if (problem is null && File.Exists(Path.Combine(root, "cesium-package.json")))
        {
            problem = CesiumStationFolder.TryReadManifest(root) is null
                ? $"the package manifest in '{root}' cannot be read"
                : ReadPublished(root, model, published);
        }

        return problem != null ? CesiumVerticalCirculationHead.Invalid(problem) : Combine(published, record);
    }

    /// <summary>Adds the handover the package at <paramref name="packageRoot"/> declares, when it is a package of <paramref name="modelId"/>.</summary>
    private static string? ReadPublished(string packageRoot, string modelId, List<KnownHandover> published)
    {
        CesiumPackageManifest? manifest = CesiumStationFolder.TryReadManifest(packageRoot);
        if (manifest?.Gis?.VerticalCirculationV2 is null
            || !string.Equals(manifest.Source?.ModelId?.Trim(), modelId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? problem = ReadDeclared(packageRoot, manifest.Gis.VerticalCirculationV2, modelId, out string path, out Header? header);
        if (problem is null)
        {
            published.Add(new KnownHandover(path, header!, Path.GetFullPath(packageRoot), manifest));
        }

        return problem;
    }

    /// <summary>
    /// The head of everything a destination holds of one model. Handovers with one seq must agree on id and
    /// parent, and a handover must continue the one whose seq is one below it; a gap is a pruned history and
    /// is accepted. A published head the record does not vouch for is adopted only when its package still
    /// matches its manifest's <c>contentHash</c>: a package whose files were swapped without its manifest
    /// (an interrupted in-place publication) never becomes a parent.
    /// </summary>
    private static CesiumVerticalCirculationHead Combine(List<KnownHandover> published, KnownHandover? record)
    {
        List<KnownHandover> all = published.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToList();
        if (record != null)
        {
            all.Insert(0, record);
        }

        if (all.Count == 0)
        {
            return CesiumVerticalCirculationHead.None;
        }

        List<IGrouping<ulong, KnownHandover>> bySeq = all.GroupBy(entry => entry.Header.Seq).OrderBy(group => group.Key).ToList();
        foreach (IGrouping<ulong, KnownHandover> group in bySeq)
        {
            KnownHandover first = group.First();
            KnownHandover? other = group.FirstOrDefault(entry => !first.SameHandover(entry));
            if (other != null)
            {
                return CesiumVerticalCirculationHead.Invalid(
                    $"two handovers of this model have seq {group.Key} with different handover ids or parents " +
                    $"('{first.Path}' is {first.Describe()}, '{other.Path}' is {other.Describe()}); " +
                    "remove the one that should not count, then send again");
            }
        }

        for (int i = 1; i < bySeq.Count; i++)
        {
            KnownHandover lower = bySeq[i - 1].First();
            KnownHandover upper = bySeq[i].First();
            if (upper.Header.Seq == lower.Header.Seq + 1
                && !string.Equals(upper.Header.ParentHandoverId, lower.Header.HandoverId, StringComparison.Ordinal))
            {
                return CesiumVerticalCirculationHead.Invalid(
                    $"'{upper.Path}' has seq {upper.Header.Seq} but does not continue the seq {lower.Header.Seq} handover '{lower.Path}' " +
                    $"(its parent is '{upper.Header.ParentHandoverId ?? "(none)"}', not '{lower.Header.HandoverId}'); " +
                    "remove the one that should not count, then send again");
            }
        }

        List<KnownHandover> top = bySeq[bySeq.Count - 1].ToList();
        List<KnownHandover> publishedTop = top.Where(entry => !entry.IsRecord).ToList();
        if (publishedTop.Count == 0)
        {
            return CesiumVerticalCirculationHead.Found(top[0].Path, top[0].Header.Seq, top[0].Header.HandoverId);
        }

        if (publishedTop.Count == top.Count)
        {
            foreach (KnownHandover entry in publishedTop)
            {
                string? problem = CheckContentHash(entry);
                if (problem != null)
                {
                    return CesiumVerticalCirculationHead.Invalid(problem);
                }
            }
        }

        KnownHandover head = publishedTop[0];
        return CesiumVerticalCirculationHead.Found(head.Path, head.Header.Seq, head.Header.HandoverId);
    }

    /// <summary>Why a published package's files are not the ones its manifest's <c>contentHash</c> covers, or null when they are.</summary>
    private static string? CheckContentHash(KnownHandover published)
    {
        string root = published.PackageRoot!;
        CesiumPackageManifest manifest = published.Manifest!;
        string actual;
        try
        {
            List<string> payload = CesiumPackagePayloadResolver.Resolve(root, new CesiumPackageManifest { Tiles = manifest.Tiles, Gis = manifest.Gis });
            actual = CesiumPackageContentHasher.Compute(root, payload);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
        {
            return $"the package '{root}' cannot be checked against its manifest's contentHash ({ex.Message})";
        }

        return string.Equals(actual, manifest.ContentHash, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"the files of the package '{root}' do not match its manifest's contentHash, so the handover it declares was never published whole " +
              "(a publication was interrupted, or its files were changed); replace or remove that package, then send again";
    }

    /// <summary>
    /// Chains the freshly exported document at <paramref name="stagedPath"/> to the destination's latest
    /// handover with <paramref name="resequence"/> (the Verticals lineage), and returns it for the manifest
    /// to declare. When that cannot be done safely the staged document is removed, a warning says why, and
    /// null is returned: the package then carries no vertical-circulation review data.
    /// </summary>
    public static CesiumVerticalCirculationV2Input? Prepare(
        string? stagedPath,
        string? modelId,
        Func<CesiumVerticalCirculationHead> currentHead,
        Action<string, string?> resequence,
        ICollection<string> warnings)
    {
        if (currentHead is null)
        {
            throw new ArgumentNullException(nameof(currentHead));
        }

        if (resequence is null)
        {
            throw new ArgumentNullException(nameof(resequence));
        }

        if (string.IsNullOrWhiteSpace(stagedPath) || !File.Exists(stagedPath))
        {
            return null;
        }

        string? problem;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            problem = "the model has no model id; georeference the model and save it to give it one";
        }
        else
        {
            CesiumVerticalCirculationHead head = currentHead();
            problem = head.State == CesiumVerticalCirculationHeadState.Invalid ? head.Reason : null;
            if (problem is null)
            {
                try
                {
                    resequence(stagedPath!, head.State == CesiumVerticalCirculationHeadState.Found ? head.Path : null);
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    problem = ex.Message;
                }
            }
        }

        if (problem is null)
        {
            return new CesiumVerticalCirculationV2Input(stagedPath!, currentHead);
        }

        Omit(stagedPath!, problem, warnings);
        return null;
    }

    /// <summary>
    /// Publishes a staged package to <paramref name="destination"/> while holding the destination's
    /// publication lock, from reading its latest handover to recording the published one: the staged
    /// handover is chained to that head (<see cref="Prepare"/>), the manifest is written, the package is
    /// published, the declared handover becomes the destination's lineage record, and
    /// <paramref name="onPublished"/> runs. Cooperating writers on any machine therefore never chain two
    /// handovers to the same head. Cancellation is honoured until the package is published.
    /// </summary>
    /// <exception cref="IOException">The destination cannot be locked: it is unavailable, or another writer kept it.</exception>
    public static CesiumPackageLayout PublishPackage(
        CesiumVerticalCirculationDestination destination,
        CesiumPackageLayoutBuilder builder,
        CesiumPackageLayout staging,
        CesiumPackageBuildInputs inputs,
        string? stagedSidecarPath,
        Action<string, string?> resequence,
        ICollection<string> warnings,
        Action onPublished,
        CancellationToken cancellationToken,
        out CesiumPackageManifest manifest)
    {
        if (destination is null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (inputs is null)
        {
            throw new ArgumentNullException(nameof(inputs));
        }

        if (onPublished is null)
        {
            throw new ArgumentNullException(nameof(onPublished));
        }

        using (destination.Lock(cancellationToken))
        {
            string? modelId = inputs.ModelId;
            Func<CesiumVerticalCirculationHead> currentHead = () => destination.FindHead(modelId);
            RecordPublishedHead(destination, modelId, warnings);
            inputs.GisVerticalCirculationV2 = Prepare(
                stagedSidecarPath,
                modelId,
                currentHead,
                resequence,
                warnings);
            manifest = builder.WriteManifest(staging, inputs, warnings);
            cancellationToken.ThrowIfCancellationRequested();
            CesiumPackageLayout published = destination.Publish(builder, staging, manifest);
            if (manifest.Gis?.VerticalCirculationV2 is string declared)
            {
                Record(destination, Path.Combine(published.RootDirectory, declared.Replace('/', Path.DirectorySeparatorChar)), warnings);
            }

            onPublished();
            return published;
        }
    }

    /// <summary>
    /// Before anything is published, records the published handovers the destination's lineage record does
    /// not hold yet: at a station, the sending model's latest version; in place, the handover of the package
    /// about to be replaced, whichever model it is of, so switching models does not lose it. Only a head
    /// <see cref="FindHead"/> proves is recorded. An in-place package whose handover cannot be proven is
    /// replaced with a warning, and the record is left as it is. Never stops the publication.
    /// </summary>
    private static void RecordPublishedHead(CesiumVerticalCirculationDestination destination, string? incomingModelId, ICollection<string> warnings)
    {
        string? model = destination.ModelWithPublishedHandover(incomingModelId);
        if (model is null)
        {
            return;
        }

        CesiumVerticalCirculationHead head = destination.FindHead(model);
        if (head.State == CesiumVerticalCirculationHeadState.Found
            && !string.Equals(Path.GetDirectoryName(head.Path), destination.StoreDirectory, StringComparison.OrdinalIgnoreCase))
        {
            Record(destination, head.Path!, warnings);
        }
        else if (head.State == CesiumVerticalCirculationHeadState.Invalid && destination.ReplacesPackage)
        {
            warnings.Add(
                $"The vertical-circulation handover of model '{model}' in the package being replaced was not recorded in '{destination.StoreDirectory}': " +
                $"{head.Reason}. Its lineage record was left as it is.");
        }
    }

    /// <summary>
    /// Records the published handover at <paramref name="documentPath"/> as its model's latest at the destination.
    /// Never moves a record back and never replaces an unreadable one. Callers pass only handovers already checked
    /// against the record (<see cref="Combine"/>, <see cref="CheckDeclaration"/>). A failure only warns: the package
    /// is already published, or is published anyway.
    /// </summary>
    private static void Record(CesiumVerticalCirculationDestination destination, string documentPath, ICollection<string> warnings)
    {
        string? problem;
        try
        {
            string text = File.ReadAllText(documentPath);
            Header header = Header.Parse(text, documentPath);
            problem = ReadRecord(destination, header.Model, out KnownHandover? current);
            if (problem is null && (current is null || current.Header.Seq < header.Seq))
            {
                HandoverLineageLayout.WriteTextAtomically(destination.RecordPath(header.Model), text);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
        {
            problem = ex.Message;
        }

        if (problem != null)
        {
            warnings.Add(
                $"The vertical-circulation handover '{documentPath}' was not recorded in '{destination.StoreDirectory}' ({problem}). " +
                "The lineage record was left as it is.");
        }
    }

    /// <summary>
    /// The last handover of <paramref name="modelId"/> the destination recorded, in <paramref name="record"/>
    /// (null when there is none), or why it cannot be used. Its content hashes are verified when it is chained to
    /// (<see cref="Prepare"/>'s resequence), so a record that fails there stops publication of review data as well.
    /// </summary>
    private static string? ReadRecord(CesiumVerticalCirculationDestination destination, string modelId, out KnownHandover? record)
    {
        record = null;
        string path = destination.RecordPath(modelId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            Header header = Header.Read(path);
            if (!string.Equals(header.Model, modelId, StringComparison.Ordinal))
            {
                return $"the lineage record '{path}' is of model '{header.Model}', not '{modelId}'";
            }

            record = new KnownHandover(path, header, null, null);
            return null;
        }
        catch (InvalidDataException ex)
        {
            return $"the lineage record '{path}' cannot be read ({ex.Message}), so the next seq of this model at this destination is unknown; " +
                   "delete that file to start a new sequence on purpose";
        }
    }

    /// <summary>
    /// Why the staged document at <paramref name="fullPath"/> may not be declared by a manifest with
    /// <paramref name="modelId"/> and <paramref name="gisEpsg"/> at a destination whose latest handover is
    /// <paramref name="head"/>, or null when it may.
    /// </summary>
    internal static string? CheckDeclaration(string fullPath, string? modelId, int? gisEpsg, CesiumVerticalCirculationHead head)
    {
        Header header;
        try
        {
            header = Header.Read(fullPath);
        }
        catch (InvalidDataException ex)
        {
            return ex.Message;
        }

        if (string.IsNullOrWhiteSpace(modelId) || !string.Equals(header.Model, modelId, StringComparison.Ordinal))
        {
            return $"its model '{header.Model}' is not the package's source.modelId '{modelId}'";
        }

        if (!gisEpsg.HasValue || gisEpsg.Value <= 0 || header.Epsg != (ulong)gisEpsg.Value)
        {
            return $"its frame EPSG {header.Epsg} is not the package's crs.gisEpsg {gisEpsg?.ToString() ?? "(none)"}";
        }

        if (header.Complete)
        {
            return "it claims a complete scope, which a Revit export cannot prove";
        }

        switch (head.State)
        {
            case CesiumVerticalCirculationHeadState.Invalid:
                return head.Reason;
            case CesiumVerticalCirculationHeadState.None:
                return header.Seq == 1 && header.ParentHandoverId is null
                    ? null
                    : $"the destination holds no earlier handover of this model, but this one has seq {header.Seq}";
            default:
                bool same = header.Seq == head.Seq && string.Equals(header.HandoverId, head.HandoverId, StringComparison.Ordinal);
                bool next = head.Seq < ulong.MaxValue && header.Seq == head.Seq + 1
                    && string.Equals(header.ParentHandoverId, head.HandoverId, StringComparison.Ordinal);
                return same || next
                    ? null
                    : $"the destination's latest handover is now seq {head.Seq} ('{head.HandoverId}'), published while this export ran; send again";
        }
    }

    /// <summary>Removes a staged document the package will not declare, with a warning saying why.</summary>
    internal static void Omit(string fullPath, string reason, ICollection<string>? warnings)
    {
        string message = $"This package carries no vertical-circulation review data ({FileName}): {reason}.";
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{message} The staged file '{fullPath}' could not be removed: {ex.Message}", ex);
        }

        warnings?.Add(message);
    }

    private static string? ReadDeclared(string packageRoot, string declared, string modelId, out string fullPath, out Header? header)
    {
        header = null;
        string root = Path.GetFullPath(packageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        fullPath = string.Empty;
        try
        {
            string relative = CesiumPackagePayloadResolver
                .Resolve(root, new CesiumPackageManifest { Gis = new CesiumPackageGis { VerticalCirculationV2 = declared } })
                .Single();
            fullPath = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            header = Header.Read(fullPath);
        }
        catch (Exception ex) when (ex is InvalidOperationException || ex is InvalidDataException)
        {
            return $"'{root}' declares a vertical-circulation handover that cannot be read ({ex.Message})";
        }

        return string.Equals(header.Model, modelId.Trim(), StringComparison.Ordinal)
            ? null
            : $"'{fullPath}' is a handover of model '{header.Model}', not '{modelId}'";
    }

    /// <summary>The top-level fields of a v2 document that decide where it fits in a sequence.</summary>
    private sealed class Header
    {
        public string Model { get; private set; } = string.Empty;

        public ulong Epsg { get; private set; }

        public ulong Seq { get; private set; }

        public string HandoverId { get; private set; } = string.Empty;

        public string? ParentHandoverId { get; private set; }

        public bool Complete { get; private set; }

        /// <exception cref="InvalidDataException">The file is missing, not JSON, or not a Revit v2 handover.</exception>
        public static Header Read(string path)
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                throw new InvalidDataException($"'{path}' cannot be read as a vertical-circulation v2 document ({ex.Message})", ex);
            }

            return Parse(text, path);
        }

        /// <exception cref="InvalidDataException"><paramref name="text"/> is not JSON or not a Revit v2 handover.</exception>
        public static Header Parse(string text, string path)
        {
            try
            {
                JObject root;
                using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None })
                {
                    root = JObject.Load(reader);
                }

                if (!string.Equals((string?)root["schema"], SchemaName, StringComparison.Ordinal)
                    || root["schema_version"]?.Type != JTokenType.Integer
                    || (long)root["schema_version"]! != 2)
                {
                    throw new InvalidDataException("it is not a kanizu.vertical-circulation v2 document");
                }

                if (!string.Equals((string?)root["source"], SourceRevit, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"its source is '{(string?)root["source"]}', not 'revit'");
                }

                ulong seq = root["seq"]?.Type == JTokenType.Integer ? (ulong)root["seq"]! : 0;
                string handoverId = (string?)root["handover_id"] ?? string.Empty;
                if (seq == 0 || handoverId.Length == 0)
                {
                    throw new InvalidDataException("it has no seq of 1 or more and a handover_id");
                }

                JToken? parent = root["parent_handover_id"];
                JToken? complete = (root["scope"] as JObject)?["complete"];
                JToken? epsg = (root["frame"] as JObject)?["epsg"];
                if (complete?.Type != JTokenType.Boolean || epsg?.Type != JTokenType.Integer)
                {
                    throw new InvalidDataException("it has no scope.complete flag and frame.epsg code");
                }

                if (parent != null && parent.Type != JTokenType.Null && parent.Type != JTokenType.String)
                {
                    throw new InvalidDataException("its parent_handover_id is not a string");
                }
                return new Header
                {
                    Model = (string?)root["model"] ?? string.Empty,
                    Epsg = (ulong)epsg,
                    Seq = seq,
                    HandoverId = handoverId,
                    ParentHandoverId = parent is null || parent.Type == JTokenType.Null ? null : (string?)parent,
                    Complete = (bool)complete,
                };
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is InvalidCastException
                                       || ex is OverflowException || ex is InvalidOperationException)
            {
                throw new InvalidDataException($"'{path}' cannot be read as a vertical-circulation v2 document ({ex.Message})", ex);
            }
        }
    }

    /// <summary>One handover a destination holds of a model: a published package's declared document, or the lineage record.</summary>
    private sealed class KnownHandover
    {
        public KnownHandover(string path, Header header, string? packageRoot, CesiumPackageManifest? manifest)
        {
            Path = path;
            Header = header;
            PackageRoot = packageRoot;
            Manifest = manifest;
        }

        public string Path { get; }

        public Header Header { get; }

        /// <summary>The package that declares it; null for the lineage record.</summary>
        public string? PackageRoot { get; }

        public CesiumPackageManifest? Manifest { get; }

        public bool IsRecord => PackageRoot is null;

        /// <summary>The handover id does not cover the parent, so one handover is the same id and the same parent.</summary>
        public bool SameHandover(KnownHandover other) =>
            string.Equals(Header.HandoverId, other.Header.HandoverId, StringComparison.Ordinal)
            && string.Equals(Header.ParentHandoverId, other.Header.ParentHandoverId, StringComparison.Ordinal);

        public string Describe() =>
            $"seq {Header.Seq} '{Header.HandoverId}' with parent '{Header.ParentHandoverId ?? "(none)"}'";
    }
}

/// <summary>Where a package is published: a versioned station folder, or one package replaced in place.</summary>
public sealed class CesiumVerticalCirculationDestination
{
    private readonly string _folder;
    private readonly bool _versioned;

    private CesiumVerticalCirculationDestination(string folder, bool versioned, string lineageRoot)
    {
        _folder = folder;
        _versioned = versioned;
        StoreDirectory = HandoverLineageLayout.StoreDirectory(lineageRoot);
    }

    /// <summary>The destination's lineage records and publication lock, outside every package payload.</summary>
    public string StoreDirectory { get; }

    /// <summary>Full path of the lock file every cooperating writer holds while it publishes here.</summary>
    public string LockPath => HandoverLineageLayout.LockPath(StoreDirectory);

    /// <summary>A station folder: versions go to <c>revit/&lt;model&gt;/&lt;version&gt;/</c>; the lineage lives in <c>revit/.kanizu-lineage</c>.</summary>
    public static CesiumVerticalCirculationDestination StationFolder(string stationFolder) =>
        new(stationFolder, versioned: true, Path.Combine(Path.GetFullPath(stationFolder), CesiumStationFolder.RevitDirectoryName));

    /// <summary>One package replaced in place; the lineage lives in <c>.kanizu-lineage</c> beside its <c>tiles</c> and <c>gis</c>.</summary>
    public static CesiumVerticalCirculationDestination InPlace(string packageRoot) =>
        new(packageRoot, versioned: false, packageRoot);

    /// <summary>Full path of the record of the last handover of <paramref name="modelId"/> published here.</summary>
    public string RecordPath(string modelId) => HandoverLineageLayout.RecordPath(StoreDirectory, modelId);

    /// <summary>Holds this destination against every other cooperating writer, in any process or on any machine, until disposed.</summary>
    /// <exception cref="IOException">The destination is unavailable, or another writer kept it for all of <paramref name="wait"/>.</exception>
    public IDisposable Lock(CancellationToken cancellationToken, TimeSpan? wait = null) =>
        HandoverLineageLayout.Lock(StoreDirectory, cancellationToken, wait);

    /// <summary>True when publishing replaces the package at the destination, false when it adds a version.</summary>
    internal bool ReplacesPackage => !_versioned;

    /// <summary>
    /// The model whose published handover a publication here must record first, or null: the sending model at a
    /// station, and in place the model of the package about to be replaced, when that package declares a handover.
    /// </summary>
    internal string? ModelWithPublishedHandover(string? incomingModelId)
    {
        string? model = _versioned
            ? incomingModelId
            : CesiumStationFolder.TryReadManifest(Path.GetFullPath(_folder)) is { Gis.VerticalCirculationV2: not null } manifest
                ? manifest.Source?.ModelId
                : null;
        return string.IsNullOrWhiteSpace(model) ? null : model!.Trim();
    }

    public CesiumVerticalCirculationHead FindHead(string? modelId) => _versioned
        ? CesiumVerticalCirculationV2.FindStationHead(_folder, modelId)
        : CesiumVerticalCirculationV2.FindPackageHead(_folder, modelId);

    internal CesiumPackageLayout Publish(CesiumPackageLayoutBuilder builder, CesiumPackageLayout staging, CesiumPackageManifest manifest) => _versioned
        ? CesiumStationFolder.Publish(staging, _folder, manifest)
        : builder.PublishLayout(staging, _folder);
}
