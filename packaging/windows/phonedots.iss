; Makes the Windows installer. Run through package.py, which passes Version, Source and Out.
[Setup]
AppId={{6E0B6C1B-1F0A-4C5D-9E57-2D5C1C0A7D11}
AppName=PhoneDots
AppVersion={#Version}
AppVerName=PhoneDots {#Version}
AppPublisher=Gr33nOps
AppPublisherURL=https://github.com/Gr33nOps/PhoneDots
AppSupportURL=https://github.com/Gr33nOps/PhoneDots/issues
VersionInfoVersion={#Version}
DefaultDirName={autopf}\PhoneDots
DefaultGroupName=PhoneDots
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
WizardStyle=modern
SetupIconFile=..\..\app\phonedots.ico
UninstallDisplayIcon={app}\PhoneDots.exe
LicenseFile=..\..\LICENSE
OutputDir={#Out}
OutputBaseFilename=PhoneDots-{#Version}-windows-x64-setup
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=force

[Tasks]
Name: desktop; Description: "Desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

; Voice files of version 1.0, 260 MB that nothing uses any more
[InstallDelete]
Type: files; Name: "{app}\DirectML.dll"
Type: files; Name: "{app}\voices\content.onnx"
Type: files; Name: "{app}\voices\voice.onnx"
Type: files; Name: "{app}\voices\pitch.onnx"
Type: files; Name: "{app}\licenses\*.txt"

[Icons]
Name: "{autoprograms}\PhoneDots"; Filename: "{app}\PhoneDots.exe"
Name: "{autodesktop}\PhoneDots"; Filename: "{app}\PhoneDots.exe"; Tasks: desktop

[Run]
Filename: "https://vb-audio.com/Cable/"; Description: "Get VB-Cable, which the mic needs"; Flags: postinstall shellexec skipifsilent; Check: NeedsCable
Filename: "{app}\PhoneDots.exe"; Description: "Open PhoneDots"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{app}\PhoneDots.exe"; Parameters: "--quit"; RunOnceId: "Quit"
Filename: "{app}\scrcpy\adb.exe"; Parameters: "kill-server"; Flags: runhidden; RunOnceId: "Adb"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "PhoneDots"; ValueType: none; Flags: dontcreatekey uninsdeletevalue

[Code]
function NeedsCable: Boolean;
begin
  Result := not RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\VBAudioVACMME');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Code: Integer;
begin
  if FileExists(ExpandConstant('{app}\PhoneDots.exe')) then
    Exec(ExpandConstant('{app}\PhoneDots.exe'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;
