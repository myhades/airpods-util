; AirPods Utility installer (Inno Setup 6). Built by installer/build.ps1, which passes /DAppVersion.
#ifndef AppVersion
  #error AppVersion is not defined: build with build.ps1
#endif
; Fetched by ..\native\fetch-usbip.ps1 into ..\.build\deps.
#define UsbipSetup "USBip-0.9.8.1-x64.exe"

[Setup]
AppId={{97F61603-407B-49C7-B2A2-8729418B5248}
AppName=AirPods Utility
AppVersion={#AppVersion}
AppPublisher=myhades
AppCopyright=Copyright (C) 2026 AirPods Utility contributors
DisableWelcomePage=no
DisableReadyPage=yes
DisableDirPage=no
ShowLanguageDialog=no
UsePreviousLanguage=no
LanguageDetectionMethod=uilanguage
VersionInfoVersion={#FileVersion}
UninstallDisplayName=AirPods Utility
UninstallDisplayIcon={app}\native-ui\AirPodsUtility.ico
DefaultDirName={autopf}\AirPodsUtility
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
SetupIconFile=..\src\AirPodsUtility.Host\Assets\AirPodsUtility.ico
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; Keep Restart Manager as a fallback for the host only. The service keeps running
; through the copy (see MoveServiceFilesAside); stopped by Restart Manager, it would leave the adapter on WinUSB.
CloseApplications=yes
CloseApplicationsFilter=airpods-util.exe
RestartApplications=no
RestartIfNeededByRun=no
SetupLogging=yes
OutputDir=..\dist
OutputBaseFilename=airpods-util-setup

#include "include\Languages.iss"

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: startup; Description: "{cm:StartAtSignIn}"; Check: IsFirstInstall

[InstallDelete]
Type: filesandordirs; Name: "{app}\locales"

[Files]
Source: "..\.build\publish\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
; Extracted to {tmp} and run by PrepareToInstall, before any file is copied.
Source: "..\.build\deps\{#UsbipSetup}"; Flags: dontcopy

#include "include\Audio.iss"

[Icons]
Name: "{autoprograms}\AirPods Utility"; Filename: "{app}\airpods-util.exe"; IconFilename: "{app}\native-ui\AirPodsUtility.ico"
Name: "{autodesktop}\AirPods Utility"; Filename: "{app}\airpods-util.exe"; IconFilename: "{app}\native-ui\AirPodsUtility.ico"; Tasks: desktopicon

[Run]
; The app writes the HKCU Run value itself, as the user who started Setup (never the elevating admin).
Filename: "{app}\airpods-util.exe"; Parameters: "--register-startup"; Tasks: startup; Check: IsFirstInstall; Flags: runasoriginaluser waituntilterminated
Filename: "{app}\airpods-util.exe"; Description: "{cm:LaunchProgram,AirPods Utility}"; Flags: postinstall skipifsilent runasoriginaluser nowait

Filename: "{app}\airpods-util.exe"; Parameters: "--startup"; Check: IsAppUpdate; Flags: runasoriginaluser nowait

[Code]
const
  DotNetUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';
  DotNetFile = 'windowsdesktop-runtime-win-x64.exe';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  UsbipSetup = '{#UsbipSetup}';
  ServiceName = 'AirPodsUtilityService';
  AirPodsUtilityKey = 'SOFTWARE\AirPodsUtility';
  // Exit code of RunMicrosoftInstaller when the file is not validly signed by Microsoft Corporation.
  NotMicrosoftSigned = 22352;
var
  DownloadPage: TDownloadWizardPage;
  DesktopOption, StartupOption: TNewCheckBox;
  AdapterChecked, UnsupportedAdapter: Boolean;
  RemoveSettings: Boolean;
  FirstInstall: Boolean;
  // Uninstall: the Bluetooth adapter is back on Windows' own driver, so usbip-win2 may go.
  AdapterRestored: Boolean;
  // Uninstall: usbip-win2 was installed by Setup but stays, so its marker must stay too.
  UsbipKept: Boolean;
  // Uninstall: this run removed usbip-win2 (and with it the virtual adapter's device nodes).
  UsbipRemoved: Boolean;
  // Uninstall: the service files were kept aside, so the service is removed at the end (usPostUninstall).
  ServiceKeptForLater: Boolean;
  // This run installed usbip-win2, which works only after a restart.
  UsbipJustInstalled: Boolean;
  // The stamp of the service files MoveServiceFilesAside renamed ('' = none moved, or moved back).
  MovedAsideStamp: String;
  // The files are installed (ssPostInstall reached): no rollback can take the new service files away any more.
  FilesInstalled: Boolean;

function InitializeSetup: Boolean;
begin
  // Read once, before this install registers itself: an update must not touch the user's startup choice.
  FirstInstall := not RegKeyExists(HKLM64,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{97F61603-407B-49C7-B2A2-8729418B5248}_is1');
  Result := True;
end;

// Startup is owned by the app; Setup offers it only on a first install.
function IsFirstInstall: Boolean;
begin
  Result := FirstInstall;
end;

function PowerShell: String;
begin
  Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

// PowerShell single-quoted string literal.
function PSString(const S: String): String;
begin
  Result := S;
  StringChangeEx(Result, '''', '''''', True);
  Result := '''' + Result + '''';
end;

function AirPodsUtilityFlag(const Name: String): Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, AirPodsUtilityKey, Name, Value) and (Value = 1);
end;

#include "include\Dependencies.iss"
#include "include\Bluetooth.iss"

function AddOption(const Caption: String; Top: Integer; Checked: Boolean): TNewCheckBox;
begin
  Result := TNewCheckBox.Create(WizardForm);
  Result.Parent := WizardForm.SelectDirPage;
  Result.Caption := Caption;
  Result.Checked := Checked;
  Result.SetBounds(WizardForm.DirEdit.Left, Top, WizardForm.SelectDirPage.ClientWidth - WizardForm.DirEdit.Left, ScaleY(22));
end;

procedure InitializeWizard;
var
  Offset: Integer;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
  if not FirstInstall then Exit;

  // Keep the native directory picker, path validation and disk space check.
  WizardForm.SelectDirBrowseLabel.Visible := False;
  Offset := WizardForm.DirEdit.Top - WizardForm.SelectDirBrowseLabel.Top;
  WizardForm.DirEdit.Top := WizardForm.DirEdit.Top - Offset;
  WizardForm.DirBrowseButton.Top := WizardForm.DirBrowseButton.Top - Offset;
  DesktopOption := AddOption(CustomMessage('CreateDesktopIcon'),
    WizardForm.DirEdit.Top + WizardForm.DirEdit.Height + ScaleY(16), False);
  StartupOption := AddOption(CustomMessage('StartAtSignIn'),
    DesktopOption.Top + DesktopOption.Height, True);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = wpSelectTasks) or ((PageID = wpSelectDir) and not FirstInstall);
  // Inno builds its task list just before deciding whether to show it.
  // Leave previous choices and unattended /TASKS arguments to Inno.
  if (PageID = wpSelectTasks) and FirstInstall and not WizardSilent then begin
    if DesktopOption.Checked then WizardSelectTasks('desktopicon') else WizardSelectTasks('!desktopicon');
    if StartupOption.Checked then WizardSelectTasks('startup') else WizardSelectTasks('!startup');
  end;
end;

function InstallPage(PageID: Integer): Boolean;
begin
  Result := (FirstInstall and (PageID = wpSelectDir)) or
    (not FirstInstall and (PageID = wpWelcome));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if InstallPage(CurPageID) then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

// The PC's Bluetooth adapters: 0 = a USB adapter AirPodsUtility can use (or none at all), 3 = only adapters not connected over
// USB (UART, SDIO). Same rule as the service (code B3).
function AdapterProblem: Integer;
begin
  if not Exec(PowerShell, '-NoProfile -NonInteractive -Command "' +
    '$r = @(Get-PnpDevice -PresentOnly -Class Bluetooth -ErrorAction Ignore | Where-Object { $_.InstanceId -notmatch ''^BTH'' } | ForEach-Object InstanceId); ' +
    'if (($r.Count -eq 0) -or ($r | Where-Object { $_ -match ''^USB\\VID_'' })) { exit 0 }; exit 3"', '', SW_HIDE,
    ewWaitUntilTerminated, Result) then
    Result := 0;
  Log(Format('Bluetooth adapter check: %d', [Result]));
end;

function InstallMessageBox(Owner: HWND; Text, Caption: String; Flags: Cardinal): Integer;
  external 'MessageBoxW@user32.dll stdcall';

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Notice: String;
begin
  Result := True;
  if WizardSilent or not InstallPage(CurPageID) then Exit;

  if FirstInstall and not AdapterChecked then begin
    UnsupportedAdapter := AdapterProblem = 3;
    AdapterChecked := True;
  end;
  Notice := CustomMessage('BluetoothNotice');
  if UnsupportedAdapter then Notice := CustomMessage('AdapterWarning') + #13#10#13#10 + Notice;
  Result := InstallMessageBox(WizardForm.Handle, Notice, WizardForm.Caption,
    MB_OKCANCEL or $30 { MB_ICONWARNING }) = IDOK;
end;

// Before any file is copied: installs the .NET 10 Desktop Runtime and usbip-win2 when missing.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  NeedDotNet: Boolean;
begin
  Result := '';
  NeedDotNet := not DotNetInstalled;
  if NeedDotNet then begin
    DownloadPage.Clear;
    DownloadPage.Add(DotNetUrl, DotNetFile, '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        if DownloadPage.AbortedByUser then
          Result := 'The download was canceled.'
        else
          Result := 'Setup could not download ' + DownloadPage.LastBaseNameOrUrl + ': ' + GetExceptionMessage;
      end;
      if Result = '' then
        Result := InstallPrerequisite('the .NET 10 Desktop Runtime', DotNetFile, '/install /quiet /norestart');
    finally
      DownloadPage.Hide;
    end;
  end;
  if (Result = '') and not UsbipInstalled then
    Result := InstallUsbip;
  // Close the installed host before Restart Manager checks for files in use.
  if (Result = '') and FileExists(ExpandConstant('{app}\airpods-util.exe')) then
    StopAirPodsUtility;
end;

function IsAppUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:UPDATE|0}') = '1') and
    not UsbipJustInstalled and not ServiceWaitsForRestart;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then begin
    if not MoveServiceFilesAside then
      StopService;
  end else if CurStep = ssPostInstall then begin
    FilesInstalled := True;
    // The old service still runs from the renamed files: restart it as the new one.
    StopService;
    InstallService;
    DeleteServiceFilesAside;
  end;
end;

// A cancelled or failed install rolled back the new service files: the old service keeps running from the files moved
// aside, and gets them back under their names, or it would not start again after a restart.
procedure DeinitializeSetup;
begin
  if not FilesInstalled then
    MoveServiceFilesBack;
end;

// Offers the restart usbip-win2 needs before Bluetooth works through AirPodsUtility.
function NeedRestart: Boolean;
begin
  Result := UsbipJustInstalled or ServiceWaitsForRestart;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Startup: String;
  ReplugCode: Integer;
begin
  if CurUninstallStep = usUninstall then begin
    RemoveSettings := SuppressibleMsgBox(CustomMessage('RemovePreferences'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2,
      IDNO) = IDYES;
    StopAirPodsUtility;
    // The service (and Bluetooth through it) keeps running until the end; if its files cannot be kept for that, it
    // goes now, before file removal.
    ServiceKeptForLater := KeepServiceForLater;
    if not ServiceKeptForLater then
      UninstallService(ExpandConstant('{app}\AirPodsUtility.Service.exe'));
  end else if CurUninstallStep = usPostUninstall then begin
    if ServiceKeptForLater then begin
      UninstallService(ExpandConstant('{tmp}\svc\AirPodsUtility.Service.exe'));
      DeleteServiceFilesAside;
    end;
    // {localappdata} and HKCU belong to the account Uninstall runs as (the signed-in user when they approve the
    // UAC prompt themselves; the admin's when another account elevates it).
    if RegQueryStringValue(HKCU, RunKey, 'AirPodsUtility', Startup) and
      (Pos(Lowercase(ExpandConstant('{app}\airpods-util.exe')), Lowercase(Startup)) > 0) then
      RegDeleteValue(HKCU, RunKey, 'AirPodsUtility');
    if RemoveSettings then begin
      DelTree(ExpandConstant('{localappdata}\AirPodsUtility'), True, True, True);
    end;
    UninstallUsbip;
    // The native driver sets paired devices up while usbip-win2 still removes the virtual adapter's nodes, which can
    // leave one failed ("driver error"); a re-plug sets them all up again.
    if UsbipRemoved and ServiceKeptForLater then
      Exec(ExpandConstant('{tmp}\svc\AirPodsUtility.Service.exe'), '--replug', '', SW_HIDE, ewWaitUntilTerminated, ReplugCode);
    if not UsbipKept then begin
      RegDeleteValue(HKLM64, AirPodsUtilityKey, 'UsbipInstalledByAirPodsUtility');
      RegDeleteKeyIfEmpty(HKLM64, AirPodsUtilityKey);
    end;
  end;
end;
