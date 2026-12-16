using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Modules;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.Shell.Commands;

namespace RevitGeoSuite.Shell;

/// <summary>One ribbon string in English and Japanese.</summary>
internal readonly struct RibbonText
{
    public RibbonText(string english, string japanese)
    {
        English = english;
        Japanese = japanese;
    }

    public string English { get; }

    public string Japanese { get; }

    public string In(UiLanguage language) => language == UiLanguage.Japanese ? Japanese : English;

    /// <summary>A UiLocalizer string in both languages: the same words the web shell shows for that key.</summary>
    public static RibbonText Ui(string key) => new(UiLocalizer.Text(UiLanguage.English, key), UiLocalizer.Text(UiLanguage.Japanese, key));
}

/// <summary>A class Revit loads by name for a button: its command or its availability class.</summary>
internal sealed class RibbonClass
{
    public const string ShellAssembly = "RevitGeoSuite.Shell";
    public const string FloorPlanExportAssembly = "RevitGeoSuite.FloorPlanExport";

    public RibbonClass(string assemblyName, string typeName)
    {
        AssemblyName = assemblyName;
        TypeName = typeName;
    }

    public string AssemblyName { get; }

    public string TypeName { get; }

    public static RibbonClass Shell(string name) => new(ShellAssembly, "RevitGeoSuite.Shell.Commands." + name);
}

internal sealed class RibbonButtonSpec
{
    public RibbonButtonSpec(string id, RibbonClass command, RibbonClass? availability, RibbonIconKind icon, RibbonText label, RibbonText toolTip, string? route)
    {
        Id = id;
        Command = command;
        Availability = availability;
        Icon = icon;
        Label = label;
        ToolTip = toolTip;
        Route = route;
    }

    /// <summary>The button's Revit name. Kept from the earlier ribbon where the command is the same.</summary>
    public string Id { get; }

    public RibbonClass Command { get; }

    /// <summary>Null keeps Revit's default: enabled with a document open, project or family.</summary>
    public RibbonClass? Availability { get; }

    public RibbonIconKind Icon { get; }

    public RibbonText Label { get; }

    public RibbonText ToolTip { get; }

    /// <summary>The web shell route the command opens, or null for a native command.</summary>
    public string? Route { get; }
}

/// <summary>One job: a large button, and the small buttons stacked beside it.</summary>
internal sealed class RibbonJobSpec
{
    public RibbonJobSpec(RibbonButtonSpec primary, params RibbonButtonSpec[] stack)
        : this(primary, Array.Empty<RibbonButtonSpec>(), stack)
    {
    }

    public RibbonJobSpec(RibbonButtonSpec primary, IReadOnlyList<RibbonButtonSpec> menu, params RibbonButtonSpec[] stack)
    {
        Primary = primary;
        Menu = menu;
        Stack = stack;
    }

    public RibbonButtonSpec Primary { get; }

    /// <summary>
    /// With items, the large button is a split button named <see cref="SplitId"/>. Its face keeps the job's
    /// name and opens the job; its menu lists the job, then these.
    /// </summary>
    public IReadOnlyList<RibbonButtonSpec> Menu { get; }

    public IReadOnlyList<RibbonButtonSpec> Stack { get; }

    public string SplitId => Primary.Id + "Menu";
}

internal sealed class RibbonPanelSpec
{
    public RibbonPanelSpec(string name, RibbonText title, params RibbonJobSpec[] jobs)
    {
        Name = name;
        Title = title;
        Jobs = jobs;
    }

    /// <summary>Revit's panel name, which never changes with the language.</summary>
    public string Name { get; }

    public RibbonText Title { get; }

    public IReadOnlyList<RibbonJobSpec> Jobs { get; }
}

/// <summary>
/// The Kanizu Revit tab: five jobs in three panels, each job one large button that opens its workspace
/// in the shared window, with its native and secondary commands stacked beside it. Free of Revit and
/// WPF types so tests can read it outside Revit, like <see cref="RibbonAvailabilityGuard"/>. Command
/// classes are named, not typed: loading one needs RevitAPIUI, which only Revit can load.
/// </summary>
internal static class KanizuRibbonLayout
{
    public const string CheckButtonId = "GisStandard";

