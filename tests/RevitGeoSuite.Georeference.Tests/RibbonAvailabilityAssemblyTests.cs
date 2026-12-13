using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using RevitGeoSuite.Shell;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

// Command and availability classes implement RevitAPIUI interfaces, and RevitAPIUI loads only
// inside Revit. Read the built assemblies through a MetadataLoadContext instead: the guard
// compares only each type's assembly, which metadata alone provides.
//
// Resolve the dlls from the test output folder, AppContext.BaseDirectory. On net48 the xUnit
// runner shadow-copies each loaded assembly into its own temporary folder, so a loaded
// assembly's Location holds only that one dll.
public sealed class RibbonAvailabilityAssemblyTests : IDisposable
{
    private readonly MetadataLoadContext _metadata;

    public RibbonAvailabilityAssemblyTests()
    {
        string[] paths = Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")
            .Concat(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"))
            .ToArray();
        _metadata = new MetadataLoadContext(new PathAssemblyResolver(paths), typeof(object).Assembly.GetName().Name);
    }

    public void Dispose() => _metadata.Dispose();

    private Type BuiltType(string assemblyName, string typeName) =>
        _metadata.LoadFromAssemblyName(assemblyName).GetType(typeName, throwOnError: true)!;

    [Fact]
    public void ShellCommandWithShellAvailabilityIsAccepted()
    {
        RibbonAvailabilityGuard.ValidateAssembly(
            "SyncFromKanizuBootstrap",
            BuiltType("RevitGeoSuite.Shell", "RevitGeoSuite.Shell.Commands.SyncFromKanizuBootstrapCommand"),
            BuiltType("RevitGeoSuite.Shell", "RevitGeoSuite.Shell.Commands.ShellZeroDocumentCommandAvailability"));
    }

    [Fact]
    public void ButtonWithoutAvailabilityIsAccepted()
    {
        RibbonAvailabilityGuard.ValidateAssembly(
            "GisStandard",
            BuiltType("RevitGeoSuite.Shell", "RevitGeoSuite.Shell.Commands.GisStandardCommand"),
            null);
    }

    [Fact]
    public void ShellCommandWithFloorPlanExportAvailabilityIsRejected()
    {
        Type command = BuiltType("RevitGeoSuite.Shell", "RevitGeoSuite.Shell.Commands.SyncFromKanizuBootstrapCommand");
        Type availability = BuiltType(
            "RevitGeoSuite.FloorPlanExport",
            "RevitGeoSuite.FloorPlanExport.StarterKit.ZeroDocumentCommandAvailability");

        Assert.Throws<InvalidOperationException>(() =>
            RibbonAvailabilityGuard.ValidateAssembly("SyncFromKanizuBootstrap", command, availability));
    }
}
