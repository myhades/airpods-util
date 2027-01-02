// Stops the old service with the adapter kept on WinUSB, so InstallService starts the new one without a driver switch.
procedure StopService;
var
  Code: Integer;
  Exe: String;
begin
  Exe := ExpandConstant('{app}\AirPodsUtility.Service.exe');
  if not FileExists(Exe) then
    Exit;
  if not ExecAndLogOutput(Exe, '--stop', '', SW_HIDE, ewWaitUntilTerminated, Code, nil) then
    Log('Could not run AirPodsUtility.Service.exe --stop: ' + SysErrorMessage(Code))
  else if Code <> 0 then
    Log(Format('AirPodsUtility.Service.exe --stop exit code: %d', [Code]));
end;

// Files the running service keeps open. Files in use can be renamed, so they are moved aside before the copy or
// delete and the service (and Bluetooth) keeps running until the end; if a rename fails, it is stopped first.
function ServiceFiles: TArrayOfString;
begin
  SetArrayLength(Result, 6);
  Result[0] := 'AirPodsUtility.Service.exe';
  Result[1] := 'AirPodsUtility.Service.dll';
  Result[2] := 'System.ServiceProcess.ServiceController.dll';
  Result[3] := 'System.Diagnostics.EventLog.dll';
  Result[4] := 'System.Diagnostics.EventLog.Messages.dll';
  // The mic's shared jitter buffer.
  Result[5] := 'airpods_native.dll';
end;

// Puts moved-aside files back where nothing replaced them: after a partial move or a cancelled or failed install.
procedure MoveServiceFilesBack;
var
  Names: TArrayOfString;
  I: Integer;
  Path: String;
