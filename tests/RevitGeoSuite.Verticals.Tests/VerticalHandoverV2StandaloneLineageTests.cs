using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using Xunit;

namespace RevitGeoSuite.Verticals.Tests;

/// <summary>
/// The lineage of a standalone <c>vertical_circulation.v2.json</c> survives failed, skipped, interrupted
/// and other models' exports, concurrent writers are serialized by a lock no dead writer can keep, and a
/// file the folder did not publish is never replaced or removed. Synthetic stairs only.
/// </summary>
public sealed class VerticalHandoverV2StandaloneLineageTests : IDisposable
{
    private const string ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a";
    private const uint Epsg = 6677;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vc-standalone-tests", Guid.NewGuid().ToString("N"));

    public VerticalHandoverV2StandaloneLineageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string SidecarPath => Path.Combine(_root, VerticalCirculationHandoverV2Exporter.DefaultFileName);

    private VerticalHandoverV2LineageStore Store => VerticalHandoverV2LineageStore.At(_root);

    private VerticalHandoverV2LineageStore Other => VerticalHandoverV2LineageStore.At(Path.Combine(_root, "dest"));

    private static VerticalHandoverV2Options Options(string model = ModelId) => new()
    {
        Epsg = Epsg,
        StationName = "Synthetic Station",
        Model = model,
    };

    private static VerticalHandoverStairInput[] Stairs(double length = 6d) => new[]
    {
        new VerticalHandoverStairInput("m|st-1|0", StairTestFixtures.CreateStraightStair("m|st-1|0", length: length, width: 2d), "1F", "2F"),
    };

