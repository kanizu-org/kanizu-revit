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

/// <summary>Verifies RPC registration, bridge round-trip serialization, and EN/JA localization for vertical circulation import.</summary>
[Collection("UiLocalizer")]
public sealed class VerticalImportContractTests
{
    private sealed class InspectStubHandler : IRpcHandler
    {
        public string ReceivedPath { get; private set; } = string.Empty;

        public string Method => "verticalImport.inspect";

        public Task<object?> HandleAsync(object? payload)
        {
            ReceivedPath = ((payload as JObject)?.ToObject<VerticalImportInspectRequest>() ?? new VerticalImportInspectRequest()).Path;
            return Task.FromResult<object?>(new VerticalImportInspectResponse
            {
                StationName = "Demo Station",
                SchemaVersion = 1,
                OriginLon = 139.7671,
                OriginLat = 35.6812,
                OriginTpMeters = 3.5,
                StairCount = 2,
                EscalatorCount = 1,
                MovingWalkwayCount = 1,
                ElevatorCount = 1,
                VoidCount = 2,
                DefaultStairTypeId = 801,
                HasExistingLinkFile = true,
                ExistingLinkFilePath = @"C:\Data\vertical_circulation.vertical-import.json",
                Levels = new[]
                {
                    new VerticalImportLevelMappingItem
                    {
                        KanizuLevelId = "b1f",
                        KanizuLevelName = "B1F",
                        BuildingKey = "main",
                        Ordinal = -1,
                        KanizuElevationMeters = -5.0,
                        MatchedLevelId = 30,
                        MatchedLevelName = "B1",
                        MatchedElevationMeters = -5.0,
                        MatchKind = "NormalizedName",
                    },
                },
                StairTypes = new[]
                {
                    new VerticalImportTypeOption { Id = 801, Name = "KNZ_Stair_Monolithic", FamilyName = "Cast-In-Place Stair", IsStarterKit = true },
                },
                CirculationFamilies = new[]
                {
                    new VerticalImportTypeOption { Id = 811, Name = "KNZ_CIRC_Escalator", FamilyName = "KNZ_CIRC_Escalator", IsStarterKit = true },
                },
            });
        }
    }

    private sealed class PreviewStubHandler : IRpcHandler
    {
        public VerticalImportPlanRequest? Received { get; private set; }

        public string Method => "verticalImport.preview";

        public Task<object?> HandleAsync(object? payload)
        {
            Received = (payload as JObject)?.ToObject<VerticalImportPlanRequest>() ?? new VerticalImportPlanRequest();
            return Task.FromResult<object?>(new VerticalImportPreviewResponse
            {
                StationName = "Demo Station",
                TotalItems = 3,
                CreateCount = 4,
                UpdateCount = 1,
                SkipCount = 0,
                NativeStairCount = 1,
                FallbackStairCount = 1,
                EscalatorCount = 1,
                VoidCount = 2,
                Items = new[]
                {
                    new VerticalImportPreviewItem
                    {
                        Id = "flight:stairs:b1f:st1:to:1f",
                        Name = "Central Stair",
                        Kind = "stairs",
                        Shape = "l_shaped",
                        BuildMode = "NativeStraightRuns",
                        Action = "Create",
                        BaseLevelName = "B1",
                        TopLevelName = "1F",
                        RunCount = 2,
                        LandingCount = 1,
                    },
                },
                Voids = new[]
                {
                    new VerticalImportVoidPreviewItem
                    {
                        Id = "void:1f:st1",
                        Reason = "flight_upper",
                        LevelName = "1F",
                        AreaSquareMeters = 12.5,
                        Action = "Create",
                    },
                },
                Warnings = new[]
                {
                    new VerticalImportWarningItem
                    {
                        Code = "VI-ST-005",
                        LocalizationKey = "verticalImport.warn.stairTightGeometryFallback",
                        ItemId = "flight:stairs:1f:st2:to:2f",
                        Severity = "Warning",
                        Message = "Tight geometry fallback.",
                    },
                },
            });
        }
    }

    private sealed class ApplyStubHandler : IRpcHandler
    {
        public VerticalImportPlanRequest? Received { get; private set; }

        public string Method => "verticalImport.apply";

