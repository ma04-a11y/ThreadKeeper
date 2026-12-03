; Thread Keeper installer (Inno Setup 6).
; Easiest: powershell -ExecutionPolicy Bypass -File installer\build.ps1 (builds the app and this).
; By hand: build the app first, then the installer:
;   dotnet publish -p:PublishProfile=Standalone
;   & "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\ThreadKeeper.iss
; Output: publish\ThreadKeeper-Setup-<version>.exe

#ifndef AppExe
  #define AppExe AddBackslash(SourcePath) + "..\publish\ThreadKeeper.exe"
#endif
#if !FileExists(AppExe)
  #error publish\ThreadKeeper.exe not found: run "dotnet publish -p:PublishProfile=Standalone" first
#endif
#define AppVersion GetStringFileInfo(AppExe, "ProductVersion")
#define AppName "Thread Keeper"

[Setup]
; Keep this AppId forever: it's how new versions find and replace the installed one.
AppId={{F2706F76-1A00-425D-AE47-95E977A1D82D}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
VersionInfoVersion={#GetVersionNumbersString(AppExe)}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup

; Installs for the current user (no admin prompt) into %LOCALAPPDATA%\Programs;
; the first page also offers "Install for all users", which asks for admin.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

; Upgrades: closes a running Thread Keeper before replacing it.
CloseApplications=yes
RestartApplications=no

OutputDir=..\publish
OutputBaseFilename=ThreadKeeper-Setup-{#AppVersion}
SetupIconFile=..\app.ico
UninstallDisplayIcon={app}\ThreadKeeper.exe
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\ThreadKeeper.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\ThreadKeeper.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ThreadKeeper.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; Uninstalling removes only the program. Saved threads (Documents\4chan Threads, or wherever
; the library was moved) and settings (%APPDATA%\ThreadKeeper) are left alone.

[Code]
const
  WebView2Key = 'Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2Page = 'https://developer.microsoft.com/microsoft-edge/webview2/';

function HasVersion(Root: Integer; SubKey: String): Boolean;
var
  V: String;
begin
  Result := RegQueryStringValue(Root, SubKey, 'pv', V) and (V <> '') and (V <> '0.0.0.0');
end;

{ The WebView2 Runtime shows the threads. It ships with Windows 11 and current Windows 10,
  so this only warns; the app itself also explains what to do if it's missing. }
function WebView2Installed: Boolean;
begin
  Result := HasVersion(HKLM32, 'SOFTWARE\' + WebView2Key) or
            HasVersion(HKLM64, 'SOFTWARE\' + WebView2Key) or
            HasVersion(HKCU, 'Software\' + WebView2Key);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and not WebView2Installed then
    if SuppressibleMsgBox('Thread Keeper shows threads with the Microsoft Edge WebView2 Runtime, ' +
         'which isn''t installed on this PC.' + #13#10#13#10 +
         'Open Microsoft''s download page now? (Choose "Evergreen Bootstrapper".)',
         mbConfirmation, MB_YESNO, IDNO) = IDYES then
      ShellExecAsOriginalUser('open', WebView2Page, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;
