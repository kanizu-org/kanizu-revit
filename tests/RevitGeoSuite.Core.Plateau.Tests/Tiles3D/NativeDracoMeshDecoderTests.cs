using System;
using System.Collections.Generic;
using System.IO;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Tiles3D;

public sealed class NativeDracoMeshDecoderTests
{
    // Synthetic 1-triangle Draco bitstream encoded with Google Draco 1.5.9 (lossless POSITION):
    //   POSITION (unique_id = 0): (0, 0, 0), (3, 0, 0), (0, 4, 0)
    //   _BATCHID (unique_id = 1): [7, 7, 7]
    //   Face: (0, 1, 2)
    private static readonly byte[] SampleDracoTriangle =
    {
        0x44, 0x52, 0x41, 0x43, 0x4F, 0x02, 0x02, 0x01, 0x01, 0x00, 0x00, 0x00, 0x03, 0x01, 0x01, 0x01,
        0x00, 0x00, 0x01, 0x07, 0xFF, 0x01, 0x11, 0x01, 0x01, 0x00, 0x02, 0xFF, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x01, 0x00, 0x09, 0x03, 0x00, 0x00, 0x00, 0x01, 0x04, 0x06, 0x01, 0x00, 0x01, 0x01, 0x00,
        0x00, 0x40, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x80, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x40, 0x01, 0x00, 0x07, 0x00, 0x00,
        0x00, 0x07, 0x00, 0x00, 0x00,
    };

    [Fact]
    public void GetCandidateLibraryPaths_prefers_assembly_directory_over_host_base_directory()
    {
        string root = Path.GetTempPath();
        string addinDir = Path.Combine(root, "KanizuRevitAddin");
        string assemblyLocation = Path.Combine(addinDir, "RevitGeoSuite.Core.Plateau.dll");
        string hostDir = Path.Combine(root, "AutodeskRevitHost");

        IReadOnlyList<string> candidates = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation,
            assemblyCodeBase: null,
            baseDirectory: hostDir,
            isWindows: true,
            isMacOs: false);

