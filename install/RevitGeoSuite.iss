; Kanizu Revit installer definition (Inno Setup 6)
;
; Build with:
;   ISCC.exe /DMyAppVersion=0.1.0 /DRevitYear=2024 /DDistDir="C:\path\to\install\dist" /DOutputDir="C:\path\to\install\output" install\RevitGeoSuite.iss

#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif

#ifndef DistDir
  #define DistDir "dist"
#endif
#ifndef OutputDir
  #define OutputDir "output"
#endif

#ifndef RevitYear
  #define RevitYear "2024"
#endif

; Point releases that switched runtimes (2025.5 / 2026.5 on .NET 10) install into the host major
; year's Revit directory and Addins\<RevitMajorYear> folder while keeping RevitYear distinct for
; payload verification (RevitYear.txt) and installer naming.
#if Pos(".", RevitYear) > 0
  #define RevitMajorYear Copy(RevitYear, 1, Pos(".", RevitYear) - 1)
#else
  #define RevitMajorYear RevitYear
#endif

; Upgrades: Setup never compares AppVersion, so any version, including 0.1.x over 1.7.0, replaces the
; install with the same AppId. [InstallDelete] clears {app} and every legacy .addin first, and
; ignoreversion makes [Files] overwrite DLLs whose file version is higher than the new one.

#define AppName "Kanizu Revit"
#define AppPublisher "Kanizu"
; Keep the legacy AppId per major year so upgrading 2025 -> 2025.5 or from RevitGeoSuite replaces
; the Windows Installed Apps entry cleanly.
#define AppId "RevitGeoSuite.Revit" + RevitMajorYear
; Same rule as install\RevitAddinPaths.ps1: Revit 2026 and earlier read machine-wide add-ins from
; ProgramData; Revit 2027 and later read them from Program Files only. StaleAddinsRoot is the folder
; this year does not read, cleared in case an earlier install put a copy there.
#if Int(RevitMajorYear) >= 2027
  #define AddinsRoot "{commonpf64}\Autodesk\Revit\Addins\" + RevitMajorYear
  #define StaleAddinsRoot "{commonappdata}\Autodesk\Revit\Addins\" + RevitMajorYear
#else
  #define AddinsRoot "{commonappdata}\Autodesk\Revit\Addins\" + RevitMajorYear
  #define StaleAddinsRoot "{commonpf64}\Autodesk\Revit\Addins\" + RevitMajorYear
#endif
#define InstallSubDir "KanizuRevit"

; Refuse to compile an installer from a dist folder staged for a different Revit year.
#define DistRevitYearFile AddBackslash(DistDir) + "RevitYear.txt"
#define YearFileHandle FileOpen(DistRevitYearFile)
#if !YearFileHandle
  #error Missing RevitYear.txt in DistDir. Run build-release.ps1 -RevitYear <year> first.
#endif
#define DistRevitYear Trim(FileRead(YearFileHandle))
#expr FileClose(YearFileHandle)
#if DistRevitYear != RevitYear
  #error DistDir payload RevitYear.txt does not match RevitYear. Rebuild and run build-release.ps1 for the requested Revit year.
#endif

; CI and release installers pass /DRequireDraco=1 so an installer can never silently ship without draco_dec.dll and its Apache-2.0 license.
#ifdef RequireDraco
  #if !FileExists(AddBackslash(DistDir) + "draco_dec.dll")
    #error Missing draco_dec.dll in DistDir. Build native/draco_dec.dll with native/build-draco.ps1 and stage it first.
  #endif
  #if !FileExists(AddBackslash(DistDir) + "DRACO-LICENSE.txt")
    #error Missing DRACO-LICENSE.txt in DistDir. Stage native/DRACO-LICENSE.txt via build-release.ps1 first.
  #endif
#endif

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#MyAppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={#AddinsRoot}\{#InstallSubDir}
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName} for Revit {#RevitYear}
UninstallDisplayIcon={app}\RevitGeoSuite.Shell.dll
OutputDir={#OutputDir}
OutputBaseFilename=KanizuRevit-Setup-{#RevitYear}-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[InstallDelete]
Type: filesandordirs; Name: "{app}"
; Cleanly remove any legacy RevitGeoSuite install so both add-ins can never load side-by-side.
Type: files; Name: "{#AddinsRoot}\RevitGeoSuite.addin"
Type: filesandordirs; Name: "{#AddinsRoot}\RevitGeoSuite"
Type: files; Name: "{userappdata}\Autodesk\Revit\Addins\{#RevitMajorYear}\RevitGeoSuite.addin"
Type: files; Name: "{#StaleAddinsRoot}\KanizuRevit.addin"
Type: filesandordirs; Name: "{#StaleAddinsRoot}\KanizuRevit"
Type: files; Name: "{#StaleAddinsRoot}\RevitGeoSuite.addin"
Type: filesandordirs; Name: "{#StaleAddinsRoot}\RevitGeoSuite"

[Files]
Source: "{#DistDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "KanizuRevit.addin,RevitGeoSuite.addin"
Source: "{#DistDir}\KanizuRevit.addin"; DestDir: "{#AddinsRoot}"; Flags: ignoreversion

[Code]
function InitializeSetup(): Boolean;
begin
  Result := True;
  // A /SILENT or /VERYSILENT install has no one to answer the question: install anyway.
  if not WizardSilent() and not FileExists(ExpandConstant('{pf}\Autodesk\Revit {#RevitMajorYear}\Revit.exe')) then
  begin
    if MsgBox(
      'Autodesk Revit {#RevitMajorYear} was not detected on this machine.'#13#10#13#10 +
      'Install anyway?',
      mbConfirmation,
      MB_YESNO) = IDNO then
    begin
      Result := False;
    end;
  end;
end;