    private static readonly RibbonClass ProjectsAndHome = RibbonClass.Shell(nameof(ShellZeroDocumentCommandAvailability));
    private static readonly RibbonClass Always = RibbonClass.Shell(nameof(AlwaysAvailable));

    public static readonly RibbonText CheckLabel = new("Check", "チェック");

    public static readonly RibbonText CheckToolTip = new(
        "Open Check: where the active model stands against the Kanizu GIS standard. Opening it changes nothing.",
        "チェックを開きます。アクティブなモデルが Kanizu GIS 標準をどこまで満たしているかを表示します。開くだけでは何も変更しません。");

    public const string SyncButtonId = "KanizuSync";

    /// <summary>The Kanizu Sync menu's words: UiLocalizer keys the web shell's Sync tabs read too.</summary>
    public const string SyncPullKey = "Sync.Action.Pull";
    public const string SyncSendKey = "Sync.Action.Send";

    public static readonly RibbonText SyncLabel = new("Kanizu\nSync", "Kanizu\n同期");

    public static readonly RibbonText SyncToolTip = new(
        "Open Kanizu Sync to review what comes from Kanizu and what goes to it. Opening it sends and writes nothing.",
        "Kanizu 同期を開き、Kanizu から届く内容と Kanizu へ送る内容を確認します。開くだけでは何も送信・書き込みしません。");

    public static readonly RibbonText SyncNeedsProject = new(
        "Open a project model to use Kanizu Sync. To create one from a Kanizu bundle, use Native Sync from Kanizu.",
        "Kanizu 同期を使うには、プロジェクトモデルを開いてください。Kanizu のバンドルから作成するには「Kanizu から同期（ネイティブ）」を使います。");

