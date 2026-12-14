using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.StarterKit;

/// <summary>Classification of the template seed used to initialize or create a Revit project.</summary>
public enum TemplateSeedKind
{
    Unknown = 0,
    StarterKit = 1,
    GenericFallback = 2,
    OpenDocument = 3,
}

/// <summary>Where the template <c>.rte</c> seed path was resolved from.</summary>
public enum TemplateSeedResolutionSource
{
    None = 0,
    ExplicitPath = 1,
    RememberedStarterKit = 2,
    DefaultStarterKit = 3,
    ConfiguredTemplatesDirectory = 4,
    RevitDefaultProjectTemplate = 5,
    RevitProgramDataTemplates = 6,
}

/// <summary>
/// Structured record of which template seed resolved and whether it verified as a genuine
/// Kanizu Starter Kit <c>.rte</c> or a generic fallback template.
/// </summary>
public sealed class ResolvedTemplateSeed
{
    public ResolvedTemplateSeed(
        string? path,
        TemplateSeedKind kind,
        TemplateSeedResolutionSource source,
        string? seedKitVersion = null,
        int preloadedStarterKitFamilyCount = 0,
        int expectedStarterKitFamilyCount = 0)
    {
        Path = string.IsNullOrWhiteSpace(path) ? null : path!.Trim();
        FileName = Path is null ? string.Empty : System.IO.Path.GetFileName(Path);
        Kind = kind;
        Source = source;
        SeedKitVersion = string.IsNullOrWhiteSpace(seedKitVersion) ? null : seedKitVersion!.Trim();
        PreloadedStarterKitFamilyCount = Math.Max(0, preloadedStarterKitFamilyCount);
        ExpectedStarterKitFamilyCount = Math.Max(0, expectedStarterKitFamilyCount);
    }

    public string? Path { get; }

    public string FileName { get; }

    public TemplateSeedKind Kind { get; }

    public TemplateSeedResolutionSource Source { get; }

    /// <summary>Pre-stamp <c>gis_kit_version</c> read strictly by GUID from the opened template seed, or <c>null</c>.</summary>
    public string? SeedKitVersion { get; }

    public int PreloadedStarterKitFamilyCount { get; }

    public int ExpectedStarterKitFamilyCount { get; }

    public bool IsStarterKit => Kind == TemplateSeedKind.StarterKit;

    public bool IsFallbackGeneric => Kind == TemplateSeedKind.GenericFallback;

    public string KindToken => Kind switch
    {
        TemplateSeedKind.StarterKit => "starter_kit",
        TemplateSeedKind.GenericFallback => "generic_fallback",
        TemplateSeedKind.OpenDocument => "open_document",
        _ => "unknown",
    };

    public string SourceToken => Source switch
    {
        TemplateSeedResolutionSource.ExplicitPath => "explicit_path",
        TemplateSeedResolutionSource.RememberedStarterKit => "remembered_starter_kit",
        TemplateSeedResolutionSource.DefaultStarterKit => "default_starter_kit",
        TemplateSeedResolutionSource.ConfiguredTemplatesDirectory => "configured_templates_directory",
        TemplateSeedResolutionSource.RevitDefaultProjectTemplate => "revit_default_project_template",
        TemplateSeedResolutionSource.RevitProgramDataTemplates => "revit_program_data_templates",
        _ => "none",
    };

    public static ResolvedTemplateSeed ForOpenDocument() =>
        new(
            path: null,
            kind: TemplateSeedKind.OpenDocument,
            source: TemplateSeedResolutionSource.None);

    public string Describe(NewKanizuProjectLanguage language) =>
        language == NewKanizuProjectLanguage.Japanese ? DescribeJa() : DescribeEn();

    public static string DescribePendingInspection(string? path)
    {
        string label = string.IsNullOrWhiteSpace(path) ? "the selected template" : path!;
        return $"Revit will verify the Starter Kit contents when it opens {label}.";
    }

