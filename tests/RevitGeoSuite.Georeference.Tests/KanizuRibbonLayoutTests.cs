using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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
                ("Station", "PLATEAU Context", "/context"),
                ("Deliver", "Export", "/export"),
                ("Deliver", "Check", "/check"),
            },
            primaries.Select(p => (p.Name, p.Label, p.Route)));
    }

    [Fact]
    public void SecondaryCommandsStackBesideTheirJob()
    {
        var stacks = KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs)
            .ToDictionary(job => OneLine(job.Primary.Label.English), job => job.Stack.Select(button => button.Label.English).ToArray());

        Assert.Equal(new[] { "New project", "Coordinates" }, stacks["Project"]);
        Assert.Equal(new[] { "Sync from Kanizu", "Contractor handover check" }, stacks["Kanizu Sync"]);
        Assert.Empty(stacks["PLATEAU Context"]);
        Assert.Equal(new[] { "Settings", "Updates", "Help" }, stacks["Export"]);
        Assert.Empty(stacks["Check"]);

        // Revit stacks two or three small buttons, never one or four.
        Assert.All(KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs), job => Assert.Contains(job.Stack.Count, new[] { 0, 2, 3 }));
        Assert.Equal("/georeference", Button("GeoreferenceSetup").Route);
        Assert.Equal("/settings", Button("KanizuSettings").Route);
    }

    [Fact]
    public void KanizuSyncIsASplitButtonWhoseMenuPullsAndSendsInTheWebShellsWords()
    {
        RibbonJobSpec sync = KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs).Single(job => job.Primary.Id == KanizuRibbonLayout.SyncButtonId);
        Assert.Equal("KanizuSyncMenu", sync.SplitId);
        Assert.Equal(new[] { "KanizuSyncPull", "KanizuSyncSend" }, sync.Menu.Select(button => button.Id));
        Assert.Equal(new[] { "/sync/review", "/sync/send" }, sync.Menu.Select(button => button.Route));
        Assert.All(KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs).Where(job => job != sync), job => Assert.Empty(job.Menu));

        // The labels are the UiLocalizer strings the web shell's Sync tabs show, in both languages.
        Assert.Equal(new[] { "Pull latest", "Send changes" }, sync.Menu.Select(button => button.Label.English));
        Assert.Equal(new[] { "最新を取り込む", "変更を送る" }, sync.Menu.Select(button => button.Label.Japanese));
        foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Japanese })
        {
            Assert.Equal(UiLocalizer.Text(language, KanizuRibbonLayout.SyncPullKey), sync.Menu[0].Label.In(language));
            Assert.Equal(UiLocalizer.Text(language, KanizuRibbonLayout.SyncSendKey), sync.Menu[1].Label.In(language));
        }

        // Neither item does anything on its own: both open a review in the shared window.
        Assert.All(sync.Menu, button => Assert.Contains("nothing", button.ToolTip.English));
    }

    // Revit draws a split button's face from its first item and ignores the split's own text and tooltip,
    // so the round-trip word goes to that PushButton. RevitAPIUI loads only inside Revit: read the
    // declared types from the built Shell's metadata.
    [Fact]
    public void TheNotifierLabelsTheKanizuSyncFaceButtonNotItsSplit()
    {
        using var pe = new PEReader(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "RevitGeoSuite.Shell.dll")));
        MetadataReader reader = pe.GetMetadataReader();
        TypeDefinition Type(string name) => reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(type => reader.GetString(type.Name) == name);
        string ClassName(ref BlobReader blob)
        {
            Assert.Equal(SignatureTypeCode.TypeHandle, blob.ReadSignatureTypeCode());
            return reader.GetString(reader.GetTypeReference((TypeReferenceHandle)blob.ReadTypeHandle()).Name);
        }

        PropertyDefinition face = Type("KanizuRibbon").GetProperties().Select(reader.GetPropertyDefinition).Single(property => reader.GetString(property.Name) == "SyncButton");
        BlobReader faceType = reader.GetBlobReader(face.Signature);
        faceType.ReadSignatureHeader();
        Assert.Equal(0, faceType.ReadCompressedInteger());
        Assert.Equal("PushButton", ClassName(ref faceType));

        MethodDefinition attach = Type("GisStandardNotifier").GetMethods().Select(reader.GetMethodDefinition).Single(method => reader.GetString(method.Name) == "Attach");
        BlobReader parameters = reader.GetBlobReader(attach.Signature);
        parameters.ReadSignatureHeader();
        Assert.Equal(3, parameters.ReadCompressedInteger());
        Assert.Equal(SignatureTypeCode.Void, parameters.ReadSignatureTypeCode());
        Assert.Equal("UIControlledApplication", ClassName(ref parameters));
        Assert.Equal("PushButton", ClassName(ref parameters));
        Assert.Equal("PushButton", ClassName(ref parameters));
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

        Assert.Equal("/sync/bundle", Built(Button("SyncFromKanizuBootstrap").Command)!.GetField("Route")!.GetRawConstantValue());
        var project = Button("NewKanizuProject");
        Assert.Equal("/project/new", Built(project.Command)!.GetField("Route")!.GetRawConstantValue());
        Assert.Equal(RibbonClass.FloorPlanExportAssembly, project.Availability!.AssemblyName);
        Assert.Equal("RevitGeoSuite.FloorPlanExport.StarterKit.ZeroDocumentCommandAvailability", project.Availability.TypeName);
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
        Assert.Equal("Check", KanizuRibbonLayout.CheckText(UiLanguage.English, null));
        Assert.Equal("チェック", KanizuRibbonLayout.CheckText(UiLanguage.Japanese, null));
        Assert.Equal("Check\nCurrent", KanizuRibbonLayout.CheckText(UiLanguage.English, "Current"));
        Assert.Equal("チェック\n最新", KanizuRibbonLayout.CheckText(UiLanguage.Japanese, "最新"));
        Assert.DoesNotContain("GIS standard", KanizuRibbonLayout.CheckText(UiLanguage.English, "Current"));
    }

    [Fact]
    public void KanizuSyncShowsTheRoundTripWordAndTheWaitingEdits()
    {
        // No station folder yet: the plain two-line name.
        Assert.Equal("Kanizu\nSync", KanizuRibbonLayout.SyncText(UiLanguage.English, null, 0));
        Assert.Equal("Kanizu\n同期", KanizuRibbonLayout.SyncText(UiLanguage.Japanese, null, 0));

        Assert.Equal("Kanizu Sync\nIn sync", KanizuRibbonLayout.SyncText(UiLanguage.English, "In sync", 0));
        Assert.Equal("Kanizu Sync\nGDB ahead · 2 GDB edits", KanizuRibbonLayout.SyncText(UiLanguage.English, "GDB ahead", 2));
        Assert.Equal("Kanizu Sync\n1 GDB edit", KanizuRibbonLayout.SyncText(UiLanguage.English, null, 1));
        Assert.Equal("Kanizu 同期\n両方で変更あり · GDB の編集 3 件", KanizuRibbonLayout.SyncText(UiLanguage.Japanese, "両方で変更あり", 3));

        // Too long for the button with the word: the count stays in the tooltip.
        Assert.Equal("Kanizu Sync\nBoth changed since the send", KanizuRibbonLayout.SyncText(UiLanguage.English, "Both changed since the send", 12));

        Assert.Equal(
            $"{KanizuRibbonLayout.SyncToolTip.English}\nThe GDB holds edits.\n{KanizuRibbonLayout.WaitingHint(UiLanguage.English, 2)}",
            KanizuRibbonLayout.SyncToolTipFor(UiLanguage.English, "The GDB holds edits.", 2));
        Assert.Equal(KanizuRibbonLayout.SyncToolTip.Japanese, KanizuRibbonLayout.SyncToolTipFor(UiLanguage.Japanese, null, 0));

        // The hint sends people to the menu item that shows the edits, in its own words.
        Assert.Contains("1 GDB edit from Kanizu waits", KanizuRibbonLayout.WaitingHint(UiLanguage.English, 1));
        Assert.Contains("Open Kanizu Sync, then Pull latest", KanizuRibbonLayout.WaitingHint(UiLanguage.English, 1));
        Assert.Contains("「最新を取り込む」", KanizuRibbonLayout.WaitingHint(UiLanguage.Japanese, 1));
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
        var visibleIds = KanizuRibbonLayout.Panels.SelectMany(panel => panel.Jobs.SelectMany(job => new[] { job.Primary }.Concat(job.Menu).Concat(job.Stack)).Select(button => KanizuRibbonLayout.CommandId(panel.Name, button.Id)));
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

        string englishText = KanizuRibbonLayout.CheckText(UiLanguage.English, KanizuRibbonLayout.CheckState(status).In(UiLanguage.English));
        Assert.Equal($"Check\n{status.ShortLabel}", englishText);

        // Switching to Japanese relabels the state and the summary.
        string japaneseState = KanizuRibbonLayout.CheckState(status).In(UiLanguage.Japanese);
        string japaneseText = KanizuRibbonLayout.CheckText(UiLanguage.Japanese, japaneseState);
        string japaneseTip = KanizuRibbonLayout.CheckSummary(status).In(UiLanguage.Japanese);
        Assert.Equal("チェック\n" + japaneseState, japaneseText);
        Assert.DoesNotContain(status.ShortLabel, japaneseText);
        Assert.Contains(japaneseState, c => c >= '\u3040' && c <= '\u9FFF');
        Assert.DoesNotContain(status.Summary, japaneseTip);
        Assert.DoesNotContain("Kanizu GIS standard", japaneseTip);
        Assert.DoesNotContain("Run Set up model", japaneseTip);
        if (status.ModelVersion is int modelVersion)
        {
            Assert.Contains(modelVersion.ToString(), japaneseTip);
        }

        // And back: the English returns unchanged.
        Assert.Equal(status.Summary, KanizuRibbonLayout.CheckSummary(status).In(UiLanguage.English));
    }

    [Fact]
    public void CheckStatesAreDistinctInEachLanguage()
    {
        GisStandardStatus[] statuses = StandardStates().Select(row => Status((string)row[0], (string)row[1])).ToArray();
        foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Japanese })
        {
            // Two statuses share a label only when their English labels match: no state collapses in Japanese.
            var pairs = statuses.Select(status => (status.ShortLabel, Label: KanizuRibbonLayout.CheckState(status).In(language))).Distinct().ToArray();
            Assert.Equal(pairs.Select(pair => pair.ShortLabel).Distinct().Count(), pairs.Select(pair => pair.Label).Distinct().Count());
        }

        GisStandardStatus current = Status(GisStandard.Version.ToString(), string.Empty);
        Assert.Equal("Kanizu GIS standard " + GisStandard.Version + ": current.", KanizuRibbonLayout.CheckSummary(current).In(UiLanguage.English));
        Assert.Equal("チェック", KanizuRibbonLayout.CheckText(UiLanguage.Japanese, null));
        Assert.Equal(KanizuRibbonLayout.CheckToolTip.Japanese, KanizuRibbonLayout.CheckToolTip.In(UiLanguage.Japanese));
    }
}
