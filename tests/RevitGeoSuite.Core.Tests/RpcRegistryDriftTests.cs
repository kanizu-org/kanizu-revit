using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

/// <summary>
/// Executable drift guard keeping <c>RpcRegistry.cs</c>, generated TypeScript contracts, and
/// production <c>IRpcHandler</c> registrations in sync.
/// </summary>
public sealed class RpcRegistryDriftTests
{
    // EchoHandler is a test-only WebRpcBridge fixture referenced exclusively by
    // tests/RevitGeoSuite.SharedUI.Tests/WebRpcBridgeTests.cs. It is intentionally never registered
    // in WebShellWindow or WebShellHandlerRegistry and therefore excluded from RpcRegistry.
    private static readonly HashSet<string> AllowedNonProductionHandlerClasses = new(StringComparer.Ordinal)
    {
        "EchoHandler",
    };

    // FloorPlanRpcHandler is a generic adapter whose Method string is passed to its constructor by
    // FloorPlanExportSessionManager.RegisterHandlers (parsed directly from registration call sites).
    private static readonly HashSet<string> DynamicMethodAdapterClasses = new(StringComparer.Ordinal)
    {
        "FloorPlanRpcHandler",
    };

    private static readonly HashSet<string> BuiltInFloorPlanSessionDuplicateClasses = new(StringComparer.Ordinal)
    {
        "GetInitialStateHandler",
        "PreparePreviewHandler",
        "PreviewGetInitialStateHandler",
        "PreviewLoadViewHandler",
        "PreviewAssignCategoryHandler",
        "PreviewClearAssignmentHandler",
        "PreviewSaveAssignmentsHandler",
        "PreviewDiscardAssignmentsHandler",
        "PreviewDiscardOnCloseHandler",
        "RunExportHandler",
        "ProgressInitialStateHandler",
        "ResultInitialStateHandler",
        "OpenOutputFolderHandler",
        "SaveProfileHandler",
        "DeleteProfileHandler",
        "CancelHandler",
    };

