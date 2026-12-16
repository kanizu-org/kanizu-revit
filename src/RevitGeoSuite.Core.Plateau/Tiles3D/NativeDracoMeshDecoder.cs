using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace RevitGeoSuite.Core.Plateau.Tiles3D;

/// <summary>
/// P/Invoke shim against draco_dec.dll (a small C wrapper around Google's Draco library).
/// See native/draco_c_api.cpp + native/CMakeLists.txt for the source of the matching DLL.
/// </summary>
public sealed class NativeDracoMeshDecoder : IDracoMeshDecoder
{
    private const string DllName = "draco_dec";

    // draco_dec_decode_mesh takes caller vertex and face budgets from API version 2.
    internal const int RequiredApiVersion = 2;
    private const int StatusOverBudget = -10;
    private static readonly object NativeLoadLock = new object();
    private static IntPtr cachedLibraryHandle;

#if NETFRAMEWORK
    private const uint LoadWithAlteredSearchPath = 0x00000008;
#else
    static NativeDracoMeshDecoder()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(NativeDracoMeshDecoder).Assembly, ResolveNativeLibrary);
        }
        catch (InvalidOperationException)
        {
            // A DllImportResolver was already registered for this assembly.
        }
    }
#endif

    public static bool IsAvailable()
    {
        return TryGetApiVersion(out int version) && version == RequiredApiVersion;
    }

    internal static bool TryGetApiVersion(out int version)
    {
        try
        {
            EnsureNativeLibraryLoaded();
            version = draco_dec_version();
            return true;
        }
        catch (DllNotFoundException)
        {
            version = 0;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            version = 0;
            return false;
        }
        catch (BadImageFormatException)
        {
            version = 0;
            return false;
        }
    }

    internal static IReadOnlyList<string> GetCandidateLibraryPaths(
        string? assemblyLocation,
        string? assemblyCodeBase,
        string? baseDirectory,
        bool isWindows,
        bool isMacOs)
    {
        string fileName = isWindows
            ? "draco_dec.dll"
            : (isMacOs ? "draco_dec.dylib" : "draco_dec.so");

        List<string> candidates = new List<string>(3);
        StringComparer pathComparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string> seen = new HashSet<string>(pathComparer);

        void TryAddDirectory(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            string candidate = Path.Combine(directory!.Trim(), fileName);
            if (seen.Add(candidate))
            {
                candidates.Add(candidate);
            }
        }

        if (!string.IsNullOrWhiteSpace(assemblyLocation))
        {
            TryAddDirectory(Path.GetDirectoryName(assemblyLocation!));
        }

        if (!string.IsNullOrWhiteSpace(assemblyCodeBase))
        {
            try
            {
                Uri uri = new Uri(assemblyCodeBase!);
                if (uri.IsFile)
                {
                    TryAddDirectory(Path.GetDirectoryName(uri.LocalPath));
                }
            }
            catch (UriFormatException)
            {
                // Ignore non-URI or malformed codebase strings.
            }
        }

        TryAddDirectory(baseDirectory);
        return candidates;
    }

    private static IReadOnlyList<string> GetCurrentCandidateLibraryPaths()
    {
        Assembly assembly = typeof(NativeDracoMeshDecoder).Assembly;
        string? location = assembly.Location;
        string? codeBase = null;
#if NETFRAMEWORK
        codeBase = assembly.CodeBase;
        bool isWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        bool isMacOs = Environment.OSVersion.Platform == PlatformID.MacOSX;
#else
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        bool isMacOs = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
#endif
        return GetCandidateLibraryPaths(location, codeBase, AppContext.BaseDirectory, isWindows, isMacOs);
    }

    private static void EnsureNativeLibraryLoaded()
    {
#if NETFRAMEWORK
        if (Volatile.Read(ref cachedLibraryHandle) != IntPtr.Zero)
        {
            return;
        }

        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
        {
            return;
        }

        lock (NativeLoadLock)
        {
            if (Volatile.Read(ref cachedLibraryHandle) != IntPtr.Zero)
            {
                return;
            }

            // Inside Revit 2024 (.NET Framework 4.8), the host executable is Revit.exe rather than
            // the add-in deploy folder, so default [DllImport] does not search next to the add-in
            // assemblies. Pre-loading draco_dec.dll by full path registers it in the process so
            // subsequent P/Invoke calls bind directly to the bundled DLL.
            IReadOnlyList<string> candidates = GetCurrentCandidateLibraryPaths();
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (!File.Exists(candidate))
                {
                    continue;
                }

                IntPtr handle = LoadLibraryEx(candidate, IntPtr.Zero, LoadWithAlteredSearchPath);
                if (handle != IntPtr.Zero)
                {
                    Volatile.Write(ref cachedLibraryHandle, handle);
                    return;
                }
            }
        }
#endif
    }

