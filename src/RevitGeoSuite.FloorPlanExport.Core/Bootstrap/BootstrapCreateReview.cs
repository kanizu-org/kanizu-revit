using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>One pending create review per window, independent of the active Revit document.</summary>
public sealed class BootstrapCreatePlanLedger
{
    private readonly object gate = new();
    private long generation;
    private ReviewedBootstrapCreatePlan? pending;

    internal long BeginInspection()
    {
        lock (gate)
        {
            pending = null;
            return ++generation;
        }
    }

    public void ExpirePlans() => BeginInspection();

    internal string Issue(long inspection, ReviewedBootstrapCreatePlan reviewed)
    {
        lock (gate)
        {
            if (inspection != generation) throw new BootstrapReviewRefusedException(BootstrapReviewFailure.PlanExpired);
            pending = reviewed;
            return reviewed.PlanId;
        }
    }

    internal ReviewedBootstrapCreatePlan Take(string planId, Action<ReviewedBootstrapCreatePlan> verify)
    {
        lock (gate)
        {
            if (pending is null || pending.PlanId != planId)
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.PlanExpired);
            var reviewed = pending;
            pending = null;
            verify(reviewed);
            return reviewed;
        }
    }
}

internal sealed class ReviewedBootstrapCreatePlan
{
    private readonly KanizuBootstrapSyncOptions options;

    internal ReviewedBootstrapCreatePlan(LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options,
        IEnumerable<BootstrapInputStamp> inputs)
    {
        Loaded = loaded;
        this.options = BootstrapReviewOptions.Copy(options);
        Inputs = Array.AsReadOnly(inputs.ToArray());
    }

    public string PlanId { get; } = Guid.NewGuid().ToString("N");
    public LoadedKanizuBootstrap Loaded { get; }
    public string ResolvedTemplatePath => options.ExplicitTemplatePath!;
    public string SaveAsRvtPath => options.SaveAsRvtPath!;
    public IReadOnlyList<BootstrapInputStamp> Inputs { get; }
    public KanizuBootstrapSyncOptions CopyOptions() => BootstrapReviewOptions.Copy(options);
}

public interface IBootstrapCreateReviewHost<TResult>
{
    Task<ResolvedTemplateSeed> ResolveTemplateSeedAsync(KanizuBootstrapSyncOptions options);
    TResult Execute(LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options);
}

public sealed class BootstrapCreatePreview
{
    internal BootstrapCreatePreview(KanizuBootstrapSyncPlan plan, string? destination)
    {
        Plan = plan;
        SaveAsRvtPath = destination;
    }

    public KanizuBootstrapSyncPlan Plan { get; }
    public string? SaveAsRvtPath { get; }
    public string? PlanId { get; internal set; }
    public ResolvedTemplateSeed? Seed { get; internal set; }
    public string? ResolutionError { get; internal set; }
}

public sealed class BootstrapCreateReviewFlow<TResult>
{
    private readonly BootstrapCreatePlanLedger ledger;
    private readonly IBootstrapCreateReviewHost<TResult> host;

    public BootstrapCreateReviewFlow(BootstrapCreatePlanLedger ledger, IBootstrapCreateReviewHost<TResult> host)
    {
        this.ledger = ledger;
        this.host = host;
    }

    public Task<BootstrapCreatePreview> InspectAsync(string manifestPath, KanizuBootstrapSyncOptions options)
    {
        // Reserve on receipt, before any file work is queued. Never block the shell on hashing or planning.
        long inspection = ledger.BeginInspection();
        var reviewedOptions = BootstrapReviewOptions.Copy(options);
        reviewedOptions.Mode = KanizuBootstrapSyncMode.CreateNewProject;
        return Task.Run(() => InspectAsync(inspection, manifestPath, reviewedOptions));
    }

