; Inno Setup 6 script for TeamsFast. Build with tools/make-setup.ps1 (passes SourceDir, AppVersion, OutputDir).
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #error SourceDir must be passed with /DSourceDir=<publish output>
#endif
#ifndef OutputDir
  #define OutputDir "..\..\artifacts\installer"
#endif
#ifndef IconFile
  #define IconFile "..\..\assets\app.ico"
#endif

[Setup]
; Fixed forever: changing it makes upgrades install side by side.
AppId={{3BA0A6DF-FA5B-4252-998F-C8CF68176F05}
AppName=TeamsFast
AppVersion={#AppVersion}
AppPublisher=TeamsFast
DefaultDirName={localappdata}\Programs\TeamsFast
DefaultGroupName=TeamsFast
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\TeamsFast.exe
UninstallDisplayName=TeamsFast
OutputDir={#OutputDir}
OutputBaseFilename=TeamsFast-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; The single-instance mutex of the app (App.xaml.cs); Setup asks to close the running app.
AppMutex=Local\TeamsFast.Desktop.SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
; Never ship a filled-in .env (user config); the template is fine. Debug symbols are not needed.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: ".env,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\TeamsFast"; Filename: "{app}\TeamsFast.exe"
Name: "{autodesktop}\TeamsFast"; Filename: "{app}\TeamsFast.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\TeamsFast.exe"; Description: "Launch TeamsFast"; Flags: nowait postinstall skipifsilent

; User data (%LOCALAPPDATA%\TeamsFast cache and logs, %APPDATA%\TeamsFast\.env) is intentionally left on uninstall.
; The app config is embedded in TeamsFast.exe at build time (publish.ps1 -ConfigFile); a .env is only an optional override.

[Code]
function DesktopRuntimeInstalled: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  FindRec: TFindRec;
begin
  Result := False;
  if RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Copy(Names[I], 1, 3) = '10.' then
      begin
        Result := True;
        Exit;
      end;
  if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec) then
  begin
    Result := True;
    FindClose(FindRec);
  end;
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if not DesktopRuntimeInstalled then
    Result := MsgBox('The .NET 10 Windows Desktop Runtime (x64) was not found. TeamsFast will not start without it.' + #13#10#13#10 +
      'Download it from https://dotnet.microsoft.com/download/dotnet/10.0' + #13#10#13#10 +
      'Continue installing anyway?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;
