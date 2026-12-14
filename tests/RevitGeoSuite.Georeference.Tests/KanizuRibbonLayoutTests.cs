using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.Shell;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

// The ribbon as Revit will build it, read from the layout and checked against the built command
// assemblies through a MetadataLoadContext (see RibbonAvailabilityAssemblyTests for why).
public sealed class KanizuRibbonLayoutTests : IDisposable
{
    private readonly MetadataLoadContext _metadata;

    public KanizuRibbonLayoutTests()
    {
        string[] paths = Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")
            .Concat(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"))
            .ToArray();
        _metadata = new MetadataLoadContext(new PathAssemblyResolver(paths), typeof(object).Assembly.GetName().Name);
    }

    public void Dispose() => _metadata.Dispose();

    private Type? Built(RibbonClass type) => _metadata.LoadFromAssemblyName(type.AssemblyName).GetType(type.TypeName);

    private Type BuiltShell(string name) =>
        _metadata.LoadFromAssemblyName(RibbonClass.ShellAssembly).GetType("RevitGeoSuite.Shell.Commands." + name, throwOnError: true)!;

    private static string OneLine(string text) => text.Replace("\n", " ");

    private static RibbonButtonSpec Button(string id) => KanizuRibbonLayout.Buttons.Single(button => button.Id == id);

    [Fact]
    public void FiveJobsInThreePanelsOpenTheirWorkspaces()
    {
        Assert.Equal(new[] { "Project", "Station", "Deliver" }, KanizuRibbonLayout.Panels.Select(panel => panel.Title.English));

        var primaries = KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs.Select(job => (panel.Name, Label: OneLine(job.Primary.Label.English), job.Primary.Route)));
        Assert.Equal(
            new (string, string, string?)[]
            {
                ("Project", "Project", "/project"),
                ("Station", "Kanizu Sync", "/sync"),
                ("Station", "PLATEAU Context", "/import"),
                ("Deliver", "Export", "/export"),
                ("Deliver", "Check", "/gis-standard"),
            },
            primaries.Select(p => (p.Name, p.Label, p.Route)));
    }

    [Fact]
    public void SecondaryCommandsStackBesideTheirJob()
    {
        var stacks = KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs)
            .ToDictionary(job => OneLine(job.Primary.Label.English), job => job.Stack.Select(button => button.Label.English).ToArray());

        Assert.Equal(new[] { "New project", "Coordinates" }, stacks["Project"]);
        Assert.Equal(new[] { "Native Sync from Kanizu", "Contractor handover check" }, stacks["Kanizu Sync"]);
        Assert.Empty(stacks["PLATEAU Context"]);
        Assert.Equal(new[] { "Settings", "Updates", "Help" }, stacks["Export"]);
        Assert.Empty(stacks["Check"]);