        Assert.Equal(2, candidates.Count);
        Assert.Equal(Path.Combine(addinDir, "draco_dec.dll"), candidates[0]);
        Assert.Equal(Path.Combine(hostDir, "draco_dec.dll"), candidates[1]);
    }

    [Fact]
    public void GetCandidateLibraryPaths_uses_platform_library_name_and_deduplicates()
    {
        string dir = Path.Combine(Path.GetTempPath(), "DracoDedupeDir");
        string assemblyLocation = Path.Combine(dir, "RevitGeoSuite.Core.Plateau.dll");
        string codeBaseUri = new Uri(assemblyLocation).AbsoluteUri;

        IReadOnlyList<string> linuxCandidates = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation,
            codeBaseUri,
            dir,
            isWindows: false,
            isMacOs: false);

        Assert.Single(linuxCandidates);
        Assert.Equal(Path.Combine(dir, "draco_dec.so"), linuxCandidates[0]);

        IReadOnlyList<string> macCandidates = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation,
            assemblyCodeBase: null,
            baseDirectory: null,
            isWindows: false,
            isMacOs: true);

        Assert.Single(macCandidates);
        Assert.Equal(Path.Combine(dir, "draco_dec.dylib"), macCandidates[0]);
    }

    [Fact]
    public void GetCandidateLibraryPaths_falls_back_to_codebase_when_assembly_location_is_empty()
    {
        string dir = Path.Combine(Path.GetTempPath(), "DracoCodeBaseDir");
        string assemblyPath = Path.Combine(dir, "RevitGeoSuite.Core.Plateau.dll");
        string codeBaseUri = new Uri(assemblyPath).AbsoluteUri;

        IReadOnlyList<string> candidates = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation: string.Empty,
            assemblyCodeBase: codeBaseUri,
            baseDirectory: null,
            isWindows: true,
            isMacOs: false);

        Assert.Single(candidates);
        Assert.Equal(Path.Combine(dir, "draco_dec.dll"), candidates[0]);
    }

    [Fact]
    public void GetCandidateLibraryPaths_handles_spaces_and_japanese_characters_in_assembly_location_and_codebase()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Kanizu Revit テスト フォルダ");
        string assemblyPath = Path.Combine(dir, "RevitGeoSuite.Core.Plateau.dll");
        string escapedCodeBaseUri = new Uri(assemblyPath).AbsoluteUri;
        string unescapedCodeBaseUri = Uri.UnescapeDataString(escapedCodeBaseUri);
        string expectedDllPath = Path.Combine(dir, "draco_dec.dll");

        IReadOnlyList<string> fromLocation = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation: assemblyPath,
            assemblyCodeBase: escapedCodeBaseUri,
            baseDirectory: null,
            isWindows: true,
            isMacOs: false);

        Assert.Single(fromLocation);
        Assert.Equal(expectedDllPath, fromLocation[0]);

        IReadOnlyList<string> fromEscapedCodeBase = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation: string.Empty,
            assemblyCodeBase: escapedCodeBaseUri,
            baseDirectory: null,
            isWindows: true,
            isMacOs: false);

        Assert.Single(fromEscapedCodeBase);
        Assert.Equal(expectedDllPath, fromEscapedCodeBase[0]);

        IReadOnlyList<string> fromUnescapedCodeBase = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
            assemblyLocation: string.Empty,
            assemblyCodeBase: unescapedCodeBaseUri,
            baseDirectory: null,
            isWindows: true,
            isMacOs: false);

        Assert.Single(fromUnescapedCodeBase);
        Assert.Equal(expectedDllPath, fromUnescapedCodeBase[0]);
    }

    [Fact]
    public void GetCandidateLibraryPaths_is_independent_of_current_working_directory()
    {
        string previousCwd = Environment.CurrentDirectory;
        string isolatedCwd = Path.Combine(Path.GetTempPath(), "kanizu-revit-cwd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedCwd);

        try
        {
            Environment.CurrentDirectory = isolatedCwd;

            string addinDir = Path.Combine(Path.GetTempPath(), "Autodesk Addins 2024", "Kanizu Revit");
            string assemblyPath = Path.Combine(addinDir, "RevitGeoSuite.Core.Plateau.dll");
            string hostDir = Path.Combine(Path.GetTempPath(), "Autodesk Revit Host");

            IReadOnlyList<string> candidates = NativeDracoMeshDecoder.GetCandidateLibraryPaths(
                assemblyLocation: assemblyPath,
                assemblyCodeBase: new Uri(assemblyPath).AbsoluteUri,
                baseDirectory: hostDir,
                isWindows: true,
                isMacOs: false);

            Assert.Equal(2, candidates.Count);
            Assert.Equal(Path.Combine(addinDir, "draco_dec.dll"), candidates[0]);
            Assert.Equal(Path.Combine(hostDir, "draco_dec.dll"), candidates[1]);
            Assert.DoesNotContain(candidates, path => path.StartsWith(isolatedCwd, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.CurrentDirectory = previousCwd;
            if (Directory.Exists(isolatedCwd))
            {
                Directory.Delete(isolatedCwd, recursive: true);
            }
        }
    }

    [Fact]
    public void Decode_rejects_empty_buffer()
    {
        NativeDracoMeshDecoder decoder = new NativeDracoMeshDecoder();

        Assert.Throws<InvalidDataException>(() =>
            decoder.Decode(ReadOnlySpan<byte>.Empty, new DracoMeshAttributes(0, -1, -1), Tiles3DLimits.MaxVerticesPerTile, Tiles3DLimits.MaxTrianglesPerTile));
    }

    [Fact]
    public void Native_draco_library_loads_reports_version_2_and_decodes_real_mesh_when_present_or_required()
    {
        bool requireNative = string.Equals(
            Environment.GetEnvironmentVariable("KANIZU_REQUIRE_DRACO_TESTS"),
            "1",
            StringComparison.Ordinal);

        string previousCwd = Environment.CurrentDirectory;
        string isolatedCwd = Path.Combine(Path.GetTempPath(), "kanizu-revit-host-cwd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedCwd);
        try
        {
            // Simulate Revit.exe running from an unrelated directory that contains no native DLLs.
            Environment.CurrentDirectory = isolatedCwd;
            Assert.False(File.Exists(Path.Combine(isolatedCwd, "draco_dec.dll")));

            if (!requireNative && !NativeDracoMeshDecoder.IsAvailable())
            {
                return;
            }

            Assert.True(NativeDracoMeshDecoder.IsAvailable(), "Expected native draco_dec library to be available.");
            Assert.True(NativeDracoMeshDecoder.TryGetApiVersion(out int version), "Expected draco_dec_version() to succeed.");
            Assert.Equal(2, version);

            NativeDracoMeshDecoder decoder = new NativeDracoMeshDecoder();
            DracoDecodedMesh mesh = decoder.Decode(SampleDracoTriangle, new DracoMeshAttributes(0, 1, -1), Tiles3DLimits.MaxVerticesPerTile, Tiles3DLimits.MaxTrianglesPerTile);

            Assert.Equal(3, mesh.VertexCount);
            Assert.Equal(1, mesh.TriangleCount);
            Assert.Equal(9, mesh.Positions.Length);
            Assert.Equal(3, mesh.Indices.Length);
            Assert.NotNull(mesh.BatchIds);
            Assert.Equal(3, mesh.BatchIds!.Length);
            Assert.All(mesh.BatchIds!, batchId => Assert.Equal(7u, batchId));

            Assert.True(ContainsVertex(mesh.Positions, 0f, 0f, 0f), "Expected vertex (0, 0, 0).");
            Assert.True(ContainsVertex(mesh.Positions, 3f, 0f, 0f), "Expected vertex (3, 0, 0).");
            Assert.True(ContainsVertex(mesh.Positions, 0f, 4f, 0f), "Expected vertex (0, 4, 0).");

            // Repeated calls exercise the cached native library handle cleanly.
            Assert.True(NativeDracoMeshDecoder.TryGetApiVersion(out int secondVersion));
            Assert.Equal(2, secondVersion);
            DracoDecodedMesh secondMesh = decoder.Decode(SampleDracoTriangle, new DracoMeshAttributes(0, 1, -1), Tiles3DLimits.MaxVerticesPerTile, Tiles3DLimits.MaxTrianglesPerTile);
            Assert.Equal(3, secondMesh.VertexCount);

            // The sample has 3 vertices and 1 triangle; the native decoder refuses a smaller budget.
            InvalidOperationException vertexBudget = Assert.Throws<InvalidOperationException>(() =>
                decoder.Decode(SampleDracoTriangle, new DracoMeshAttributes(0, 1, -1), maxVertexCount: 2, maxTriangleCount: 1));
            Assert.Contains("remaining budget", vertexBudget.Message);
            InvalidOperationException triangleBudget = Assert.Throws<InvalidOperationException>(() =>
                decoder.Decode(SampleDracoTriangle, new DracoMeshAttributes(0, 1, -1), maxVertexCount: 3, maxTriangleCount: 0));
            Assert.Contains("remaining budget", triangleBudget.Message);

            // Corrupt buffers must surface as InvalidDataException rather than crashing the host process.
            byte[] corrupt = { 0x00, 0x01, 0x02, 0x03, 0x04 };
            Assert.Throws<InvalidDataException>(() =>
                decoder.Decode(corrupt, new DracoMeshAttributes(0, -1, -1), Tiles3DLimits.MaxVerticesPerTile, Tiles3DLimits.MaxTrianglesPerTile));
        }
        finally
        {
            Environment.CurrentDirectory = previousCwd;
            if (Directory.Exists(isolatedCwd))
            {
                Directory.Delete(isolatedCwd, recursive: true);
            }
        }
    }

    private static bool ContainsVertex(float[] positions, float expectedX, float expectedY, float expectedZ)
    {
        for (int i = 0; i + 2 < positions.Length; i += 3)
        {
            if (Math.Abs(positions[i] - expectedX) < 1e-5f &&
                Math.Abs(positions[i + 1] - expectedY) < 1e-5f &&
                Math.Abs(positions[i + 2] - expectedZ) < 1e-5f)
            {
                return true;
            }
        }

        return false;
    }
}