#if !NETFRAMEWORK
    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        IntPtr cached = Volatile.Read(ref cachedLibraryHandle);
        if (cached != IntPtr.Zero)
        {
            return cached;
        }

        lock (NativeLoadLock)
        {
            cached = Volatile.Read(ref cachedLibraryHandle);
            if (cached != IntPtr.Zero)
            {
                return cached;
            }

            // Inside Revit 2025-2027 (.NET 8 / .NET 10), probe the add-in assembly directory first so
            // draco_dec.dll resolves reliably regardless of Revit.exe's base directory or ALC deps.json.
            // Cache the loaded handle so CoreCLR's per-entry-point resolver invocations never acquire
            // duplicate native library references.
            IReadOnlyList<string> candidates = GetCurrentCandidateLibraryPaths();
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                {
                    Volatile.Write(ref cachedLibraryHandle, handle);
                    return handle;
                }
            }

            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out IntPtr fallbackHandle))
            {
                Volatile.Write(ref cachedLibraryHandle, fallbackHandle);
                return fallbackHandle;
            }

            return IntPtr.Zero;
        }
    }
#endif

    public DracoDecodedMesh Decode(ReadOnlySpan<byte> dracoBuffer, DracoMeshAttributes attributes, int maxVertexCount, int maxTriangleCount)
    {
        if (dracoBuffer.IsEmpty) throw new InvalidDataException("Draco buffer is empty.");
        if (maxVertexCount < 0) throw new ArgumentOutOfRangeException(nameof(maxVertexCount));
        if (maxTriangleCount < 0) throw new ArgumentOutOfRangeException(nameof(maxTriangleCount));

        EnsureNativeLibraryLoaded();

        // An older DLL ignores the budget arguments, so it must not be called.
        int apiVersion = draco_dec_version();
        if (apiVersion != RequiredApiVersion)
        {
            throw new DracoDecoderUnavailableException(
                $"draco_dec.dll reports API version {apiVersion}; this add-in needs version {RequiredApiVersion}. " +
                "Rebuild draco_dec.dll from native/ (see native/README.md) and restart Revit.");
        }

        IntPtr positionsPtr = IntPtr.Zero;
        IntPtr batchIdsPtr = IntPtr.Zero;
        IntPtr indicesPtr = IntPtr.Zero;
        int vertexCount = 0;
        int indexCount = 0;

        unsafe
        {
            fixed (byte* bufferPtr = dracoBuffer)
            {
                int status = draco_dec_decode_mesh(
                    (IntPtr)bufferPtr,
                    dracoBuffer.Length,
                    attributes.PositionAttributeId,
                    attributes.BatchIdAttributeId,
                    attributes.NormalAttributeId,
                    maxVertexCount,
                    maxTriangleCount,
                    out vertexCount,
                    out indexCount,
                    out positionsPtr,
                    out batchIdsPtr,
                    out indicesPtr);

                if (status == StatusOverBudget)
                {
                    throw new InvalidOperationException(
                        $"Draco mesh does not fit this tile's remaining budget of {maxVertexCount} vertices and {maxTriangleCount} triangles.");
                }

                if (status != 0)
                {
                    throw new InvalidDataException($"Draco decode failed (status={status}). Mesh may be malformed.");
                }
            }
        }

        try
        {
            // The native counts size every managed copy below, so check them against the budget first.
            if (vertexCount < 0 || vertexCount > maxVertexCount)
            {
                throw new InvalidDataException($"Draco mesh reports {vertexCount} vertices; at most {maxVertexCount} fit this tile.");
            }

            if (indexCount < 0 || indexCount % 3 != 0 || indexCount / 3 > maxTriangleCount)
            {
                throw new InvalidDataException($"Draco mesh reports {indexCount} indices; at most {maxTriangleCount} triangles fit this tile.");
            }

            float[] positions = new float[vertexCount * 3];
            Marshal.Copy(positionsPtr, positions, 0, positions.Length);

            uint[]? batchIds = null;
            if (attributes.HasBatchIds && batchIdsPtr != IntPtr.Zero)
            {
                int[] temp = new int[vertexCount];
                Marshal.Copy(batchIdsPtr, temp, 0, temp.Length);
                batchIds = new uint[vertexCount];
                Buffer.BlockCopy(temp, 0, batchIds, 0, vertexCount * sizeof(uint));
            }

            int[] tempIndices = new int[indexCount];
            Marshal.Copy(indicesPtr, tempIndices, 0, indexCount);
            uint[] indices = new uint[indexCount];
            Buffer.BlockCopy(tempIndices, 0, indices, 0, indexCount * sizeof(uint));

            return new DracoDecodedMesh(positions, batchIds, indices);
        }
        finally
        {
            draco_dec_free_mesh_buffers(positionsPtr, batchIdsPtr, indicesPtr);
        }
    }

#if NETFRAMEWORK
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);
#endif

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int draco_dec_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int draco_dec_decode_mesh(
        IntPtr buffer,
        int bufferSize,
        int positionAttributeId,
        int batchIdAttributeId,
        int normalAttributeId,
        int maxVertexCount,
        int maxFaceCount,
        out int vertexCount,
        out int indexCount,
        out IntPtr positions,
        out IntPtr batchIds,
        out IntPtr indices);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void draco_dec_free_mesh_buffers(
        IntPtr positions,
        IntPtr batchIds,
        IntPtr indices);
}