        // Revit stacks two or three small buttons, never one or four.
        Assert.All(KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs), job => Assert.Contains(job.Stack.Count, new[] { 0, 2, 3 }));
        Assert.Equal("/georeference", Button("GeoreferenceSetup").Route);
        Assert.Equal("/settings", Button("KanizuSettings").Route);
    }

    [Fact]
    public void EveryButtonLoadsItsCommandAndAvailabilityFromOneAssembly()
    {
        Assert.Equal(KanizuRibbonLayout.Buttons.Count(), KanizuRibbonLayout.Buttons.Select(button => button.Id).Distinct().Count());
        foreach (RibbonButtonSpec button in KanizuRibbonLayout.Buttons.Concat(KanizuRibbonLayout.CompatibilityButtons))
        {
            Type? command = Built(button.Command);
            Assert.True(command is { IsPublic: true, IsClass: true, IsAbstract: false }, $"{button.Id}: no public command {button.Command.TypeName}");
            Type? availability = button.Availability == null ? null : Built(button.Availability);
            Assert.True(button.Availability == null || availability is { IsPublic: true }, $"{button.Id}: no availability class {button.Availability?.TypeName}");
            RibbonAvailabilityGuard.ValidateAssembly(button.Id, command!, availability);
        }
    }

    [Fact]
    public void WorkspaceCommandsOpenTheSameRouteColdAndWarm()
    {
        // Each web command opens the window on its Route constant and navigates to the same constant.
        foreach (RibbonButtonSpec button in KanizuRibbonLayout.Buttons.Where(button => button.Route != null))
        {
            FieldInfo? route = Built(button.Command)!.GetField("Route", BindingFlags.Public | BindingFlags.Static);
            Assert.True(route is { IsLiteral: true }, $"{button.Id}: {button.Command.TypeName} has no Route constant");
            Assert.Equal(button.Route, route!.GetRawConstantValue());
        }
    }

    [Fact]
    public void NativeToolsNeedNoWebViewAndHomeKeepsProjectSettingsNewAndSync()
    {
        string[] native = { "NewKanizuProject", "SyncFromKanizuBootstrap", "ContractorHandoverCheck", "CheckForUpdates", "KanizuHelp" };
        Assert.All(native, id => Assert.Null(Button(id).Route));

        string[] onHome = { "KanizuProject", "KanizuSettings", "NewKanizuProject", "SyncFromKanizuBootstrap", "CheckForUpdates", "KanizuHelp" };
        Assert.All(onHome, id => Assert.Contains(Button(id).Availability!.TypeName.Split('.').Last(), new[] { "ShellZeroDocumentCommandAvailability", "ZeroDocumentCommandAvailability", "AlwaysAvailable" }));
        Assert.EndsWith(".ShellZeroDocumentCommandAvailability", Button("KanizuProject").Availability!.TypeName);
        Assert.EndsWith(".ShellZeroDocumentCommandAvailability", Button("KanizuSettings").Availability!.TypeName);
    }

    [Fact]
    public void EarlierButtonsKeepTheirNamesAndCommands()
    {
        var kept = new (string Id, string Command)[]
        {
            ("NewKanizuProject", "RevitGeoSuite.FloorPlanExport.StarterKit.NewKanizuProjectCommand"),
            ("SyncFromKanizuBootstrap", "RevitGeoSuite.Shell.Commands.SyncFromKanizuBootstrapCommand"),
            ("GeoreferenceSetup", "RevitGeoSuite.Shell.Commands.GeoreferenceSetupCommand"),
            ("PlateauImportNew", "RevitGeoSuite.Shell.Commands.ImportCommand"),
            ("ExportNew", "RevitGeoSuite.Shell.Commands.ExportCommand"),
            ("ContractorHandoverCheck", "RevitGeoSuite.Shell.Commands.ContractorHandoverCheckCommand"),
            ("GisStandard", "RevitGeoSuite.Shell.Commands.GisStandardCommand"),
            ("CheckForUpdates", "RevitGeoSuite.Shell.Commands.CheckForUpdatesCommand"),
        };
        Assert.All(kept, k => Assert.Equal(k.Command, Button(k.Id).Command.TypeName));
    }

    [Fact]
    public void LegacySendStaysCallableAndOpensTheReviewOnlySendTab()
    {
        Type send = BuiltShell("SendToKanizuCommand");
        Assert.True(send.IsPublic);
        Assert.Equal("/sync/send", send.GetField("Route")!.GetRawConstantValue());
        Assert.DoesNotContain(KanizuRibbonLayout.Buttons, button => button.Command.TypeName.EndsWith(".SendToKanizuCommand", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryLabelAndTooltipHasEnglishAndJapanese()
    {
        foreach (RibbonButtonSpec button in KanizuRibbonLayout.Buttons)
        {
            foreach (RibbonText text in new[] { button.Label, button.ToolTip })
            {
                Assert.False(string.IsNullOrWhiteSpace(text.English), button.Id);
                Assert.False(string.IsNullOrWhiteSpace(text.Japanese), button.Id);
                Assert.NotEqual(text.English, text.Japanese);
                Assert.Contains(text.Japanese, c => c >= '\u3040' && c <= '\u9FFF');
            }

            Assert.Equal(button.Label.English, button.Label.In(UiLanguage.English));
            Assert.Equal(button.Label.Japanese, button.Label.In(UiLanguage.Japanese));
        }

        Assert.All(KanizuRibbonLayout.Panels, panel => Assert.NotEqual(panel.Title.English, panel.Title.Japanese));
        Assert.Equal("プロジェクト", Button("KanizuProject").Label.Japanese);
        Assert.Equal("チェック", Button("GisStandard").Label.Japanese);
    }

    [Theory]
    [InlineData(UiLanguage.English)]
    [InlineData(UiLanguage.Japanese)]
    public void HelpPointsToTheFiveJobsTheNativeToolsAndWebViewRecoveryWithoutDownloads(UiLanguage language)
    {
        string help = KanizuRibbonLayout.HelpText(language);

        foreach (string id in new[] { "KanizuProject", "KanizuSync", "PlateauImportNew", "ExportNew", "GisStandard", "NewKanizuProject", "SyncFromKanizuBootstrap", "ContractorHandoverCheck", "CheckForUpdates" })
        {
            Assert.Contains(OneLine(Button(id).Label.In(language)), help);
        }

        Assert.Contains("WebView2", help);
        Assert.DoesNotContain("http", help, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("www.", help, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(KanizuRibbonLayout.HelpTitle.In(language)));
    }

    [Fact]
    public void CheckKeepsItsNameWhateverTheStatus()
    {
        Assert.Equal("Check", KanizuRibbonLayout.CheckText(UiLanguage.English, null, null, 0));
        Assert.Equal("チェック", KanizuRibbonLayout.CheckText(UiLanguage.Japanese, null, null, 3));
        Assert.Equal("Check\nCurrent · 1 GDB edit", KanizuRibbonLayout.CheckText(UiLanguage.English, "Current", null, 1));
        Assert.Equal("Check\nCurrent · In sync · 2 GDB edits", KanizuRibbonLayout.CheckText(UiLanguage.English, "Current", "In sync", 2));
        Assert.Equal("チェック\nCurrent · GDB の編集 2 件", KanizuRibbonLayout.CheckText(UiLanguage.Japanese, "Current", null, 2));

        // Too long for the button with the state word: the count moves to the tooltip.
        Assert.Equal("Check\nBehind (v3) · Both changed", KanizuRibbonLayout.CheckText(UiLanguage.English, "Behind (v3)", "Both changed", 12));

        foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Japanese })
        {
            string text = KanizuRibbonLayout.CheckText(language, "Current", "In sync", 4);
            Assert.DoesNotContain("GIS standard", text);
            Assert.StartsWith(KanizuRibbonLayout.CheckLabel.In(language) + "\n", text);
            Assert.DoesNotContain("GIS standard", KanizuRibbonLayout.WaitingHint(language, 4));
        }

        Assert.Contains("Open Check", KanizuRibbonLayout.WaitingHint(UiLanguage.English, 1));
        Assert.Contains("1 GDB edit from Kanizu waits", KanizuRibbonLayout.WaitingHint(UiLanguage.English, 1));
    }

    // The single "Kanizu Revit" panel at df4eedbd, in its order. Saved shortcuts, Quick Access Toolbar
    // entries, journals and PostCommand callers name these IDs.
    private static readonly string[] EarlierButtonIds =
    {
        "NewKanizuProject", "SyncFromKanizuBootstrap", "GeoreferenceSetup", "PlateauImportNew", "ExportNew",
        "SendToKanizu", "ContractorHandoverCheck", "GisStandard", "CheckForUpdates",
    };

    [Fact]
    public void EarlierCommandIdsStayRegisteredOnAHiddenPanelNamedAsBefore()
    {
        Assert.Equal("Kanizu Revit", KanizuRibbonLayout.CompatibilityPanelName);
        Assert.DoesNotContain(KanizuRibbonLayout.Panels, panel => panel.Name == KanizuRibbonLayout.CompatibilityPanelName);
        Assert.Equal(EarlierButtonIds, KanizuRibbonLayout.CompatibilityButtons.Select(button => button.Id));
        Assert.Equal(
            "CustomCtrl_%CustomCtrl_%Kanizu Revit%Kanizu Revit%SendToKanizu",
            KanizuRibbonLayout.CommandId(KanizuRibbonLayout.CompatibilityPanelName, "SendToKanizu"));

        // No earlier ID collides with a visible one: every full command ID is registered once.
        var visibleIds = KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs.SelectMany(job => new[] { job.Primary }.Concat(job.Stack)).Select(button => KanizuRibbonLayout.CommandId(panel.Name, button.Id)));
        var earlierIds = KanizuRibbonLayout.CompatibilityButtons.Select(button => KanizuRibbonLayout.CommandId(KanizuRibbonLayout.CompatibilityPanelName, button.Id));
        var all = visibleIds.Concat(earlierIds).ToArray();
        Assert.Equal(all.Length, all.Distinct().Count());
    }

    [Fact]
    public void EarlierCommandIdsRunTheSameCommandsWithTheSameGuardsAndText()
    {
        foreach (RibbonButtonSpec earlier in KanizuRibbonLayout.CompatibilityButtons.Where(button => button.Id != "SendToKanizu"))
        {
            // The same spec as the visible button: command, availability, icon, route and EN/JA text.
            Assert.Same(Button(earlier.Id), earlier);
        }

        RibbonButtonSpec send = KanizuRibbonLayout.CompatibilityButtons.Single(button => button.Id == "SendToKanizu");
        Assert.Equal("RevitGeoSuite.Shell.Commands.SendToKanizuCommand", send.Command.TypeName);
        Assert.Equal("/sync/send", send.Route);
        Assert.Equal(BuiltShell("SendToKanizuCommand").GetField("Route")!.GetRawConstantValue(), send.Route);
        foreach (RibbonText text in new[] { send.Label, send.ToolTip })
        {
            Assert.Contains(text.Japanese, c => c >= '\u3040' && c <= '\u9FFF');
            Assert.NotEqual(text.English, text.Japanese);
        }

        // Exactly one route to the Send tab, and none of it visible.
        Assert.Single(KanizuRibbonLayout.CompatibilityButtons, button => button.Command.TypeName.EndsWith(".SendToKanizuCommand", StringComparison.Ordinal));
    }

    // One model in every standard state, each also with an export block (a showcase model role).
    public static TheoryData<string, string> StandardStates()
    {
        var data = new TheoryData<string, string>();
        foreach (string version in new[] { string.Empty, "x", "0", (GisStandard.Version - 1).ToString(), GisStandard.Version.ToString(), (GisStandard.Version + 1).ToString() })
        {
            data.Add(version, string.Empty);
            data.Add(version, ShowcaseExportGuard.ShowcaseModelRole);
        }

        return data;
    }

    private static GisStandardStatus Status(string version, string role) =>
        GisStandardCheck.Check(new GisStandardModelState { StandardVersionText = version, ModelRole = role, GisViewCount = 1 });

    [Theory]
    [MemberData(nameof(StandardStates))]
    public void CheckStatusAndTooltipFollowTheLanguageInEveryState(string version, string role)
    {
        GisStandardStatus status = Status(version, role);

        // English stays word for word what the export and its report say.
        Assert.Equal(status.ShortLabel, KanizuRibbonLayout.CheckState(status).English);
        Assert.Equal(status.Summary, KanizuRibbonLayout.CheckSummary(status).English);

        string englishText = KanizuRibbonLayout.CheckText(UiLanguage.English, KanizuRibbonLayout.CheckState(status).In(UiLanguage.English), "In sync", 2);
        string englishTip = KanizuRibbonLayout.CheckToolTipFor(UiLanguage.English, status, "Revit and the GDB match.", 2);
        Assert.Equal($"Check\n{status.ShortLabel} · In sync", englishText.Replace(" · 2 GDB edits", string.Empty));
        Assert.Equal($"{status.Summary}\nRevit and the GDB match.\n{KanizuRibbonLayout.WaitingHint(UiLanguage.English, 2)}", englishTip);

        // Switching to Japanese relabels the state, the summary and the hints, and keeps the count.
        string japaneseState = KanizuRibbonLayout.CheckState(status).In(UiLanguage.Japanese);
        string japaneseText = KanizuRibbonLayout.CheckText(UiLanguage.Japanese, japaneseState, "同期済み", 2);
        string japaneseTip = KanizuRibbonLayout.CheckToolTipFor(UiLanguage.Japanese, status, "Revit と GDB は一致しています。", 2);
        Assert.StartsWith("チェック\n" + japaneseState + " · 同期済み", japaneseText);
        Assert.Contains("GDB の編集 2 件", japaneseText);
        Assert.DoesNotContain(status.ShortLabel, japaneseText);
        Assert.Contains(japaneseState, c => c >= '\u3040' && c <= '\u9FFF');
        Assert.DoesNotContain(status.Summary, japaneseTip);
        Assert.DoesNotContain("Kanizu GIS standard", japaneseTip);
        Assert.DoesNotContain("Run Set up model", japaneseTip);
        Assert.StartsWith(KanizuRibbonLayout.CheckSummary(status).Japanese + "\nRevit と GDB は一致しています。\n", japaneseTip);
        Assert.EndsWith(KanizuRibbonLayout.WaitingHint(UiLanguage.Japanese, 2), japaneseTip);
        if (status.ModelVersion is int modelVersion)
        {
            Assert.Contains(modelVersion.ToString(), japaneseTip);
        }

        // And back: the English returns unchanged.
        Assert.Equal(englishTip, KanizuRibbonLayout.CheckToolTipFor(UiLanguage.English, status, "Revit and the GDB match.", 2));
    }

    [Fact]
    public void CheckStatesAreDistinctInEachLanguageAndTheToolTipSkipsMissingHints()
    {
        GisStandardStatus[] statuses = StandardStates().Select(row => Status((string)row[0], (string)row[1])).ToArray();
        foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Japanese })
        {
            // Two statuses share a label only when their English labels match: no state collapses in Japanese.
            var pairs = statuses.Select(status => (status.ShortLabel, Label: KanizuRibbonLayout.CheckState(status).In(language))).Distinct().ToArray();
            Assert.Equal(pairs.Select(pair => pair.ShortLabel).Distinct().Count(), pairs.Select(pair => pair.Label).Distinct().Count());
        }

        GisStandardStatus current = Status(GisStandard.Version.ToString(), string.Empty);
        Assert.Equal("Kanizu GIS standard " + GisStandard.Version + ": current.", KanizuRibbonLayout.CheckToolTipFor(UiLanguage.English, current, null, 0));
        Assert.Equal(KanizuRibbonLayout.CheckSummary(current).Japanese, KanizuRibbonLayout.CheckToolTipFor(UiLanguage.Japanese, current, null, 0));
        Assert.Equal("チェック", KanizuRibbonLayout.CheckText(UiLanguage.Japanese, null, null, 0));
        Assert.Equal(KanizuRibbonLayout.CheckToolTip.Japanese, KanizuRibbonLayout.CheckToolTip.In(UiLanguage.Japanese));
    }
}
