using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace RevitGeoSuite.UiTestRunner;

/// <summary>
/// The survey point question (R7). It is answered on Project and nowhere else, against the placement
/// Revit reports now; Export to Cesium only shows that answer and never asks or blocks for it. The run
/// reads the copy's state without changing it, checks that refused answers change nothing, saves "No"
/// and then "Yes" on Project the way a person does, and exports after each: "No" writes heightDatum
/// unknown in the manifest, "Yes" writes TP, and a client that claims otherwise cannot change either.
/// Step ids R7.*. Everything it writes goes to station/ in the run folder; the answers go to the copy.
/// </summary>
internal sealed partial class GisStandardRun
{
    private const string ConfirmTransaction = "Confirm Height Datum";

    private async Task HeightDatumSteps()
    {
        string station = Path.Combine(options.OutputFolder, "station");
        await Step("R7.G", "The copy gets RevitGeoSuite's georeference record from its own coordinates, which the Cesium export needs", EnsureGeoreference);

        DatumReview? first = null;
        await Step("R7.1", "project.getSnapshot reports the copy's T.P. state, and Project shows it without changing the model", async step =>
        {
            int seq = host.LastEvent();
            first = await ReadDatum(step);
            if (first == null)
            {
                return;
            }

            step.Check(first.Frame != null, "Revit can check the copy's placement (heightDatumFrame is set), so the question can be answered.");
            if (first.Kind is "unanswered" or "stale")
            {
                step.Note($"The copy is {first.Kind}: this is the state that must ask again, not block an export.");
            }

            await ProjectCardShows(step, first, "R7-1-project");
            DatumReview? after = await ReadDatum(step);
            step.Check(after != null && after.SameAs(first) && after.Revision == first.Revision, $"Opening Project changed nothing in the snapshot ({after}).");
            NoCommitAfter(step, seq, "Opening Project");
        });

        await Step("R7.2", "Export to Cesium shows Project's answer instead of asking, and Export stays on whatever the answer", async step =>
        {
            if (first == null)
            {
                step.NotRun("R7.1 did not read the snapshot.");
                return;
            }

            // The dialog shows a first-run note instead of a profile on a PC that never saved one.
            if (((await Shell.RpcAsync("cesium.export.getState"))?["floorPlanProfiles"]?.AsArray().Count ?? 0) == 0)
            {
                await SaveTestProfile(step);
            }

            int seq = host.LastEvent();
            await CesiumDialogShows(step, first, "R7-2-dialog");
            await Shell.Button("Close").First.ClickAsync();
            NoCommitAfter(step, seq, "Opening Export to Cesium");
        });

        await Step("R7.3", "project.confirmHeightDatum refuses a stale review, another document and an answer that is not Yes or No, and changes nothing", async step =>
        {
            DatumReview? now = await ReadDatum(step);
            if (now?.Frame == null || now.DocumentId == null)
            {
                step.NotRun("The copy has no document or no checkable placement, so there is no review to make stale.");
                return;
            }

            int seq = host.LastEvent();
            await Refused(step, "a frame the user did not review", new { documentId = now.DocumentId, revision = now.Revision, heightDatumFrame = "hdf1:ui-test-not-reviewed", answer = "notTp" }, "HEIGHT_DATUM_REVIEW_STALE");
            await Refused(step, "an older revision", new { documentId = now.DocumentId, revision = now.Revision - 1, heightDatumFrame = now.Frame, answer = "notTp" }, "HEIGHT_DATUM_REVIEW_STALE");
            await Refused(step, "another document", new { documentId = "ui-test-other-document", revision = now.Revision, heightDatumFrame = now.Frame, answer = "notTp" }, "HEIGHT_DATUM_DOCUMENT_CHANGED");
            foreach (string answer in new[] { "unknown", "", "yes" })
            {
                await Refused(step, $"the answer '{answer}'", new { documentId = now.DocumentId, revision = now.Revision, heightDatumFrame = now.Frame, answer }, "HEIGHT_DATUM_ANSWER_INVALID");
            }

            DatumReview? after = await ReadDatum(step);
            step.Check(after != null && after.SameAs(now), $"The snapshot's answer, frame and staleness are what they were ({after}).");
            NoCommitAfter(step, seq, "The refused answers");
        });

        bool savedNo = false;
        await Step("R7.4", "\"No\" saved on Project is notTp for the current placement, and Export to Cesium writes heightDatum unknown", async step =>
        {
            savedNo = await SaveOnProject(step, "notTp", "R7-4-project-no");
            if (!savedNo)
            {
                return;
            }

            string? package = await ExportFromDialog(step, station, "unknown", "R7-4-exported");
            if (package != null)
            {
                string? datum = await ManifestDatum(package);
                step.Check(datum == "unknown", $"The manifest's anchor.heightDatum is 'unknown' ({datum}), so Kanizu never applies these heights.");
            }
        });

        await Step("R7.5", "With \"No\" on Project, an export request that claims TP still writes heightDatum unknown and warns", async step =>
        {
            if (!savedNo)
            {
                step.NotRun("R7.4 did not save \"No\".");
                return;
            }

            CesiumRun? run = await ExportCesium(step, station, heightDatum: "TP");
            if (run == null)
            {
                return;
            }

            string? datum = await ManifestDatum(run.PackageRoot);
            step.Check(datum == "unknown", $"The manifest's anchor.heightDatum is 'unknown' ({datum}): the request cannot promote the project's answer.");
            step.Check(run.Warnings.Any(warning => warning.StartsWith("Heights were sent as unknown", StringComparison.Ordinal)), $"The export warns that T.P. is not confirmed ({string.Join(" | ", run.Warnings)}).");
        });

        bool savedYes = false;
        await Step("R7.6", "\"Yes\" saved on Project is TP for the current placement, Export to Cesium writes heightDatum TP, and both pages show it after a reload", async step =>
        {
            savedYes = await SaveOnProject(step, "TP", "R7-6-project-yes");
            if (!savedYes)
            {
                return;
            }

            string? package = await ExportFromDialog(step, station, "TP", "R7-6-exported");
            if (package != null)
            {
                string? datum = await ManifestDatum(package);
                step.Check(datum == "TP", $"The manifest's anchor.heightDatum is 'TP' ({datum}).");
            }

            await Shell.Page.ReloadAsync();
            DatumReview? now = await ReadDatum(step);
            if (now != null)
            {
                step.Check(now.Kind == "answered" && now.Answer == "TP", $"After the export the copy still answers TP for the current placement ({now}).");
                await ProjectCardShows(step, now, "R7-6-reloaded");
                await CesiumDialogShows(step, now, "R7-6-dialog");
                await Shell.Button("Close").First.ClickAsync();
            }
        });

        await Step("R7.7", "With \"Yes\" on Project, an export request that says notTp writes heightDatum unknown", async step =>
        {
            if (!savedYes)
            {
                step.NotRun("R7.6 did not save \"Yes\".");
                return;
            }

            CesiumRun? run = await ExportCesium(step, station, heightDatum: "notTp");
            if (run == null)
            {
                return;
            }

            string? datum = await ManifestDatum(run.PackageRoot);
            step.Check(datum == "unknown", $"The manifest's anchor.heightDatum is 'unknown' ({datum}): a request that says not T.P. is never published as TP.");
        });
    }