    [Fact]
    public void RpcRegistry_HasNoDuplicateMethodsOrEvents()
    {
        Assembly contractsAssembly = typeof(RpcMethodAttribute).Assembly;

        RpcMethodAttribute[] methods = contractsAssembly.GetCustomAttributes<RpcMethodAttribute>().ToArray();
        Assert.NotEmpty(methods);

        foreach (RpcMethodAttribute method in methods)
        {
            Assert.False(string.IsNullOrWhiteSpace(method.Method), "RpcMethodAttribute must declare a non-empty method name.");
            Assert.Equal(method.Method.Trim(), method.Method);
        }

        string[] duplicateMethods = methods
            .GroupBy(m => m.Method, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            duplicateMethods.Length == 0,
            "Duplicate RpcMethod registrations in RpcRegistry.cs: " + string.Join(", ", duplicateMethods));

        RpcEventAttribute[] events = contractsAssembly.GetCustomAttributes<RpcEventAttribute>().ToArray();
        Assert.NotEmpty(events);

        string[] duplicateEvents = events
            .GroupBy(e => e.Method, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .OrderBy(e => e, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            duplicateEvents.Length == 0,
            "Duplicate RpcEvent registrations in RpcRegistry.cs: " + string.Join(", ", duplicateEvents));
    }

    [Fact]
    public void EchoHandler_IsTestOnlyOutsideProductionAndExcludedFromRegistry()
    {
        Dictionary<string, HandlerDefinition> allHandlers = DiscoverAllHandlerDefinitionsInSrc();
        Assert.True(allHandlers.TryGetValue("EchoHandler", out HandlerDefinition? echoDef), "Expected EchoHandler in src.");
        Assert.Equal("echo", echoDef!.Method);

        ProductionRegistrationSet production = DiscoverProductionRegistrations(allHandlers);
        Assert.DoesNotContain("EchoHandler", production.RegisteredHandlerClasses);
        Assert.DoesNotContain("echo", production.Methods);

        string[] registryMethods = typeof(RpcMethodAttribute).Assembly
            .GetCustomAttributes<RpcMethodAttribute>()
            .Select(a => a.Method)
            .ToArray();
        Assert.DoesNotContain("echo", registryMethods, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void RpcRegistry_MatchesProductionRegisteredHandlersBidirectionally()
    {
        Dictionary<string, HandlerDefinition> allHandlers = DiscoverAllHandlerDefinitionsInSrc();
        ProductionRegistrationSet production = DiscoverProductionRegistrations(allHandlers);

        Assert.True(
            production.DuplicateMethods.Count == 0,
            "Duplicate production RPC handler registrations: " + string.Join(", ", production.DuplicateMethods));

        // Standalone FloorPlanExportSession handlers must cover the exact same floorplan.* methods
        // as FloorPlanExportSessionManager in Shell.
        HashSet<string> sessionMethods = DiscoverFloorPlanSessionMethods(allHandlers);
        HashSet<string> shellFloorPlanMethods = new(
            production.Methods.Where(m => m.StartsWith("floorplan.", StringComparison.Ordinal)),
            StringComparer.Ordinal);
        Assert.Equal(
            shellFloorPlanMethods.OrderBy(m => m, StringComparer.Ordinal).ToArray(),
            sessionMethods.OrderBy(m => m, StringComparer.Ordinal).ToArray());

        // Every IRpcHandler class in src/ must either be registered in production (or standalone
        // FloorPlanExportSession), be the FloorPlanRpcHandler adapter, or be the justified test-only EchoHandler.
        string[] unregisteredHandlers = allHandlers.Keys
            .Where(cls =>
                !production.RegisteredHandlerClasses.Contains(cls) &&
                !BuiltInFloorPlanSessionDuplicateClasses.Contains(cls) &&
                !DynamicMethodAdapterClasses.Contains(cls) &&
                !AllowedNonProductionHandlerClasses.Contains(cls))
            .OrderBy(cls => cls, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            unregisteredHandlers.Length == 0,
            "Unregistered IRpcHandler classes found under src/: " + string.Join(", ", unregisteredHandlers));

        HashSet<string> registryMethods = new(
            typeof(RpcMethodAttribute).Assembly
                .GetCustomAttributes<RpcMethodAttribute>()
                .Select(a => a.Method),
            StringComparer.Ordinal);

        string[] missingFromRegistry = production.Methods
            .Where(m => !registryMethods.Contains(m))
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();

        string[] extraInRegistry = registryMethods
            .Where(m => !production.Methods.Contains(m))
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            missingFromRegistry.Length == 0,
            $"Production RPC methods missing from RpcRegistry.cs ({missingFromRegistry.Length}): " +
            string.Join(", ", missingFromRegistry));

        Assert.True(
            extraInRegistry.Length == 0,
            $"Stale RpcRegistry.cs methods not registered in production ({extraInRegistry.Length}): " +
            string.Join(", ", extraInRegistry));
    }

    [Fact]
    public void RpcRegistry_UsesConcreteExportedDtosAndMatchesHandlerJobAndVoidSignatures()
    {
        Dictionary<string, HandlerDefinition> allHandlers = DiscoverAllHandlerDefinitionsInSrc();
        ProductionRegistrationSet production = DiscoverProductionRegistrations(allHandlers);

        RpcMethodAttribute[] registryEntries = typeof(RpcMethodAttribute).Assembly
            .GetCustomAttributes<RpcMethodAttribute>()
            .ToArray();

        List<string> errors = new();

        foreach (RpcMethodAttribute entry in registryEntries)
        {
            if (entry.RequestType == typeof(void) || entry.RequestType == typeof(object))
            {
                errors.Add($"{entry.Method}: RequestType must be a concrete [TsExport] DTO, got {entry.RequestType.Name}.");
            }
            else if (!HasTsExportAttribute(entry.RequestType))
            {
                errors.Add($"{entry.Method}: RequestType {entry.RequestType.Name} is missing [TsExport].");
            }

            if (entry.ResponseType == typeof(object))
            {
                errors.Add($"{entry.Method}: ResponseType must be void or a concrete [TsExport] DTO, not object.");
            }
            else if (entry.ResponseType != typeof(void) && !HasTsExportAttribute(entry.ResponseType))
            {
                errors.Add($"{entry.Method}: ResponseType {entry.ResponseType.Name} is missing [TsExport].");
            }

            if (production.HandlerByMethod.TryGetValue(entry.Method, out HandlerDefinition? handler))
            {
                bool registryExpectsJob = entry.ResponseType == typeof(JobStarted);
                if (handler.StartsJob && !registryExpectsJob)
                {
                    errors.Add($"{entry.Method}: handler {handler.ClassName} starts a JobManager job, so RpcRegistry response must be JobStarted (got {entry.ResponseType.Name}).");
                }
                else if (!handler.StartsJob && registryExpectsJob)
                {
                    errors.Add($"{entry.Method}: handler {handler.ClassName} does not start a job, so RpcRegistry response must not be JobStarted.");
                }

                bool registryExpectsVoid = entry.ResponseType == typeof(void);
                if (handler.ReturnsNullOnly && !registryExpectsVoid)
                {
                    errors.Add($"{entry.Method}: handler {handler.ClassName} returns null, so RpcRegistry response must be void (got {entry.ResponseType.Name}).");
                }
            }
        }

        Assert.True(errors.Count == 0, "RPC signature/DTO mismatches:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void ContractsGeneratedTs_MatchesCompiledRpcRegistryMethodsAndEvents()
    {
        string generatedPath = TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.SharedUI.Web", "src", "lib", "bridge", "contracts.generated.ts"));
        string generated = File.ReadAllText(generatedPath);

        Dictionary<string, (string Request, string Response)> tsMethods = ParseTsRpcMethods(generated);
        Dictionary<string, string> tsEvents = ParseTsRpcEvents(generated);

        Dictionary<string, (string Request, string Response)> compiledMethods = typeof(RpcMethodAttribute).Assembly
            .GetCustomAttributes<RpcMethodAttribute>()
            .ToDictionary(
                a => a.Method,
                a => (FormatTsTypeName(a.RequestType), FormatTsTypeName(a.ResponseType)),
                StringComparer.Ordinal);

        Dictionary<string, string> compiledEvents = typeof(RpcEventAttribute).Assembly
            .GetCustomAttributes<RpcEventAttribute>()
            .ToDictionary(
                a => a.Method,
                a => FormatTsTypeName(a.PayloadType),
                StringComparer.Ordinal);

        string[] missingInTs = compiledMethods.Keys.Except(tsMethods.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        string[] extraInTs = tsMethods.Keys.Except(compiledMethods.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        Assert.True(missingInTs.Length == 0, "Methods in RpcRegistry.cs missing from contracts.generated.ts: " + string.Join(", ", missingInTs));
        Assert.True(extraInTs.Length == 0, "Extra methods in contracts.generated.ts not in RpcRegistry.cs: " + string.Join(", ", extraInTs));

        foreach (KeyValuePair<string, (string Request, string Response)> pair in compiledMethods)
        {
            (string Request, string Response) actual = tsMethods[pair.Key];
            Assert.Equal(pair.Value, actual);
        }

        Assert.Equal(
            compiledEvents.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray(),
            tsEvents.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void RpcRegistry_AllReachableContractDtoTypesHaveTsExport()
    {
        Assembly contractsAssembly = typeof(RpcMethodAttribute).Assembly;
        HashSet<Type> visited = new();
        List<string> missingExport = new();

        void Walk(Type type)
        {
            if (type == typeof(void) || !visited.Add(type))
            {
                return;
            }

            if (type.IsArray)
            {
                Walk(type.GetElementType()!);
                return;
            }

            if (type.IsGenericType)
            {
                foreach (Type arg in type.GetGenericArguments())
                {
                    Walk(arg);
                }

                return;
            }

            if (type.Assembly != contractsAssembly)
            {
                return;
            }

            if (!HasTsExportAttribute(type))
            {
                missingExport.Add(type.FullName ?? type.Name);
                return;
            }

            if (type.IsEnum)
            {
                return;
            }

            foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Walk(prop.PropertyType);
            }
        }

        foreach (RpcMethodAttribute method in contractsAssembly.GetCustomAttributes<RpcMethodAttribute>())
        {
            Walk(method.RequestType);
            Walk(method.ResponseType);
        }

        foreach (RpcEventAttribute evt in contractsAssembly.GetCustomAttributes<RpcEventAttribute>())
        {
            Walk(evt.PayloadType);
        }

        Assert.True(
            missingExport.Count == 0,
            "Contract types reachable from RpcRegistry without [TsExport]: " + string.Join(", ", missingExport));
    }

    [Theory]
    [InlineData("dialog.saveFile", typeof(DialogSaveFileRequest), typeof(DialogSaveFileResponse))]
    [InlineData("newProject.getState", typeof(NewProjectGetStateRequest), typeof(NewProjectStateResponse))]
    [InlineData("newProject.validate", typeof(NewProjectValidateRequest), typeof(NewProjectValidateResponse))]
    [InlineData("newProject.generateStarterKit", typeof(NewProjectGenerateStarterKitRequest), typeof(JobStarted))]
    [InlineData("newProject.run", typeof(NewProjectRunRequest), typeof(JobStarted))]
    [InlineData("bootstrapSync.create.inspect", typeof(BootstrapCreateInspectRequest), typeof(BootstrapCreateInspectResponse))]
    [InlineData("bootstrapSync.create.run", typeof(BootstrapCreateRunRequest), typeof(JobStarted))]
    public void ProjectCreation_WireContracts(string method, Type request, Type response)
    {
        var entry = typeof(RpcMethodAttribute).Assembly.GetCustomAttributes<RpcMethodAttribute>().Single(m => m.Method == method);
        Assert.Equal(request, entry.RequestType);
        Assert.Equal(response, entry.ResponseType);
        Assert.Null(request.GetProperty("ModelRole"));
    }

    [Fact]
    public void RevitTheme_IsOneMethodAndOneEventWithTheWireShapeThePageReads()
    {
        Assembly contracts = typeof(RpcMethodAttribute).Assembly;
        Assert.Contains(contracts.GetCustomAttributes<RpcMethodAttribute>(), m => m.Method == "revitTheme.get" && m.ResponseType == typeof(RevitTheme));
        Assert.Contains(contracts.GetCustomAttributes<RpcEventAttribute>(), e => e.Method == "revitTheme.changed" && e.PayloadType == typeof(RevitTheme));

        JsonSerializerSettings wireSettings = new()
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() },
        };
        // The page shows light for anything but "dark", so a theme Revit cannot report defaults to unknown.
        Assert.Equal("{\"theme\":\"unknown\"}", JsonConvert.SerializeObject(new RevitTheme(), wireSettings));
        Assert.Equal("{\"theme\":\"dark\"}", JsonConvert.SerializeObject(new RevitTheme { Theme = RevitTheme.Dark }, wireSettings));
    }

    [Fact]
    public void NewlyRegisteredContracts_MatchHostWireFieldNamesAndDomainShapes()
    {
        JsonSerializerSettings wireSettings = new()
        {
            ContractResolver = new DefaultContractResolver
            {
                NamingStrategy = new CamelCaseNamingStrategy
                {
                    ProcessDictionaryKeys = false,
                    OverrideSpecifiedNames = true,
                },
            },
        };

        // 1. WindowResizeRequest wire shape
        JObject resizeJson = JObject.Parse(JsonConvert.SerializeObject(new WindowResizeRequest { Direction = "bottom-right" }, wireSettings));
        Assert.Equal("bottom-right", resizeJson.Value<string>("direction"));

        // 2. PlateauGroundImportRequest & PlateauGroundImportResponse wire shapes
        JObject groundReqJson = JObject.Parse(JsonConvert.SerializeObject(new PlateauGroundImportRequest
        {
            Source = "online",
            Path = @"C:\data",
            TileIds = new[] { "533945" },
            GridSpacingMeters = 10d,
            RadiusMeters = 600d,
            GeoidOffsetMeters = 36.7d,
            DocumentId = "doc-1",
        }, wireSettings));
        Assert.Equal(
            new[] { "documentId", "geoidOffsetMeters", "gridSpacingMeters", "path", "radiusMeters", "source", "tileIds" },
            groundReqJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        JObject groundResJson = JObject.Parse(JsonConvert.SerializeObject(new PlateauGroundImportResponse
        {
            Mode = "ground",
            SurfaceId = 1234567890123L,
            PointCount = 42,
            Replaced = 1,
            SpacingMeters = 5.0d,
            Summary = "ok",
            Warnings = new[] { "w1" },
        }, wireSettings));
        Assert.Equal(
            new[] { "mode", "pointCount", "replaced", "spacingMeters", "summary", "surfaceId", "warnings" },
            groundResJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        // 3. PlateauCkanDownloadCheckRequest does not include force; PlateauCkanDownloadRequest does
        JObject ckanCheckJson = JObject.Parse(JsonConvert.SerializeObject(new PlateauCkanDownloadCheckRequest
        {
            Code = "13113",
            Year = "2023",
            AreaName = "Shibuya-ku",
            DestinationFolder = @"C:\dl",
            ResourceUrls = new[] { "https://example.invalid/a.zip" },
        }, wireSettings));
        Assert.Equal(
            new[] { "areaName", "code", "destinationFolder", "inspectMeshes", "resourceUrls", "year" },
            ckanCheckJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Null(ckanCheckJson["force"]);

        // 4. BootstrapSyncRequest wire keys (including 3D acronym casing)
        JObject bootstrapReqJson = JObject.Parse(JsonConvert.SerializeObject(new BootstrapSyncRequest
        {
            ManifestPath = @"C:\station\kanizu-bootstrap.json",
            IncludeContextBuildings3D = true,
            AllowPlannedDeletions = true,
            ContextBuildingsMaxCount = 300,
        }, wireSettings));
        Assert.Contains("manifestPath", bootstrapReqJson.Properties().Select(p => p.Name));
        Assert.True(bootstrapReqJson.Value<bool>("allowPlannedDeletions"));
        Assert.Contains("includeContextBuildings3D", bootstrapReqJson.Properties().Select(p => p.Name));
        Assert.Contains("contextBuildingsMaxCount", bootstrapReqJson.Properties().Select(p => p.Name));

        // 5. BootstrapSyncInspectResponse wire keys match BootstrapSyncInspectHandler
        JObject bootstrapInspectJson = JObject.Parse(JsonConvert.SerializeObject(new BootstrapSyncInspectResponse
        {
            StationId = "s1",
            Levels = new[] { new BootstrapSyncLevelPlanItem { Id = "L1", ElevationTpM = 1.5, InternalElevationM = 0.0 } },
            SiteMapDxf = new BootstrapSyncSiteMapDxfPlan(),
            FloorGdbDxfs = new[] { new BootstrapSyncFloorGdbDxfPlan() },
            ContextBuildings3D = new BootstrapSyncContextBuildingsPlan(),
        }, wireSettings));
        Assert.Equal(
            new[]
            {
                "allowPlannedDeletions", "anchorRevision", "applyBlockedReason", "contextBuildings3D", "coordinateAction", "documentId", "dxfOutputDirectory",
                "eligibleDeleteCount", "eligibleDeleteElementCount", "eligibleDeletions", "floorGdbDxfs", "legacyFilesForCleanup", "levels", "modelId", "northReference",
                "orderedSteps", "planId", "plannedDeleteCount", "plannedDeleteElementCount", "preservedOmittedItems", "projectEpsg",
                "requiresPlannedDeletionsToApply", "revision", "shellImportAction", "siteMapDxf", "stationId",
                "stationName", "stationNameJa", "stationUuid", "verticalDatumEpsg",
                "verticalImportAction", "warnings",
            },
            bootstrapInspectJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        // The WebView bridge preserves explicit nulls for missing project metadata.
        Assert.Equal(JTokenType.Null, bootstrapInspectJson["anchorRevision"]!.Type);
        Assert.Equal(JTokenType.Null, bootstrapInspectJson["stationNameJa"]!.Type);
        // 5b. Create runs only echo the reviewed destination and one-use ID. In-place retains its binding.
        var create = JObject.Parse(JsonConvert.SerializeObject(new BootstrapCreateRunRequest(), wireSettings));
        Assert.Equal(new[] { "planId", "saveAsRvtPath" }, create.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        var preview = JObject.Parse(JsonConvert.SerializeObject(new BootstrapCreateInspectResponse(), wireSettings));
        Assert.Equal(JTokenType.Null, preview["planId"]!.Type);
        Assert.NotNull(preview["contextBuildings3D"]);
        Assert.NotNull(preview["templateSeed"]!["isProvisional"]);
        string bootstrapHandlersText = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.Shell", "Handlers", "BootstrapSyncHandlers.cs")));
        Assert.Contains("PlanId = issued.PlanId", bootstrapHandlersText);
        Assert.Contains("DocumentId = issued.Binding.DocumentId", bootstrapHandlersText);
        Assert.Contains("Revision = issued.Binding.Revision", bootstrapHandlersText);

        // 5c. Review binding on the request, and the project snapshot with nulls kept for unavailable data.
        JObject reviewedRunJson = JObject.Parse(JsonConvert.SerializeObject(new BootstrapSyncRequest
        {
            PlanId = "p1",
            DocumentId = "d1",
            Revision = 7,
        }, wireSettings));
        Assert.Equal("p1", reviewedRunJson.Value<string>("planId"));
        Assert.Equal("d1", reviewedRunJson.Value<string>("documentId"));
        Assert.Equal(7L, reviewedRunJson.Value<long>("revision"));

        JObject emptySnapshotJson = JObject.Parse(JsonConvert.SerializeObject(new ProjectSnapshotResponse { Revision = 3 }, wireSettings));
        Assert.Equal(
            new[]
            {
                "crsEpsg", "documentId", "heightDatumAnswer", "heightDatumFrame", "heightDatumStale",
                "lastOutcome", "modelId", "revision", "state", "station", "syncState", "templateStatus", "title", "verticalDatumEpsg",
            },
            emptySnapshotJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("none", emptySnapshotJson.Value<string>("state"));
        Assert.Equal(JTokenType.Null, emptySnapshotJson["documentId"]!.Type);
        Assert.Equal(JTokenType.Null, emptySnapshotJson["lastOutcome"]!.Type);
        Assert.Equal(JTokenType.Null, emptySnapshotJson["heightDatumAnswer"]!.Type);
        Assert.Equal(JTokenType.Null, emptySnapshotJson["heightDatumStale"]!.Type);
        Assert.Equal(JTokenType.Null, emptySnapshotJson["syncState"]!.Type);

        JObject changedJson = JObject.Parse(JsonConvert.SerializeObject(new ProjectChangedEvent { DocumentId = "d1", Revision = 4 }, wireSettings));
        Assert.Equal(new[] { "documentId", "revision" }, changedJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        JObject statusChangedJson = JObject.Parse(JsonConvert.SerializeObject(new ProjectStatusChangedEvent { DocumentId = "d1" }, wireSettings));
        Assert.Equal(new[] { "documentId" }, statusChangedJson.Properties().Select(p => p.Name).ToArray());

        // 6. BootstrapSyncRunResponse properties stay in exact 1-to-1 sync with KanizuBootstrapSyncResult
        string coordinatorText = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.Shell", "Bootstrap", "KanizuBootstrapSyncCoordinator.cs")));
        Match resultClassMatch = Regex.Match(
            coordinatorText,
            @"public sealed class KanizuBootstrapSyncResult\s*\{(?<body>[\s\S]*?)public string FormatHumanSummary\(");
        Assert.True(resultClassMatch.Success, "Could not locate KanizuBootstrapSyncResult in KanizuBootstrapSyncCoordinator.cs.");

        string[] hostResultProps = Regex.Matches(
                resultClassMatch.Groups["body"].Value,
                @"public\s+[^\s]+\s+(?<prop>\w+)\s*\{\s*get;")
            .Cast<Match>()
            .Select(m => m.Groups["prop"].Value)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        string[] dtoRunProps = typeof(BootstrapSyncRunResponse)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(hostResultProps, dtoRunProps);

        // 7. PlateauCachedPackagesRequest & PlateauCachedPackagesResponse wire shapes
        JObject cachedReqJson = JObject.Parse(JsonConvert.SerializeObject(new PlateauCachedPackagesRequest(), wireSettings));
        Assert.Empty(cachedReqJson.Properties());

        JObject cachedResJson = JObject.Parse(JsonConvert.SerializeObject(new PlateauCachedPackagesResponse
        {
            Packages = new[]
            {
                new PlateauCachedPackage
                {
                    Code = "13101",
                    Year = 2023,
                    FolderPath = @"C:\Users\u\AppData\Local\Kanizu\cache\plateau\13101-2023",
                    FileCount = 4,
                },
            },
            Incomplete = false,
        }, wireSettings));
        Assert.Equal(
            new[] { "incomplete", "packages" },
            cachedResJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        JObject cachedItemJson = Assert.IsType<JObject>(Assert.IsType<JArray>(cachedResJson["packages"])[0]);
        Assert.Equal(
            new[] { "code", "fileCount", "folderPath", "year" },
            cachedItemJson.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    private static bool HasTsExportAttribute(Type type)
    {
        return type.GetCustomAttribute<TsExportAttribute>(inherit: false) is not null;
    }

    private static string FormatTsTypeName(Type type)
    {
        if (type == typeof(void))
        {
            return "void";
        }

        TsExportAttribute? attr = type.GetCustomAttribute<TsExportAttribute>(inherit: false);
        return !string.IsNullOrWhiteSpace(attr?.Name) ? attr!.Name! : type.Name;
    }

    private static Dictionary<string, (string Request, string Response)> ParseTsRpcMethods(string content)
    {
        Match block = Regex.Match(content, @"export interface RpcMethods \{(?<body>[\s\S]*?)\r?\n\}");
        Assert.True(block.Success, "Could not locate export interface RpcMethods in contracts.generated.ts.");

        Dictionary<string, (string Request, string Response)> result = new(StringComparer.Ordinal);
        MatchCollection matches = Regex.Matches(
            block.Groups["body"].Value,
            @"^\s*'([^']+)':\s*\{\s*request:\s*([^;]+);\s*response:\s*([^\s}]+)\s*\}\s*$",
            RegexOptions.Multiline);

        foreach (Match match in matches)
        {
            string method = match.Groups[1].Value;
            Assert.False(result.ContainsKey(method), $"Duplicate method '{method}' in contracts.generated.ts RpcMethods.");
            result[method] = (match.Groups[2].Value.Trim(), match.Groups[3].Value.Trim());
        }

        return result;
    }

    private static Dictionary<string, string> ParseTsRpcEvents(string content)
    {
        Match block = Regex.Match(content, @"export interface RpcEvents \{(?<body>[\s\S]*?)\r?\n\}");
        Assert.True(block.Success, "Could not locate export interface RpcEvents in contracts.generated.ts.");

        Dictionary<string, string> result = new(StringComparer.Ordinal);
        MatchCollection matches = Regex.Matches(
            block.Groups["body"].Value,
            @"^\s*'([^']+)':\s*([^\s]+)\s*$",
            RegexOptions.Multiline);

        foreach (Match match in matches)
        {
            string evt = match.Groups[1].Value;
            Assert.False(result.ContainsKey(evt), $"Duplicate event '{evt}' in contracts.generated.ts RpcEvents.");
            result[evt] = match.Groups[2].Value.Trim();
        }

        return result;
    }

    private static Dictionary<string, HandlerDefinition> DiscoverAllHandlerDefinitionsInSrc()
    {
        string srcRoot = TestPaths.GetRepoPath("src");
        Dictionary<string, HandlerDefinition> handlers = new(StringComparer.Ordinal);

        Regex classRegex = new(@"\bclass\s+(?<name>\w+)[^{]*?:\s*[^{]*\bIRpcHandler\b", RegexOptions.Compiled);
        Regex methodRegex = new(@"public\s+string\s+Method\s*=>\s*""(?<method>[^""]+)""", RegexOptions.Compiled);

        foreach (string file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildArtifactPath(file))
            {
                continue;
            }

            string text = File.ReadAllText(file);
            if (text.IndexOf("IRpcHandler", StringComparison.Ordinal) < 0)
            {
                continue;
            }

            MatchCollection classMatches = classRegex.Matches(text);
            for (int i = 0; i < classMatches.Count; i++)
            {
                string className = classMatches[i].Groups["name"].Value;
                int start = classMatches[i].Index;
                int end = i + 1 < classMatches.Count ? classMatches[i + 1].Index : text.Length;
                string body = text.Substring(start, end - start);

                Match methodMatch = methodRegex.Match(body);
                string? method = methodMatch.Success ? methodMatch.Groups["method"].Value : null;
                bool startsJob = body.IndexOf("jobs.Start(", StringComparison.Ordinal) >= 0
                    || body.IndexOf("new JobStarted", StringComparison.Ordinal) >= 0;
                bool returnsNullOnly = !startsJob
                    && body.IndexOf("Task.FromResult<object?>(null)", StringComparison.Ordinal) >= 0
                    && body.IndexOf("return new ", StringComparison.Ordinal) < 0
                    && body.IndexOf("return (object?)new", StringComparison.Ordinal) < 0;

                Assert.False(
                    handlers.ContainsKey(className),
                    $"Duplicate IRpcHandler class name '{className}' found in src/.");

                handlers[className] = new HandlerDefinition(className, method, file, startsJob, returnsNullOnly);
            }
        }

        return handlers;
    }

    private static ProductionRegistrationSet DiscoverProductionRegistrations(
        Dictionary<string, HandlerDefinition> allHandlers)
    {
        HashSet<string> methods = new(StringComparer.Ordinal);
        List<string> duplicates = new();
        HashSet<string> registeredClasses = new(StringComparer.Ordinal);
        Dictionary<string, HandlerDefinition> handlerByMethod = new(StringComparer.Ordinal);

        void RecordMethod(string method, HandlerDefinition? handler)
        {
            if (!methods.Add(method))
            {
                duplicates.Add(method);
            }
            else if (handler is not null)
            {
                handlerByMethod[method] = handler;
            }
        }

        // 1. WebShellWindow built-in handlers (allHandlers initializer + RegisterHandler calls)
        string webShellWindowText = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.SharedUI", "Shell", "WebShellWindow.xaml.cs")));
        foreach (Match match in Regex.Matches(webShellWindowText, @"new\s+(?<cls>\w+Handler)\s*\("))
        {
            string cls = match.Groups["cls"].Value;
            Assert.True(allHandlers.TryGetValue(cls, out HandlerDefinition? def), $"Handler class '{cls}' registered in WebShellWindow was not found.");
            Assert.False(string.IsNullOrWhiteSpace(def!.Method), $"Handler class '{cls}' has no literal Method property.");
            registeredClasses.Add(cls);
            RecordMethod(def.Method!, def);
        }

        // 2. WebShellHandlerRegistry.RegisterAll
        string shellRegistryText = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.Shell", "WebShellHandlerRegistry.cs")));
        foreach (Match match in Regex.Matches(shellRegistryText, @"bridge\.RegisterHandler\(\s*new\s+(?<cls>\w+)\s*\("))
        {
            string cls = match.Groups["cls"].Value;
            Assert.True(allHandlers.TryGetValue(cls, out HandlerDefinition? def), $"Handler class '{cls}' registered in WebShellHandlerRegistry was not found.");
            Assert.False(string.IsNullOrWhiteSpace(def!.Method), $"Handler class '{cls}' has no literal Method property.");
            registeredClasses.Add(cls);
            RecordMethod(def.Method!, def);
        }

        // 3. FloorPlanExportSessionManager.RegisterHandlers (wired by WebShellHandlerRegistry)
        string floorPlanHandlersText = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.Shell", "Handlers", "FloorPlanExportHandlers.cs")));
        foreach (Match match in Regex.Matches(floorPlanHandlersText, @"target\.RegisterHandler\(\s*new\s+FloorPlanRpcHandler\(\s*""(?<method>[^""]+)"""))
        {
            registeredClasses.Add("FloorPlanRpcHandler");
            RecordMethod(match.Groups["method"].Value, null);
        }

        foreach (Match match in Regex.Matches(floorPlanHandlersText, @"target\.RegisterHandler\(\s*new\s+(?<cls>(?!FloorPlanRpcHandler)\w+)\s*\("))
        {
            string cls = match.Groups["cls"].Value;
            Assert.True(allHandlers.TryGetValue(cls, out HandlerDefinition? def), $"Handler class '{cls}' registered in FloorPlanExportHandlers was not found.");
            Assert.False(string.IsNullOrWhiteSpace(def!.Method), $"Handler class '{cls}' has no literal Method property.");
            registeredClasses.Add(cls);
            RecordMethod(def.Method!, def);
        }

        return new ProductionRegistrationSet(methods, duplicates, registeredClasses, handlerByMethod);
    }

    private static HashSet<string> DiscoverFloorPlanSessionMethods(
        Dictionary<string, HandlerDefinition> allHandlers)
    {
        string sessionText = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.FloorPlanExport", "UI", "FloorPlanExportSession.cs")));
        HashSet<string> methods = new(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(sessionText, @"bridge\.RegisterHandler\(\s*new\s+(?<cls>\w+)\s*\("))
        {
            string cls = match.Groups["cls"].Value;
            Assert.True(allHandlers.TryGetValue(cls, out HandlerDefinition? def), $"Handler class '{cls}' registered in FloorPlanExportSession was not found.");
            Assert.False(string.IsNullOrWhiteSpace(def!.Method), $"Handler class '{cls}' has no literal Method property.");
            methods.Add(def.Method!);
        }

        return methods;
    }

    private static bool IsBuildArtifactPath(string path)
    {
        string normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return normalized.IndexOf(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private sealed class HandlerDefinition
    {
        public HandlerDefinition(string className, string? method, string filePath, bool startsJob, bool returnsNullOnly)
        {
            ClassName = className;
            Method = method;
            FilePath = filePath;
            StartsJob = startsJob;
            ReturnsNullOnly = returnsNullOnly;
        }

        public string ClassName { get; }

        public string? Method { get; }

        public string FilePath { get; }

        public bool StartsJob { get; }

        public bool ReturnsNullOnly { get; }
    }

    private sealed class ProductionRegistrationSet
    {
        public ProductionRegistrationSet(
            HashSet<string> methods,
            List<string> duplicateMethods,
            HashSet<string> registeredHandlerClasses,
            Dictionary<string, HandlerDefinition> handlerByMethod)
        {
            Methods = methods;
            DuplicateMethods = duplicateMethods;
            RegisteredHandlerClasses = registeredHandlerClasses;
            HandlerByMethod = handlerByMethod;
        }

        public HashSet<string> Methods { get; }

        public List<string> DuplicateMethods { get; }

        public HashSet<string> RegisteredHandlerClasses { get; }

        public Dictionary<string, HandlerDefinition> HandlerByMethod { get; }
    }
}