    public static IReadOnlyList<RibbonPanelSpec> Panels { get; } = new[]
    {
        new RibbonPanelSpec(
            "Project",
            new RibbonText("Project", "プロジェクト"),
            new RibbonJobSpec(
                new RibbonButtonSpec(
                    "KanizuProject",
                    RibbonClass.Shell(nameof(ProjectCommand)),
                    ProjectsAndHome,
                    RibbonIconKind.WebNewProject,
                    new RibbonText("Project", "プロジェクト"),
                    new RibbonText(
                        "Open Project: the current project, its readiness and the next step. Works with no project open. Opening it changes nothing.",
                        "プロジェクトを開きます。現在のプロジェクト、準備状況、次の手順を表示します。プロジェクトを開いていなくても使えます。開くだけでは何も変更しません。"),
                    ProjectCommand.Route),
                new RibbonButtonSpec(
                    "NewKanizuProject",
                    new RibbonClass(RibbonClass.FloorPlanExportAssembly, "RevitGeoSuite.FloorPlanExport.StarterKit.NewKanizuProjectCommand"),
                    new RibbonClass(RibbonClass.FloorPlanExportAssembly, "RevitGeoSuite.FloorPlanExport.StarterKit.ZeroDocumentCommandAvailability"),
                    RibbonIconKind.WebNewProject,
                    new RibbonText("New project", "新規プロジェクト"),
                    new RibbonText(
                        "Create or initialize a Kanizu station authoring project with a fresh ModelId, unique level_ids, GIS views, and optional Kanizu worksets. Native: works without WebView2.",
                        "新しい ModelId、固有の level_id、GIS ビュー、任意の Kanizu ワークセットで、Kanizu 駅のオーサリングプロジェクトを作成または初期化します。ネイティブ画面のため WebView2 がなくても使えます。"),
                    null),
                new RibbonButtonSpec(
                    "GeoreferenceSetup",
                    RibbonClass.Shell(nameof(GeoreferenceSetupCommand)),
                    null,
                    RibbonIconKind.WebGeoreference,
                    new RibbonText("Coordinates", "座標"),
                    new RibbonText("Open Coordinates, the georeference workflow.", "座標（ジオリファレンス）を開きます。"),
                    GeoreferenceSetupCommand.Route))),
        new RibbonPanelSpec(
            "Station",
            new RibbonText("Station", "駅"),
            new RibbonJobSpec(
                new RibbonButtonSpec(
                    SyncButtonId,
                    RibbonClass.Shell(nameof(KanizuSyncCommand)),
                    null,
                    RibbonIconKind.WebSend,
                    SyncLabel,
                    SyncToolTip,
                    KanizuSyncCommand.Route),
                new[]
                {
                    new RibbonButtonSpec(
                        "KanizuSyncPull",
                        RibbonClass.Shell(nameof(KanizuSyncPullCommand)),
                        null,
                        RibbonIconKind.WebBootstrapSync,
                        RibbonText.Ui(SyncPullKey),
                        new RibbonText(
                            "Open Kanizu Sync on the GDB edits from Kanizu that wait for this model, to take them in. Opening it changes nothing.",
                            "Kanizu 同期を開き、このモデルを待っている Kanizu からの GDB の編集を表示して取り込みます。開くだけでは何も変更しません。"),
                        KanizuSyncPullCommand.Route),
                    new RibbonButtonSpec(
                        "KanizuSyncSend",
                        RibbonClass.Shell(nameof(KanizuSyncSendCommand)),
                        null,
                        RibbonIconKind.WebSend,
                        RibbonText.Ui(SyncSendKey),
                        new RibbonText(
                            "Open Kanizu Sync on Send, to review what goes to Kanizu before you send it. Opening it sends nothing.",
                            "Kanizu 同期の送信を開き、Kanizu へ送る内容を送信前に確認します。開くだけでは何も送信しません。"),
                        KanizuSyncSendCommand.Route),
                },
                new RibbonButtonSpec(
                    "SyncFromKanizuBootstrap",
                    RibbonClass.Shell(nameof(SyncFromKanizuBootstrapCommand)),
                    ProjectsAndHome,
                    RibbonIconKind.WebBootstrapSync,
                    new RibbonText("Native Sync from Kanizu", "Kanizu から同期（ネイティブ）"),
                    new RibbonText(
                        "Create or re-sync a full station project from a Kanizu kanizu-bootstrap.json bundle (coordinates, levels, Site Map DXF, per-floor 2D GDB DXFs, 3D context buildings, and native 3D elements). Native: works without WebView2.",
                        "Kanizu の kanizu-bootstrap.json バンドルから駅プロジェクト一式（座標、レベル、サイトマップ DXF、各階の 2D GDB DXF、3D 周辺建物、ネイティブ 3D 要素）を作成または再同期します。ネイティブ画面のため WebView2 がなくても使えます。"),
                    null),
                new RibbonButtonSpec(
                    "ContractorHandoverCheck",
                    RibbonClass.Shell(nameof(ContractorHandoverCheckCommand)),
                    null,
                    RibbonIconKind.WebHandoverCheck,
                    new RibbonText("Contractor handover check", "引渡しチェック"),
                    new RibbonText(
                        "Open the Contractor Handover Check on Check: readiness, federation, Top-10 heavy families and a scratch 2D/3D export, ending in a verifiable receipt. Opening it runs nothing. Without WebView2 it runs natively.",
                        "チェックで引渡しチェックを開きます（準備状況、フェデレーション、重いファミリ上位 10 件、作業用コピーでの 2D/3D エクスポート）。最後に検証可能なレシートを書き出します。開くだけでは何も実行しません。WebView2 がない場合はネイティブで実行します。"),
                    null)),
            new RibbonJobSpec(
                new RibbonButtonSpec(
                    "PlateauImportNew",
                    RibbonClass.Shell(nameof(ImportCommand)),
                    null,
                    RibbonIconKind.WebImport,
                    new RibbonText("PLATEAU\nContext", "PLATEAU\nコンテキスト"),
                    new RibbonText("Open PLATEAU Context, the PLATEAU import workflow. Opening it imports nothing.", "PLATEAU コンテキスト（PLATEAU インポート）を開きます。開くだけでは何もインポートしません。"),
                    ImportCommand.Route))),
        new RibbonPanelSpec(
            "Deliver",
            new RibbonText("Deliver", "納品"),
            new RibbonJobSpec(
                new RibbonButtonSpec(
                    "ExportNew",
                    RibbonClass.Shell(nameof(ExportCommand)),
                    null,
                    RibbonIconKind.WebExport,
                    new RibbonText("Export", "エクスポート"),
                    new RibbonText("Open Export. Nothing is exported until you start it.", "エクスポートを開きます。開始するまで何も書き出しません。"),
                    ExportCommand.Route),
                new RibbonButtonSpec(
                    "KanizuSettings",
                    RibbonClass.Shell(nameof(SettingsCommand)),
                    ProjectsAndHome,
                    RibbonIconKind.Default,
                    new RibbonText("Settings", "環境設定"),
                    new RibbonText(
                        "Open Settings over the current workspace. Works with no project open.",
                        "現在のワークスペースの上に環境設定を開きます。プロジェクトを開いていなくても使えます。"),
                    SettingsCommand.Route),
                new RibbonButtonSpec(
                    "CheckForUpdates",
                    RibbonClass.Shell(nameof(CheckForUpdatesCommand)),
                    Always,
                    RibbonIconKind.WebUpdate,
                    new RibbonText("Updates", "更新"),
                    new RibbonText(
                        "Look for a newer Kanizu Revit on GitHub. Nothing is installed without your OK.",
                        "GitHub で新しい Kanizu Revit を探します。了承なしにインストールすることはありません。"),
                    null),
                new RibbonButtonSpec(
                    "KanizuHelp",
                    RibbonClass.Shell(nameof(HelpCommand)),
                    Always,
                    RibbonIconKind.Default,
                    new RibbonText("Help", "ヘルプ"),
                    new RibbonText(
                        "A short guide to the five jobs, the native tools, and what to do when the Kanizu window cannot show.",
                        "5 つの作業、ネイティブツール、Kanizu ウィンドウが表示できないときの対処を簡単に説明します。"),
                    null)),
            new RibbonJobSpec(
                new RibbonButtonSpec(
                    CheckButtonId,
                    RibbonClass.Shell(nameof(GisStandardCommand)),
                    null,
                    RibbonIconKind.Default,
                    CheckLabel,
                    CheckToolTip,
                    GisStandardCommand.Route))),
    };

