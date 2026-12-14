; ============================================================================
;  Pitwall - installer script (Inno Setup 6)
;  Green Delta Systems
;
;  Build with installer\build-installer.bat (publishes the app first).
;  Read installer\README.md before shipping, especially the AppId note.
; ============================================================================

#define AppName        "Pitwall"
#define AppExeName     "Pitwall.exe"
#define AppVersion     "1.1.0"
#define AppPublisher   "Green Delta Systems"
#define AppURL         "https://greendeltasystems.com/suite/pitwall"
#define PublishDir     "..\publish"
#define AssetsDir      "..\src\Pitwall.App\Assets"

[Setup]
; ---------------------------------------------------------------------------
; AppId is how Windows recognises an upgrade. It MUST stay the same for every
; release, or a new version installs beside the old one instead of replacing it.
; ---------------------------------------------------------------------------
AppId={{8FDC6F11-9A66-43AF-9879-964987ED2517}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL=https://greendeltasystems.com/support
AppUpdatesURL={#AppURL}

; Per-user install by default (%LocalAppData%\Programs, no UAC prompt); the
; first dialog offers an all-users install instead.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

; iRacing is 64-bit only.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

OutputDir=output
; Unversioned on purpose: the website links to GitHub's
; ".../releases/latest/download/Pitwall-Setup.exe", which needs the same name every release.
OutputBaseFilename=Pitwall-Setup
SetupIconFile={#AssetsDir}\pitwall.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}

Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

; Detects a running copy and offers to close it instead of failing with "file in use".
; (That covers installing over a running Pitwall. Uninstalling one is refused in [Code] below.)
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"

[InstallDelete]
; Remove the obsolete paid agreement left by earlier releases during an upgrade.
Type: files; Name: "{app}\EULA.txt"

[Files]
Source: "..\SOURCE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
const
  // Pitwall holds these while it runs (App.RunningMutexName in App.xaml.cs; the Global one is for
  // a copy running in another Windows session). A test keeps the two files in step.
  RunningMutexes = 'GreenDeltaSystems.Pitwall.Running,Global\GreenDeltaSystems.Pitwall.Running';
  // Keep the legacy cache for users who downgrade to a paid build.
  LegacyActivationFile = 'license.dat';

// ---------------------------------------------------------------------------
// Uninstall: not while Pitwall is running. Its files would be left behind in use,
// and on closing it would write its settings back after they had been removed.
// Unattended (/SUPPRESSMSGBOXES), the uninstall is cancelled rather than forced.
// ---------------------------------------------------------------------------
function InitializeUninstall(): Boolean;
begin
  Result := True;
  while CheckForMutexes(RunningMutexes) do
  begin
    if SuppressibleMsgBox('Pitwall is still running.' + #13#10#13#10 +
                          'Close Pitwall, then click OK to carry on uninstalling it.',
                          mbError, MB_OKCANCEL, IDCANCEL) <> IDOK then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

// ---------------------------------------------------------------------------
// Preserve the old cache without reading it, even when the user removes their laps.
procedure DeleteDataButKeepLegacyActivation(const DataDir: String);
var
  FindRec: TFindRec;
  Path: String;
begin
  if FindFirst(DataDir + '\*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') and
           (CompareText(FindRec.Name, LegacyActivationFile) <> 0) then
        begin
          Path := DataDir + '\' + FindRec.Name;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            DelTree(Path, True, True, True)
          else
            DeleteFile(Path);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
  RemoveDir(DataDir);
end;

// ---------------------------------------------------------------------------
// Uninstall: offer to delete the user's data, defaulting to KEEP.
// %LocalAppData%\GreenDelta\Pitwall holds every recorded lap, settings, and logs.
// Losing laps to an uninstall/reinstall would be awful.
// (A data folder the user moved elsewhere in Settings is never touched.)
// ---------------------------------------------------------------------------
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\GreenDelta\Pitwall');
    if DirExists(DataDir) then
    begin
      if SuppressibleMsgBox('Also delete your Pitwall data?' + #13#10#13#10 +
                'This permanently deletes your recorded sessions and laps, settings, and logs from:' + #13#10 +
                DataDir + #13#10#13#10 +
                'Choose No to keep them for a future reinstall.',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
        DeleteDataButKeepLegacyActivation(DataDir);
    end;
  end;
end;