        public Task<object?> HandleAsync(object? payload)
        {
            Received = (payload as JObject)?.ToObject<VerticalImportPlanRequest>() ?? new VerticalImportPlanRequest();
            return Task.FromResult<object?>(new VerticalImportApplyResponse
            {
                Created = 4,
                Updated = 1,
                Skipped = 0,
                Failed = 0,
                StairsCreated = 2,
                EscalatorsCreated = 1,
                MovingWalkwaysCreated = 0,
                ElevatorsCreated = 0,
                VoidsCreated = 2,
                LinkFilePath = @"C:\Data\vertical_circulation.vertical-import.json",
                Results = new[]
                {
                    new VerticalImportApplyResultItem
                    {
                        Id = "flight:stairs:b1f:st1:to:1f",
                        Kind = "stairs",
                        Action = "Create",
                        Status = "Created",
                        ElementId = 9001,
                        UniqueId = "u-9001",
                        BuildMode = "NativeStraightRuns",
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
    public void RpcRegistryRegistersVerticalImportMethodsWithExpectedTypes()
    {
        Dictionary<string, RpcMethodAttribute> registered = typeof(VerticalImportInspectRequest).Assembly
            .GetCustomAttributes<RpcMethodAttribute>()
            .ToDictionary(attr => attr.Method, StringComparer.Ordinal);

        Assert.True(registered.TryGetValue("verticalImport.inspect", out RpcMethodAttribute? inspect));
        Assert.Equal(typeof(VerticalImportInspectRequest), inspect!.RequestType);
        Assert.Equal(typeof(VerticalImportInspectResponse), inspect.ResponseType);

        Assert.True(registered.TryGetValue("verticalImport.preview", out RpcMethodAttribute? preview));
        Assert.Equal(typeof(VerticalImportPlanRequest), preview!.RequestType);
        Assert.Equal(typeof(VerticalImportPreviewResponse), preview.ResponseType);

        Assert.True(registered.TryGetValue("verticalImport.apply", out RpcMethodAttribute? apply));
        Assert.Equal(typeof(VerticalImportPlanRequest), apply!.RequestType);
        Assert.Equal(typeof(VerticalImportApplyResponse), apply.ResponseType);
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

        JObject inspectRes = await Dispatch(bridge, "verticalImport.inspect", new JObject
        {
            ["path"] = @"C:\Data\vertical_circulation.json",
        });
        Assert.Equal(@"C:\Data\vertical_circulation.json", inspectHandler.ReceivedPath);
        Assert.Equal("Demo Station", (string)inspectRes["payload"]!["stationName"]!);
        Assert.Equal(801L, (long)inspectRes["payload"]!["defaultStairTypeId"]!);
        Assert.True((bool)inspectRes["payload"]!["hasExistingLinkFile"]!);

        JObject planPayload = new()
        {
            ["path"] = @"C:\Data\vertical_circulation.json",
            ["stairTypeId"] = 801,
            ["levelOverrides"] = new JArray(new JObject
            {
                ["kanizuLevelId"] = "b1f",
                ["revitLevelId"] = 30,
            }),
            ["includeStairs"] = true,
            ["includeEscalators"] = true,
            ["includeMovingWalkways"] = false,
            ["includeElevators"] = false,
            ["includeVoidCutouts"] = true,
            ["updateExistingOnChange"] = true,
        };

        JObject previewRes = await Dispatch(bridge, "verticalImport.preview", planPayload);
        Assert.NotNull(previewHandler.Received);
        Assert.Equal(801L, previewHandler.Received!.StairTypeId);
        Assert.Single(previewHandler.Received.LevelOverrides);
        Assert.Equal("b1f", previewHandler.Received.LevelOverrides[0].KanizuLevelId);
        Assert.Equal(30L, previewHandler.Received.LevelOverrides[0].RevitLevelId);
        Assert.False(previewHandler.Received.IncludeMovingWalkways);
        Assert.Equal(4, (int)previewRes["payload"]!["createCount"]!);
        Assert.Equal("NativeStraightRuns", (string)previewRes["payload"]!["items"]![0]!["buildMode"]!);
        Assert.Equal("void:1f:st1", (string)previewRes["payload"]!["voids"]![0]!["id"]!);

        JObject applyRes = await Dispatch(bridge, "verticalImport.apply", planPayload);
        Assert.NotNull(applyHandler.Received);
        Assert.Equal(4, (int)applyRes["payload"]!["created"]!);
        Assert.Equal(2, (int)applyRes["payload"]!["stairsCreated"]!);
        Assert.Equal(2, (int)applyRes["payload"]!["voidsCreated"]!);
        Assert.Equal(@"C:\Data\vertical_circulation.vertical-import.json", (string)applyRes["payload"]!["linkFilePath"]!);
    }

    [Fact]
    public void VerticalImportLocalizationKeysHaveEnglishAndJapaneseParity()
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
            "Import.Source.VerticalCirculation.Title",
            "Import.Source.VerticalCirculation.Description",
            "Import.Flow.ImportVertical",
            "VerticalImport.Title",
            "VerticalImport.Apply",
            "VerticalImport.Done",
            "VerticalImport.Mode.NativeStraightRuns",
            "VerticalImport.Mode.FallbackSteppedDirectShape",
            "verticalImport.warn.levelUnmatched",
            "verticalImport.warn.stairTightGeometryFallback",
            "verticalImport.warn.stairTopDownStubFallback",
            "verticalImport.warn.stairIrregularFallback",
            "verticalImport.warn.familyNotLoadedFallback",
            "verticalImport.warn.voidNoHostFloor",
            "verticalImport.warn.voidCutFailed",
        };

        foreach (string key in requiredKeys)
        {
            Assert.True(en.ContainsKey(key), $"Missing English key: {key}");
            Assert.True(ja.ContainsKey(key), $"Missing Japanese key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"Empty English value for: {key}");
            Assert.False(string.IsNullOrWhiteSpace(ja[key]), $"Empty Japanese value for: {key}");
        }

        string[] enVerticalKeys = en.Keys
            .Where(k => k.StartsWith("VerticalImport.", StringComparison.Ordinal) ||
                        k.StartsWith("verticalImport.", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        string[] jaVerticalKeys = ja.Keys
            .Where(k => k.StartsWith("VerticalImport.", StringComparison.Ordinal) ||
                        k.StartsWith("verticalImport.", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(enVerticalKeys, jaVerticalKeys);
    }
}
