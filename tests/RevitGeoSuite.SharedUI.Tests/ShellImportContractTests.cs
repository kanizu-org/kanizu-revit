using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.SharedUI.Tests;

/// <summary>Verifies RPC registration, bridge round-trip serialization, and EN/JA localization for station shell import.</summary>
[Collection("UiLocalizer")]
public sealed class ShellImportContractTests
{
    private sealed class InspectStubHandler : IRpcHandler
    {
        public string ReceivedPath { get; private set; } = string.Empty;

        public string Method => "shellImport.inspect";

        public Task<object?> HandleAsync(object? payload)
        {
            ReceivedPath = ((payload as JObject)?.ToObject<ShellImportInspectRequest>() ?? new ShellImportInspectRequest()).Path;
            return Task.FromResult<object?>(new ShellImportInspectResponse
            {
                StationName = "Demo Station",
                SchemaVersion = 1,
                OriginLon = 139.7671,
                OriginLat = 35.6812,
                OriginTpMeters = 3.5,
                WallCount = 3,
                PerimeterWallCount = 1,
                PartitionWallCount = 1,
                GuardWallCount = 1,
                OpeningCount = 2,
                HostedOpeningCount = 1,
                UnhostedOpeningCount = 1,
                TicketGateCount = 1,
                DefaultPerimeterWallTypeId = 901,
                DefaultPartitionWallTypeId = 902,
                DefaultGuardWallTypeId = 903,
                HasExistingLinkFile = true,
                ExistingLinkFilePath = @"C:\Data\station_shell.shell-import.json",
                Levels = new[]
                {
                    new ShellImportLevelMappingItem
                    {
                        KanizuLevelId = "1f",
                        KanizuLevelName = "1F",
                        BuildingKey = "main",
                        Ordinal = 0,
                        KanizuElevationMeters = 0.0,
                        MatchedLevelId = 31,
                        MatchedLevelName = "1F",
                        MatchedElevationMeters = 0.0,
                        MatchKind = "NormalizedName",
                    },
                },
                WallTypes = new[]
                {
                    new ShellImportTypeOption { Id = 901, Name = "KNZ_Wall_Perimeter_250", FamilyName = "Basic Wall", ThicknessMeters = 0.25, IsStarterKit = true },
                    new ShellImportTypeOption { Id = 902, Name = "KNZ_Wall_Partition_150", FamilyName = "Basic Wall", ThicknessMeters = 0.15, IsStarterKit = true },
                    new ShellImportTypeOption { Id = 903, Name = "KNZ_Wall_GlassGuard_1100", FamilyName = "Basic Wall", ThicknessMeters = 0.06, IsStarterKit = true },
                },
                OpeningFamilies = new[]
                {
                    new ShellImportTypeOption { Id = 911, Name = "KNZ_OPEN_DoorAuto", FamilyName = "KNZ_OPEN_DoorAuto", IsStarterKit = true },
                },
                TicketGateFamilies = new[]
                {
                    new ShellImportTypeOption { Id = 921, Name = "5-Lane", FamilyName = "KNZ_FIX_TicketGateBank", IsStarterKit = true },
                },
            });
        }
    }

    private sealed class PreviewStubHandler : IRpcHandler
    {
        public ShellImportPlanRequest? Received { get; private set; }

        public string Method => "shellImport.preview";