    public string DescribeEn()
    {
        if (Kind == TemplateSeedKind.OpenDocument)
        {
            return "Open Revit document (no .rte template seed)";
        }

        string fileLabel = string.IsNullOrWhiteSpace(FileName) ? "(unspecified .rte)" : FileName;
        string sourceLabel = Source switch
        {
            TemplateSeedResolutionSource.ExplicitPath => "explicit template path",
            TemplateSeedResolutionSource.RememberedStarterKit => "remembered Starter Kit path",
            TemplateSeedResolutionSource.DefaultStarterKit => "default Starter Kit path",
            TemplateSeedResolutionSource.ConfiguredTemplatesDirectory => "configured templates directory fallback",
            TemplateSeedResolutionSource.RevitDefaultProjectTemplate => "Revit default project template fallback",
            TemplateSeedResolutionSource.RevitProgramDataTemplates => "Revit ProgramData templates fallback",
            _ => "template path",
        };

        string kindLabel = Kind switch
        {
            TemplateSeedKind.StarterKit => SeedKitVersion is not null
                ? $"Kanizu Starter Kit v{SeedKitVersion}"
                : "Kanizu Starter Kit",
            TemplateSeedKind.GenericFallback => ExpectedStarterKitFamilyCount > 0
                ? $"generic fallback template (NOT Kanizu Starter Kit; {PreloadedStarterKitFamilyCount}/{ExpectedStarterKitFamilyCount} required KNZ_* families)"
                : "generic fallback template (NOT Kanizu Starter Kit)",
            _ => "unverified .rte template",
        };

        return $"{fileLabel} [{kindLabel} via {sourceLabel}]";
    }

    public string DescribeJa()
    {
        if (Kind == TemplateSeedKind.OpenDocument)
        {
            return "開いている Revit ドキュメント（.rte テンプレート不使用）";
        }

        string fileLabel = string.IsNullOrWhiteSpace(FileName) ? "(未指定 .rte)" : FileName;
        string sourceLabel = Source switch
        {
            TemplateSeedResolutionSource.ExplicitPath => "明示テンプレートパス",
            TemplateSeedResolutionSource.RememberedStarterKit => "保存済みスターターキットパス",
            TemplateSeedResolutionSource.DefaultStarterKit => "既定スターターキットパス",
            TemplateSeedResolutionSource.ConfiguredTemplatesDirectory => "テンプレートフォルダ既定フォールバック",
            TemplateSeedResolutionSource.RevitDefaultProjectTemplate => "Revit 既定テンプレートフォールバック",
            TemplateSeedResolutionSource.RevitProgramDataTemplates => "Revit ProgramData テンプレートフォールバック",
            _ => "テンプレートパス",
        };

        string kindLabel = Kind switch
        {
            TemplateSeedKind.StarterKit => SeedKitVersion is not null
                ? $"Kanizu スターターキット v{SeedKitVersion}"
                : "Kanizu スターターキット",
            TemplateSeedKind.GenericFallback => ExpectedStarterKitFamilyCount > 0
                ? $"汎用フォールバックテンプレート（Kanizu スターターキットではありません。必須 KNZ_* ファミリ {PreloadedStarterKitFamilyCount}/{ExpectedStarterKitFamilyCount}）"
                : "汎用フォールバックテンプレート（Kanizu スターターキットではありません）",
            _ => "未検証 .rte テンプレート",
        };

        return $"{fileLabel} [{kindLabel} / {sourceLabel}]";
    }
}

