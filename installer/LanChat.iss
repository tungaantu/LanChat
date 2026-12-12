; Inno Setup 6 script for LanChat. Built by build/release.ps1 (or: ISCC /DAppVersion=1.3.0 /DSourceDir=..\dist\LanChat LanChat.iss)
; Plain, transparent installer: no bundled offers, no services, no drivers. Per-user install by default (no admin needed);
; an administrator install additionally adds a Windows Firewall rule limited to Private/Domain networks.

#ifndef AppVersion
  #define AppVersion "1.3.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\LanChat"
#endif

[Setup]
AppId={{6F1C2B7A-4D0E-4B8F-9C6A-2E5D7F3A9B11}
AppName=LanChat
AppVersion={#AppVersion}
AppVerName=LanChat {#AppVersion}
AppPublisher=Antu Tunga
AppPublisherURL=https://github.com/tungaantu
AppSupportURL=https://github.com/tungaantu/LanChat/issues
AppUpdatesURL=https://github.com/tungaantu/LanChat/releases
AppCopyright=Copyright (c) 2026 Antu Tunga
AppComments=Serverless, end-to-end encrypted messenger for local networks
VersionInfoVersion={#AppVersion}
VersionInfoDescription=LanChat Setup
VersionInfoProductName=LanChat Messenger
DefaultDirName={autopf}\LanChat
DefaultGroupName=LanChat
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputBaseFilename=LanChat-Setup-{#AppVersion}
SetupIconFile=..\src\LanChat.App\Assets\lanchat.ico
UninstallDisplayIcon={app}\LanChat.exe
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start LanChat when I sign in (recommended, so messages arrive while you work)"; GroupDescription: "Startup:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\LanChat"; Filename: "{app}\LanChat.exe"
Name: "{autodesktop}\LanChat"; Filename: "{app}\LanChat.exe"; Tasks: desktopicon

[Registry]
; Visible, per-user Run entry (same one the in-app "Start LanChat when I sign in" switch manages).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LanChat"; \
  ValueData: """{app}\LanChat.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Firewall: allow inbound for LanChat only, only on Private and Domain networks (never Public Wi-Fi). Admin installs only.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""LanChat"" dir=in action=allow program=""{app}\LanChat.exe"" enable=yes profile=private,domain"; \
  Flags: runhidden; Check: IsAdminInstallMode; StatusMsg: "Adding Windows Firewall rule (private/domain networks)..."
Filename: "{app}\LanChat.exe"; Description: "{cm:LaunchProgram,LanChat}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""LanChat"" program=""{app}\LanChat.exe"""; \
  Flags: runhidden; Check: IsAdminInstallMode; RunOnceId: "LanChatFirewall"

; User data (%LOCALAPPDATA%\LanChat: account keys, messages, settings) is kept unless the user chooses to delete it,
; so a reinstall or upgrade keeps the same account. Files saved to Downloads\LanChat are never touched.

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
    if MsgBox('Also delete your LanChat account, messages and settings from this PC?' + #13#10 + #13#10 +
              'Choose Yes for a fresh start: next time LanChat asks for your name and employee ID again.' + #13#10 +
              'Choose No to keep everything for a reinstall or upgrade.' + #13#10 + #13#10 +
              'Files you downloaded stay in Downloads\LanChat either way.',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    begin
      DelTree(ExpandConstant('{localappdata}\LanChat'), True, True, True);
      RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'LanChat');
    end;
end;
