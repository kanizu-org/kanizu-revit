using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Standards;

/// <summary>
/// Keep Revit's value answers under Kanizu's station lock (<c>.kanizu-transaction/station.lock</c>,
/// kanizu-core <c>working_copy/transaction.rs</c>), so Kanizu cannot renumber a key between the
/// fresh read of the drift file and the keep write. Kanizu is played by another process holding the
/// lock as it does: <c>flock(2)</c> on Unix, an open handle with write access sharing read and write
/// but not delete, locked with <c>LockFileEx</c>, on Windows. Every station is an invented one in a
/// private temp folder.
/// </summary>
public sealed class KanizuStationLockTests : IDisposable
{
    private const string Model = "8d7f3c1e-0000-4000-8000-000000000001";

    private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private readonly string _station;

    public KanizuStationLockTests()
    {
        _station = Path.Combine(Path.GetTempPath(), "rgs-station-lock", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_station);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_station, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string TransactionFolder => Path.Combine(_station, KanizuStationLock.Folder);

    private string LockPath => Path.Combine(TransactionFolder, KanizuStationLock.LockName);

    private string DriftPath => Path.Combine(_station, GisDrift.Folder, GisDrift.FileName(Model));

    private string KeepPath => GisKeep.PathFor(_station, Model);

    private static KanizuStationLockRefusal Refused(Action action) =>
        Assert.Throws<KanizuStationLockException>(action).Refusal;

    [Fact]
    public void TheWorkRunsHoldingTheLockKanizuTakesAndLeavesNothingBehind()
    {
        bool kanizuCouldTake = true;

        int result = KanizuStationLock.Run(_station, () =>
        {
            kanizuCouldTake = KanizuCanTake(LockPath);
            return 7;
        });

        Assert.Equal(7, result);
        Assert.False(kanizuCouldTake, "Kanizu must not take the station lock while the keep work runs.");
        Assert.False(Directory.Exists(TransactionFolder), "The lock folder exists only while a writer works.");
        Assert.True(KanizuCanTake(LockPath));
    }

    [Fact]
    public void AnEmptyLockFileKanizuLeftIsTakenAndRemoved()
    {
        Directory.CreateDirectory(TransactionFolder);
        File.WriteAllBytes(LockPath, Array.Empty<byte>());
        bool ran = false;

        KanizuStationLock.Run(_station, () => ran = true);

        Assert.True(ran);
        Assert.False(File.Exists(LockPath));
    }

    [Fact]
    public void WhileKanizuHoldsTheLockTheWorkNeverRuns()
    {
        using KanizuHolder kanizu = KanizuHolder.Take(LockPath);
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.Busy, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.True(File.Exists(LockPath), "Kanizu's lock file stays.");
        Assert.False(KanizuCanTake(LockPath), "Kanizu still holds its lock.");
    }

    [Fact]
    public void AnUnrecoveredJournalIsRefusedAndLeftAsItIs()
    {
        Directory.CreateDirectory(TransactionFolder);
        string journal = Path.Combine(TransactionFolder, KanizuStationLock.JournalName);
        byte[] bytes = Encoding.UTF8.GetBytes("{\"format\":1,\"phase\":\"committed\"}");
        File.WriteAllBytes(journal, bytes);
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.Unrecovered, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.Equal(bytes, File.ReadAllBytes(journal));
        Assert.False(File.Exists(LockPath), "The lock this call made is gone again.");
        Assert.True(KanizuCanTake(LockPath));
    }

    [Fact]
    public void AJournalFolderIsAlsoUnrecoveredWork()
    {
        Directory.CreateDirectory(Path.Combine(TransactionFolder, KanizuStationLock.JournalName));
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.Unrecovered, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.True(Directory.Exists(Path.Combine(TransactionFolder, KanizuStationLock.JournalName)));
    }

    [Fact]
    public void ALockFileWithContentsIsRefusedAndLeftAsItIs()
    {
        Directory.CreateDirectory(TransactionFolder);
        File.WriteAllText(LockPath, "{\"version\": 1}");
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.NotALock, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.Equal("{\"version\": 1}", File.ReadAllText(LockPath));
    }

    [Fact]
    public void AFolderWhereTheLockFileGoesIsRefusedAndLeftAsItIs()
    {
        Directory.CreateDirectory(Path.Combine(LockPath, "inside"));
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.NotALock, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.True(Directory.Exists(Path.Combine(LockPath, "inside")));
    }

    [Fact]
    public void ATransactionPathThatIsAFileIsRefusedAndLeftAsItIs()
    {
        File.WriteAllText(TransactionFolder, "not a folder");
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.NotALock, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.Equal("not a folder", File.ReadAllText(TransactionFolder));
    }

#if !NETFRAMEWORK
    [Fact]
    public void ALinkedLockFileIsRefusedAndNothingIsMadeOrRemovedThroughIt()
    {
        if (Windows)
        {
            return; // Links need a privilege on Windows; the attribute check is the same code.
        }

        string target = Path.Combine(_station, "elsewhere.lock");
        Directory.CreateDirectory(TransactionFolder);
        File.CreateSymbolicLink(LockPath, target);
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.NotALock, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.False(File.Exists(target), "Nothing is made through the link.");
        Assert.NotNull(new FileInfo(LockPath).LinkTarget);
    }

    [Fact]
    public void ALinkedTransactionFolderIsRefusedAndNothingIsMadeThroughIt()
    {
        if (Windows)
        {
            return;
        }

        string target = Path.Combine(_station, "elsewhere");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(TransactionFolder, target);
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.NotALock, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));

