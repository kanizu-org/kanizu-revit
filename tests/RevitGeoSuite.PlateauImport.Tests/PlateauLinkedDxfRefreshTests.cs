using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using RevitGeoSuite.PlateauImport;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Drives the linked linework refresh against real files in a temporary project folder and a transactional
/// fake of the Revit document. The fake snapshots its model on every transaction and transaction group, so a
/// failed or cancelled run can be checked for leaving both the model and the files exactly as they were.
/// </summary>
public sealed class PlateauLinkedDxfRefreshTests : IDisposable
{
    private static readonly PlateauLinkedDxfFrame Frame = new(Math.Cos(0.3), -Math.Sin(0.3), Math.Sin(0.3), Math.Cos(0.3), -12000d, 34000d, 3.5d);

    private readonly string root;
    private readonly string folder;

    public PlateauLinkedDxfRefreshTests()
    {
        root = Path.Combine(Path.GetTempPath(), "plateau-linked-dxf-tests-" + Guid.NewGuid().ToString("N"));
        folder = Path.Combine(root, "Station_PLATEAU");
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void First_import_links_one_stamped_shared_link_per_grid_in_the_project_folder()
    {
        var host = new FakeHost { ManagedFolder = folder };

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "a"), Grid("53394612", "b"));

        Assert.Equal(2, summary.Created);
        Assert.Equal(2, host.Model.Count);
        foreach (FakeLink link in host.Model.Values)
        {
            Assert.True(link.IsLinked);
            Assert.False(link.ViewSpecific);
            Assert.Equal(folder, Path.GetDirectoryName(link.Path));
            Assert.True(PlateauLinkedDxfPartition.RevisionOf(File.ReadAllBytes(link.Path)) == Key(link).Revision);
            Assert.Equal(link.UniqueId, Key(link).UniqueId);
            Assert.DoesNotContain(root, link.Key!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".dxf", link.Key!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("local", Key(link).Identity.ContextId);
            Assert.Equal("dxf", Key(link).Identity.Layer);
        }

        Assert.Equal(
            new[] { "grid:53394611|shared", "grid:53394612|shared" },
            host.Model.Values.Select(l => Key(l).Identity.Partition).OrderBy(p => p, StringComparer.Ordinal));
        Assert.True(File.Exists(Managed("53394611", "a")));
        Assert.True(File.Exists(Managed("53394612", "b")));
        Assert.False(Directory.Exists(Path.Combine(folder, PlateauLinkedDxfFiles.StagingFolderName)));
    }

    [Fact]
    public void Identical_repeat_keeps_the_link_and_its_file_without_any_transaction()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        string path = host.Model.Values.Single().Path;
        DateTime written = File.GetLastWriteTimeUtc(path);
        host.Log.Clear();

        PlateauLinkedDxfSummary again = Run(host, Grid("53394611", "a"));

