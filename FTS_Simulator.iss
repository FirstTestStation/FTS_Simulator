; FTS_Simulator - Windows installer script (Inno Setup)
; ============================================================================
; Requires Inno Setup 6: https://jrsoftware.org/isdl.php
; Build:  1) Set <Version> in the .csproj (single source of truth for the version)
;         2) dotnet publish -c Release -r win-x64 --self-contained false
;         3) open this file in Inno Setup (or: ISCC.exe FTS_Simulator.iss)
;
; Ships the framework-dependent publish output (SelfContained=false, per the
; csproj), so the target machine needs the .NET 9 Desktop Runtime - the
; installer checks for it below and offers to download it if missing.

#define MyAppName "FTS Simulator"
#define MyAppPublisher "FirstTestStation"
#define MyAppURL "https://firstteststation.github.io/FTS_Website/"
#define MyAppExeName "FTS_Simulator.exe"

; Folder produced by: dotnet publish -c Release -r win-x64 --self-contained false
; NOTE: with "-r win-x64" the output is often "...\net9.0-windows\win-x64\publish".
; Adjust this path to the folder that actually contains FTS_Simulator.exe.
#define PublishDir "bin\Release\net9.0-windows\publish"

; Version is read at compile time from the published exe, so it always matches
; the <Version> set in the .csproj (no second place to edit).
#define Major
#define Minor
#define Rev
#define Build
#expr ParseVersion(PublishDir + "\" + MyAppExeName, Major, Minor, Rev, Build)
#define MyAppVersion Str(Major) + "." + Str(Minor) + "." + Str(Rev)

[Setup]
; Generated once for this app - never change it, later installers use it to
; recognize/upgrade a previous install rather than install side by side.
AppId={{168F3C55-1C84-4CDF-A00F-A23442DF8579}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={autopf}\FTS_Simulator
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Per-machine by default (Program Files, needs admin); switch to "auto" or
; comment out to let the user pick per-user (no admin needed) at install time.
PrivilegesRequired=admin
OutputDir=Installer
OutputBaseFilename=FTS_Simulator_Setup_{#MyAppVersion}
SetupIconFile=Themes\FtsSimulator.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Dirs]
; The simulator rewrites SimulationSetup.xml in the install folder (instrument
; switching) and writes session logs, so normal users need modify rights.
; Program Files only grants Users read/execute by default.
Name: "{app}"; Permissions: users-modify
Name: "{app}\Logs"; Permissions: users-modify

[Files]
; Everything dotnet publish produced: exe, dll, .deps.json, .runtimeconfig.json,
; third-party assemblies, the Tutorial folder, and the data folders (Instruments\,
; DutProfiles\, DutProfiles\DevicesTypes\, SignalMap.xml) since they were published
; alongside the app via the CopyToOutputDirectory/CopyToPublishDirectory rules in the csproj.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Log files are created after install, so the uninstaller does not know them.
Type: filesandordirs; Name: "{app}\Logs"

[Code]
// .NET 9 Desktop Runtime check - the installer only carries the app itself
// (SelfContained=false), so warn up front rather than let the app crash
// silently on first launch with no runtime installed.
function IsDotNet9DesktopInstalled: Boolean;
var
  ResultCode: Integer;
  TmpFile: String;
  Output: AnsiString;
begin
  Result := False;
  TmpFile := ExpandConstant('{tmp}\dotnetcheck.txt');
  if Exec(ExpandConstant('{cmd}'), '/C dotnet --list-runtimes > "' + TmpFile + '" 2>&1',
          '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    if LoadStringFromFile(TmpFile, Output) then
      if Pos('Microsoft.WindowsDesktop.App 9.', String(Output)) > 0 then
        Result := True;
  end;
  DeleteFile(TmpFile);
end;

function InitializeSetup: Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  if not IsDotNet9DesktopInstalled then
  begin
    if MsgBox('The .NET 9 Desktop Runtime was not found on this computer.' + #13#10 +
               '{#MyAppName} needs it to run.' + #13#10#13#10 +
               'Open the download page now?', mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/9.0/runtime?os=windows&arch=x64', '', '', SW_SHOW, ewNoWait, ResultCode);
    // Setup still proceeds either way: the person may install the runtime
    // afterwards, or already has a newer compatible one this simple text
    // check didn't recognize.
  end;
end;