        Assert.False(ran);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.NotNull(new DirectoryInfo(TransactionFolder).LinkTarget);
    }

    [Fact]
    public void AStationWhereNoLockCanBeMadeIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix modes; Windows ACLs refuse through the same catch.
        }

        File.SetUnixFileMode(_station, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        bool ran = false;
        try
        {
            Assert.Equal(KanizuStationLockRefusal.Busy, Refused(() => KanizuStationLock.Run(_station, () => ran = true)));
        }
        finally
        {
            File.SetUnixFileMode(_station, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False(ran);
        Assert.False(Directory.Exists(TransactionFolder));
    }
#endif

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative/station")]
    public void AStationThatIsNoFullPathIsRefused(string station)
    {
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.InvalidStation, Refused(() => KanizuStationLock.Run(station, () => ran = true)));

        Assert.False(ran);
    }

    [Fact]
    public void AMissingStationIsRefusedAndNotMade()
    {
        string missing = Path.Combine(_station, "missing");
        bool ran = false;

        Assert.Equal(KanizuStationLockRefusal.InvalidStation, Refused(() => KanizuStationLock.Run(missing, () => ran = true)));

        Assert.False(ran);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void AFailingWorkStillLetsGoOfTheLock()
    {
        Assert.Throws<FormatException>(() => KanizuStationLock.Run<int>(_station, () => throw new FormatException("bad keep file")));

        Assert.False(Directory.Exists(TransactionFolder));
        Assert.True(KanizuCanTake(LockPath));
    }

    /// <summary>
    /// The P1-6 race. Revit reviews the drift file while key <c>m|f|0</c> names part A. Kanizu then
    /// takes its lock and renumbers: <c>m|f|0</c> now names part B. Keep Revit's value for the
    /// reviewed row must never reach the keep file: while Kanizu holds the lock it is refused as busy,
    /// and after it lets go the fresh read under Revit's lock finds the drift file changed.
    /// </summary>
    [Fact]
    public void AnAnswerReviewedBeforeKanizuRenumberedTheKeyNeverReachesTheKeepFile()
    {
        GisDriftReviewScope scope = new("doc-a", 3, _station, Model);
        WriteDrift(Drift(part: "Shop A", gdb: "Shop A (GDB)"));
        string stamp = GisDriftReview.Stamp(scope, GisDriftReview.Read(DriftPath));

        using (KanizuHolder kanizu = KanizuHolder.Take(LockPath))
        {
            Assert.Equal(KanizuStationLockRefusal.Busy, Refused(() => Keep(scope, stamp)));
            Assert.False(File.Exists(KeepPath));

            // Kanizu's apply, still under its lock, writes the drift file where m|f|0 is part B.
            WriteDrift(Drift(part: "Shop B", gdb: "Shop B (GDB)"));
        }

        Assert.Throws<GisDriftReviewStaleException>(() => Keep(scope, stamp));
        Assert.False(File.Exists(KeepPath));

        // A review of the drift file as it is now answers for part B.
        string fresh = GisDriftReview.Stamp(scope, GisDriftReview.Read(DriftPath));
        Keep(scope, fresh);
        GisKeepEntry kept = Assert.Single(GisKeep.Read(KeepPath, Model));
        Assert.Equal(("Shop B", "Shop B (GDB)"), (kept.Revit, kept.Gdb));
    }

    /// <summary>While the keep work runs, Kanizu can neither take the lock nor so renumber anything.</summary>
    [Fact]
    public void KanizuCannotRenumberBetweenTheFreshReadAndTheKeepWrite()
    {
        GisDriftReviewScope scope = new("doc-a", 3, _station, Model);
        WriteDrift(Drift(part: "Shop A", gdb: "Shop A (GDB)"));
        string stamp = GisDriftReview.Stamp(scope, GisDriftReview.Read(DriftPath));
        bool kanizuCouldTake = true;

        Keep(scope, stamp, betweenReadAndWrite: () => kanizuCouldTake = KanizuCanTake(LockPath));

        Assert.False(kanizuCouldTake);
        GisKeepEntry kept = Assert.Single(GisKeep.Read(KeepPath, Model));
        Assert.Equal(("Shop A", "Shop A (GDB)"), (kept.Revit, kept.Gdb));
    }

    /// <summary>
    /// What <c>gisDrift.keep</c> does once it has located the station: under the lock, one fresh
    /// read verified against the review stamp, the entries of the rows it plans, and the keep write.
    /// The Revit plan step (live values) is the drift rows themselves here.
    /// </summary>
    private void Keep(GisDriftReviewScope scope, string stamp, Action? betweenReadAndWrite = null) =>
        KanizuStationLock.Run(_station, () =>
        {
            GisDriftReviewedFile reviewed = GisDriftReview.Verify(stamp, scope, DriftPath);
            Assert.Equal(Model, reviewed.File.Model);
            (var entries, var skipped) = GisKeep.EntriesFor(reviewed.File.Rows, "2026-12-14T10:00:00Z");
            Assert.Empty(skipped);
            betweenReadAndWrite?.Invoke();
            GisKeep.Add(GisKeep.PathFor(scope.Station, reviewed.File.Model), reviewed.File.Model, entries);
            return 0;
        });

    private void WriteDrift(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DriftPath)!);
        File.WriteAllText(DriftPath, text, new UTF8Encoding(false));
    }

    private static string Drift(string part, string gdb) =>
        new JObject
        {
            ["schema"] = GisDrift.Schema,
            ["version"] = GisDrift.Version,
            ["model"] = Model,
            ["appliedVersion"] = "v/2",
            ["rows"] = new JArray(new JObject
            {
                ["revitKey"] = $"{Model}|floor-1|0",
                ["uniqueId"] = "floor-1",
                ["layer"] = "unit",
                ["field"] = "name",
                ["parameter"] = "",
                ["guid"] = "",
                ["binding"] = "",
                ["label"] = part,
                ["revit"] = part,
                ["gdb"] = gdb,
                ["base"] = part,
                ["conflict"] = true,
            }),
        }.ToString();

    /// <summary>Whether Kanizu's <c>FileLock::take</c> would get the lock at <paramref name="path"/> now.</summary>
    private static bool KanizuCanTake(string path)
    {
        if (Windows)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                using FileStream held = KanizuHolder.TakeAsKanizu(path);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        // flock(1) takes flock(2) as Rust's File::try_lock does; it may leave an empty lock file.
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using Process probe = Process.Start(new ProcessStartInfo("flock", $"-n -E 75 \"{path}\" true") { UseShellExecute = false })!;
        probe.WaitForExit();
        Assert.True(probe.ExitCode is 0 or 75, $"flock exited with {probe.ExitCode}");
        return probe.ExitCode == 0;
    }

    /// <summary>Another process (on Windows, another handle) holding the station lock as Kanizu does.</summary>
    private sealed class KanizuHolder : IDisposable
    {
        private readonly Process? _process;
        private readonly FileStream? _handle;

        private KanizuHolder(Process? process, FileStream? handle)
        {
            _process = process;
            _handle = handle;
        }

        /// <summary>
        /// Rust's <c>FileLock::take</c> on Windows: open with <c>holder_options</c> (write access, sharing read and
        /// write, never delete), then <c>File::try_lock</c>, an exclusive byte-range lock over the whole file. Two
        /// handles that share read and write both open, so only the lock keeps a second Kanizu out.
        /// </summary>
        public static FileStream TakeAsKanizu(string path)
        {
            FileStream stream = new(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Write);
            try
            {
                stream.Lock(0, long.MaxValue);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public static KanizuHolder Take(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (Windows)
            {
                return new KanizuHolder(null, TakeAsKanizu(path));
            }

            Process process = Process.Start(new ProcessStartInfo("flock", $"-n -E 75 \"{path}\" sh -c \"echo held; exec cat\"")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            })!;
            Assert.Equal("held", process.StandardOutput.ReadLine());
            return new KanizuHolder(process, null);
        }

        public void Dispose()
        {
            _handle?.Dispose();
            if (_process != null)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(10_000))
                {
                    _process.Kill();
                }

                _process.Dispose();
            }
        }
    }
}