    /// <summary>The height fields of project.getSnapshot, classified the way the page does (heightDatum.ts).</summary>
    private sealed record DatumReview(string? DocumentId, long Revision, string? Answer, string? Frame, bool? Stale)
    {
        public string Kind =>
            Frame == null ? "noFrame"
            : Answer is not ("TP" or "notTp") ? "unanswered"
            : Stale != false ? "stale"
            : "answered";

        /// <summary>What an export may send for this state: TP only for a current, verified yes.</summary>
        public string ExportDatum => Kind == "answered" && Answer == "TP" ? "TP" : "unknown";

        public bool SameAs(DatumReview other) =>
            DocumentId == other.DocumentId && Answer == other.Answer && Frame == other.Frame && Stale == other.Stale;

        public override string ToString() =>
            $"{Kind}: heightDatumAnswer {Answer ?? "absent"}, heightDatumStale {Stale?.ToString() ?? "absent"}, heightDatumFrame {Frame ?? "absent"}, revision {Revision}";
    }

    private async Task<DatumReview?> ReadDatum(StepResult step)
    {
        JsonNode? snapshot = await Shell.RpcAsync("project.getSnapshot");
        string state = snapshot?["state"]?.GetValue<string>() ?? string.Empty;
        if (!step.Check(state == "active", $"project.getSnapshot reports an active project ({state})."))
        {
            return null;
        }

        string? frame = snapshot?["heightDatumFrame"]?.GetValue<string>();
        DatumReview review = new(
            snapshot?["documentId"]?.GetValue<string>(),
            snapshot?["revision"]?.GetValue<long>() ?? 0,
            snapshot?["heightDatumAnswer"]?.GetValue<string>(),
            string.IsNullOrWhiteSpace(frame) ? null : frame,
            snapshot?["heightDatumStale"]?.GetValue<bool>());
        step.Note($"project.getSnapshot: {review}.");
        return review;
    }