    private async Task<BootstrapCreatePreview> InspectAsync(long inspection, string manifestPath, KanizuBootstrapSyncOptions reviewedOptions)
    {
        if (string.IsNullOrWhiteSpace(manifestPath)) throw new ArgumentException("A path to kanizu-bootstrap.json is required.");
        string fullManifestPath = Path.GetFullPath(manifestPath.Trim());
        using BootstrapInputSnapshot inputs = new();
        inputs.Pin(BootstrapInputFingerprint.RoleManifest, fullManifestPath);
        LoadedKanizuBootstrap loaded;
        KanizuBootstrapSyncPlan plan;
        using (inputs.Activate())
        {
            inputs.PinAll(BootstrapInputFingerprint.SourcesOf(KanizuBootstrapManifestLoader.Load(fullManifestPath)));
            loaded = KanizuBootstrapManifestLoader.Load(fullManifestPath);
            string bundle = loaded.Paths.BootstrapDirectory;
            reviewedOptions.DxfOutputDirectory = KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(bundle, reviewedOptions.DxfOutputDirectory);
            string? destination = reviewedOptions.SaveAsRvtPath?.Trim();
            if (!string.IsNullOrEmpty(destination))
            {
                if (!destination!.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a .rvt destination outside the bundle.");
                destination = KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(bundle, Path.GetFullPath(destination));
            }
            reviewedOptions.SaveAsRvtPath = string.IsNullOrEmpty(destination) ? null : destination;

            // Defer template lookup to Revit. Even a missing explicit override must yield a usable preview.
            var planning = BootstrapReviewOptions.Copy(reviewedOptions);
            planning.ExplicitTemplatePath = null;
            planning.ProjectTemplatesDirectory = null;
            var handovers = KanizuBootstrapHandoverPreflight.Validate(loaded, planning);
            plan = KanizuBootstrapSyncPlanner.Plan(loaded, planning, existingDocument: null);
            KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(handovers, targetModelId: null, createsNewProject: true);
            KanizuBootstrapHandoverPreflight.PlanV2Handovers(plan, handovers, loaded.Manifest.StationUuid,
                modelId: null, Array.Empty<ExistingBootstrapLevelSnapshot>(), existingBindings: null, _ => null);
            // The preview exposes a mutable manifest. Keep a separate copy from the same pinned bytes.
            loaded = KanizuBootstrapManifestLoader.Load(fullManifestPath);
        }

        var preview = new BootstrapCreatePreview(plan, reviewedOptions.SaveAsRvtPath);
        BootstrapInputStamp template;
        try
        {
            var seed = await host.ResolveTemplateSeedAsync(BootstrapReviewOptions.Copy(reviewedOptions)).ConfigureAwait(false);
            if (seed.Path is null || !seed.Path.EndsWith(".rte", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a Revit project template (.rte).");
            reviewedOptions.ExplicitTemplatePath = Path.GetFullPath(seed.Path);
            reviewedOptions.ProjectTemplatesDirectory = null;
            template = BootstrapInputFingerprint.Stamp(BootstrapInputFingerprint.RoleTemplate, reviewedOptions.ExplicitTemplatePath);
            if (!template.Exists) throw new FileNotFoundException("Template not found: " + template.Path);
            preview.Seed = seed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            preview.ResolutionError = ex.Message;
            return preview;
        }

        if (preview.SaveAsRvtPath is null) return preview;
        var outputs = BootstrapInputFingerprint.DestinationsOf(plan).ToList();
        outputs.Add(new KeyValuePair<string, string>(BootstrapInputFingerprint.RoleOutput, preview.SaveAsRvtPath));
        var stamps = inputs.Stamps.Concat(new[] { template }).Concat(BootstrapInputFingerprint.Capture(outputs));
        preview.PlanId = ledger.Issue(inspection, new ReviewedBootstrapCreatePlan(loaded, reviewedOptions, stamps));
        return preview;
    }

    /// <summary>One synchronous API turn. No mutation until the reviewed files and destination are verified.</summary>
    public TResult ExecuteReviewed(string planId, string saveAsRvtPath, Func<bool> tryCommit, CancellationToken ct)
    {
        BootstrapInputSnapshot? inputs = null;
        try
        {
            var reviewed = ledger.Take(planId, record =>
            {
                if (!string.Equals(Path.GetFullPath(saveAsRvtPath.Trim()), record.SaveAsRvtPath,
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new BootstrapReviewRefusedException(BootstrapReviewFailure.StaleReview, "destination changed");
                inputs = BootstrapInputSnapshot.PinReviewed(record.Inputs);
            });
            if (!tryCommit()) throw new OperationCanceledException(ct);
            using (inputs!.Activate())
            {
                return host.Execute(reviewed.Loaded, reviewed.CopyOptions());
            }
        }
        finally
        {
            inputs?.Dispose();
        }
    }
}
