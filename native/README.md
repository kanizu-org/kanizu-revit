# Building `draco_dec.dll` for PLATEAU online import

The Revit add-in's PLATEAU online import path consumes 3D Tiles whose meshes are
compressed with `KHR_draco_mesh_compression`. Decoding requires Google's Draco
C++ library plus the small C wrapper in [`draco_c_api.cpp`](./draco_c_api.cpp).
The wrapper exports a stable C ABI that matches the P/Invoke contract in
[`NativeDracoMeshDecoder.cs`](../src/RevitGeoSuite.Core.Plateau/Tiles3D/NativeDracoMeshDecoder.cs).

Release and `dev-latest` installers built by GitHub Actions automatically build
and bundle `draco_dec.dll` next to the add-in assemblies so PLATEAU 3D Tiles
online import works out of the box.

## Build prerequisites

- Windows 10/11 x64
- Visual Studio 2022 (or Build Tools) with the C++ workload
- CMake 3.16+
- PowerShell 5.1+ or PowerShell 7 (`pwsh`)

## Recommended build (pinned Google Draco release)

Run [`build-draco.ps1`](./build-draco.ps1) from the repository root. It downloads
the pinned Google Draco `1.5.9` release archive, verifies its SHA-256 checksum,
builds `draco_dec.dll` (x64, static MSVC runtime `/MT` with zero external
`vcruntime140`/`msvcp140` DLL dependencies), and verifies the PE import table:

```powershell
# Builds native\build\Release\draco_dec.dll (picked up automatically by `dotnet build`)
pwsh ./native/build-draco.ps1

# Or copy directly into a Revit deploy folder as well:
pwsh ./native/build-draco.ps1 -OutputPath ./bin/Deploy/2024/draco_dec.dll

# To reuse an existing local Google Draco checkout/archive instead of downloading:
pwsh ./native/build-draco.ps1 -DracoRoot C:\src\draco-1.5.9
```

When `native\build\Release\draco_dec.dll` is present, building the .NET solution
(`RevitGeoSuite.Core.Plateau.csproj`) automatically copies it into
`bin\Deploy\<RevitYear>\draco_dec.dll`, and `install\build-release.ps1` /
`install\build-installer.ps1` bundle it into the installed add-in folder.

## Manual CMake steps

```powershell
# 1. Download and extract Google Draco 1.5.9 (SHA-256 verified by build-draco.ps1).
# 2. Configure + build the wrapper with static MSVC runtime (/MT).
cd native
cmake -S . -B build -A x64 -DDRACO_ROOT=C:\src\draco-1.5.9
cmake --build build --config Release --target draco_dec --parallel

# 3. Copy the DLL next to the add-in.
copy build\Release\draco_dec.dll ..\bin\Deploy\2024\draco_dec.dll
```

After the DLL is in `bin\Deploy\<RevitYear>\`, restart Revit. The Import PLATEAU Online
command auto-detects the DLL via `NativeDracoMeshDecoder.IsAvailable()`, which resolves
`draco_dec.dll` directly from the add-in's assembly directory on both Revit 2024
(.NET Framework 4.8) and Revit 2027 (.NET 10).

## ABI summary

```c
int32_t draco_dec_version();           // returns 1 for v1 of this wrapper

int32_t draco_dec_decode_mesh(
    const void* buffer, int32_t buffer_size,
    int32_t position_attribute_id,
    int32_t batch_id_attribute_id,     // -1 if absent
    int32_t normal_attribute_id,       // -1 to skip; currently ignored
    int32_t* out_vertex_count,
    int32_t* out_index_count,
    float**  out_positions,            // [x,y,z,...]; free with draco_dec_free_mesh_buffers
    uint32_t** out_batch_ids,          // NULL if batch_id_attribute_id < 0
    uint32_t** out_indices);

void draco_dec_free_mesh_buffers(float* positions, uint32_t* batch_ids, uint32_t* indices);
```

Status codes: `0` = success; negative values indicate decode failure. See
`draco_c_api.cpp` for details.

## Third-party attribution

`draco_dec.dll` statically links [Google Draco](https://github.com/google/draco)
(version `1.5.9`), Copyright The Draco Authors, licensed under the
[Apache License, Version 2.0](https://www.apache.org/licenses/LICENSE-2.0).
The complete upstream license text is stored in [`DRACO-LICENSE.txt`](./DRACO-LICENSE.txt)
and staged/packaged alongside `draco_dec.dll` in every installer.
