using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Export;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Export;

/// <summary>
/// A floor-plan export runs as a chain of Revit callbacks, and the user can work in Revit between
/// any two of them. These tests drive the export's callback order against a stand-in Revit that
/// advances the real project revision (<see cref="ProjectReviewLedger"/>) the way the host's event
/// hooks do: every committed transaction, edit, undo or redo, and every switch of active model.
/// </summary>
public sealed class ExportRevisionGuardTests
{
    private const long RoomA = 101;
    private const long RoomB = 202;

    [Fact]
    public async Task An_unchanged_model_exports_through_its_own_transactions_and_writes_metadata_back()
    {
        var revit = new StandInRevit();
        revit.Between("prepare view 2", () => revit.ActivateViewOfSameModel());

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.Null(export.Failure);
        Assert.Equal("Office", export.Output![RoomA]);
        Assert.Equal("Office", revit.Categories[RoomA]);
        Assert.True(revit.MetadataWritten);
        Assert.True(revit.ExportRecorded);
        Assert.Equal(0, revit.TempViews);
    }

    [Fact]
    public async Task A_category_edit_after_the_first_room_view_is_kept_and_stops_the_export()
    {
        var revit = new StandInRevit();
        revit.Between("prepare view 2", () => revit.UserEdits(RoomA, "Storage"));

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.IsType<ExportModelChangedException>(export.Failure);
        Assert.Equal("Storage", revit.Categories[RoomA]);
        Assert.False(revit.MetadataWritten);
        Assert.Null(export.Output);
        Assert.Equal(0, revit.TempViews);
    }

    [Fact]
    public async Task An_edit_just_before_the_final_callback_is_not_overwritten()
    {
        var revit = new StandInRevit();
        revit.Between("finalize", () => revit.UserEdits(RoomB, "Lobby"));

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.IsType<ExportModelChangedException>(export.Failure);
        Assert.Equal("Lobby", revit.Categories[RoomB]);
        Assert.False(revit.MetadataWritten);
        Assert.Equal(0, revit.TempViews);
    }

    [Fact]
    public async Task An_undo_between_callbacks_stops_the_export()
    {
        var revit = new StandInRevit();
        revit.Between("assign ids", () => revit.UserUndoes());

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.IsType<ExportModelChangedException>(export.Failure);
        Assert.False(revit.MetadataWritten);
        Assert.Equal(0, revit.TempViews);
    }

    [Fact]
    public async Task Switching_to_another_model_and_back_stops_the_export()
    {
        var revit = new StandInRevit();
        revit.Between("prepare view 2", () =>
        {
            revit.Activate("model B");
            revit.UserEdits(RoomA, "Storage", inModel: "model B");
            revit.Activate(StandInRevit.ExportModel);
        });

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.IsType<ExportModelChangedException>(export.Failure);
        Assert.False(revit.MetadataWritten);
        Assert.Equal(0, revit.TempViews);
    }

    [Fact]
    public async Task Temporary_views_are_removed_while_another_model_is_active()
    {
        var revit = new StandInRevit();
        revit.Between("prepare view 2", () => revit.Activate("model B"));

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.NotNull(export.Failure);
        Assert.False(revit.MetadataWritten);
        Assert.Equal(0, revit.TempViews);
    }

    [Fact]
    public async Task An_edit_after_the_files_are_written_skips_only_the_export_record()
    {
        var revit = new StandInRevit();
        revit.Between("record export", () => revit.UserEdits(RoomA, "Storage"));

        StandInExport export = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.Null(export.Failure);
        Assert.Equal("Office", export.Output![RoomA]);
        Assert.True(revit.MetadataWritten);
        Assert.False(revit.ExportRecorded);
        Assert.Contains(export.Warnings, warning => warning.IndexOf("gis-model.json", StringComparison.Ordinal) >= 0);
        Assert.Equal("Storage", revit.Categories[RoomA]);
    }

    [Fact]
    public async Task The_next_export_after_a_stopped_one_starts_from_the_current_model()
    {
        var revit = new StandInRevit();
        revit.Between("prepare view 2", () => revit.UserEdits(RoomA, "Storage"));
        StandInExport stopped = await StandInExport.RunAsync(revit, Guarded(revit));
        Assert.IsType<ExportModelChangedException>(stopped.Failure);

        revit.ClearBetween();
        StandInExport next = await StandInExport.RunAsync(revit, Guarded(revit));

        Assert.Null(next.Failure);
        Assert.Equal("Storage", next.Output![RoomA]);
        Assert.Equal("Storage", revit.Categories[RoomA]);
    }

    /// <summary>What the host wires per run: the document-pinned invoker wrapped in the revision guard.</summary>
    private static IRevitThreadInvoker Guarded(StandInRevit revit) =>
        new RevisionGuardedRevitInvoker(new StandInHostInvoker(revit), () => revit.Ledger.Revision);

    /// <summary>
    /// Revit and the host's event hooks: a commit, edit, undo or redo calls NoteModelChanged before
    /// it returns (DocumentChanged), and activating a view calls Observe (ViewActivated).
    /// </summary>
    private sealed class StandInRevit
    {
        public const string ExportModel = "model A";