        public Task<object?> HandleAsync(object? payload)
        {
            Received = (payload as JObject)?.ToObject<ShellImportPlanRequest>() ?? new ShellImportPlanRequest();
            return Task.FromResult<object?>(new ShellImportPreviewResponse
            {
                StationName = "Demo Station",
                TotalItems = 6,
                CreateCount = 4,
                UpdateCount = 1,
                SkipCount = 1,
                WallCount = 3,
                PerimeterWallCount = 1,
                PartitionWallCount = 1,
                GuardWallCount = 1,
                HostedOpeningCount = 1,
                UnhostedOpeningCount = 1,
                TicketGateCount = 1,
                DirectShapeFallbackGateCount = 0,
                Walls = new[]
                {
                    new ShellImportWallPreviewItem
                    {
                        Id = "wall:1f:w1",
                        WallClass = "perimeter",
                        BuildMode = "NativeBasicWall",
                        Action = "Create",
                        LevelName = "1F",
                        LengthMeters = 18.5,
                        ThicknessMeters = 0.25,
                        HeightMeters = 4.0,
                        WallTypeName = "KNZ_Wall_Perimeter_250",
                        HostedOpeningCount = 1,
                    },
                },
                Openings = new[]
                {
                    new ShellImportOpeningPreviewItem
                    {
                        Id = "open:1f:d1",
                        Name = "Main Entrance",
                        DoorKind = "auto",
                        Category = "pedestrian.principal",
                        BuildMode = "HostedDoorFamily",
                        Action = "Update",
                        LevelName = "1F",
                        HostWallId = "wall:1f:w1",
                        WidthMeters = 2.4,
                        HeightMeters = 2.4,
                        FamilyName = "KNZ_OPEN_DoorAuto",
                        GisDoor = "automatic",
                        GisOpeningCategory = "pedestrian.principal",
                    },
                },
                TicketGates = new[]
                {
                    new ShellImportTicketGatePreviewItem
                    {
                        Id = "tg:1f:central",
                        Name = "Central Gates",
                        BuildMode = "FamilyInstance",
                        Action = "Create",
                        LevelName = "1F",
                        WidthMeters = 5.04,
                        DepthMeters = 1.6,
                        HeightMeters = 1.02,
                        LaneCount = 5,
                        FamilyName = "KNZ_FIX_TicketGateBank",
                        FamilyTypeName = "5-Lane",
                    },
                },
                Warnings = new[]
                {
                    new ShellImportWarningItem
                    {
                        Code = "SH-OP-001",
                        LocalizationKey = "shellImport.warn.openingUnhosted",
                        ItemId = "open:1f:tg1",
                        Severity = "Info",
                        Message = "Opening has no host wall and will be skipped as unhosted.",
                    },
                },
            });
        }
    }

    private sealed class ApplyStubHandler : IRpcHandler
    {
        public ShellImportPlanRequest? Received { get; private set; }

        public string Method => "shellImport.apply";

        public Task<object?> HandleAsync(object? payload)
        {
            Received = (payload as JObject)?.ToObject<ShellImportPlanRequest>() ?? new ShellImportPlanRequest();
            return Task.FromResult<object?>(new ShellImportApplyResponse
            {
                Created = 4,
                Updated = 1,
                Skipped = 1,
                Failed = 0,
                WallsCreated = 3,
                OpeningsCreated = 1,
                TicketGatesCreated = 1,
                LinkFilePath = @"C:\Data\station_shell.shell-import.json",
                Results = new[]
                {
                    new ShellImportApplyResultItem
                    {
                        Id = "wall:1f:w1",
                        Kind = "wall",
                        Action = "Create",
                        Status = "Created",
                        ElementId = 9101,
                        UniqueId = "u-9101",
                        BuildMode = "NativeBasicWall",
                    },
                },
            });
        }
    }

    private static async Task<JObject> Dispatch(WebRpcBridge bridge, string method, JObject payload) =>
        JObject.Parse(await bridge.DispatchRequestAsync(new JObject
        {
            ["kind"] = "req",
            ["id"] = "1",
            ["method"] = method,
            ["payload"] = payload,
        }.ToString()));

    [Fact]
    public void RpcRegistryRegistersShellImportMethodsWithExpectedTypes()
    {
        Dictionary<string, RpcMethodAttribute> registered = typeof(ShellImportInspectRequest).Assembly
            .GetCustomAttributes<RpcMethodAttribute>()
            .ToDictionary(attr => attr.Method, StringComparer.Ordinal);

        Assert.True(registered.TryGetValue("shellImport.inspect", out RpcMethodAttribute? inspect));
        Assert.Equal(typeof(ShellImportInspectRequest), inspect!.RequestType);
        Assert.Equal(typeof(ShellImportInspectResponse), inspect.ResponseType);

        Assert.True(registered.TryGetValue("shellImport.preview", out RpcMethodAttribute? preview));
        Assert.Equal(typeof(ShellImportPlanRequest), preview!.RequestType);
        Assert.Equal(typeof(ShellImportPreviewResponse), preview.ResponseType);

        Assert.True(registered.TryGetValue("shellImport.apply", out RpcMethodAttribute? apply));
        Assert.Equal(typeof(ShellImportPlanRequest), apply!.RequestType);
        Assert.Equal(typeof(ShellImportApplyResponse), apply.ResponseType);
    }