    private string? Write(ICollection<string> warnings, double length = 6d, string model = ModelId) =>
        VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, Options(model), warnings, stairs: Stairs(length));

    private string? WriteFailing(ICollection<string> warnings)
    {
        VerticalHandoverV2Options options = Options();
        options.PointTransform = _ => new VerticalPoint2D(double.NaN, 0d);
        return VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, options, warnings, stairs: Stairs());
    }

    private JObject Public() => JObject.Parse(File.ReadAllText(SidecarPath));

    private static (ulong Seq, string? Parent, string Id) Lineage(JObject doc) =>
        ((ulong)doc["seq"]!, (string?)doc["parent_handover_id"], (string)doc["handover_id"]!);

    private static VerticalHandoverV2Document Draft(double length, string model = ModelId) =>
        VerticalCirculationHandoverV2Exporter.Build(new VerticalHandoverV2Options { Epsg = Epsg, Model = model, Complete = false }, stairs: Stairs(length));

    // ---- lineage across exports that publish nothing ----

    [Fact]
    public void FailedExportBetweenChanges_ContinuesTheSequence()
    {
        var warnings = new List<string>();
        Write(warnings);
        string first = Lineage(Public()).Id;

        Assert.Null(WriteFailing(warnings));
        Assert.False(File.Exists(SidecarPath));
        Write(warnings, length: 7d);

        Assert.Equal((2UL, first), (Lineage(Public()).Seq, Lineage(Public()).Parent));
    }

    [Fact]
    public void ExportWithoutElementsOrModelIdBetweenChanges_ContinuesTheSequence()
    {
        var warnings = new List<string>();
        Write(warnings);
        string first = Lineage(Public()).Id;

        Assert.Null(VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, Options(), warnings));
        Assert.Null(Write(warnings, model: " "));
        Assert.False(File.Exists(SidecarPath));
        Write(warnings, length: 7d);

        Assert.Equal((2UL, first), (Lineage(Public()).Seq, Lineage(Public()).Parent));
    }

    [Fact]
    public void RetryWithTheSameContentAfterAFailure_RepublishesTheRecordedHandoverUnchanged()
    {
        var warnings = new List<string>();
        Write(warnings);
        byte[] published = File.ReadAllBytes(SidecarPath);

        WriteFailing(warnings);
        Write(warnings);

        Assert.Equal(published, File.ReadAllBytes(SidecarPath));
    }

    [Fact]
    public void Withdraw_RemovesOnlyAFileThisFolderPublished_AndKeepsItsLineage()
    {
        var warnings = new List<string>();
        Write(warnings);
        string first = Lineage(Public()).Id;

        VerticalHandoverV2SidecarWriter.Withdraw(SidecarPath, warnings);
        Assert.False(File.Exists(SidecarPath));
        Write(warnings, length: 7d);

        Assert.Empty(warnings);
        Assert.Equal((2UL, first), (Lineage(Public()).Seq, Lineage(Public()).Parent));
    }

    // ---- files the folder did not publish ----

    [Theory]
    [InlineData("{\"note\":\"written by another tool\"}")]
    [InlineData("not json at all")]
    public void FileThisFolderDidNotWrite_IsNeitherReplacedNorRemoved(string foreign)
    {
        var warnings = new List<string>();
        File.WriteAllText(SidecarPath, foreign);

        Assert.Null(Write(warnings));
        Assert.Null(VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, Options(), warnings));
        Assert.Null(WriteFailing(warnings));
        VerticalHandoverV2SidecarWriter.Withdraw(SidecarPath, warnings);

        Assert.Equal(foreign, File.ReadAllText(SidecarPath));
        Assert.Contains(warnings, w => w.Contains("left untouched", StringComparison.Ordinal));
    }

    [Fact]
    public void StaleCopyOfAnEarlierHandover_IsNotReusedAsNewEvidenceOrReplaced()
    {
        var warnings = new List<string>();
        Write(warnings);
        byte[] seq1 = File.ReadAllBytes(SidecarPath);
        Write(warnings, length: 7d);
        File.WriteAllBytes(SidecarPath, seq1);

        Assert.Null(Write(warnings, length: 6d));

        Assert.Equal(seq1, File.ReadAllBytes(SidecarPath));
        Assert.Contains(warnings, w => w.Contains("seq 2", StringComparison.Ordinal));
        Assert.Equal(2UL, Store.Read(ModelId).Document!.Seq);
    }

    [Fact]
    public void FileWrittenBeforeTheLineageStore_IsAdoptedAndContinued()
    {
        VerticalCirculationHandoverV2Exporter.WriteToFile(SidecarPath, VerticalHandoverV2Lineage.Sequence(Draft(6d), null));
        string legacy = Lineage(Public()).Id;
        var warnings = new List<string>();

        Write(warnings, length: 7d);

        Assert.Empty(warnings);
        Assert.Equal((2UL, legacy), (Lineage(Public()).Seq, Lineage(Public()).Parent));
    }

    // ---- interruption, corruption, restart ----

    [Fact]
    public void PublicationInterruptedBeforeItWasRecorded_IsRecognisedAndContinued()
    {
        var warnings = new List<string>();
        Write(warnings);
        VerticalHandoverV2Document recorded = Store.Read(ModelId).Document!;
        // The crash window: the public file already holds seq 2, the record still says seq 1.
        VerticalHandoverV2Document seq2 = VerticalHandoverV2Lineage.Sequence(Draft(7d), recorded);
        VerticalCirculationHandoverV2Exporter.WriteToFile(SidecarPath, seq2);

        Write(warnings, length: 8d);

        Assert.Empty(warnings);
        Assert.Equal((3UL, seq2.HandoverId), (Lineage(Public()).Seq, Lineage(Public()).Parent));
    }

    [Fact]
    public void CorruptLineageRecord_PublishesNothingAndNeverRestartsTheSequence()
    {
        var warnings = new List<string>();
        Write(warnings);
        string record = Store.RecordPath(ModelId);
        File.WriteAllText(record, "{ truncated");

        Assert.Null(Write(warnings, length: 7d));
        Assert.Equal(1UL, Lineage(Public()).Seq);
        Assert.Contains(warnings, w => w.Contains(record, StringComparison.Ordinal));

        // Even with the public file gone, the unknown seq is not restarted at 1.
        File.Delete(SidecarPath);
        Assert.Null(Write(warnings, length: 8d));
        Assert.False(File.Exists(SidecarPath));
        Assert.Equal("{ truncated", File.ReadAllText(record));

        // Deleting the record is the user's call to start over.
        File.Delete(record);
        Write(warnings, length: 9d);
        Assert.Equal((1UL, (string?)null), (Lineage(Public()).Seq, Lineage(Public()).Parent));
    }

    [Fact]
    public void LineageStore_NeverMovesARecordBack()
    {
        VerticalHandoverV2Document seq1 = VerticalHandoverV2Lineage.Sequence(Draft(6d), null);
        VerticalHandoverV2Document seq2 = VerticalHandoverV2Lineage.Sequence(Draft(7d), seq1);
        using (Store.Lock(CancellationToken.None))
        {
            Store.Write(VerticalCirculationHandoverV2Exporter.Serialize(seq2));
            Store.Write(VerticalCirculationHandoverV2Exporter.Serialize(seq1));
            Assert.Throws<InvalidDataException>(() => Store.Write("{\"schema\":\"kanizu.vertical-circulation\"}"));
        }

        Assert.Equal(seq2.HandoverId, Store.Read(ModelId).Document!.HandoverId);
    }

    [Fact]
    public void LineageStore_IsHiddenAndHoldsNothingButRecordsAndTheLock()
    {
        var warnings = new List<string>();
        Write(warnings);
        Write(warnings, length: 7d, model: "other-model");

        Assert.Equal(new[] { VerticalCirculationHandoverV2Exporter.DefaultFileName }, Directory.GetFiles(_root).Select(Path.GetFileName));
        Assert.Equal(new[] { VerticalHandoverV2LineageStore.FolderName }, Directory.GetDirectories(_root).Select(Path.GetFileName));
        string[] stored = Directory.GetFiles(Store.Directory).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;
        Assert.Equal(
            new[] { Path.GetFileName(Store.RecordPath("other-model")), Path.GetFileName(Store.RecordPath(ModelId)), "publish.lock" }
                .OrderBy(n => n, StringComparer.Ordinal),
            stored);
    }

    // ---- concurrency ----

    [Fact]
    public async Task WriterWaitsForTheHolderOfTheLock()
    {
        var warnings = new List<string>();
        Write(warnings);
        Task<string?> writer;
        using (Store.Lock(CancellationToken.None))
        {
            writer = Task.Run(() => Write(new List<string>(), length: 7d));
            Assert.NotSame(writer, await Task.WhenAny(writer, Task.Delay(500)));
            Assert.Equal(1UL, Lineage(Public()).Seq);
        }

        Assert.Equal(SidecarPath, await writer);
        Assert.Equal(2UL, Lineage(Public()).Seq);
    }

    [Fact]
    public async Task ConcurrentWriters_PublishOneLinearSequence()
    {
        const int writers = 8;
        using var start = new Barrier(writers);
        var warnings = new System.Collections.Concurrent.ConcurrentBag<string>();
        Task[] tasks = Enumerable.Range(0, writers)
            .Select(i => Task.Run(() =>
            {
                var own = new List<string>();
                start.SignalAndWait();
                Write(own, length: 6d + i);
                foreach (string w in own)
                {
                    warnings.Add(w);
                }
            }))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Empty(warnings);
        Assert.Equal((ulong)writers, Store.Read(ModelId).Document!.Seq);
        Assert.Equal(File.ReadAllText(SidecarPath), Store.Read(ModelId).Text);
    }

    // ---- the lock itself ----

    [Fact]
    public void WriteStandalone_AlreadyCancelledAttempt_LeavesPreviousSidecarAndLineageUntouched()
    {
        var warnings = new List<string>();
        Assert.Equal(SidecarPath, Write(warnings));
        byte[] before = File.ReadAllBytes(SidecarPath);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(
            () => VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, Options(), warnings, stairs: Stairs(7d), cancellationToken: cts.Token));

        Assert.True(File.Exists(SidecarPath));
        Assert.Equal(before, File.ReadAllBytes(SidecarPath));
        Assert.Equal(1UL, Store.Read(ModelId).Document!.Seq);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task WriteStandalone_CancelledWhileWaitingForLock_DoesNotDeleteCompetingWritersCommittedSidecar()
    {
        const string modelB = "0b9a5e7c-1d2f-4a3b-8c4d-5e6f7a8b9c0d";
        var warnings = new List<string>();
        Assert.Equal(SidecarPath, Write(warnings));

        string partnerFolder = Path.Combine(_root, "partner-b");
        Directory.CreateDirectory(partnerFolder);
        string partnerPath = Path.Combine(partnerFolder, VerticalCirculationHandoverV2Exporter.DefaultFileName);
        Assert.Equal(
            partnerPath,
            VerticalHandoverV2SidecarWriter.WriteStandalone(partnerPath, Options(modelB), new List<string>(), stairs: Stairs(8d)));
        string committedModelB = File.ReadAllText(partnerPath);

        using var waiting = new CancellationTokenSource();
        Task<string?> waiter;
        using (Store.Lock(CancellationToken.None))
        {
            waiter = Task.Run(() => VerticalHandoverV2SidecarWriter.WriteStandalone(
                SidecarPath, Options(ModelId), new List<string>(), stairs: Stairs(7d), cancellationToken: waiting.Token));
            Assert.NotSame(waiter, await Task.WhenAny(waiter, Task.Delay(250)));

            File.Copy(partnerPath, SidecarPath, overwrite: true);
            Store.Write(committedModelB);
            waiting.Cancel();
            await Task.Delay(80);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        Assert.True(File.Exists(SidecarPath));
        Assert.Equal(committedModelB, File.ReadAllText(SidecarPath));
        Assert.Equal(VerticalHandoverV2RecordState.Found, Store.Read(modelB).State);
        Assert.Equal(1UL, Store.Read(ModelId).Document!.Seq);
    }

    [Fact]
    public async Task WriteStandalone_CancelledWhileWaitingForLock_DoesNotDeleteSameModelsNewerCommit()
    {
        var warnings = new List<string>();
        Assert.Equal(SidecarPath, Write(warnings));
        VerticalHandoverV2Document seq1 = Store.Read(ModelId).Document!;
        VerticalHandoverV2Document seq2 = VerticalHandoverV2Lineage.Sequence(Draft(9d), seq1);
        string seq2Text = VerticalCirculationHandoverV2Exporter.Serialize(seq2);

        using var waiting = new CancellationTokenSource();
        Task<string?> waiter;
        using (Store.Lock(CancellationToken.None))
        {
            waiter = Task.Run(() => VerticalHandoverV2SidecarWriter.WriteStandalone(
                SidecarPath, Options(ModelId), new List<string>(), stairs: Stairs(7d), cancellationToken: waiting.Token));
            Assert.NotSame(waiter, await Task.WhenAny(waiter, Task.Delay(250)));

            VerticalCirculationHandoverV2Exporter.WriteToFile(SidecarPath, seq2);
            Store.Write(seq2Text);
            waiting.Cancel();
            await Task.Delay(80);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        Assert.True(File.Exists(SidecarPath));
        Assert.Equal(seq2Text, File.ReadAllText(SidecarPath));
        Assert.Equal(2UL, Store.Read(ModelId).Document!.Seq);
    }

    [Fact]
    public void PrepareStandalone_WithoutPublish_LeavesPublicFileAndLineageStoreUntouched()
    {
        var warnings = new List<string>();
        Assert.Equal(SidecarPath, Write(warnings));
        byte[] before = File.ReadAllBytes(SidecarPath);
        string firstId = Lineage(Public()).Id;

        VerticalHandoverV2StandalonePlan plan = VerticalHandoverV2SidecarWriter.PrepareStandalone(
            SidecarPath, Options(), warnings, stairs: Stairs(7d));

        Assert.NotNull(plan.Draft);
        Assert.Empty(warnings);
        Assert.Equal(before, File.ReadAllBytes(SidecarPath));
        Assert.Equal(1UL, Store.Read(ModelId).Document!.Seq);
        Assert.Equal(firstId, Store.Read(ModelId).Document!.HandoverId);
    }

    [Fact]
    public void PublishStandalone_ReturnsExactPublishedJsonEvenWhenOverwrittenAfterLockRelease()
    {
        const string modelB = "0b9a5e7c-1d2f-4a3b-8c4d-5e6f7a8b9c0d";
        var warnings = new List<string>();
        VerticalHandoverV2StandalonePlan planA = VerticalHandoverV2SidecarWriter.PrepareStandalone(
            SidecarPath, Options(ModelId), warnings, stairs: Stairs(6d));

        VerticalHandoverV2PublishedSidecar? publishedA = VerticalHandoverV2SidecarWriter.PublishStandalone(
            planA, warnings, CancellationToken.None);

        Assert.NotNull(publishedA);
        Assert.Equal(SidecarPath, publishedA!.Path);
        Assert.Equal(1UL, publishedA.Document.Seq);
        Assert.Equal(File.ReadAllText(SidecarPath), publishedA.Json);

        // Competing writer overwrites public sidecar immediately after lock release.
        Assert.Equal(SidecarPath, Write(new List<string>(), length: 8d, model: modelB));
        Assert.NotEqual(publishedA.Json, File.ReadAllText(SidecarPath));

        // The captured published payload still holds Model A's exact verified handover.
        VerticalHandoverV2Document captured = VerticalCirculationHandoverV2Exporter.Deserialize(publishedA.Json);
        Assert.Equal(ModelId, captured.Model);
        Assert.Equal(1UL, captured.Seq);
        Assert.Null(VerticalHandoverV2Lineage.Verify(captured));
    }

    [Fact]
    public void PublishStandalone_UnchangedRepeat_ReturnsExactRecordedJsonWithoutTouchingFileTimestamp()
    {
        var warnings = new List<string>();
        Assert.Equal(SidecarPath, Write(warnings, length: 6d));
        string expectedJson = File.ReadAllText(SidecarPath);
        DateTime stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(SidecarPath, stamp);

        VerticalHandoverV2StandalonePlan repeatPlan = VerticalHandoverV2SidecarWriter.PrepareStandalone(
            SidecarPath, Options(), warnings, stairs: Stairs(6d));
        VerticalHandoverV2PublishedSidecar? published = VerticalHandoverV2SidecarWriter.PublishStandalone(
            repeatPlan, warnings, CancellationToken.None);

        Assert.NotNull(published);
        Assert.Empty(warnings);
        Assert.Equal(expectedJson, published!.Json);
        Assert.Equal(1UL, published.Document.Seq);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SidecarPath));
    }

    [Fact]
    public void Lock_IsExclusiveUntilDisposed()
    {
        using (Other.Lock(CancellationToken.None))
        {
            Assert.Throws<IOException>(() => Other.Lock(CancellationToken.None, TimeSpan.FromMilliseconds(300)));
        }

        using IDisposable again = Other.Lock(CancellationToken.None, TimeSpan.Zero);
        Assert.True(File.Exists(Other.LockPath));
    }

    [Fact]
    public void Lock_WaitIsCancellable()
    {
        using IDisposable held = Other.Lock(CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Stopwatch clock = Stopwatch.StartNew();

        Assert.ThrowsAny<OperationCanceledException>(() => Other.Lock(cts.Token));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "publish.lock" }, Directory.GetFiles(Other.Directory).Select(Path.GetFileName));
    }

    [Fact]
    public void Lock_OnAnUnavailableDestination_FailsAtOnce()
    {
        string blocker = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(blocker, "file");
        Stopwatch clock = Stopwatch.StartNew();

        IOException ex = Assert.ThrowsAny<IOException>(
            () => VerticalHandoverV2LineageStore.At(blocker).Lock(CancellationToken.None));

        Assert.Contains("not available", ex.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Lock_IsSharedWithOtherProcesses_AndADeadHolderLocksNobodyOut()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/flock") || !File.Exists("/usr/bin/sleep"))
        {
            return; // Windows enforces FileShare.None for every process and SMB client; flock(1) is how Linux shows it.
        }

        string path = Other.LockPath;
        Directory.CreateDirectory(Other.Directory);
        using Process holder = Process.Start(new ProcessStartInfo("/usr/bin/flock", $"-x \"{path}\" /usr/bin/sleep 60") { UseShellExecute = false })!;
        try
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                try
                {
                    using (Other.Lock(CancellationToken.None, TimeSpan.Zero))
                    {
                    }

                    Thread.Sleep(50);
                }
                catch (IOException)
                {
                    break;
                }
            }

            Assert.Throws<IOException>(() => Other.Lock(CancellationToken.None, TimeSpan.FromMilliseconds(300)));

            holder.Kill(entireProcessTree: true);
            holder.WaitForExit();

            using IDisposable taken = Other.Lock(CancellationToken.None, TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(path));
        }
        finally
        {
            if (!holder.HasExited)
            {
                holder.Kill(entireProcessTree: true);
            }
        }
    }
}