    /// <summary>The Project card shows <paramref name="review"/>: its state, the saved answer picked or none, and Save off with nothing picked.</summary>
    private async Task ProjectCardShows(StepResult step, DatumReview review, string shot)
    {
        await Shell.GoToAsync("/project");
        ILocator card = Shell.Page.GetByTestId("height-datum");
        ILocator shown = Shell.Page.Locator($"[data-testid='height-datum'][data-state='{review.Kind}']");
        bool matches = await Shell.ShowsAsync(shown);
        await Shot(step, shot);
        if (!step.Check(matches, $"Project's height card shows the state '{review.Kind}' ({await card.GetAttributeAsync("data-state")})."))
        {
            return;
        }

        ILocator radios = card.Locator("input[name='project-height-datum']");
        bool tp = await radios.And(Shell.Page.Locator("[value='TP']")).IsCheckedAsync();
        bool notTp = await radios.And(Shell.Page.Locator("[value='notTp']")).IsCheckedAsync();
        string? answered = review.Kind == "answered" ? review.Answer : null;
        step.Check(tp == (answered == "TP") && notTp == (answered == "notTp"), $"{(answered == null ? "Neither answer is picked" : $"'{answered}' is picked")} (TP {tp}, notTp {notTp}).");
        if (review.Kind == "noFrame")
        {
            step.Check(await Shell.ShowsAsync(card.GetByRole(AriaRole.Button, new() { Name = "Open Georeference", Exact = true })), "Project offers Open Georeference instead of Save answer.");
            return;
        }

        step.Check(await card.GetByRole(AriaRole.Button, new() { Name = "Save answer", Exact = true }).IsDisabledAsync(), "Save answer is off until an answer is picked.");
    }

    /// <summary>
    /// Export to Cesium shows <paramref name="review"/> and asks nothing: no height question of its own, the
    /// heightDatum it would send, and Export on. Leaves the dialog open.
    /// </summary>
    private async Task CesiumDialogShows(StepResult step, DatumReview review, string shot)
    {
        await Shell.GoToAsync("/export");
        await Shell.Button(new Regex("Export to Cesium")).First.ClickAsync();
        ILocator dialog = Shell.Page.GetByRole(AriaRole.Dialog);
        // The dialog reads the project again when it opens; wait for the value, not for a time.
        bool sends = await Shell.ShowsAsync(dialog.Locator($"[data-testid='cesium-height-datum'][data-height-datum='{review.ExportDatum}']"));
        await Shot(step, shot);
        step.Check(sends, $"The dialog says it sends heightDatum '{review.ExportDatum}' for '{review.Kind}' ({await dialog.GetByTestId("cesium-height-datum").GetAttributeAsync("data-height-datum")}).");
        step.Check(await dialog.Locator("input[type='radio']").CountAsync() == 0, "The dialog has no height choice of its own.");
        step.Check(await dialog.GetByText("Answer this before you export.").CountAsync() == 0, "The dialog does not ask for an answer before exporting.");
        string link = review.Kind is "unanswered" or "stale" ? "Answer on Project" : "Open Project";
        step.Check(await dialog.GetByRole(AriaRole.Button, new() { Name = link, Exact = true }).IsVisibleAsync(), $"The dialog links to Project with '{link}'.");
        // Export waits for the export state to load; wait for it to turn on rather than for a time.
        ILocator export = dialog.GetByRole(AriaRole.Button, new() { Name = "Export", Exact = true });
        step.Check(await Shell.ShowsAsync(export.And(dialog.Locator(":enabled"))), "Export is on: the height answer never blocks it.");
    }

