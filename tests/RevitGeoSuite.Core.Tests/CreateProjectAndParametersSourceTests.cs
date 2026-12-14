using System;
using System.IO;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

/// <summary>
/// Revit-only paths that cannot run outside Revit, checked in their source as <see cref="ExtractorModelWriteTests"/> does.
/// </summary>
public sealed class CreateProjectAndParametersSourceTests
{
    private const string StarterKitFolder = "src/RevitGeoSuite.FloorPlanExport/StarterKit/";

    /// <summary>
    /// The Parameters table shows a cell, previews a CSV edit and writes it. If the reader resolved a parameter
    /// differently from the writer (by frozen GUID only against by name), an edited non-canonical
    /// <c>gis_direction</c> read as blank in preview and recheck while the writer still overwrote it.
    /// </summary>
    [Fact]
    public void ParametersReaderAndWriter_FindACellParameterTheSameWay()
    {
        string reader = Read("src/RevitGeoSuite.FloorPlanExport/GisTools/ModelSnapshotReader.cs");
        string writer = Read("src/RevitGeoSuite.FloorPlanExport/GisTools/GisStandardWriter.cs");

        Assert.Contains("FindByName(element, name)", Body(reader, "public static string ReadText("), StringComparison.Ordinal);
        Assert.Contains("FindByName(element, name)", Body(reader, "public static int? ReadInteger("), StringComparison.Ordinal);
        Assert.Contains("ModelSnapshotReader.FindByName(element, change.Column)", Body(writer, "ApplyParameters("), StringComparison.Ordinal);
        Assert.DoesNotContain("allowNameFallback: false", reader, StringComparison.Ordinal);
    }

    /// <summary>A failed readiness check closes the new unsaved model before any SaveAs can overwrite the target.</summary>
    [Fact]
    public void CreateNewProject_RefusesAFailedProjectBeforeSaveAs()
    {
        string body = Body(Read(StarterKitFolder + "NewKanizuProjectBootstrapper.cs"), "CreateNewProject(");
        int refusal = body.IndexOf("if (!result.Succeeded)", StringComparison.Ordinal);
        int saveAs = body.IndexOf(".SaveAs(", StringComparison.Ordinal);

        Assert.True(refusal > 0, "CreateNewProject must check result.Succeeded.");
        Assert.True(refusal < saveAs, "CreateNewProject must check result.Succeeded before SaveAs.");
        string refusalBranch = body.Substring(refusal, saveAs - refusal);
        Assert.Contains("createdDoc.Close(false)", refusalBranch, StringComparison.Ordinal);
        Assert.Contains("return (null, result)", refusalBranch, StringComparison.Ordinal);
    }

    /// <summary>The command neither remembers the template nor opens the project when creation was refused.</summary>
    [Fact]
    public void NewProjectCommand_RemembersAndOpensOnlyASucceededProject()
    {
        string body = Body(Read(StarterKitFolder + "NewKanizuProjectCommand.cs"), "private static Result ExecuteInteractive(");
        int refusal = body.IndexOf("if (!createdResult.Succeeded)", StringComparison.Ordinal);

        Assert.True(refusal > 0, "The interactive command must check createdResult.Succeeded.");
        Assert.True(refusal < body.IndexOf("TryRememberTemplatePath(", StringComparison.Ordinal));
        Assert.True(refusal < body.IndexOf("OpenAndActivateDocument(", StringComparison.Ordinal));
        Assert.Contains("FormatCreateProjectRefused(", body.Substring(refusal), StringComparison.Ordinal);
    }

    private static string Read(string relativePath) => File.ReadAllText(TestPaths.GetRepoPath(relativePath));

    /// <summary>The text of the member that starts at <paramref name="signature"/>, up to its closing brace at member indent.</summary>
    private static string Body(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{signature}' is missing.");
        int end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        return source.Substring(start, end - start);
    }
}