/// <summary>
/// Pure-C# template seed resolver and post-open classifier shared by Create Project
/// (<c>NewKanizuProjectBootstrapper</c>) and create-from-bundle (<c>KanizuBootstrapSyncCoordinator</c>).
/// </summary>
public static class TemplateSeedResolver
{
    /// <summary>Returns the required (non-optional) Starter Kit family names from <paramref name="spec"/> or the embedded kit spec.</summary>
    public static IReadOnlyList<string> GetExpectedRequiredFamilyNames(StarterKitSpec? spec = null)
    {
        StarterKitSpec? effective = spec ?? TryLoadEmbeddedSpec();
        if (effective is null)
        {
            return Array.Empty<string>();
        }

        return Array.AsReadOnly(effective.Header.Families
            .Where(f => f != null && !f.Optional && !string.IsNullOrWhiteSpace(f.Id))
            .Select(f => f.Id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray());
    }

    /// <summary>
    /// Preliminary filename-based seed classification before opening the <c>.rte</c> in Revit.
    /// Post-open inspection via <see cref="ClassifyOpenedSeed"/> is authoritative.
    /// </summary>
    public static TemplateSeedKind ClassifyByFileName(string? templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath))
        {
            return TemplateSeedKind.Unknown;
        }

        string fileName = Path.GetFileName(templatePath!.Trim());
        if (string.Equals(fileName, StarterKitSettingsStore.DefaultTemplateFileName, StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("KanizuStationStarter", StringComparison.OrdinalIgnoreCase))
        {
            return TemplateSeedKind.StarterKit;
        }

        return TemplateSeedKind.GenericFallback;
    }

    /// <summary>
    /// Resolves the runtime <c>.rte</c> seed for create-from-bundle while recording both the
    /// resolution source and whether a Starter Kit or generic fallback template was resolved.
    /// </summary>
    public static ResolvedTemplateSeed ResolveForBootstrap(
        string? explicitTemplatePath,
        string? rememberedStarterKitPath,
        string? defaultStarterKitPath,
        string? projectTemplatesDirectory,
        string? revitDefaultProjectTemplatePath,
        string? programDataTemplatesDirectory,
        bool preferJapanese,
        Func<string, bool>? fileExists = null)
    {
        Func<string, bool> exists = fileExists ?? File.Exists;

        if (!string.IsNullOrWhiteSpace(explicitTemplatePath))
        {
            string resolvedExplicit = StarterKitProjectTemplateResolver.ResolveProjectTemplatePath(
                projectTemplatesDirectory: null,
                explicitSeedTemplatePath: explicitTemplatePath,
                preferJapanese: preferJapanese);
            return new ResolvedTemplateSeed(
                resolvedExplicit,
                ClassifyByFileName(resolvedExplicit),
                TemplateSeedResolutionSource.ExplicitPath);
        }

        if (!string.IsNullOrWhiteSpace(rememberedStarterKitPath) && SafeExists(rememberedStarterKitPath!, exists))
        {
            string fullRemembered = Path.GetFullPath(rememberedStarterKitPath!.Trim());
            return new ResolvedTemplateSeed(
                fullRemembered,
                ClassifyByFileName(fullRemembered),
                TemplateSeedResolutionSource.RememberedStarterKit);
        }

        if (!string.IsNullOrWhiteSpace(defaultStarterKitPath) && SafeExists(defaultStarterKitPath!, exists))
        {
            string fullDefault = Path.GetFullPath(defaultStarterKitPath!.Trim());
            return new ResolvedTemplateSeed(
                fullDefault,
                ClassifyByFileName(fullDefault),
                TemplateSeedResolutionSource.DefaultStarterKit);
        }

        if (!string.IsNullOrWhiteSpace(projectTemplatesDirectory))
        {
            string resolvedDir = StarterKitProjectTemplateResolver.ResolveProjectTemplatePath(
                projectTemplatesDirectory,
                explicitSeedTemplatePath: null,
                preferJapanese: preferJapanese);
            return new ResolvedTemplateSeed(
                resolvedDir,
                ClassifyByFileName(resolvedDir),
                TemplateSeedResolutionSource.ConfiguredTemplatesDirectory);
        }

        if (!string.IsNullOrWhiteSpace(revitDefaultProjectTemplatePath))
        {
            string trimmedDefault = revitDefaultProjectTemplatePath!.Trim();
            if (SafeExists(trimmedDefault, exists)
                && trimmedDefault.EndsWith(".rte", StringComparison.OrdinalIgnoreCase))
            {
                string fullDefault = Path.GetFullPath(trimmedDefault);
                return new ResolvedTemplateSeed(
                    fullDefault,
                    ClassifyByFileName(fullDefault),
                    TemplateSeedResolutionSource.RevitDefaultProjectTemplate);
            }

            string? parentDir = Path.GetDirectoryName(trimmedDefault);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                string resolvedFromDefaultDir = StarterKitProjectTemplateResolver.ResolveProjectTemplatePath(
                    parentDir,
                    explicitSeedTemplatePath: null,
                    preferJapanese: preferJapanese);
                return new ResolvedTemplateSeed(
                    resolvedFromDefaultDir,
                    ClassifyByFileName(resolvedFromDefaultDir),
                    TemplateSeedResolutionSource.RevitDefaultProjectTemplate);
            }
        }