    /// <summary>Sends <paramref name="payload"/> to project.confirmHeightDatum and expects the refusal <paramref name="code"/>.</summary>
    private async Task Refused(StepResult step, string what, object payload, string code)
    {
        try
        {
            JsonNode? reply = await Shell.RpcAsync("project.confirmHeightDatum", payload);
            step.Check(false, $"{what} is refused with {code}, but it was accepted ({reply?["heightDatumAnswer"]}).");
        }
        catch (PlaywrightException ex)
        {
            string message = ex.Message.Split('\n')[0];
            step.Check(message.Contains(code + ":", StringComparison.Ordinal), $"{what} is refused with {code} ({message}).");
        }
    }

    private void NoCommitAfter(StepResult step, int seq, string what)
    {
        string commits = string.Join(" / ", host.EventsAfter(seq).Where(item => item.Kind == "commit"));
        step.Check(commits.Length == 0, $"{what} committed no transaction ({(commits.Length == 0 ? "none" : commits)}).");
    }

    /// <summary>
    /// Saves <paramref name="answer"/> on Project the way a person does: picks it and presses Save answer.
    /// Expects the page to say it was saved, one Confirm Height Datum transaction, and the snapshot and
    /// cesium.export.getState to report the answer for the placement the user reviewed.
    /// </summary>
    private async Task<bool> SaveOnProject(StepResult step, string answer, string shot)
    {
        DatumReview? before = await ReadDatum(step);
        if (before == null || !step.Check(before.Frame != null, "The copy's placement can be checked, so the answer can be saved."))
        {
            return false;
        }

        await Shell.GoToAsync("/project");
        ILocator card = Shell.Page.GetByTestId("height-datum");
        if (!step.Check(await Shell.ShowsAsync(Shell.Page.Locator($"[data-testid='height-datum'][data-state='{before.Kind}']")), $"Project's height card shows the state '{before.Kind}' before the pick."))
        {
            return false;
        }

        if (before.Kind == "answered" && before.Answer == answer)
        {
            // The page offers no save for the answer the model already holds.
            step.Note($"The copy already answers '{answer}' for this placement, so there is nothing to save; the run checks the stored answer.");
            await Shot(step, shot);
            return step.Check(await card.GetByRole(AriaRole.Button, new() { Name = "Save answer", Exact = true }).IsDisabledAsync(), "Save answer is off for the answer already saved.");
        }

        int seq = host.LastEvent();
        await card.Locator($"input[name='project-height-datum'][value='{answer}']").CheckAsync();
        ILocator save = card.GetByRole(AriaRole.Button, new() { Name = "Save answer", Exact = true });
        if (!step.Check(await save.IsEnabledAsync(), "Save answer is on once an answer is picked."))
        {
            await Shot(step, shot);
            return false;
        }

        await save.ClickAsync();
        ILocator saved = card.GetByText("Saved in the model.");
        ILocator outcome = saved
            .Or(card.GetByText("Not saved. The model was not changed."))
            .Or(card.GetByText("Revit did not confirm that the answer was saved"));
        bool settled = await Shell.ShowsAsync(outcome, 60000);
        await Shot(step, shot);
        if (!step.Check(settled && await saved.IsVisibleAsync(), $"The page says the answer was saved ({(settled ? (await card.InnerTextAsync()).Replace('\n', ' ') : "no outcome within 60 s")})."))
        {
            return false;
        }

        string commits = string.Join(" / ", host.EventsAfter(seq).Where(item => item.Kind == "commit"));
        step.Check(host.EventsAfter(seq).Count(item => item.Is("commit", ConfirmTransaction)) == 1, $"Saving committed one '{ConfirmTransaction}' transaction ({(commits.Length == 0 ? "none" : commits)}).");
        DatumReview? after = await ReadDatum(step);
        bool stored = step.Check(after != null && after.Kind == "answered" && after.Answer == answer, $"project.getSnapshot answers '{answer}', not stale ({after}).");
        step.Check(after?.Frame == before.Frame, "The answer holds for the placement that was reviewed: saving it did not move the frame.");
        step.Check(await Shell.ShowsAsync(Shell.Page.Locator($"[data-testid='height-datum'][data-state='answered'][data-answer='{answer}']")), $"The card shows '{answer}' as the saved answer.");
        string remembered = (await Shell.RpcAsync("cesium.export.getState"))?["lastHeightDatum"]?.GetValue<string>() ?? string.Empty;
        step.Check(remembered == answer, $"cesium.export.getState reports '{answer}' too ({remembered}).");
        return stored;
    }

