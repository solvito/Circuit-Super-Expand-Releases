#ifndef Payload
  #error Payload must name the verified release directory
#endif
#ifndef ArtifactDir
  #error ArtifactDir must name the installer output directory
#endif
#ifndef ReleaseVersion
  #error ReleaseVersion must name this release
#endif
#ifndef SteamBuild
  #error SteamBuild must name the supported Steam build
#endif

[Setup]
AppId={{4BA44A84-C123-49E9-989B-D588240CB4FC}
AppName=Circuit Super Expand
AppVersion={#ReleaseVersion}
#ifdef BetaInstaller
AppVerName=Circuit Super Expand {#ReleaseVersion}
#endif
AppPublisher=Circuit Super Expand
DefaultDirName={localappdata}\CSE Steam
UsePreviousAppDir=yes
DefaultGroupName=Circuit Super Expand
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
MinVersion=10.0
OutputDir={#ArtifactDir}
OutputBaseFilename=Circuit-Super-Expand-{#ReleaseVersion}-Windows-x64-Setup
Compression=lzma2/fast
SolidCompression=yes
; Allow for two clean imports while both previous copies remain available for rollback.
ExtraDiskSpaceRequired=3221225472
WizardStyle=modern
DisableProgramGroupPage=yes
CloseApplications=no
RestartApplications=no
SetupLogging=yes
CreateUninstallRegKey=RegisterInstallation
InfoBeforeFile={#Payload}\START-HERE.txt

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Excludes: "distribution\inventory.json"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Payload}\distribution\inventory.json"; DestDir: "{app}\distribution"; Flags: ignoreversion uninsneveruninstall

[Icons]
Name: "{group}\Play Circuit Superstars"; Filename: "steam://rungameid/1097130"; Check: RegisterInstallation
Name: "{group}\Uninstall Circuit Super Expand"; Filename: "{uninstallexe}"; Check: RegisterInstallation

[InstallDelete]
Type: files; Name: "{group}\Enable Steam Play.lnk"; Check: RegisterInstallation
Type: files; Name: "{group}\Play Circuit Superstars or Expand.lnk"; Check: RegisterInstallation

[Code]
var
  SteamDirectory: TInputDirWizardPage;

function RegisterInstallation: Boolean;
begin
  Result := ExpandConstant('{param:NOREGISTER|0}') <> '1';
end;

function ReadQuoted(var Line: String): String;
var
  Last: Integer;
begin
  Result := '';
  Line := Trim(Line);
  if Copy(Line, 1, 1) <> '"' then Exit;
  Delete(Line, 1, 1);
  Last := Pos('"', Line);
  if Last = 0 then Exit;
  Result := Copy(Line, 1, Last - 1);
  Delete(Line, 1, Last);
end;

function SteamInstallName(const SteamApps: String; var BuildID: String): String;
var
  Lines: TArrayOfString;
  Index: Integer;
  Line, Key, AppID, InstallName: String;
begin
  Result := '';
  BuildID := '';
  if not LoadStringsFromFile(AddBackslash(SteamApps) + 'appmanifest_1097130.acf', Lines) then Exit;
  for Index := 0 to GetArrayLength(Lines) - 1 do begin
    Line := Lines[Index];
    Key := Lowercase(ReadQuoted(Line));
    if Key = 'appid' then AppID := ReadQuoted(Line)
    else if Key = 'installdir' then InstallName := ReadQuoted(Line)
    else if Key = 'buildid' then BuildID := ReadQuoted(Line);
  end;
  if (AppID = '1097130') and (InstallName <> '.') and (InstallName <> '..') and
     (Pos('\', InstallName) = 0) and (Pos('/', InstallName) = 0) and (Pos(':', InstallName) = 0) then
    Result := InstallName;
end;

function SteamGameBuild(Directory: String): String;
var
  Common, SteamApps, InstallName, BuildID: String;
begin
  Result := '';
  if Directory = '' then Exit;
  Directory := RemoveBackslashUnlessRoot(ExpandFileName(Directory));
  Common := ExtractFileDir(Directory);
  SteamApps := ExtractFileDir(Common);
  if (CompareText(ExtractFileName(Common), 'common') <> 0) or
     (CompareText(ExtractFileName(SteamApps), 'steamapps') <> 0) then Exit;
  InstallName := SteamInstallName(SteamApps, BuildID);
  if (InstallName <> '') and (CompareText(ExtractFileName(Directory), InstallName) = 0) and
     FileExists(AddBackslash(Directory) + 'circuit-superstars.exe') and
     FileExists(AddBackslash(Directory) + 'circuit-superstars_Data\Managed\Assembly-CSharp.dll') then
    Result := BuildID;
end;

function HasSteamGame(const Directory: String): Boolean;
begin
  Result := SteamGameBuild(Directory) <> '';
end;

function SteamGameInLibrary(LibraryPath: String): String;
var
  SteamApps, InstallName, BuildID, Candidate: String;
begin
  Result := '';
  if LibraryPath = '' then Exit;
  StringChangeEx(LibraryPath, '/', '\', True);
  if (Length(LibraryPath) < 3) or (Copy(LibraryPath, 2, 2) <> ':\') then Exit;
  SteamApps := AddBackslash(LibraryPath) + 'steamapps';
  InstallName := SteamInstallName(SteamApps, BuildID);
  if InstallName = '' then Exit;
  Candidate := SteamApps + '\common\' + InstallName;
  if HasSteamGame(Candidate) then Result := Candidate;
end;

function FindInSteamLibraries(SteamRoot: String): String;
var
  Lines: TArrayOfString;
  Index: Integer;
  Line, Key, Location: String;
begin
  Result := SteamGameInLibrary(SteamRoot);
  if (Result <> '') or (SteamRoot = '') then Exit;
  StringChangeEx(SteamRoot, '/', '\', True);
  if not LoadStringsFromFile(AddBackslash(SteamRoot) + 'steamapps\libraryfolders.vdf', Lines) then Exit;
  for Index := 0 to GetArrayLength(Lines) - 1 do begin
    Line := Lines[Index];
    Key := ReadQuoted(Line);
    { Modern Steam uses "path". Older library lists use numbered entries. }
    if (CompareText(Key, 'path') = 0) or (StrToIntDef(Key, -1) >= 0) then begin
      Location := ReadQuoted(Line);
      StringChangeEx(Location, '\\', '\', True);
      Result := SteamGameInLibrary(Location);
      if Result <> '' then Exit;
    end;
  end;
end;

function FindSteamGame: String;
var
  Location: String;
  Key: String;
begin
  Result := GetPreviousData('SteamDirectory', '');
  if HasSteamGame(Result) then Exit;
  Key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 1097130';
  if RegQueryStringValue(HKLM32, Key, 'InstallLocation', Location) and HasSteamGame(Location) then begin
    Result := Location;
    Exit;
  end;
  if RegQueryStringValue(HKLM64, Key, 'InstallLocation', Location) and HasSteamGame(Location) then begin
    Result := Location;
    Exit;
  end;
  Result := '';
  if RegQueryStringValue(HKCU, 'Software\Valve\Steam', 'SteamPath', Location) then begin
    Result := FindInSteamLibraries(Location);
    if Result <> '' then Exit;
  end;
  if RegQueryStringValue(HKLM32, 'Software\Valve\Steam', 'InstallPath', Location) then begin
    Result := FindInSteamLibraries(Location);
    if Result <> '' then Exit;
  end;
  if RegQueryStringValue(HKLM64, 'Software\Valve\Steam', 'InstallPath', Location) then begin
    Result := FindInSteamLibraries(Location);
    if Result <> '' then Exit;
  end;
  Result := FindInSteamLibraries(ExpandConstant('{pf32}\Steam'));
end;

procedure InitializeWizard;
var
  Location: String;
begin
  SteamDirectory := CreateInputDirPage(wpSelectDir, 'Find Circuit Superstars in Steam',
    'Setup adds the removable Load Circuit Super Expand button here.',
    'In the Steam Library, right-click Circuit Superstars and choose Manage > Browse local files. Select that folder below.',
    False, '');
  SteamDirectory.Add('');
  Location := ExpandConstant('{param:STEAMDIR|}');
  if Location = '' then begin
    Location := FindSteamGame;
    if Location <> '' then Log('Detected Circuit Superstars Steam installation: ' + Location);
  end;
  SteamDirectory.Values[0] := Location;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = SteamDirectory.ID) and not WizardSilent then begin
    Result := HasSteamGame(SteamDirectory.Values[0]);
    if not Result then
      MsgBox('Select the Circuit Superstars folder shown by Steam''s Browse local files.', mbError, MB_OK);
  end;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'SteamDirectory', SteamDirectory.Values[0]);
end;

function CheckClosed(const Directory: String): Boolean;
var
  ResultCode: Integer;
  ScriptPath: String;
begin
  ScriptPath := Directory + '\scripts\install_expand_patch.py';
  Result := not FileExists(ScriptPath);
  if not Result then
    Result := ExecAndLogOutput(Directory + '\.venv\Scripts\python.exe', '-E -s "' +
      ScriptPath + '" --check-closed', Directory, SW_HIDE, ewWaitUntilTerminated, ResultCode, nil) and
      (ResultCode = 0);
end;

function GetPathAttributes(Path: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function HasLinkedAncestor(Directory: String): Boolean;
var
  Attributes: LongWord;
  Parent: String;
begin
  Result := False;
  repeat
    Attributes := GetPathAttributes(Directory);
    if (Attributes <> $FFFFFFFF) and ((Attributes and $400) <> 0) then begin
      Result := True;
      Exit;
    end;
    Parent := ExtractFileDir(Directory);
    if Parent = Directory then Exit;
    Directory := Parent;
  until Directory = '';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Destination, Original, BuildID: String;
  Entry: TFindRec;
begin
  Result := '';
  Destination := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  BuildID := SteamGameBuild(SteamDirectory.Values[0]);
  if BuildID = '' then begin
    Result := 'Select the installed Circuit Superstars folder in your Steam library.';
    Exit;
  end;
  if BuildID <> '{#SteamBuild}' then begin
    Result := 'This installer requires Circuit Superstars Steam build {#SteamBuild}.';
    Exit;
  end;
  Original := RemoveBackslashUnlessRoot(ExpandFileName(SteamDirectory.Values[0]));
  if HasLinkedAncestor(Original) then begin
    Result := 'Choose a local Steam folder without linked directories.';
    Exit;
  end;
  if (Pos('\steamapps\common\', Lowercase(AddBackslash(Destination))) > 0) or
     (Pos(Lowercase(AddBackslash(Destination)), Lowercase(AddBackslash(Original))) = 1) or
     HasLinkedAncestor(Destination) then begin
    Result := 'Choose a separate, local Expand folder outside your Steam game files.';
    Exit;
  end;
  if (Length(Destination) > 50) or (Pos('%', Destination) > 0) then begin
    Result := 'Choose an Expand folder of 50 characters or fewer, without percent signs.';
    Exit;
  end;
  if not FileExists(Destination + '\distribution\inventory.json') then
    if FindFirst(Destination + '\*', Entry) then begin
      try
        repeat
          if (Entry.Name <> '.') and (Entry.Name <> '..') then begin
            Result := 'Choose an empty folder for a new Circuit Super Expand installation.';
            Exit;
          end;
        until not FindNext(Entry);
      finally
        FindClose(Entry);
      end;
    end;
  if FileExists(Original + '\winhttp.dll') and
     not FileExists(Destination + '\SteamSwitch\installed.json') and
     not (FileExists(Destination + '\SteamSwitch\handoff.py') and
          FileExists(Original + '\BepInEx\plugins\CseSwitch.dll')) then begin
    Result := 'Another loader is installed. Setup will not overwrite it. Use the existing Expand folder when upgrading.';
    Exit;
  end;
  if not CheckClosed(Destination) then begin
    Result := 'Close Circuit Superstars, Expand and its private race server before updating.';
    Exit;
  end;
  if FileExists(Destination + '\distribution\inventory.json') and
     not FileExists(Destination + '\distribution\previous-inventory.json') and
     not FileCopy(Destination + '\distribution\inventory.json',
       Destination + '\distribution\previous-inventory.json', True) then
    Result := 'Setup could not save the previous Expand file inventory.';
end;

procedure ImportLog(const Line: String; const OutputError, FirstLine: Boolean);
begin
  Log(Line);
  if (Pos('Expand setup stopped. ', Line) = 1) or
     (Pos('Preparing clean Expand game files', Line) = 1) or
     (Pos('Reinstalled ', Line) = 1) then WizardForm.StatusLabel.Caption := Line;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  Original: String;
begin
  if CurStep <> ssPostInstall then Exit;
  WizardForm.StatusLabel.Caption := 'Verifying circuits and preparing clean Expand client and server copies...';
  Original := RemoveBackslashUnlessRoot(ExpandFileName(SteamDirectory.Values[0]));
  if not ExecAndLogOutput(ExpandConstant('{app}\.venv\Scripts\python.exe'),
    ExpandConstant('-E -s "{app}\scripts\install_expand_patch.py" --steam-setup') + ' "' + Original + '"',
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode, @ImportLog) or (ResultCode <> 0) then
    RaiseException('Circuit Super Expand could not complete setup. See the Setup log for details.');
end;

function InitializeUninstall: Boolean;
begin
  Result := CheckClosed(ExpandConstant('{app}'));
  if not Result then
    SuppressibleMsgBox('Close Circuit Superstars, Expand and its private race server before uninstalling.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if not Exec(ExpandConstant('{app}\.venv\Scripts\python.exe'),
    ExpandConstant('-E -s -B "{app}\scripts\install_expand_patch.py" --remove-menu'),
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    RaiseException('Could not detach the Steam menu. Close Circuit Superstars and try again.');
end;
