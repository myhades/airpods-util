; The engine may keep the previous image mapped until its graph closes.
#define ImageHash GetSHA256OfFile(SourcePath + "..\.build\spatial-apo\Endpoint.dll")
#define ImageName "Endpoint-" + ImageHash + ".dll"
[Files]
Source: "..\.build\spatial-apo\Endpoint.dll"; DestDir: "{app}\audio"; DestName: "{#ImageName}"; Flags: ignoreversion uninsrestartdelete; Check: NeedsEndpointImage
Source: "..\.build\spatial-apo\pose.bin"; DestDir: "{app}\audio"; Flags: onlyifdoesntexist uninsrestartdelete

[Code]
function NeedsEndpointImage: Boolean;
var
  ImagePath: String;
begin
  ImagePath := ExpandConstant('{app}\audio\{#ImageName}');
  Result := True;
  if FileExists(ImagePath) then begin
    Result := CompareText(GetSHA256OfFile(ImagePath), '{#ImageHash}') <> 0;
    if not Result then
      Log('Reusing the installed audio effect (SHA-256 matches).');
  end;
end;

[Registry]
Root: HKLM64; Subkey: "SOFTWARE\Classes\CLSID\{{9D842D04-758B-4AB7-838C-71D46394378E}"; Flags: uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\CLSID\{{9D842D04-758B-4AB7-838C-71D46394378E}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\audio\{#ImageName}"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\CLSID\{{9D842D04-758B-4AB7-838C-71D46394378E}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Both"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: string; ValueName: "FriendlyName"; ValueData: "AirPods Utility Spatial"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: string; ValueName: "Copyright"; ValueData: "AirPods Utility"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "Flags"; ValueData: "15"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MajorVersion"; ValueData: "1"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MinorVersion"; ValueData: "0"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MinInputConnections"; ValueData: "1"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MaxInputConnections"; ValueData: "1"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MinOutputConnections"; ValueData: "1"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MaxOutputConnections"; ValueData: "1"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "MaxInstances"; ValueData: "$ffffffff"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: dword; ValueName: "NumAPOInterfaces"; ValueData: "1"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{{9D842D04-758B-4AB7-838C-71D46394378E}"; ValueType: string; ValueName: "APOInterface0"; ValueData: "{{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}"; Flags: uninsdeletevalue uninsdeletekeyifempty