    [Fact]
    public async Task InspectPreviewAndApplyRoundTripThroughBridge()
    {
        WebRpcBridge bridge = new();
        InspectStubHandler inspectHandler = new();
        PreviewStubHandler previewHandler = new();
        ApplyStubHandler applyHandler = new();
        bridge.RegisterHandler(inspectHandler);
        bridge.RegisterHandler(previewHandler);
        bridge.RegisterHandler(applyHandler);

        JObject inspectRes = await Dispatch(bridge, "shellImport.inspect", new JObject
        {
            ["path"] = @"C:\Data\station_shell.json",
        });
        Assert.Equal(@"C:\Data\station_shell.json", inspectHandler.ReceivedPath);
        Assert.Equal("Demo Station", (string)inspectRes["payload"]!["stationName"]!);
        Assert.Equal(901L, (long)inspectRes["payload"]!["defaultPerimeterWallTypeId"]!);
        Assert.Equal(902L, (long)inspectRes["payload"]!["defaultPartitionWallTypeId"]!);
        Assert.Equal(903L, (long)inspectRes["payload"]!["defaultGuardWallTypeId"]!);
        Assert.True((bool)inspectRes["payload"]!["hasExistingLinkFile"]!);

        JObject planPayload = new()
        {
            ["path"] = @"C:\Data\station_shell.json",
            ["perimeterWallTypeId"] = 901,
            ["partitionWallTypeId"] = 902,
            ["guardWallTypeId"] = 903,
            ["levelOverrides"] = new JArray(new JObject
            {
                ["kanizuLevelId"] = "1f",
                ["revitLevelId"] = 31,
            }),
            ["includePerimeterWalls"] = true,
            ["includePartitionWalls"] = true,
            ["includeGuardWalls"] = false,
            ["includeOpenings"] = true,
            ["includeTicketGates"] = true,
            ["updateExistingOnChange"] = true,
        };

        JObject previewRes = await Dispatch(bridge, "shellImport.preview", planPayload);
        Assert.NotNull(previewHandler.Received);
        Assert.Equal(901L, previewHandler.Received!.PerimeterWallTypeId);
        Assert.Equal(902L, previewHandler.Received.PartitionWallTypeId);
        Assert.Equal(903L, previewHandler.Received.GuardWallTypeId);
        Assert.Single(previewHandler.Received.LevelOverrides);
        Assert.Equal("1f", previewHandler.Received.LevelOverrides[0].KanizuLevelId);
        Assert.Equal(31L, previewHandler.Received.LevelOverrides[0].RevitLevelId);
        Assert.False(previewHandler.Received.IncludeGuardWalls);
        Assert.Equal(4, (int)previewRes["payload"]!["createCount"]!);
        Assert.Equal("NativeBasicWall", (string)previewRes["payload"]!["walls"]![0]!["buildMode"]!);
        Assert.Equal("HostedDoorFamily", (string)previewRes["payload"]!["openings"]![0]!["buildMode"]!);
        Assert.Equal("5-Lane", (string)previewRes["payload"]!["ticketGates"]![0]!["familyTypeName"]!);

        JObject applyRes = await Dispatch(bridge, "shellImport.apply", planPayload);
        Assert.NotNull(applyHandler.Received);
        Assert.Equal(4, (int)applyRes["payload"]!["created"]!);
        Assert.Equal(3, (int)applyRes["payload"]!["wallsCreated"]!);
        Assert.Equal(1, (int)applyRes["payload"]!["openingsCreated"]!);
        Assert.Equal(1, (int)applyRes["payload"]!["ticketGatesCreated"]!);
        Assert.Equal(@"C:\Data\station_shell.shell-import.json", (string)applyRes["payload"]!["linkFilePath"]!);
    }