    /// <summary>The single panel of the earlier ribbon. Revit builds command IDs from tab, panel and button names.</summary>
    public const string CompatibilityPanelName = "Kanizu Revit";

    /// <summary>
    /// The earlier ribbon's buttons, in its order, registered again on a hidden <see cref="CompatibilityPanelName"/>
    /// panel so saved shortcuts, Quick Access Toolbar entries, journals and PostCommand callers still resolve
    /// <c>CustomCtrl_%CustomCtrl_%Kanizu Revit%Kanizu Revit%&lt;id&gt;</c>. Each reuses its visible button's
    /// command, availability, icon and text. Send to Kanizu, no longer visible, opens the review-only Send tab.
    /// </summary>
    public static IReadOnlyList<RibbonButtonSpec> CompatibilityButtons { get; } = new[]
    {
        Button("NewKanizuProject"),
        Button("SyncFromKanizuBootstrap"),
        Button("GeoreferenceSetup"),
        Button("PlateauImportNew"),
        Button("ExportNew"),
        new RibbonButtonSpec(
            "SendToKanizu",
            RibbonClass.Shell(nameof(SendToKanizuCommand)),
            null,
            RibbonIconKind.WebSend,
            new RibbonText("Send to\nKanizu", "Kanizu\nへ送る"),
            new RibbonText(
                "Open the Send tab of Kanizu Sync to review what goes to Kanizu. Opening it sends nothing.",
                "Kanizu 同期の送信タブを開き、Kanizu へ送る内容を確認します。開くだけでは何も送信しません。"),
            SendToKanizuCommand.Route),
        Button("ContractorHandoverCheck"),
        Button(CheckButtonId),
        Button("CheckForUpdates"),
    };

    public static string CommandId(string panelName, string buttonId) => $"CustomCtrl_%CustomCtrl_%{App.TabName}%{panelName}%{buttonId}";