        private readonly Dictionary<string, Action> between = new(StringComparer.Ordinal);

        public StandInRevit()
        {
            Ledger.Observe(ExportModel);
        }

        public ProjectReviewLedger Ledger { get; } = new();

        public string ActiveModel { get; private set; } = ExportModel;

        public Dictionary<long, string> Categories { get; } = new() { [RoomA] = "Office", [RoomB] = "Meeting" };

        public int TempViews { get; set; }

        public bool MetadataWritten { get; set; }

        public bool ExportRecorded { get; set; }

        public void Between(string callback, Action userAction) => between[callback] = userAction;

        public void ClearBetween() => between.Clear();

        /// <summary>The dispatcher's turn before <paramref name="callback"/>: the user may act in Revit.</summary>
        public void BeforeCallback(string callback)
        {
            if (between.TryGetValue(callback, out Action? userAction))
            {
                userAction();
            }
        }

        public void Commit(Action change)
        {
            change();
            Ledger.NoteModelChanged();
        }

        public void UserEdits(long room, string category, string inModel = ExportModel)
        {
            if (inModel == ExportModel)
            {
                Categories[room] = category;
            }

            Ledger.NoteModelChanged();
        }

        public void UserUndoes() => Ledger.NoteModelChanged();

        public void Activate(string model)
        {
            ActiveModel = model;
            Ledger.Observe(model);
        }

        public void ActivateViewOfSameModel() => Ledger.Observe(ActiveModel);
    }

    /// <summary>The Revit host's invoker: export callbacks need the export's model active; cleanup does not.</summary>
    private sealed class StandInHostInvoker : IRevitThreadInvoker
    {
        private readonly StandInRevit revit;

        public StandInHostInvoker(StandInRevit revit) => this.revit = revit;

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            if (revit.ActiveModel != StandInRevit.ExportModel)
            {
                return Task.FromException<T>(new InvalidOperationException("Active Revit model changed."));
            }

            try
            {
                return Task.FromResult(action());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        public Task InvokeCleanupAsync(Action cleanup)
        {
            cleanup();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The export's Revit callbacks in the order ExportWorkflowCoordinator.RunExportAsync and
    /// FloorGeoPackageExporter.PrepareExportAsync run them, for two room-based views.
    /// </summary>
    private sealed class StandInExport
    {
        public Exception? Failure { get; private set; }

        public Dictionary<long, string>? Output { get; private set; }

        public List<string> Warnings { get; } = new();

        public static async Task<StandInExport> RunAsync(StandInRevit revit, IRevitThreadInvoker invoker)
        {
            var export = new StandInExport();
            try
            {
                await export.RunCoreAsync(revit, invoker);
            }
            catch (Exception ex)
            {
                export.Failure = ex;
            }

            return export;
        }

        private async Task RunCoreAsync(StandInRevit revit, IRevitThreadInvoker invoker)
        {
            Task<bool> Callback(string name, Action work)
            {
                revit.BeforeCallback(name);
                return invoker.InvokeAsync(() =>
                {
                    work();
                    return true;
                });
            }

            await Callback("resolve rules", () => { });
            bool tempViewsLive = false;
            var extracted = new Dictionary<long, string>();
            try
            {
                await Callback("setup", () =>
                {
                    revit.Commit(() => revit.TempViews = 2);
                    tempViewsLive = true;
                });
                await Callback("context view 1", () => { });
                await Callback("context view 2", () => { });
                await Callback("ensure parameters", () => revit.Commit(() => { }));
                await Callback("assign ids", () => revit.Commit(() => { }));
                await Callback("begin prepare", () => revit.Commit(() => { }));
                await Callback("prepare view 1", () => extracted[RoomA] = revit.Categories[RoomA]);
                await Callback("prepare view 2", () => extracted[RoomB] = revit.Categories[RoomB]);
                await Callback("finalize", () =>
                {
                    revit.Commit(() =>
                    {
                        foreach (KeyValuePair<long, string> entry in extracted)
                        {
                            revit.Categories[entry.Key] = entry.Value;
                        }

                        revit.MetadataWritten = true;
                    });
                    revit.Commit(() => revit.TempViews = 0);
                    tempViewsLive = false;
                });
            }
            catch (Exception stopReason) when (tempViewsLive)
            {
                Exception final = await ExportTempViewCleanup.AfterStopAsync(
                    invoker,
                    () => revit.Commit(() => revit.TempViews = 0),
                    stopReason);
                if (ReferenceEquals(final, stopReason))
                {
                    throw;
                }

                throw final;
            }

            // Detached file output, then the short callback that records the export.
            Output = new Dictionary<long, string>(extracted);
            try
            {
                await Callback("record export", () => revit.ExportRecorded = true);
            }
            catch (ExportModelChangedException)
            {
                Warnings.Add("The model changed after that, so gis-model.json was not updated.");
            }
        }
    }
}
