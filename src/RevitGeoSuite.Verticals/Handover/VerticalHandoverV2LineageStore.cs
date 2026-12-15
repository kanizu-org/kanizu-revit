using System;
using System.IO;
using System.Threading;

namespace RevitGeoSuite.Verticals.Handover;

/// <summary>What a destination's lineage store holds for one model.</summary>
public enum VerticalHandoverV2RecordState
{
    /// <summary>This destination never published a handover of the model.</summary>
    None,

    /// <summary><see cref="VerticalHandoverV2Record.Document"/> is the last handover the destination published.</summary>
    Found,

    /// <summary>The record cannot be verified; the next seq is unknown, so nothing may follow it.</summary>
    Invalid,
}

/// <summary>The last successful publication of one model at one destination.</summary>
public sealed class VerticalHandoverV2Record
{
    private VerticalHandoverV2Record(VerticalHandoverV2RecordState state, string path, VerticalHandoverV2Document? document, string? text, string? reason)
    {
        State = state;
        Path = path;
        Document = document;
        Text = text;
        Reason = reason;
    }

    public VerticalHandoverV2RecordState State { get; }

    /// <summary>Full path of the record file.</summary>
    public string Path { get; }

    /// <summary>The verified document when <see cref="State"/> is Found.</summary>
    public VerticalHandoverV2Document? Document { get; }

    /// <summary>The exact published text when <see cref="State"/> is Found.</summary>
    public string? Text { get; }

    /// <summary>Why the record cannot be used when <see cref="State"/> is Invalid.</summary>
    public string? Reason { get; }

    internal static VerticalHandoverV2Record None(string path) => new(VerticalHandoverV2RecordState.None, path, null, null, null);

    internal static VerticalHandoverV2Record Found(string path, VerticalHandoverV2Document document, string text) =>
        new(VerticalHandoverV2RecordState.Found, path, document, text, null);

    internal static VerticalHandoverV2Record Invalid(string path, string reason) =>
        new(VerticalHandoverV2RecordState.Invalid, path, null, null, reason);
}

/// <summary>
/// The private lineage of one handover destination: for each model, the exact text of the last
/// handover the destination published, and the lock that serializes its writers. It lives in a hidden
/// <c>.kanizu-lineage</c> folder beside the public output and outside every package payload, so it
/// survives exports that publish nothing, other models' exports and replaced packages, and is never
/// itself published, hashed or pushed. A record is written only after its handover was published.
/// </summary>
public sealed class VerticalHandoverV2LineageStore
{
    public const string FolderName = HandoverLineageLayout.FolderName;

    private VerticalHandoverV2LineageStore(string directory)
    {
        Directory = directory;
    }

    /// <summary>Full path of the store folder.</summary>
    public string Directory { get; }

    /// <summary>Full path of the lock file every writer of this destination holds while it publishes.</summary>
    public string LockPath => HandoverLineageLayout.LockPath(Directory);

    /// <summary>The store of the destination folder <paramref name="destinationDirectory"/>.</summary>
    public static VerticalHandoverV2LineageStore At(string destinationDirectory) =>
        new(HandoverLineageLayout.StoreDirectory(destinationDirectory));

    /// <summary>
    /// Waits until no other writer, in any process or on any machine, holds this destination, then holds it
    /// until disposed. The lock is an open handle that shares nothing, so the operating system (or the file
    /// server, when the session drops) releases it when the holder exits or dies.
    /// </summary>
    /// <param name="wait">How long to wait for another writer; ten minutes when null.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while waiting.</exception>
    /// <exception cref="IOException">The destination is unavailable, or another writer kept it for all of <paramref name="wait"/>.</exception>
    public IDisposable Lock(CancellationToken cancellationToken, TimeSpan? wait = null) =>
        HandoverLineageLayout.Lock(Directory, cancellationToken, wait);

    /// <summary>Full path of <paramref name="model"/>'s record.</summary>
    public string RecordPath(string model) => HandoverLineageLayout.RecordPath(Directory, model);

    /// <summary>The last handover of <paramref name="model"/> this destination published, verified.</summary>
    public VerticalHandoverV2Record Read(string model)
    {
        string path = RecordPath(model);
        if (!File.Exists(path))
        {
            return VerticalHandoverV2Record.None(path);
        }

        try
        {
            VerticalHandoverV2Document document = VerticalHandoverV2Lineage.ReadVerified(path, out string text);
            return string.Equals(document.Model, model, StringComparison.Ordinal)
                ? VerticalHandoverV2Record.Found(path, document, text)
                : VerticalHandoverV2Record.Invalid(path, $"the lineage record '{path}' is of model '{document.Model}', not '{model}'");
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
        {
            return VerticalHandoverV2Record.Invalid(
                path,
                $"the lineage record '{path}' cannot be verified ({ex.Message}), so the next seq of model '{model}' at this destination is unknown; " +
                "delete that file to start a new sequence on purpose");
        }
    }

    /// <summary>
    /// Records <paramref name="text"/>, a published, verified handover, as its model's latest here. The
    /// caller holds <see cref="Lock"/>. Never moves a record back: a seq at or below the recorded one is ignored.
    /// </summary>
    /// <exception cref="InvalidDataException"><paramref name="text"/> is not a verified handover.</exception>
    public void Write(string text)
    {
        VerticalHandoverV2Document document;
        string? problem;
        try
        {
            document = VerticalCirculationHandoverV2Exporter.Deserialize(text);
            problem = VerticalHandoverV2Lineage.Verify(document);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is ArgumentException || ex is InvalidCastException || ex is OverflowException)
        {
            throw new InvalidDataException($"Refusing to record a handover that cannot be read: {ex.Message}", ex);
        }

        if (problem != null)
        {
            throw new InvalidDataException($"Refusing to record an unverified handover: {problem}");
        }

        VerticalHandoverV2Record current = Read(document.Model);
        if (current.State == VerticalHandoverV2RecordState.Found
            && (current.Document!.Seq > document.Seq || string.Equals(current.Text, text, StringComparison.Ordinal)))
        {
            return;
        }

        VerticalCirculationHandoverV2Exporter.WriteTextAtomically(current.Path, text);
    }
}