    public static IEnumerable<RibbonButtonSpec> Buttons =>
        Panels.SelectMany(panel => panel.Jobs).SelectMany(job => new[] { job.Primary }.Concat(job.Menu).Concat(job.Stack));

    public static RibbonButtonSpec Button(string id) => Buttons.Single(button => button.Id == id);

    public static RibbonText HelpTitle { get; } = new("Kanizu Revit help", "Kanizu Revit ヘルプ");

    /// <summary>The native quick guide. Plain text with no links: Help never downloads or opens anything.</summary>
    public static string HelpText(UiLanguage language)
    {
        string Name(string id) => Button(id).Label.In(language).Replace("\n", " ");

        bool ja = language == UiLanguage.Japanese;
        var lines = new List<string>
        {
            ja ? "Kanizu Revit タブには 5 つの作業があります。大きいボタンは共有ウィンドウでその作業を開くだけで、監査・確定・適用・エクスポート・送信は行いません。"
               : "The Kanizu Revit tab has five jobs. Each large button opens its workspace in the shared window. Opening one never audits, confirms, applies, exports or sends anything.",
            string.Empty,
        };

        string[] jobs = ja
            ? new[] { "現在のプロジェクト、準備状況、次の手順。", "Kanizu から届く内容と Kanizu へ送る内容の確認。", "PLATEAU の周辺建物の取り込み。", "GIS パッケージなどのエクスポート。", "Kanizu GIS 標準への適合状況。" }
            : new[] { "the current project, its readiness and the next step.", "what comes from Kanizu and what goes to it.", "PLATEAU city context for the model.", "the GIS package and the other exports.", "where the model stands against the Kanizu GIS standard." };
        string[] primaries = { "KanizuProject", "KanizuSync", "PlateauImportNew", "ExportNew", CheckButtonId };
        for (int i = 0; i < primaries.Length; i++)
        {
            lines.Add($"{i + 1}. {Name(primaries[i])}{(ja ? "：" : ": ")}{jobs[i]}");
        }

        lines.Add(string.Empty);
        lines.Add(ja
            ? $"次のネイティブツールは WebView2 がなくても使えます：{Name("NewKanizuProject")}、{Name("SyncFromKanizuBootstrap")}、{Name("ContractorHandoverCheck")}、{Name("CheckForUpdates")}、{Name("KanizuHelp")}。"
            : $"These native tools work without WebView2: {Name("NewKanizuProject")}, {Name("SyncFromKanizuBootstrap")}, {Name("ContractorHandoverCheck")}, {Name("CheckForUpdates")} and {Name("KanizuHelp")}.");
        lines.Add(string.Empty);
        lines.Add(ja
            ? "ウィンドウに「WebView2 runtime is not installed」と表示された場合は、その画面の案内に従って Microsoft Edge WebView2 ランタイムをインストールし、Revit を再起動してください。インストールできない場合は IT 管理者に依頼してください。その間も上のネイティブツールは使えます。"
            : "If the window says \"WebView2 runtime is not installed\", install the Microsoft Edge WebView2 Runtime from that screen, then restart Revit. If you cannot install it, ask your IT administrator. The native tools above keep working meanwhile.");
        return string.Join(Environment.NewLine, lines);
    }

    public static string WaitingLabel(UiLanguage language, int count) =>
        language == UiLanguage.Japanese
            ? $"GDB の編集 {count} 件"
            : count == 1 ? "1 GDB edit" : $"{count} GDB edits";

    public static string WaitingHint(UiLanguage language, int count) =>
        language == UiLanguage.Japanese
            ? $"Kanizu からの {WaitingLabel(language, count)}がこのモデルを待っています。Kanizu 同期の「{RibbonText.Ui(SyncPullKey).Japanese}」で確認してください。"
            : $"{WaitingLabel(language, count)} from Kanizu {(count == 1 ? "waits" : "wait")} for this model. Open Kanizu Sync, then {RibbonText.Ui(SyncPullKey).English}, to review them.";

