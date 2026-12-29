{ Mirrors the .NET host lookup: registered x64 install location (32-bit registry view), else Program Files\dotnet.
  Preview runtimes (folder names with '-') cannot run a release build, so they don't count. }
function DotNetInstalled: Boolean;
var
  Root: String;
  FindRec: TFindRec;
begin
  Result := False;
  if not RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Root) or (Root = '') then begin
    Root := ExpandConstant('{commonpf64}\dotnet');
  end;
  if FindFirst(AddBackslash(Root) + 'shared\Microsoft.WindowsDesktop.App\10.*', FindRec) then begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and (Pos('-', FindRec.Name) = 0) then begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function UsbipInstalled: Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf64}\USBip\usbip.exe'));
end;

// usbip-win2 installed by an earlier run still waits for a restart (the service clears the value when it starts).
function ServiceWaitsForRestart: Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, 'SOFTWARE\AirPodsUtility\Service', 'WaitsForRestart', Value) and (Value = 1);
end;

function ServiceRegistered: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\' + ServiceName);
end;

// Runs a downloaded installer only if validly signed with O=Microsoft Corporation (.NET's signer is CN=.NET). The
// file is held open, write and delete denied, until the installer exits, so it cannot be swapped after the check.
function RunMicrosoftInstaller(const FileName, Params: String; var ResultCode: Integer): Boolean;
var
  Script: String;
begin
  Script :=
    '$f = [IO.File]::Open(' + PSString(FileName) + ', ''Open'', ''Read'', ''Read''); ' +
    'try { ' +
    '$s = Get-AuthenticodeSignature -LiteralPath ' + PSString(FileName) + '; ' +
    'if ($s.Status -ne ''Valid'' -or ($s.SignerCertificate.SubjectName.Format($true) -split ''\r?\n'') ' +
    '-cnotcontains ''O=Microsoft Corporation'') { exit ' + IntToStr(NotMicrosoftSigned) + ' } ' +
    '$p = [Diagnostics.Process]::Start(' + PSString(FileName) + ', ' + PSString(Params) + '); ' +
    '$p.WaitForExit(); exit $p.ExitCode ' +
    '} finally { $f.Dispose() }';
  Result := Exec(PowerShell, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Script + '"', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Returns '' on success, else the error to show.
function InstallPrerequisite(const Name, FileName, Params: String): String;
var
  Code: Integer;
begin
  DownloadPage.SetText('Installing ' + Name + '...', '');
  if not RunMicrosoftInstaller(ExpandConstant('{tmp}\' + FileName), Params, Code) then
    Result := 'Setup could not verify the ' + Name + ' installer: ' + SysErrorMessage(Code)
  else if Code = NotMicrosoftSigned then
    Result := 'The downloaded ' + Name + ' installer is not signed by Microsoft Corporation. Setup did not run it.'
  else begin
    Log(Format('%s installer exit code: %d', [Name, Code]));
    Result := '';
    if ((FileName = DotNetFile) and not DotNetInstalled) then
      Result := Format('%s could not be installed (installer exit code %d).', [Name, Code]);
  end;
end;

// Installs the bundled usbip-win2 and records it for Uninstall. Returns '' on success, else the error to show.
function InstallUsbip: String;
var
  Code, I: Integer;
  LogFile: String;
  Lines: TArrayOfString;
begin
  Result := '';
  DownloadPage.SetText('Preparing Bluetooth...', '');
  DownloadPage.Show;
  try
    ExtractTemporaryFile(UsbipSetup);
    LogFile := ExpandConstant('{tmp}\usbip-setup.log');
    // No desktop shortcut: usbip-win2 is a part of AirPodsUtility, not an app the user opens.
    if not Exec(ExpandConstant('{tmp}\' + UsbipSetup), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MERGETASKS="!desktopicon" ' +
      '/LOG="' + LogFile + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Result := 'Setup could not install a part AirPods Utility needs for Bluetooth (usbip-win2): ' + SysErrorMessage(Code) +
        ' Nothing was installed.'
    else begin
      Log(Format('usbip-win2 installer exit code: %d', [Code]));
      if UsbipInstalled then begin
        UsbipJustInstalled := True;
        if not RegWriteDWordValue(HKLM64, AirPodsUtilityKey, 'UsbipInstalledByAirPodsUtility', 1) then
          Log('Could not record HKLM64\SOFTWARE\AirPodsUtility\UsbipInstalledByAirPodsUtility.');
      end else begin
        // Its log lives in {tmp}, which goes when Setup exits: keep it in this log.
        if LoadStringsFromFile(LogFile, Lines) then
          for I := 0 to GetArrayLength(Lines) - 1 do
            Log('usbip-win2: ' + Lines[I]);
        Result := Format('Setup could not install a part AirPods Utility needs for Bluetooth (usbip-win2, error %d). ' +
          'Nothing was installed.', [Code]);
      end;
    end;
  finally
    DownloadPage.Hide;
  end;
end;