begin
  if MovedAsideStamp = '' then
    Exit;
  Names := ServiceFiles;
  for I := 0 to GetArrayLength(Names) - 1 do begin
    Path := ExpandConstant('{app}\') + Names[I];
    if FileExists(Path + '.old-' + MovedAsideStamp) and not FileExists(Path) then
      if RenameFile(Path + '.old-' + MovedAsideStamp, Path) then
        Log('Moved ' + Path + ' back.')
      else
        Log('Could not move ' + Path + ' back.');
  end;
  MovedAsideStamp := '';
end;

// False when a file could not be moved aside; the files already moved are put back then.
function MoveServiceFilesAside: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  Path: String;
begin
  Result := True;
  Names := ServiceFiles;
  MovedAsideStamp := GetDateTimeString('yyyymmddhhnnss', #0, #0);
  for I := 0 to GetArrayLength(Names) - 1 do begin
    Path := ExpandConstant('{app}\') + Names[I];
    if FileExists(Path) and not RenameFile(Path, Path + '.old-' + MovedAsideStamp) then begin
      Log('Could not move ' + Path + ' aside.');
      MoveServiceFilesBack;
      Result := False;
      Exit;
    end;
  end;
end;

// Deletes the files moved aside, once the service that used them is gone (retries while its process exits).
procedure DeleteServiceFilesAside;
var
  Names: TArrayOfString;
  I: Integer;
  Path: String;
begin
  if MovedAsideStamp = '' then Exit;
  Names := ServiceFiles;
  for I := 0 to GetArrayLength(Names) - 1 do begin
    Path := ExpandConstant('{app}\') + Names[I] + '.old-' + MovedAsideStamp;
    if FileExists(Path) then DelayDeleteFile(Path, 20);
  end;
end;

// Only stop the host from this installation. Its UI processes exit when their pipes close.
procedure StopAirPodsUtility;
var
  Code: Integer;
begin
  Exec(PowerShell, '-NoProfile -NonInteractive -Command "Get-Process airpods-util -ErrorAction Ignore | ' +
    'Where-Object { $_.Path -eq ' + PSString(ExpandConstant('{app}\airpods-util.exe')) + ' } | ' +
    'ForEach-Object { $_.Kill(); $_.WaitForExit(10000) | Out-Null }"', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;
// A failure keeps the app installed. Until the restart usbip-win2 needs, the service only starts with Windows, as a
// takeover before it would leave every Bluetooth device without a working adapter.
procedure InstallService;
var
  Code: Integer;
  Params: String;
begin
  WizardForm.StatusLabel.Caption := 'Setting up the Bluetooth adapter...';
  Params := '--install';
  if UsbipJustInstalled or ServiceWaitsForRestart then
    Params := '--install --no-start';
  if not ExecAndLogOutput(ExpandConstant('{app}\AirPodsUtility.Service.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated,
    Code, nil) then
    SuppressibleMsgBox('AirPods Utility was installed, but Setup could not start setting up its background service: ' +
      SysErrorMessage(Code) + #13#10#13#10 + 'Run Setup again to retry.', mbError, MB_OK, IDOK)
  else if Code <> 0 then
    SuppressibleMsgBox(Format('AirPods Utility was installed, but its background service could not be set up (error %d). ' +
      'AirPods Utility cannot connect to your AirPods until it is.' + #13#10#13#10 +
      'Run Setup again to retry. Details are in the setup log:' + #13#10 + '%s', [Code, ExpandConstant('{log}')]),
      mbError, MB_OK, IDOK);
end;

// Keeps the service running until the end of uninstall: its files are copied to {tmp}\svc, which UninstallService
// runs at the end, and the open ones moved aside. False when that failed; the service is then removed first.
function KeepServiceForLater: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  Dir: String;
begin
  Result := FileExists(ExpandConstant('{app}\AirPodsUtility.Service.exe'));
  if not Result then
    Exit;
  Dir := ExpandConstant('{tmp}\svc');
  ForceDirectories(Dir);
  Names := ServiceFiles;
  SetArrayLength(Names, GetArrayLength(Names) + 2);
  Names[GetArrayLength(Names) - 2] := 'AirPodsUtility.Service.deps.json';
  Names[GetArrayLength(Names) - 1] := 'AirPodsUtility.Service.runtimeconfig.json';
  for I := 0 to GetArrayLength(Names) - 1 do
    if FileExists(ExpandConstant('{app}\') + Names[I]) and
      not CopyFile(ExpandConstant('{app}\') + Names[I], Dir + '\' + Names[I], False) then begin
      Log('Could not copy ' + Names[I] + ' for the late service removal.');
      Result := False;
      Exit;
    end;
  Result := MoveServiceFilesAside;
end;

// Stops and deletes the AirPodsUtility service, which gives the Bluetooth adapter back to Windows' own driver. If that fails,
// it still tries to give the adapter back (--restore-native). AdapterRestored stays False when both fail.
procedure UninstallService(const Exe: String);
var
  Code, RestoreCode: Integer;
begin
  AdapterRestored := True;
  if not FileExists(Exe) then begin
    // No service program but a registered service: nothing here can give the adapter back.
    AdapterRestored := not ServiceRegistered;
    if not AdapterRestored then begin
      Log('AirPodsUtility.Service.exe is missing but the service is registered: the adapter cannot be given back.');
      SuppressibleMsgBox('Uninstall could not give your Bluetooth adapter back to Windows: an AirPods Utility file is missing. ' +
        'It kept usbip-win2. Install AirPods Utility again, then uninstall it.', mbError, MB_OK, IDOK);
    end;
    Exit;
  end;
  if Exec(Exe, '--uninstall', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
    Exit;
  Log(Format('AirPodsUtility.Service.exe --uninstall failed (code %d).', [Code]));
  if not Exec(Exe, '--restore-native', '', SW_HIDE, ewWaitUntilTerminated, RestoreCode) then
    RestoreCode := 1;
  AdapterRestored := RestoreCode = 0;
  if AdapterRestored then
    SuppressibleMsgBox(Format('Uninstall could not remove the AirPods Utility background service (error %d), but it gave your ' +
      'Bluetooth adapter back to Windows.', [Code]), mbError, MB_OK, IDOK)
  else begin
    Log(Format('AirPodsUtility.Service.exe --restore-native failed (code %d).', [RestoreCode]));
    SuppressibleMsgBox(Format('Uninstall could not give your Bluetooth adapter back to Windows (error %d), so it ' +
      'kept usbip-win2. If Bluetooth does not work after you restart Windows, install AirPods Utility again.', [Code]),
      mbError, MB_OK, IDOK);
  end;
end;

// Removes usbip-win2 when Setup installed it, and only once the adapter is back on Windows' own driver.
procedure UninstallUsbip;
var
  Code: Integer;
  Uninstaller: String;
begin
  if not AirPodsUtilityFlag('UsbipInstalledByAirPodsUtility') then
    Exit;
  if not AdapterRestored then begin
    UsbipKept := True;
    Exit;
  end;
  Uninstaller := ExpandConstant('{commonpf64}\USBip\unins000.exe');
  if not FileExists(Uninstaller) then
    Exit;
  UsbipRemoved := Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated,
    Code) and (Code = 0);
  if not UsbipRemoved then begin
    UsbipKept := True;
    Log(Format('Could not uninstall usbip-win2 (code %d).', [Code]));
    SuppressibleMsgBox(Format('Uninstall could not remove usbip-win2 (error %d). You can remove it yourself in ' +
      'Windows Settings, Apps.', [Code]), mbError, MB_OK, IDOK);
  end;
end;