    /// <summary>The model's state on the Check button. The English matches <see cref="GisStandardStatus.ShortLabel"/>.</summary>
    public static RibbonText CheckState(GisStandardStatus status) => status.State switch
    {
        GisStandardState.Unsupported => new("Update needed", "更新が必要"),
        _ when status.BlocksExport => new("Needs fixing", "要修正"),
        GisStandardState.Current => new("Current", "最新"),
        GisStandardState.UpdateAvailable => new("Update available", "更新あり"),
        GisStandardState.NewerThanTools => new("Update add-in", "アドインを更新"),
        GisStandardState.Unreadable => new("Check version", "バージョンを確認"),
        _ => new("Not set up", "未設定"),
    };

    /// <summary>The first line of the Check tooltip. The English matches <see cref="GisStandardStatus.Summary"/>.</summary>
    public static RibbonText CheckSummary(GisStandardStatus status) => status.State switch
    {
        GisStandardState.Current => new(
            $"Kanizu GIS standard {status.CurrentVersion}: current.",
            $"Kanizu GIS標準 {status.CurrentVersion}：最新です。"),
        GisStandardState.UpdateAvailable => new(
            $"Kanizu GIS standard {status.ModelVersion}: version {status.CurrentVersion} is available. Run Set up model.",
            $"Kanizu GIS標準 {status.ModelVersion}：バージョン {status.CurrentVersion} があります。「モデルの設定」を実行してください。"),
        GisStandardState.Unsupported => new(
            $"Kanizu GIS standard {status.ModelVersion}: below the oldest version these tools export ({status.OldestSupportedVersion}). Run Set up model.",
            $"Kanizu GIS標準 {status.ModelVersion}：このツールが書き出せる最も古いバージョン（{status.OldestSupportedVersion}）より古いです。「モデルの設定」を実行してください。"),
        GisStandardState.NewerThanTools => new(
            $"Kanizu GIS standard {status.ModelVersion}: newer than this Kanizu Revit ({status.CurrentVersion}). Update Kanizu Revit.",
            $"Kanizu GIS標準 {status.ModelVersion}：この Kanizu Revit（{status.CurrentVersion}）より新しいです。Kanizu Revit を更新してください。"),
        GisStandardState.Unreadable => new(
            "Kanizu GIS standard: gis_standard_version is not a version number.",
            "Kanizu GIS標準：gis_standard_version がバージョン番号ではありません。"),
        _ => new(
            "Kanizu GIS standard: not set up. Run Set up model.",
            "Kanizu GIS標準：未設定です。「モデルの設定」を実行してください。"),
    };

    /// <summary>The Check button's text: its label, then the model's standard state when one is shown.</summary>
    public static string CheckText(UiLanguage language, string? shortLabel) =>
        string.IsNullOrEmpty(shortLabel) ? CheckLabel.In(language) : CheckLabel.In(language) + "\n" + shortLabel;

    private const int MaxSecondLine = 32;

    /// <summary>
    /// The Kanizu Sync face: its name, then the round-trip word and the waiting GDB edits when there are
    /// any. The count joins the word only while the line stays short. The word comes already localized
    /// from the web shell's strings, so the ribbon and the status bar say the same thing.
    /// </summary>
    public static string SyncText(UiLanguage language, string? stateWord, int waiting)
    {
        if (string.IsNullOrEmpty(stateWord) && waiting <= 0)
        {
            return SyncLabel.In(language);
        }

        string count = waiting > 0 ? WaitingLabel(language, waiting) : string.Empty;
        string second = string.IsNullOrEmpty(stateWord) ? count
            : waiting > 0 && (stateWord + " · " + count).Length <= MaxSecondLine ? stateWord + " · " + count
            : stateWord!;
        return SyncLabel.In(language).Replace("\n", " ") + "\n" + second;
    }

    /// <summary>The Kanizu Sync tooltip: what it opens, then the round-trip hint and the waiting GDB edits when there are any.</summary>
    public static string SyncToolTipFor(UiLanguage language, string? roundTripHint, int waiting)
    {
        string tooltip = SyncToolTip.In(language);
        if (!string.IsNullOrEmpty(roundTripHint))
        {
            tooltip += "\n" + roundTripHint;
        }

        if (waiting > 0)
        {
            tooltip += "\n" + WaitingHint(language, waiting);
        }

        return tooltip;
    }
}