        Assert.Equal(1, again.Unchanged);
        Assert.Single(host.Model);
        Assert.DoesNotContain(host.Log, op => op.StartsWith("begin-tx"));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public void Changed_repeat_links_a_new_revision_file_into_the_same_link_and_keeps_the_earlier_file()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink before = host.Model.Values.Single();
        long id = before.Id;
        long typeId = before.TypeId;
        string beforePath = host.Types[typeId];

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Replaced);
        FakeLink after = Assert.Single(host.Model.Values);
        Assert.Equal(id, after.Id);
        Assert.Equal(typeId, after.TypeId);
        Assert.Equal(Managed("53394611", "changed"), host.Types[typeId]);
        Assert.Equal(Content("changed"), File.ReadAllText(host.Types[typeId]));
        Assert.Equal(PlateauLinkedDxfPartition.RevisionOf(Encoding.ASCII.GetBytes(Content("changed"))), Key(after).Revision);
        Assert.Equal(Content("changed"), after.LoadedContent);
        Assert.Equal(Content("a"), File.ReadAllText(beforePath));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.False(Directory.Exists(Path.Combine(folder, PlateauLinkedDxfFiles.StagingFolderName)));
    }

    [Fact]
    public void Failed_reload_keeps_the_earlier_link_file_and_stamp_removes_the_new_file_and_other_grids_still_link()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink before = host.Model.Values.Single();
        string beforeKey = before.Key!;
        host.FailReloadOf = Managed("53394611", "changed");

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"), Grid("53394612", "b"));

        Assert.Equal(1, summary.Failed);
        Assert.Equal(1, summary.Created);
        Assert.Contains(summary.Warnings, w => w.StartsWith("Grid 53394611: kept the earlier linked linework and its file", StringComparison.Ordinal));
        Assert.DoesNotContain(summary.Warnings, w => w.IndexOf("restored", StringComparison.Ordinal) >= 0);
        FakeLink kept = host.Model[before.Id];
        Assert.Equal(beforeKey, kept.Key);
        Assert.Equal(before.Path, host.Types[kept.TypeId]);
        Assert.Equal(Content("a"), File.ReadAllText(before.Path));
        Assert.Equal(Content("a"), kept.LoadedContent);
        Assert.False(File.Exists(Managed("53394611", "changed")));
        Assert.Equal(2, host.Model.Count);
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.False(Directory.Exists(Path.Combine(folder, PlateauLinkedDxfFiles.StagingFolderName)));
    }

    [Fact]
    public void A_linked_file_edited_outside_the_import_is_kept_with_its_link()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        File.WriteAllText(link.Path, "user edit");
        string key = link.Key!;

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Kept);
        Assert.Equal("user edit", File.ReadAllText(link.Path));
        Assert.Equal(key, host.Model[link.Id].Key);
        Assert.Contains(summary.Warnings, w => w.Contains("was changed outside the import"));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public void A_moved_link_is_kept()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        link.PlacementMatches = false;

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Kept);
        Assert.Equal(Content("a"), File.ReadAllText(link.Path));
        Assert.Contains(summary.Warnings, w => w.Contains("was moved"));
    }

    [Fact]
    public void A_repathed_link_is_kept_and_its_file_never_touched()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        string userFile = Path.Combine(root, "survey.dxf");
        File.WriteAllText(userFile, Content("a"));
        host.Types[link.TypeId] = userFile;

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Kept);
        Assert.Equal(Content("a"), File.ReadAllText(userFile));
        Assert.Contains(summary.Warnings, w => w.Contains("links a file outside"));
    }

    [Fact]
    public void A_copied_link_is_never_refreshed_and_blocks_reloading_the_shared_file()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink original = host.Model.Values.Single();
        FakeLink copy = host.Copy(original.Id);

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Kept);
        Assert.Equal(Content("a"), File.ReadAllText(original.Path));
        Assert.Contains(summary.Warnings, w => w.Contains("copied PLATEAU element"));
        Assert.Contains(summary.Warnings, w => w.Contains("other CAD instance(s) show the same linked file"));
        Assert.Equal(2, host.Model.Count);
        Assert.Equal(original.Key, host.Model[copy.Id].Key);
    }

    [Fact]
    public void When_only_a_copy_is_left_a_new_link_gets_its_own_file()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink original = host.Model.Values.Single();
        FakeLink copy = host.Copy(original.Id);
        host.Model.Remove(original.Id);

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Created);
        FakeLink created = host.Model.Values.Single(l => l.Id != copy.Id);
        Assert.NotEqual(copy.Path, created.Path);
        Assert.Equal(Content("a"), File.ReadAllText(copy.Path));
        Assert.Equal(Content("changed"), File.ReadAllText(created.Path));
        Assert.Equal(Managed("53394611", "changed"), created.Path);
    }

    [Fact]
    public void Undo_of_a_first_import_keeps_the_disk_file_and_allows_a_fresh_import()
    {
        var host = new FakeHost { ManagedFolder = folder };
        FakeHost.State empty = host.Save();
        Assert.Equal(1, Run(host, Grid("53394611", "a")).Created);
        string original = host.Types.Values.Single();
        host.Revert(empty);

        Assert.Equal(1, Run(host, Grid("53394611", "a")).Created);
        string next = host.Types.Values.Single();
        Assert.NotEqual(original, next);
        Assert.Equal(Content("a"), File.ReadAllText(original));
        Assert.EndsWith(Content("a"), File.ReadAllText(next), StringComparison.Ordinal);
        Assert.Equal(1, Run(host, Grid("53394611", "a")).Unchanged);
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void An_existing_file_at_the_revision_name_is_never_taken_over_and_the_grid_says_what_to_do()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Directory.CreateDirectory(folder);
        string userFile = Managed("53394611", "a");
        File.WriteAllText(userFile, Content("operator edits"), Encoding.ASCII);

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => Run(host, Grid("53394611", "a")));

        Assert.StartsWith("None of the PLATEAU grids could be linked, so nothing was changed.", refused.Message, StringComparison.Ordinal);
        Assert.Contains(userFile, refused.Message, StringComparison.Ordinal);
        Assert.Contains("already exists", refused.Message, StringComparison.Ordinal);
        Assert.Empty(host.Model);
        Assert.Equal(new[] { userFile }, Directory.GetFiles(folder));
        Assert.Equal(Content("operator edits"), File.ReadAllText(userFile));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public void A_name_that_a_foreign_link_uses_is_never_taken_over_while_other_grids_still_link()
    {
        var host = new FakeHost { ManagedFolder = folder };
        string foreign = Managed("53394611", "a");
        FakeLink other = host.AddForeignLink(foreign);

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "a"), Grid("53394612", "b"));

        Assert.Equal(1, summary.Failed);
        Assert.Equal(1, summary.Created);
        Assert.Contains(summary.Warnings, w => w.StartsWith("Grid 53394611: nothing was linked", StringComparison.Ordinal) && w.Contains(foreign));
        Assert.False(File.Exists(foreign));
        Assert.Null(host.Model[other.Id].Key);
        Assert.Equal(new[] { Managed("53394612", "b") }, Directory.GetFiles(folder));
    }

    [Fact]
    public void Commit_refusal_rolls_back_the_group_and_new_files()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        string path = host.Model.Values.Single().Path;
        using var files = new PlateauLinkedDxfFiles(folder);
        var grids = new[] { Stage(files, "53394611", "changed"), Stage(files, "53394612", "b") };
        Assert.Throws<OperationCanceledException>(() => PlateauLinkedDxfRefresh.Run(host, files,
            PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, CancellationToken.None, () => false));
        Assert.Equal(path, Assert.Single(host.Model.Values).Path);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder)));
        Assert.Equal(Content("a"), File.ReadAllText(path));
    }

    [Fact]
    public void A_cancellation_queued_before_the_revit_turn_changes_nothing()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        string path = host.Model.Values.Single().Path;
        host.Log.Clear();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfGrid grid = Stage(files, "53394611", "changed");
            Assert.Throws<OperationCanceledException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, new[] { grid }, cancel.Token));
        }

        Assert.Empty(host.Log);
        Assert.Equal(Content("a"), File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(folder));
        Assert.False(Directory.Exists(Path.Combine(folder, PlateauLinkedDxfFiles.StagingFolderName)));
    }

    [Fact]
    public void Cancelling_midway_rolls_back_every_grid_and_every_file()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink first = host.Model.Values.Single();
        string firstKey = first.Key!;
        using var cancel = new CancellationTokenSource();
        host.OnCreate = _ => cancel.Cancel();

        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "changed"), Stage(files, "53394612", "b"), Stage(files, "53394613", "c") };
            Assert.Throws<OperationCanceledException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, cancel.Token));
        }

        FakeLink kept = Assert.Single(host.Model.Values);
        Assert.Equal(firstKey, kept.Key);
        Assert.Equal(Content("a"), kept.LoadedContent);
        Assert.Equal(Content("a"), File.ReadAllText(first.Path));
        Assert.Equal(new[] { first.Path }, Directory.GetFiles(folder));
        Assert.False(Directory.Exists(Path.Combine(folder, PlateauLinkedDxfFiles.StagingFolderName)));
    }

    [Fact]
    public void An_incomplete_grid_never_replaces_earlier_linework_but_may_create_new()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "partial", complete: false), Grid("53394612", "partial", complete: false));

        Assert.Equal(1, summary.Kept);
        Assert.Equal(1, summary.Created);
        Assert.Equal(Content("a"), File.ReadAllText(link.Path));
        Assert.Contains(summary.Warnings, w => w.Contains("source data was incomplete"));
    }

    [Fact]
    public void Local_and_online_links_of_the_same_grid_keep_their_own_identities()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));

        PlateauLinkedDxfSummary online = Run(host, PlateauLinkedDxfSource.Online, PlateauLinkedDxfPlacement.SiteShared, Grid("53394611", "b"));

        Assert.Equal(1, online.Created);
        Assert.Equal(new[] { "local", "online" }, host.Model.Values.Select(l => Key(l).Identity.ContextId).OrderBy(c => c, StringComparer.Ordinal));
        Assert.True(File.Exists(Managed("53394611", "a")));
        Assert.True(File.Exists(Path.Combine(folder, "PLATEAU online 53394611 site " + Rev("b") + ".dxf")));
    }

    [Fact]
    public void A_view_specific_link_goes_into_the_requested_view_next_to_the_site_link()
    {
        var host = new FakeHost { ManagedFolder = folder };
        host.Views.Add("view-B1");
        Run(host, Grid("53394611", "a"));

        PlateauLinkedDxfSummary summary = Run(host, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.ViewSpecific("view-B1"), Grid("53394611", "a"));

        Assert.Equal(1, summary.Created);
        FakeLink viewLink = host.Model.Values.Single(l => l.ViewSpecific);
        Assert.Equal("view-B1", viewLink.OwnerView);
        Assert.Equal("grid:53394611|view:view-B1", Key(viewLink).Identity.Partition);
        Assert.Equal(2, host.Model.Count);
    }

    [Fact]
    public void A_view_specific_link_that_lands_in_another_view_is_rolled_back()
    {
        var host = new FakeHost { ManagedFolder = folder, WrongOwnerView = "view-1F" };
        host.Views.Add("view-B1");

        Assert.Throws<InvalidOperationException>(() => Run(host, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.ViewSpecific("view-B1"), Grid("53394611", "a")));

        Assert.Empty(host.Model);
        Assert.True(!Directory.Exists(folder) || Directory.GetFiles(folder).Length == 0);
    }

    [Fact]
    public void A_missing_view_is_refused_before_anything_changes()
    {
        var host = new FakeHost { ManagedFolder = folder };

        Assert.Throws<PlateauLinkedDxfRefusedException>(() => Run(host, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.ViewSpecific("gone"), Grid("53394611", "a")));

        Assert.Empty(host.Model);
        Assert.DoesNotContain(host.Log, op => op.StartsWith("begin"));
    }

    [Fact]
    public void A_stamp_that_does_not_read_back_rolls_back_the_new_link_and_its_file()
    {
        var host = new FakeHost { ManagedFolder = folder, CorruptStamps = true };

        Assert.Throws<InvalidOperationException>(() => Run(host, Grid("53394611", "a")));

        Assert.Empty(host.Model);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Changed_shared_coordinates_since_preparation_are_refused()
    {
        var host = new FakeHost { ManagedFolder = folder, CurrentFrame = PlateauLinkedDxfFrame.Identity };

        Assert.Throws<PlateauLinkedDxfRefusedException>(() => Run(host, Grid("53394611", "a")));

        Assert.Empty(host.Model);
    }

    [Fact]
    public void Legacy_embedded_imports_and_unreadable_stamps_are_reported_and_kept()
    {
        var host = new FakeHost { ManagedFolder = folder, LegacyImports = 3 };
        FakeLink odd = host.AddForeignLink(Path.Combine(root, "x.dxf"));
        odd.Owner = PlateauContextOwnership.OwnerApplicationId;
        odd.Key = "{\"version\":2}";

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "a"));

        Assert.Contains(summary.Warnings, w => w.StartsWith("Kept 3 earlier embedded PLATEAU 2D basemap import(s)"));
        Assert.Contains(summary.Warnings, w => w.Contains("unreadable or from an unsupported version"));
        Assert.Equal("{\"version\":2}", host.Model[odd.Id].Key);
    }

    [Fact]
    public void A_promoted_file_changed_after_the_import_wrote_it_is_left_alone_on_rollback_and_reported()
    {
        PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder);
        PlateauLinkedDxfStagedFile staged = files.Stage(path => File.WriteAllText(path, "new"))!;
        string target = files.Promote(staged, "PLATEAU local 1 site", _ => false);
        File.WriteAllText(target, "edited meanwhile");
        files.RollBack();

        Assert.Equal("edited meanwhile", File.ReadAllText(target));
        Assert.Contains(files.Problems, e => e.IndexOf("changed after the import wrote it", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void Promotion_writes_one_name_per_full_revision_and_refuses_an_existing_file_or_a_linked_name()
    {
        Directory.CreateDirectory(folder);
        using PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder);
        PlateauLinkedDxfStagedFile staged = files.Stage(path => File.WriteAllText(path, "new"))!;
        string name = Path.Combine(folder, "PLATEAU local 1 site " + staged.Revision + ".dxf");
        File.WriteAllText(name, "new");

        Assert.Throws<InvalidOperationException>(() => files.Promote(staged, "PLATEAU local 1 site", _ => false));
        File.Delete(name);
        Assert.Throws<InvalidOperationException>(() => files.Promote(staged, "PLATEAU local 1 site", path => string.Equals(path, name, StringComparison.OrdinalIgnoreCase)));
        Assert.Empty(Directory.GetFiles(folder));

        Assert.Equal(name, files.Promote(staged, "PLATEAU local 1 site", _ => false));
        Assert.Equal("new", File.ReadAllText(name));
        Assert.True(files.IsRevisionFile(name, "PLATEAU local 1 site", staged.Revision));
        Assert.False(files.IsRevisionFile(Path.Combine(folder, "PLATEAU local 1 site " + staged.Revision + " (2).dxf"), "PLATEAU local 1 site", staged.Revision));
        Assert.False(files.IsRevisionFile(Path.Combine(folder, "PLATEAU local 1 site " + staged.Revision.Substring(0, 16) + ".dxf"), "PLATEAU local 1 site", staged.Revision));
    }

    [Fact]
    public void A_grid_that_writes_no_file_stages_nothing_and_leaves_no_folder_behind()
    {
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            Assert.Null(files.Stage(_ => { }));
        }

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Only_dxf_files_directly_in_the_managed_folder_count_as_managed()
    {
        using PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder);

        Assert.True(files.IsManagedFile(Path.Combine(folder, "a.dxf")));
        Assert.False(files.IsManagedFile(Path.Combine(folder, "sub", "a.dxf")));
        Assert.False(files.IsManagedFile(Path.Combine(root, "a.dxf")));
        Assert.False(files.IsManagedFile(Path.Combine(folder, "a.dwg")));
        Assert.False(files.IsManagedFile(Path.Combine(folder + "-other", "a.dxf")));
    }

    [Fact]
    public void Destination_is_a_folder_next_to_a_saved_local_project()
    {
        // Resolve only reads the path, and the test root is under %TEMP% on Windows, which Resolve refuses.
        string projects = Path.Combine(Path.GetPathRoot(root)!, "Projects");
        string project = Path.Combine(projects, "Station.rvt");

        Assert.Equal(Path.Combine(projects, "Station_PLATEAU"), PlateauLinkedDxfDestination.Resolve(project, isModelInCloud: false, isWorkshared: false, tempRoot: Path.Combine(root, "tmp-root")));
    }

    [Theory]
    [InlineData(null, false, false, "Save the project first")]
    [InlineData("", false, false, "Save the project first")]
    [InlineData("Station.rvt", true, false, "stored in the cloud")]
    [InlineData("Station.rvt", false, true, "workshared")]
    public void Unsupported_destinations_are_refused_with_what_to_do(string? project, bool cloud, bool workshared, string expected)
    {
        string? path = string.IsNullOrEmpty(project) ? project : Path.Combine(root, project!);

        PlateauLinkedDxfRefusedException refused = Assert.Throws<PlateauLinkedDxfRefusedException>(
            () => PlateauLinkedDxfDestination.Resolve(path, cloud, workshared, Path.Combine(root, "tmp-root")));

        Assert.Contains(expected, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tmp-root/x/Station.rvt")]
    [InlineData("AppData/Local/Autodesk/Revit/CollaborationCache/Station.rvt")]
    [InlineData("Temp/Station.rvt")]
    public void Projects_opened_from_temporary_or_cache_folders_are_refused(string relative)
    {
        string project = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

        PlateauLinkedDxfRefusedException refused = Assert.Throws<PlateauLinkedDxfRefusedException>(
            () => PlateauLinkedDxfDestination.Resolve(project, false, false, Path.Combine(root, "tmp-root")));

        Assert.Contains("temporary or cache folder", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Partitions_separate_sources_grids_and_placements_and_exclude_paths()
    {
        PlateauContextIdentity local = PlateauLinkedDxfPartition.Identity(PlateauLinkedDxfSource.Local, "53394611", PlateauLinkedDxfPlacement.SiteShared);
        PlateauContextIdentity online = PlateauLinkedDxfPartition.Identity(PlateauLinkedDxfSource.Online, "53394611", PlateauLinkedDxfPlacement.SiteShared);
        PlateauContextIdentity view = PlateauLinkedDxfPartition.Identity(PlateauLinkedDxfSource.Local, "53394611", PlateauLinkedDxfPlacement.ViewSpecific("v"));

        Assert.Equal(new PlateauContextIdentity("local", "dxf", "grid:53394611|shared"), local);
        Assert.NotEqual(local, online);
        Assert.NotEqual(local, view);
        Assert.Throws<ArgumentException>(() => PlateauLinkedDxfPartition.Identity(PlateauLinkedDxfSource.Local, "a|b", PlateauLinkedDxfPlacement.SiteShared));
        Assert.Throws<ArgumentException>(() => PlateauLinkedDxfPlacement.ViewSpecific(" v"));
    }

    [Fact]
    public void The_file_frame_rotates_and_shifts_into_shared_metres_and_back()
    {
        (double x, double y) = Frame.Map(100d, 50d);
        Assert.Equal((Math.Cos(0.3) * 100d) - (Math.Sin(0.3) * 50d) - 12000d, x, 9);
        Assert.Equal((Math.Sin(0.3) * 100d) + (Math.Cos(0.3) * 50d) + 34000d, y, 9);

        (double ox, double oy) = Frame.FileOriginInModel();
        (double sx, double sy) = Frame.Map(ox, oy);
        Assert.Equal(0d, sx, 9);
        Assert.Equal(0d, sy, 9);
        Assert.Throws<PlateauLinkedDxfRefusedException>(() => new PlateauLinkedDxfFrame(1d, 0d, 0d, -1d, 0d, 0d, 0d));
        Assert.Throws<PlateauLinkedDxfRefusedException>(() => new PlateauLinkedDxfFrame(double.NaN, 0d, 0d, 1d, 0d, 0d, 0d));
    }

    [Fact]
    public void A_project_saved_elsewhere_since_preparation_is_refused_before_any_change()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        string key = link.Key!;
        host.Log.Clear();
        host.Destination = Path.Combine(root, "Elsewhere", "Station_PLATEAU");

        PlateauLinkedDxfRefusedException refused = Assert.Throws<PlateauLinkedDxfRefusedException>(() => Run(host, Grid("53394611", "changed"), Grid("53394612", "b")));

        Assert.Contains(host.Destination, refused.Message, StringComparison.Ordinal);
        Assert.Empty(host.Log);
        Assert.Equal(key, host.Model[link.Id].Key);
        Assert.Equal(new[] { link.Path }, Directory.GetFiles(folder));
        Assert.False(Directory.Exists(Path.Combine(root, "Elsewhere")));
    }

    [Fact]
    public void A_project_that_is_no_longer_eligible_is_refused_before_any_change()
    {
        var host = new FakeHost { ManagedFolder = folder, Refusal = "Linked PLATEAU 2D linework is not available for workshared projects yet." };

        PlateauLinkedDxfRefusedException refused = Assert.Throws<PlateauLinkedDxfRefusedException>(() => Run(host, Grid("53394611", "a")));

        Assert.Contains("workshared", refused.Message, StringComparison.Ordinal);
        Assert.Empty(host.Log);
        Assert.Empty(host.Model);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_destination_change_seen_after_linking_rolls_the_grid_back()
    {
        var host = new FakeHost { ManagedFolder = folder };
        host.OnCreate = path =>
        {
            if (path.IndexOf("53394611", StringComparison.Ordinal) >= 0)
            {
                host.Destination = Path.Combine(root, "Elsewhere", "Station_PLATEAU");
            }
        };

        Assert.Throws<PlateauLinkedDxfRefusedException>(() => Run(host, Grid("53394611", "a"), Grid("53394612", "b")));

        Assert.Empty(host.Model);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_link_repathed_to_a_byte_identical_user_file_inside_the_folder_is_kept_with_its_file()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        string survey = Path.Combine(folder, "survey.dxf");
        File.WriteAllText(survey, Content("a"), Encoding.ASCII);
        host.Types[link.TypeId] = survey;
        string key = link.Key!;
        host.Log.Clear();

        PlateauLinkedDxfSummary changed = Run(host, Grid("53394611", "changed"));
        PlateauLinkedDxfSummary same = Run(host, Grid("53394611", "a"));

        Assert.Equal(1, changed.Kept);
        Assert.Equal(1, same.Kept);
        Assert.Equal(survey, host.Types[link.TypeId]);
        Assert.Equal(key, host.Model[link.Id].Key);
        Assert.Equal(Content("a"), File.ReadAllText(survey));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("reload", StringComparison.Ordinal) || op.StartsWith("begin-tx", StringComparison.Ordinal));
        Assert.False(File.Exists(Managed("53394611", "changed")));
        Assert.Contains(changed.Warnings, w => w.IndexOf("survey.dxf", StringComparison.Ordinal) >= 0);
    }

    [Theory]
    [InlineData("closed without saving")]
    [InlineData("undone")]
    public void A_refresh_that_is_not_kept_in_the_model_still_opens_the_earlier_file_and_refreshes_again(string how)
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        string pathA = host.Types[link.TypeId];
        FakeHost.State saved = host.Save();

        Assert.Equal(1, Run(host, Grid("53394611", "b")).Replaced);
        string pathB = host.Types[link.TypeId];
        host.Revert(saved); // the refresh was closed without saving or undone: the model links A again

        Assert.Equal(pathA, host.Types[link.TypeId]);
        Assert.Equal(Content("a"), File.ReadAllText(pathA));
        Assert.Equal(Content("b"), File.ReadAllText(pathB));

        PlateauLinkedDxfSummary again = Run(host, Grid("53394611", "b"));
        Assert.True(again.Replaced == 1, how);
        string linked = host.Types[link.TypeId];
        Assert.NotEqual(pathB, linked);
        Assert.Equal(link.Id, host.Model.Values.Single().Id);
        Assert.Equal(Content("a"), File.ReadAllText(pathA));
        Assert.Equal(Content("b"), File.ReadAllText(pathB));
        Assert.EndsWith(Content("b"), host.Model[link.Id].LoadedContent, StringComparison.Ordinal);
        Assert.Contains(PlateauLinkedDxfPartition.RevisionOf(File.ReadAllBytes(linked)), linked, StringComparison.Ordinal);
        int fileCount = Directory.GetFiles(folder).Length;
        Assert.Equal(1, Run(host, Grid("53394611", "b")).Unchanged);
        Assert.Equal(fileCount, Directory.GetFiles(folder).Length);

        // A return to a previous revision also keeps both files for Undo.
        Assert.Equal(1, Run(host, Grid("53394611", "a")).Replaced);
        Assert.NotEqual(pathA, host.Types[link.TypeId]);
        Assert.Equal(Content("a"), File.ReadAllText(pathA));
        Assert.Equal(1, Run(host, Grid("53394611", "a")).Unchanged);
        File.AppendAllText(host.Types[link.TypeId], "local edit");
        Assert.Equal(1, Run(host, Grid("53394611", "a")).Kept);
    }

    [Fact]
    public void A_reload_that_lands_on_another_file_or_unloaded_fails_the_grid_and_removes_the_new_file()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"), Grid("53394612", "b"));
        FakeLink first = host.Model.Values.Single(l => Key(l).Identity.Partition == "grid:53394611|shared");
        FakeLink second = host.Model.Values.Single(l => Key(l).Identity.Partition == "grid:53394612|shared");
        string firstKey = first.Key!;
        host.ReloadRedirect = (Managed("53394611", "changed-a"), first.Path);
        host.UnloadOnReloadOf = Managed("53394612", "changed-b");

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed-a"), Grid("53394612", "changed-b"), Grid("53394613", "c"));

        Assert.Equal(2, summary.Failed);
        Assert.Equal(firstKey, host.Model[first.Id].Key);
        Assert.Equal(first.Path, host.Types[first.TypeId]);
        Assert.Equal(second.Path, host.Types[second.TypeId]);
        Assert.False(File.Exists(Managed("53394611", "changed-a")));
        Assert.False(File.Exists(Managed("53394612", "changed-b")));
        Assert.Equal(3, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void A_cancellation_whose_rollback_leaves_a_file_behind_says_so()
    {
        var host = new FakeHost { ManagedFolder = folder };
        using var cancel = new CancellationTokenSource();
        host.OnCreate = path =>
        {
            File.AppendAllText(path, "user edit while linking");
            cancel.Cancel();
        };

        InvalidOperationException failed;
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "a"), Stage(files, "53394612", "b") };
            failed = Assert.Throws<InvalidOperationException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, cancel.Token));
        }

        Assert.Contains("cancelled", failed.Message, StringComparison.Ordinal);
        Assert.Contains(Managed("53394611", "a"), failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was changed", failed.Message, StringComparison.Ordinal);
        Assert.Empty(host.Model);
        Assert.True(File.Exists(Managed("53394611", "a")));
    }

    [Fact]
    public void When_every_grid_fails_and_cleanup_fails_the_error_does_not_claim_nothing_changed()
    {
        var host = new FakeHost { ManagedFolder = folder, FailCreate = true };
        string? undeletable = null;

        InvalidOperationException failed;
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            files.DeleteFile = path =>
            {
                if (path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase))
                {
                    undeletable = path;
                    throw new IOException("the file is in use");
                }

                File.Delete(path);
            };
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "a") };
            failed = Assert.Throws<InvalidOperationException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, CancellationToken.None));
        }

        Assert.StartsWith("None of the PLATEAU grids could be linked", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was changed", failed.Message, StringComparison.Ordinal);
        Assert.NotNull(undeletable);
        Assert.Contains(undeletable!, failed.Message, StringComparison.Ordinal);
        Assert.Contains("the file is in use", failed.Message, StringComparison.Ordinal);
        Assert.Empty(host.Model);
    }

    [Fact]
    public void When_every_grid_fails_cleanly_the_error_says_nothing_was_changed()
    {
        var host = new FakeHost { ManagedFolder = folder, FailCreate = true };

        InvalidOperationException failed = Assert.Throws<InvalidOperationException>(() => Run(host, Grid("53394611", "a")));

        Assert.StartsWith("None of the PLATEAU grids could be linked, so nothing was changed.", failed.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_group_rollback_that_revit_refuses_is_reported_and_not_called_a_rollback()
    {
        var host = new FakeHost { ManagedFolder = folder, FailGroupRollback = true };
        using var cancel = new CancellationTokenSource();
        host.OnCreate = _ => cancel.Cancel();

        InvalidOperationException failed;
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "a"), Stage(files, "53394612", "b") };
            failed = Assert.Throws<InvalidOperationException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, cancel.Token));
        }

        Assert.Contains("cancelled", failed.Message, StringComparison.Ordinal);
        Assert.Contains("Revit could not roll back", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_grid_whose_transaction_revit_cannot_roll_back_stops_the_whole_import_and_is_not_reported_as_kept()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink first = host.Model.Values.Single();
        string firstKey = first.Key!;
        host.FailReloadOf = Managed("53394611", "changed");
        host.FailTransactionRollback = true;
        host.Log.Clear();

        InvalidOperationException failed = Assert.Throws<InvalidOperationException>(() => Run(host, Grid("53394611", "changed"), Grid("53394612", "b")));

        Assert.Contains("Revit could not roll back", failed.Message, StringComparison.Ordinal);
        Assert.Contains(Managed("53394611", "changed"), failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("kept the earlier", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was changed", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Log, op => op == "assimilate" || op.StartsWith("create", StringComparison.Ordinal));
        Assert.Contains("rollback-group", host.Log);
        Assert.Equal(firstKey, Assert.Single(host.Model.Values).Key);
        Assert.True(File.Exists(Managed("53394611", "changed")));
        Assert.False(File.Exists(Managed("53394612", "b")));
    }

    [Fact]
    public void A_new_link_revit_cannot_roll_back_is_never_assimilated_next_to_an_unchanged_sibling()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink sibling = host.Model.Values.Single();
        string siblingKey = sibling.Key!;
        host.CorruptStamps = true;
        host.FailTransactionRollback = true;
        host.Log.Clear();

        InvalidOperationException failed = Assert.Throws<InvalidOperationException>(() => Run(host, Grid("53394611", "a"), Grid("53394612", "b")));

        Assert.Contains("Revit could not roll back", failed.Message, StringComparison.Ordinal);
        Assert.Contains(Managed("53394612", "b"), failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was changed", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("assimilate", host.Log);
        Assert.Contains("rollback-group", host.Log);
        FakeLink kept = Assert.Single(host.Model.Values);
        Assert.Equal(sibling.Id, kept.Id);
        Assert.Equal(siblingKey, kept.Key);

        // The file the indeterminate change may link stays, whatever the group rollback reported.
        Assert.True(File.Exists(Managed("53394612", "b")));
        Assert.Equal(Content("a"), File.ReadAllText(sibling.Path));
    }

    [Fact]
    public void A_cancelled_import_whose_grid_revit_cannot_roll_back_says_it_was_cancelled_and_keeps_the_file()
    {
        var host = new FakeHost { ManagedFolder = folder, FailTransactionRollback = true };
        using var cancel = new CancellationTokenSource();
        host.OnCreate = _ =>
        {
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
        };

        InvalidOperationException failed;
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "a"), Stage(files, "53394612", "b") };
            failed = Assert.Throws<InvalidOperationException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, cancel.Token));
        }

        Assert.StartsWith("The import was cancelled", failed.Message, StringComparison.Ordinal);
        Assert.Contains("Revit could not roll back", failed.Message, StringComparison.Ordinal);
        Assert.Contains(Managed("53394611", "a"), failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was changed", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("assimilate", host.Log);
        Assert.True(File.Exists(Managed("53394611", "a")));
        Assert.False(File.Exists(Managed("53394612", "b")));
    }

    [Fact]
    public void A_grid_that_cannot_roll_back_after_cancellation_is_requested_reports_the_cancellation()
    {
        var host = new FakeHost { ManagedFolder = folder, FailTransactionRollback = true, CorruptStamps = true };
        using var cancel = new CancellationTokenSource();
        host.OnCreate = _ => cancel.Cancel();

        InvalidOperationException failed;
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "a") };
            failed = Assert.Throws<InvalidOperationException>(() => PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, cancel.Token));
        }

        Assert.StartsWith("The import was cancelled", failed.Message, StringComparison.Ordinal);
        Assert.Contains("Revit could not roll back", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was changed", failed.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Managed("53394611", "a")));
    }

    [Fact]
    public void An_unloaded_link_is_kept_unloaded_and_not_counted_as_current()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        string key = link.Key!;
        link.IsLoaded = false;
        host.Log.Clear();

        PlateauLinkedDxfSummary same = Run(host, Grid("53394611", "a"));
        PlateauLinkedDxfSummary changed = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, same.Kept);
        Assert.Equal(0, same.Unchanged);
        Assert.Equal(0, same.LinkedGrids);
        Assert.Equal(1, changed.Kept);
        Assert.Contains(same.Warnings, w => w.Contains("unloaded"));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("reload", StringComparison.Ordinal) || op.StartsWith("begin-tx", StringComparison.Ordinal));
        Assert.False(host.Model[link.Id].IsLoaded);
        Assert.Equal(key, host.Model[link.Id].Key);
        Assert.False(File.Exists(Managed("53394611", "changed")));
    }

    [Fact]
    public void A_pinned_link_is_kept_and_never_reloaded()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        link.Pinned = true;
        host.Log.Clear();

        PlateauLinkedDxfSummary summary = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, summary.Kept);
        Assert.Contains(summary.Warnings, w => w.Contains("it is pinned"));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("reload", StringComparison.Ordinal));
        Assert.Equal(Content("a"), host.Model[link.Id].LoadedContent);
    }

    [Fact]
    public void A_link_whose_status_cannot_be_read_is_kept_and_not_counted_as_current()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        link.StatusUnreadable = true;
        host.Log.Clear();

        PlateauLinkedDxfSummary same = Run(host, Grid("53394611", "a"));
        PlateauLinkedDxfSummary changed = Run(host, Grid("53394611", "changed"));

        Assert.Equal(1, same.Kept);
        Assert.Equal(1, changed.Kept);
        Assert.Contains(changed.Warnings, w => w.Contains("can't be read"));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("reload", StringComparison.Ordinal) || op.StartsWith("begin-tx", StringComparison.Ordinal));
    }

    [Fact]
    public void A_link_repathed_to_a_byte_identical_numbered_copy_in_the_folder_is_kept_with_both_files()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));
        FakeLink link = host.Model.Values.Single();
        string ours = link.Path;
        string copy = Path.Combine(folder, Path.GetFileNameWithoutExtension(ours) + " (2).dxf");
        File.Copy(ours, copy);
        host.Types[link.TypeId] = copy;
        string key = link.Key!;
        host.Log.Clear();

        PlateauLinkedDxfSummary changed = Run(host, Grid("53394611", "changed"));
        PlateauLinkedDxfSummary same = Run(host, Grid("53394611", "a"));

        Assert.Equal(1, changed.Kept);
        Assert.Equal(1, same.Kept);
        Assert.Equal(0, same.Unchanged);
        Assert.Equal(copy, host.Types[link.TypeId]);
        Assert.Equal(key, host.Model[link.Id].Key);
        Assert.Equal(Content("a"), File.ReadAllText(copy));
        Assert.Equal(Content("a"), File.ReadAllText(ours));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("reload", StringComparison.Ordinal) || op.StartsWith("begin-tx", StringComparison.Ordinal));
        Assert.Contains(changed.Warnings, w => w.Contains(copy) && w.Contains("not the file the import wrote"));
    }

    [Fact]
    public void Staging_files_that_cannot_be_removed_are_reported()
    {
        var host = new FakeHost { ManagedFolder = folder };
        Run(host, Grid("53394611", "a"));

        PlateauLinkedDxfSummary summary;
        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            files.DeleteFile = path => throw new UnauthorizedAccessException("access denied");
            PlateauLinkedDxfGrid[] grids = { Stage(files, "53394611", "a") };
            summary = PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, CancellationToken.None);
        }

        Assert.Equal(1, summary.Unchanged);
        Assert.Contains(summary.Warnings, w => w.IndexOf(PlateauLinkedDxfFiles.StagingFolderName, StringComparison.Ordinal) >= 0 && w.IndexOf("access denied", StringComparison.Ordinal) >= 0);
    }

    private PlateauLinkedDxfSummary Run(FakeHost host, params (string GridId, string Content, bool Complete)[] grids)
        => Run(host, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, grids);

    private PlateauLinkedDxfSummary Run(FakeHost host, PlateauLinkedDxfSource source, PlateauLinkedDxfPlacement placement, params (string GridId, string Content, bool Complete)[] grids)
    {
        using PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder);
        PlateauLinkedDxfGrid[] staged = grids.Select(g => Stage(files, g.GridId, g.Content, g.Complete)).ToArray();
        return PlateauLinkedDxfRefresh.Run(host, files, source, placement, Frame, staged, CancellationToken.None);
    }

    private static PlateauLinkedDxfGrid Stage(PlateauLinkedDxfFiles files, string gridId, string content, bool complete = true)
        => new(gridId, files.Stage(path => File.WriteAllText(path, Content(content), Encoding.ASCII))!, complete, featureCount: 1);

    private static (string, string, bool) Grid(string gridId, string content, bool complete = true) => (gridId, content, complete);

    private static string Content(string marker) => "0\nSECTION\n999\n" + marker + "\n0\nEOF\n";

    private static string Rev(string marker) => PlateauLinkedDxfPartition.RevisionOf(Encoding.ASCII.GetBytes(Content(marker)));

    /// <summary>The only file a run writes for a local site grid and revision: one immutable file per full revision.</summary>
    private string Managed(string gridId, string marker)
        => Path.Combine(folder, "PLATEAU local " + gridId + " site " + Rev(marker) + ".dxf");

    private static PlateauContextLinkKey Key(FakeLink link)
    {
        Assert.True(PlateauContextLinkKey.TryParse(link.Key, out PlateauContextLinkKey? key));
        return key!;
    }

    internal sealed class FakeLink
    {
        public long Id { get; set; }

        public string UniqueId { get; set; } = string.Empty;

        public long TypeId { get; set; }

        public string Path { get; set; } = string.Empty;

        public bool IsLinked { get; set; } = true;

        public bool ViewSpecific { get; set; }

        public string? OwnerView { get; set; }

        public bool PlacementMatches { get; set; } = true;

        public bool InGroup { get; set; }

        public string? Owner { get; set; }

        public string? Key { get; set; }

        public string? LoadedContent { get; set; }

        public bool IsLoaded { get; set; } = true;

        public bool Pinned { get; set; }

        /// <summary>Revit can't tell whether the link is loaded, as for a link type without a readable reference.</summary>
        public bool StatusUnreadable { get; set; }

        public FakeLink Clone() => (FakeLink)MemberwiseClone();
    }

    /// <summary>
    /// A document of CAD instances and their link types (type id to path). Like Revit, linking a path that a
    /// link type already refers to reuses that type, and a reload reads the file the type refers to.
    /// </summary>
    internal sealed class FakeHost : IPlateauLinkedDxfHost
    {
        private readonly Stack<(Dictionary<long, FakeLink> Model, Dictionary<long, string> Types)> snapshots = new();
        private long nextId = 1000;
        private bool transactionOpen;

        public Dictionary<long, FakeLink> Model { get; private set; } = new();

        public Dictionary<long, string> Types { get; private set; } = new();

        public HashSet<string> Views { get; } = new(StringComparer.Ordinal);

        public List<string> Log { get; } = new();

        public PlateauLinkedDxfFrame CurrentFrame { get; set; } = Frame;

        public string? FailReloadOf { get; set; }

        public string? WrongOwnerView { get; set; }

        public bool CorruptStamps { get; set; }

        public int LegacyImports { get; set; }

        public Action<string>? OnCreate { get; set; }

        /// <summary>Where the document's managed folder resolves now; null means the run's own folder.</summary>
        public string? Destination { get; set; }

        /// <summary>When set, the document is no longer eligible and resolving its folder is refused.</summary>
        public string? Refusal { get; set; }

        public bool FailCreate { get; set; }

        public bool FailGroupRollback { get; set; }

        public bool FailTransactionRollback { get; set; }

        /// <summary>A reload of From that makes Revit link To instead.</summary>
        public (string From, string To)? ReloadRedirect { get; set; }

        public string? UnloadOnReloadOf { get; set; }

        public string ManagedFolder { get; set; } = string.Empty;

        /// <summary>The model as saved: what reopening it without the later changes, or undoing them, shows.</summary>
        public State Save() => new State(Model.ToDictionary(p => p.Key, p => p.Value.Clone()), new Dictionary<long, string>(Types));

        public void Revert(State state)
        {
            Model = state.Model.ToDictionary(p => p.Key, p => p.Value.Clone());
            Types = new Dictionary<long, string>(state.Types);
            foreach (FakeLink link in Model.Values)
            {
                link.LoadedContent = File.ReadAllText(Types[link.TypeId]);
            }
        }

        public FakeLink Copy(long id)
        {
            FakeLink copy = Model[id].Clone();
            copy.Id = nextId++;
            copy.UniqueId = "uid-" + copy.Id;
            Model[copy.Id] = copy;
            return copy;
        }

        public FakeLink AddForeignLink(string path)
        {
            long typeId = nextId++;
            Types[typeId] = path;
            FakeLink link = new FakeLink { Id = nextId++, TypeId = typeId, Path = path };
            link.UniqueId = "uid-" + link.Id;
            Model[link.Id] = link;
            return link;
        }

        public PlateauLinkedDxfFrame ReadFrame() => CurrentFrame;

        public string ResolveDirectory()
            => Refusal is not null ? throw new PlateauLinkedDxfRefusedException(Refusal) : Destination ?? ManagedFolder;

        public IReadOnlyList<PlateauContextElementFacts> ReadStampedLinks()
            => Model.Values
                .Where(l => l.Owner == PlateauContextOwnership.OwnerApplicationId)
                .Select(l => new PlateauContextElementFacts(l.Id, l.UniqueId, l.Owner, l.Key, Protections(l)))
                .ToList();

        public int CountLegacyBasemapImports() => LegacyImports;

        public PlateauLinkedDxfLinkState? ReadLinkState(long elementId, PlateauLinkedDxfPlacement expected)
        {
            if (!Model.TryGetValue(elementId, out FakeLink? link))
            {
                return null;
            }

            bool placed = link.PlacementMatches
                && link.ViewSpecific == expected.IsViewSpecific
                && (!expected.IsViewSpecific || link.OwnerView == expected.ViewUniqueId);
            return new PlateauLinkedDxfLinkState(link.IsLinked, link.IsLoaded && !link.StatusUnreadable, Types[link.TypeId], placed, Model.Values.Count(o => o.Id != link.Id && o.TypeId == link.TypeId));
        }

        public bool IsPathLinked(string path) => Types.Values.Any(p => string.Equals(System.IO.Path.GetFullPath(p), System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

        public bool CanHostViewLink(string viewUniqueId) => Views.Contains(viewUniqueId);

        public void BeginGroup()
        {
            Log.Add("begin-group");
            Push();
        }

        public bool AssimilateGroup()
        {
            Log.Add("assimilate");
            snapshots.Pop();
            return true;
        }

        public bool RollBackGroup()
        {
            Log.Add("rollback-group");
            if (FailGroupRollback)
            {
                snapshots.Pop();
                return false;
            }

            Restore();
            return true;
        }

        public void BeginTransaction()
        {
            Log.Add("begin-tx");
            Push();
            transactionOpen = true;
        }

        public bool CommitTransaction()
        {
            Log.Add("commit");
            snapshots.Pop();
            transactionOpen = false;
            return true;
        }

        public bool RollBackTransaction()
        {
            if (!transactionOpen)
            {
                return true;
            }

            Log.Add("rollback");
            transactionOpen = false;
            if (FailTransactionRollback)
            {
                snapshots.Pop();
                return false;
            }

            Restore();
            return true;
        }

        public long CreateLink(string path, PlateauLinkedDxfPlacement placement)
        {
            Log.Add("create " + System.IO.Path.GetFileName(path));
            OnCreate?.Invoke(path);
            if (FailCreate)
            {
                throw new InvalidOperationException("Revit could not link " + path);
            }

            long typeId = Types.FirstOrDefault(t => string.Equals(t.Value, path, StringComparison.OrdinalIgnoreCase)).Key;
            if (typeId == 0)
            {
                typeId = nextId++;
                Types[typeId] = path;
            }

            FakeLink link = new FakeLink
            {
                Id = nextId++,
                TypeId = typeId,
                Path = path,
                ViewSpecific = placement.IsViewSpecific,
                OwnerView = placement.IsViewSpecific ? WrongOwnerView ?? placement.ViewUniqueId : null,
                LoadedContent = File.ReadAllText(path)
            };
            link.UniqueId = "uid-" + link.Id;
            Model[link.Id] = link;
            return link.Id;
        }

        public void Reload(long elementId, string path)
        {
            Log.Add("reload " + elementId);
            if (string.Equals(FailReloadOf, path, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Revit could not reload " + path);
            }

            FakeLink link = Model[elementId];
            string loaded = ReloadRedirect is { } redirect && string.Equals(redirect.From, path, StringComparison.OrdinalIgnoreCase) ? redirect.To : path;
            Types[link.TypeId] = loaded;
            foreach (FakeLink sharing in Model.Values.Where(l => l.TypeId == link.TypeId))
            {
                sharing.LoadedContent = File.ReadAllText(loaded);
                sharing.IsLoaded = !string.Equals(UnloadOnReloadOf, path, StringComparison.OrdinalIgnoreCase);
            }
        }

        public string ReadUniqueId(long elementId) => Model[elementId].UniqueId;

        public void Stamp(long elementId, string ownerApplicationId, string linkKey)
        {
            Model[elementId].Owner = ownerApplicationId;
            Model[elementId].Key = CorruptStamps ? linkKey.Replace("\"version\":1", "\"version\":9") : linkKey;
        }

        public (string? Owner, string? Key) ReadStamp(long elementId) => (Model[elementId].Owner, Model[elementId].Key);

        private IReadOnlyList<string> Protections(FakeLink link)
        {
            List<string> reasons = new List<string>();
            if (link.InGroup) reasons.Add("it is in a group");
            if (link.Pinned) reasons.Add("it is pinned");
            int others = Model.Values.Count(o => o.Id != link.Id && o.TypeId == link.TypeId);
            if (others > 0) reasons.Add(others + " other CAD instance(s) show the same linked file, and a reload would change them too");
            if (link.StatusUnreadable) reasons.Add("its link status can't be read");
            else if (!link.IsLoaded) reasons.Add("its link is unloaded");
            return reasons;
        }

        private void Push()
            => snapshots.Push((Model.ToDictionary(p => p.Key, p => p.Value.Clone()), new Dictionary<long, string>(Types)));

        private void Restore()
        {
            if (snapshots.Count == 0)
            {
                return;
            }

            (Dictionary<long, FakeLink> model, Dictionary<long, string> types) = snapshots.Pop();
            Model = model;
            Types = types;
        }

        internal sealed class State
        {
            public State(Dictionary<long, FakeLink> model, Dictionary<long, string> types)
            {
                Model = model;
                Types = types;
            }

            public Dictionary<long, FakeLink> Model { get; }

            public Dictionary<long, string> Types { get; }
        }
    }
}