    private static async Task<string?> ManifestDatum(string packageRoot) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(packageRoot, "cesium-package.json")))?["anchor"]?["heightDatum"]?.GetValue<string>();

    /// <summary>
    /// Exports from the dialog the way a person does: checks that it says it sends <paramref name="expected"/>,
    /// types the station folder, coarse, a new version each time, no push, and clicks Export. Returns the new
    /// package's folder. Export saves the viewer URL first (cesium.settings.save, which writes
    /// %APPDATA%\RevitGeoSuite\CesiumHandoff\viewer-settings.json); the run turns that one call into
    /// the read-only cesium.settings.get inside the page, so the real settings are never written.
    /// </summary>
    private async Task<string?> ExportFromDialog(StepResult step, string station, string expected, string shot)
    {
        Directory.CreateDirectory(station);
        string[] before = Manifests(station);
        await Shell.GoToAsync("/export");
        await Shell.Button(new Regex("Export to Cesium")).First.ClickAsync();
        ILocator dialog = Shell.Page.GetByRole(AriaRole.Dialog);
        if (!step.Check(await Shell.ShowsAsync(dialog.Locator($"[data-testid='cesium-height-datum'][data-height-datum='{expected}']")), $"The dialog says it sends heightDatum '{expected}'."))
        {
            await Shot(step, shot + "-open");
            await Shell.Button("Close").First.ClickAsync();
            return null;
        }

        bool shimmed = await Shell.Page.EvaluateAsync<bool>(@"() => {
            const webview = window.chrome.webview;
            const post = webview.postMessage.bind(webview);
            const shim = (message) => post(message && message.method === 'cesium.settings.save' ? { ...message, method: 'cesium.settings.get', payload: {} } : message);
            shim.rgsUiTest = true;
            webview.postMessage = shim;
            return webview.postMessage.rgsUiTest === true;
        }");
        if (!step.Check(shimmed, "The page's cesium.settings.save goes to cesium.settings.get for this export, so the real viewer settings stay untouched."))
        {
            await Shell.Button("Close").First.ClickAsync();
            return null;
        }

        await dialog.Locator("#cesiumFolderInput").FillAsync(station);
        await dialog.Locator("#cesiumLodSelect").SelectOptionAsync("coarse");
        await dialog.GetByLabel("Station folder for Kanizu: add a new version each time").CheckAsync();
        await dialog.GetByLabel(new Regex("Push to viewer after export")).UncheckAsync();
        ILocator export = dialog.GetByRole(AriaRole.Button, new() { Name = "Export", Exact = true });
        int seq = host.LastEvent();
        await export.ClickAsync();

        // Done when a new manifest exists and Export is on again, or the dialog shows an error.
        DateTime until = DateTime.UtcNow + CesiumWait;
        bool failed = false;
        while (DateTime.UtcNow < until)
        {
            failed = await dialog.GetByRole(AriaRole.Alert).CountAsync() > 0;
            if (failed || (Manifests(station).Length > before.Length && await export.IsEnabledAsync()))
            {
                break;
            }

            await Shell.Page.WaitForTimeoutAsync(1000);
        }

        await Shot(step, shot);
        string commits = string.Join(" / ", host.EventsAfter(seq).Where(item => item.Kind == "commit"));
        string[] added = Manifests(station).Except(before, StringComparer.OrdinalIgnoreCase).ToArray();
        step.Note($"Exported from the dialog. Transactions: {(commits.Length == 0 ? "none" : commits)}. New manifests: {string.Join(", ", added)}.");
        if (!step.Check(!failed && added.Length == 1, $"The export wrote one new package under {station}."))
        {
            step.Note($"Dialog text: {(await dialog.InnerTextAsync()).Replace('\n', ' ')}");
            await Shell.Button("Close").First.ClickAsync();
            return null;
        }

        await Shell.Button("Close").First.ClickAsync();
        return Path.GetDirectoryName(added[0]);
    }

    private static string[] Manifests(string station) =>
        Directory.Exists(station) ? Directory.GetFiles(station, "cesium-package.json", SearchOption.AllDirectories) : Array.Empty<string>();
}