    [Fact]
    public void ShellImportLocalizationKeysHaveEnglishAndJapaneseParity()
    {
        UiLanguage originalLanguage = UiLocalizer.Instance.CurrentLanguage;
        IReadOnlyDictionary<string, string> en;
        IReadOnlyDictionary<string, string> ja;
        try
        {
            UiLocalizer.Instance.SetLanguage(UiLanguage.English);
            en = UiLocalizer.Instance.GetAllStrings().ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
            UiLocalizer.Instance.SetLanguage(UiLanguage.Japanese);
            ja = UiLocalizer.Instance.GetAllStrings().ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
        }
        finally
        {
            UiLocalizer.Instance.SetLanguage(originalLanguage);
        }

        string[] requiredKeys =
        {
            "Import.Source.StationShell.Title",
            "Import.Source.StationShell.Description",
            "Import.Flow.ImportShell",
            "ShellImport.Title",
            "ShellImport.Apply",
            "ShellImport.Done",
            "ShellImport.Mode.NativeBasicWall",
            "ShellImport.Mode.HostedDoorFamily",
            "ShellImport.Mode.UnhostedOpening",
            "ShellImport.Mode.FamilyInstance",
            "ShellImport.Mode.FallbackDirectShape",
            "shellImport.warn.crsReprojection",
            "shellImport.warn.notGeoreferenced",
            "shellImport.warn.levelUnmatched",
            "shellImport.warn.noBasicWallTypes",
            "shellImport.warn.wallLevelUnmatched",
            "shellImport.warn.wallTooShort",
            "shellImport.warn.wallHeightClamped",
            "shellImport.warn.wallBuildFailed",
            "shellImport.warn.openingFamilyNotLoaded",
            "shellImport.warn.openingUnhosted",
            "shellImport.warn.openingHostWallMissing",
            "shellImport.warn.openingHostWallSkipped",
            "shellImport.warn.openingHostWallTooShort",
            "shellImport.warn.openingWidthClamped",
            "shellImport.warn.openingOffsetClamped",
            "shellImport.warn.openingHeightClamped",
            "shellImport.warn.openingOverlapOnHostWall",
            "shellImport.warn.openingHostWallNotFoundInDoc",
            "shellImport.warn.openingFamilyFallback",
            "shellImport.warn.openingNoDoorFamilyLoaded",
            "shellImport.warn.openingPlaceFailed",
            "shellImport.warn.ticketGateFamilyNotLoaded",
            "shellImport.warn.ticketGateLevelUnmatched",
            "shellImport.warn.ticketGateInvalidGeometry",
            "shellImport.warn.ticketGateLaneCountClamped",
            "shellImport.warn.ticketGateFamilyFallback",
            "shellImport.warn.ticketGateFamilyPlaceFailedFallback",
            "shellImport.warn.ticketGateBuildFailed",
            "shellImport.warn.linkLoadFailed",
            "shellImport.warn.linkSaveFailed",
            "shellImport.warn.revitWarningsSuppressed",
        };

        foreach (string key in requiredKeys)
        {
            Assert.True(en.ContainsKey(key), $"Missing English key: {key}");
            Assert.True(ja.ContainsKey(key), $"Missing Japanese key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"Empty English value for: {key}");
            Assert.False(string.IsNullOrWhiteSpace(ja[key]), $"Empty Japanese value for: {key}");
        }

        string[] enShellKeys = en.Keys
            .Where(k => k.StartsWith("ShellImport.", StringComparison.Ordinal) ||
                        k.StartsWith("shellImport.", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        string[] jaShellKeys = ja.Keys
            .Where(k => k.StartsWith("ShellImport.", StringComparison.Ordinal) ||
                        k.StartsWith("shellImport.", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(enShellKeys, jaShellKeys);
    }
}