        string resolvedProgramData = StarterKitProjectTemplateResolver.ResolveProjectTemplatePath(
            programDataTemplatesDirectory,
            explicitSeedTemplatePath: null,
            preferJapanese: preferJapanese);
        return new ResolvedTemplateSeed(
            resolvedProgramData,
            ClassifyByFileName(resolvedProgramData),
            TemplateSeedResolutionSource.RevitProgramDataTemplates);
    }

    /// <summary>
    /// Authoritatively classifies an opened Revit template document BEFORE initialization stamps
    /// <c>gis_kit_version</c> or modifies parameters. A seed is classified as <see cref="TemplateSeedKind.StarterKit"/>
    /// ONLY when it already carries a GUID-bound <c>gis_kit_version</c> and every expected required Starter Kit family.
    /// </summary>
    public static ResolvedTemplateSeed ClassifyOpenedSeed(
        ResolvedTemplateSeed? preliminary,
        bool createdFromTemplate,
        string? preStampKitVersionByGuid,
        bool hasExportPlanViewTemplate,
        IEnumerable<string>? preloadedFamilyNames,
        IReadOnlyList<string>? expectedRequiredFamilyNames)
    {
        if (!createdFromTemplate)
        {
            return ResolvedTemplateSeed.ForOpenDocument();
        }

        IReadOnlyList<string> expected = expectedRequiredFamilyNames ?? GetExpectedRequiredFamilyNames();
        HashSet<string> loadedSet = new(
            (preloadedFamilyNames ?? Array.Empty<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);

        int matchedCount = expected.Count(req => loadedSet.Contains(req));
        string trimmedKitVersion = (preStampKitVersionByGuid ?? string.Empty).Trim();
        bool hasKitVersion = trimmedKitVersion.Length > 0;
        bool hasAllRequiredFamilies = expected.Count == 0
            ? hasExportPlanViewTemplate
            : matchedCount == expected.Count;

        TemplateSeedKind verifiedKind = hasKitVersion && hasAllRequiredFamilies
            ? TemplateSeedKind.StarterKit
            : TemplateSeedKind.GenericFallback;

        return new ResolvedTemplateSeed(
            path: preliminary?.Path,
            kind: verifiedKind,
            source: preliminary?.Source ?? TemplateSeedResolutionSource.ExplicitPath,
            seedKitVersion: hasKitVersion ? trimmedKitVersion : null,
            preloadedStarterKitFamilyCount: matchedCount,
            expectedStarterKitFamilyCount: expected.Count);
    }

    private static bool SafeExists(string path, Func<string, bool> exists)
    {
        try
        {
            return exists(path.Trim());
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static StarterKitSpec? TryLoadEmbeddedSpec()
    {
        try
        {
            return StarterKitSpecLoader.LoadEmbedded().Spec;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
