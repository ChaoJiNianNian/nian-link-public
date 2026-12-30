; The release builder supplies a verified, role-specific product bundle.
#ifndef AppVersion
#error AppVersion is required.
#endif
#ifndef BundleDir
#error BundleDir is required.
#endif
#ifndef ReleaseDir
#error ReleaseDir is required.
#endif
#ifndef Role
#error Role is required.
#endif
#if Role != "Host" && Role != "Peer"
#error Role must be Host or Peer.
#endif
#ifdef QARacePhase
  #ifndef QAAppId
    #error Race injection is restricted to an isolated QA installer.
  #endif
  #if QARacePhase != "install" && QARacePhase != "uninstall"
    #error Unknown QA race phase.
  #endif
#endif
#ifdef QAPinExperiment
  #ifndef QAAppId
    #error Directory pin experiment is restricted to QA.
  #endif
#endif
#if Role == "Host"
  #define RoleName "主控"
#else
  #define RoleName "被控"
#endif
#ifdef QAAppId
  #ifndef QADataRoot
    #error QADataRoot is required for a QA build.
  #endif
  #if Pos("NianLink-QA-", QAAppId) != 1 || Len(QAAppId) != 44
    #error QA identifiers must use the reserved NianLink-QA- prefix and a 32-character id.
  #endif
  #define ProductId QAAppId
  #define ProductGroup "NianLink QA " + QAAppId
  #define ProductMutex "Local\NianLinkProductQa-" + Copy(QAAppId, 13, 32) + "-" + Role
#else
  #define ProductId "NianLink-Consumer-" + Role
  #define ProductGroup "年年互联 " + RoleName
  #define ProductMutex "Local\NianLinkProduct-" + Role
#endif
#if !FileExists(BundleDir + "\App\NianLink.DiscoveryPortable.exe") || !FileExists(BundleDir + "\Keyboard\deskflow-core.exe")
#error The product application and keyboard core are required.
#endif

[Setup]
AppId={#ProductId}
AppName=年年互联（{#RoleName}）
AppVersion={#AppVersion}
AppPublisher=年年互联
AppPublisherURL=https://github.com/ChaoJiNianNian/nian-link-public
AppUpdatesURL=https://github.com/ChaoJiNianNian/nian-link-public/releases
DefaultDirName={localappdata}\Programs\NianLink\{#Role}
DefaultGroupName={#ProductGroup}
DisableDirPage=no
UsePreviousAppDir=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
WizardStyle=modern dynamic
SetupIconFile=../assets/brand/NianLink.ico
UninstallDisplayIcon={app}\App\NianLink.DiscoveryPortable.exe
CloseApplications=no
RestartApplications=no
AppMutex={#ProductMutex}
Compression=lzma2
SolidCompression=yes
OutputDir={#ReleaseDir}
OutputBaseFilename=NianLink-{#Role}-{#AppVersion}-Setup
VersionInfoVersion={#AppVersion}

[Languages]
Name: "chinesesimplified"; MessagesFile: "languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: desktopicon; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: unchecked

[Files]
Source: "{#BundleDir}\*"; DestDir: "{app}"; Excludes: "笔记本-D盘启动.cmd,台式机-H盘启动.cmd"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "languages\ChineseSimplified.LICENSE.txt"; DestDir: "{app}\THIRD-PARTY-NOTICES"; Flags: ignoreversion
Source: "languages\README.md"; DestDir: "{app}\THIRD-PARTY-NOTICES"; DestName: "ChineseSimplified-来源.md"; Flags: ignoreversion

[Icons]
Name: "{group}\年年互联（{#RoleName}）"; Filename: "{app}\App\NianLink.DiscoveryPortable.exe"; Parameters: "--product"; WorkingDir: "{app}\App"
Name: "{group}\卸载年年互联（{#RoleName}）"; Filename: "{uninstallexe}"
Name: "{autodesktop}\年年互联（{#RoleName}）"; Filename: "{app}\App\NianLink.DiscoveryPortable.exe"; Parameters: "--product"; WorkingDir: "{app}\App"; Tasks: desktopicon

#ifndef QAAppId
[Run]
Filename: "{app}\App\NianLink.DiscoveryPortable.exe"; Parameters: "--product"; WorkingDir: "{app}\App"; Description: "打开年年互联（{#RoleName}）"; Flags: nowait postinstall skipifsilent; BeforeInstall: ReleaseProductLock
#endif

[UninstallDelete]
; This is the sole additional file created by this setup; never wildcard {app}.
Type: files; Name: "{app}\.nianlink-install-owner"

[Code]
type
  TFileInformation = record
    Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
    VolumeSerial, FileSizeHigh, FileSizeLow, Links, IndexHigh, IndexLow: Cardinal;
  end;

var
  SessionLock: THandle;
  DirectoryLocks: array of THandle;
#ifdef QAPinExperiment
  QaPinStart: Integer;
#endif

function GetFileAttributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function CreateFile(Path: String; Access, Share: Cardinal; Security: Longint;
  Disposition, Flags: Cardinal; TemplateFile: Longint): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function GetFileInformationByHandle(Handle: THandle; var Info: TFileInformation): Boolean;
  external 'GetFileInformationByHandle@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

#include "NianLinkRuntimeRequirements.iss"

function HasLinkedAncestor(Path: String): Boolean;
var Attr: Cardinal; Parent: String;
begin
  Result := False;
  while Path <> '' do begin
    Attr := GetFileAttributes(Path);
    if (Attr <> $FFFFFFFF) and ((Attr and $400) <> 0) then begin Result := True; exit; end;
    Parent := ExtractFileDir(RemoveBackslashUnlessRoot(Path));
    if (Parent = '') or (CompareText(Parent, Path) = 0) then exit;
    Path := Parent;
  end;
end;

function IsEmptyDirectory(Path: String): Boolean;
var Entry: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Path) + '*', Entry) then begin
    try
      Result := True;
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then begin Result := False; exit; end;
      until not FindNext(Entry);
    finally FindClose(Entry); end;
  end;
end;

function HasUnsafeDescendants(Path: String): Boolean;
var Entry: TFindRec; Child: String;
begin
  Result := True;
  if not FindFirst(AddBackslash(Path) + '*', Entry) then exit;
  try
    Result := False;
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then begin
        Child := AddBackslash(Path) + Entry.Name;
        if ((Entry.Attributes and $400) <> 0) or
           (((Entry.Attributes and $10) <> 0) and HasUnsafeDescendants(Child)) then begin
          Result := True;
          exit;
        end;
      end;
    until not FindNext(Entry);
  finally FindClose(Entry); end;
end;

function IsWithin(Path, Parent: String): Boolean;
begin
  Result := (CompareText(Path, Parent) = 0) or (CompareText(Copy(AddBackslash(Path), 1, Length(AddBackslash(Parent))), AddBackslash(Parent)) = 0);
end;

function TryParseProductVersion(Value: String; var Packed: Int64): Boolean;
var I, Start, Count, Number, Digit: Integer; Part: String; Parts: array of Integer;
begin
  Result := False;
  SetArrayLength(Parts, 4);
  Start := 1; Count := 0;
  for I := 1 to Length(Value) + 1 do begin
    if I <= Length(Value) then begin
      if Value[I] <> '.' then continue;
    end;
    if Count >= 4 then exit;
    Part := Copy(Value, Start, I - Start);
    if (Length(Part) = 0) or (Length(Part) > 5) then exit;
    for Digit := 1 to Length(Part) do
      if (Part[Digit] < '0') or (Part[Digit] > '9') then exit;
    Number := StrToInt(Part);
    if Number > 65535 then exit;
    Parts[Count] := Number; Count := Count + 1; Start := I + 1;
  end;
  if Count < 3 then exit;
  Packed := PackVersionComponents(Parts[0], Parts[1], Parts[2], Parts[3]);
  Result := True;
end;

procedure ReleaseProductLock;
var I: Integer;
begin
  if SessionLock <> 0 then begin CloseHandle(SessionLock); SessionLock := 0; end;
  for I := GetArrayLength(DirectoryLocks) - 1 downto 0 do CloseHandle(DirectoryLocks[I]);
  SetArrayLength(DirectoryLocks, 0);
end;

function PinDirectory(Path: String; CreateIt: Boolean): Boolean;
var Parent: String; Handle: THandle; Info: TFileInformation; Index: Integer;
begin
  Result := False;
  Path := RemoveBackslashUnlessRoot(ExpandFileName(Path));
  Parent := ExtractFileDir(Path);
  if (Parent <> '') and (CompareText(Parent, Path) <> 0) then
    if not PinDirectory(Parent, CreateIt) then exit;
  if not DirExists(Path) then begin
    if not CreateIt or not CreateDir(Path) then exit;
  end;
  Handle := CreateFile(Path, $81, 3, 0, 3, $02200000, 0);
  if Handle = THandle(-1) then exit;
  if not GetFileInformationByHandle(Handle, Info) or ((Info.Attributes and $400) <> 0) or ((Info.Attributes and $10) = 0) then begin
    CloseHandle(Handle); exit;
  end;
  Index := GetArrayLength(DirectoryLocks); SetArrayLength(DirectoryLocks, Index + 1); DirectoryLocks[Index] := Handle;
  Result := True;
end;

function AcquireProductLock: Boolean;
var Root, Allowed, Locks, LockPath: String; Info: TFileInformation;
begin
  Result := False;
#ifdef QAAppId
  Root := RemoveBackslashUnlessRoot(ExpandFileName('{#QADataRoot}'));
  Allowed := RemoveBackslashUnlessRoot(ExpandFileName('{#SourcePath}\..\tests\.work'));
  if not IsWithin(Root, Allowed) or (CompareText(Root, Allowed) = 0) then exit;
#else
  Root := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{localappdata}\NianLinkProduct')));
#endif
  if HasLinkedAncestor(Root) then exit;
  Locks := AddBackslash(Root) + 'Locks';
  if not PinDirectory(Locks, True) then begin ReleaseProductLock; exit; end;
  LockPath := AddBackslash(Locks) + '{#Role}.lock';
  SessionLock := CreateFile(LockPath, $C0000000, 0, 0, 4, $00200080, 0);
  if SessionLock = THandle(-1) then begin SessionLock := 0; ReleaseProductLock; exit; end;
  if not GetFileInformationByHandle(SessionLock, Info) or ((Info.Attributes and $410) <> 0) then begin ReleaseProductLock; exit; end;
  Result := True;
end;

#ifdef QARacePhase
// Deliberately exposed only in separately compiled QA installers for race reproduction.
function WaitForQaRace: Boolean;
var Root, Ready, Release: String; I: Integer;
begin
  Result := False;
  Root := RemoveBackslashUnlessRoot(ExpandFileName('{#QADataRoot}'));
  Ready := AddBackslash(Root) + 'race-ready-{#QARacePhase}';
  Release := AddBackslash(Root) + 'race-release-{#QARacePhase}';
  if not SaveStringToFile(Ready, 'ready', False) then exit;
  for I := 1 to 300 do begin
    if FileExists(Release) then begin Result := True; exit; end;
    Sleep(100);
  end;
end;
#endif

function InitializeSetup: Boolean;
begin
#ifdef StaticOnly
  SuppressibleMsgBox('此文件仅用于内部静态核验，尚未完成发布验证，不能安装。', mbInformation, MB_OK, IDOK);
  Result := False;
  exit;
#endif
#ifdef QAAppId
  Result := True;
#else
  Result := NianWindowsRuntimesPresent;
  if not Result then exit;
#endif
  Result := AcquireProductLock;
  if not Result then SuppressibleMsgBox('年年互联正在运行或资料目录无法安全访问。请先退出程序后重试。', mbError, MB_OK, IDOK);
end;

procedure DeinitializeSetup;
begin
  ReleaseProductLock;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Target, Previous, Expected, ProfileRoot, PreviousVersion, UninstallKey: String;
    Owner: AnsiString; Registered, HasRegistration: Boolean; InstalledVersion, NewVersion: Int64;
begin
  Result := '';
  Target := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  ProfileRoot := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{localappdata}\NianLinkProduct\Profiles')));
  UninstallKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductId}_is1';
  HasRegistration := RegKeyExists(HKCU, UninstallKey);
  Registered := RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', Previous);
  if Registered and (Previous <> '') then Previous := RemoveBackslashUnlessRoot(ExpandFileName(Previous));
  if (CompareText(Target, ExtractFileDrive(Target) + '\') = 0) or
     IsWithin(Target, ProfileRoot) or IsWithin(ProfileRoot, Target) then
    Result := '安装目录不能是磁盘根目录或程序资料目录。'
  else if HasLinkedAncestor(Target) then
    Result := '安装目录包含链接，无法安全安装。'
  else if DirExists(Target) and HasUnsafeDescendants(Target) then
    Result := '安装目录包含链接或无法读取，无法安全安装。'
  else if HasRegistration and (not Registered or (Previous = '')) then
    Result := '无法确认已安装位置，未更改现有程序。请先检查已安装的软件。'
  else if Registered and (CompareText(Target, Previous) <> 0) then
    Result := '此版本已安装在其他目录。请升级原目录，或先卸载后再选择新位置。'
  else if Registered and (not RegQueryStringValue(HKCU, UninstallKey, 'DisplayVersion', PreviousVersion) or
    not TryParseProductVersion(PreviousVersion, InstalledVersion) or not TryParseProductVersion('{#AppVersion}', NewVersion)) then
    Result := '无法确认已安装的版本，未更改现有程序。请先检查已安装的软件。'
  else if Registered and (ComparePackedVersion(NewVersion, InstalledVersion) < 0) then
    Result := '已安装更新版本，不能用旧版本覆盖。'
  else if DirExists(Target) and not IsEmptyDirectory(Target) then begin
    Expected := '{#ProductId}|{#Role}';
    if not Registered or not LoadStringFromFile(AddBackslash(Target) + '.nianlink-install-owner', Owner) or (String(Owner) <> Expected) then
      Result := '所选目录已有其他文件。请选择一个空目录，避免覆盖现有内容。';
  end;
#ifdef QARacePhase
  #if QARacePhase == "install"
  if (Result = '') and not WaitForQaRace then Result := '隔离竞态测试未完成。';
  #endif
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and not SaveStringToFile(ExpandConstant('{app}\.nianlink-install-owner'), '{#ProductId}|{#Role}', False) then
    RaiseException('无法记录安装目录，安装未完成。');
end;

function InitializeUninstall: Boolean;
var Target: String;
begin
  Target := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  Result := DirExists(Target) and not HasLinkedAncestor(Target) and not HasUnsafeDescendants(Target);
  if not Result then begin SuppressibleMsgBox('安装目录包含链接或无法读取，无法安全卸载。请先检查安装目录。', mbError, MB_OK, IDOK); exit; end;
  Result := AcquireProductLock;
  if not Result then SuppressibleMsgBox('年年互联正在运行或资料目录无法安全访问。请先退出程序后重试。', mbError, MB_OK, IDOK);
#ifdef QAPinExperiment
  if Result then begin QaPinStart := GetArrayLength(DirectoryLocks); Result := PinDirectory(AddBackslash(Target) + 'App', False); end;
#endif
#ifdef QARacePhase
  #if QARacePhase == "uninstall"
  if Result then Result := WaitForQaRace;
  #endif
#endif
end;

#ifdef QAPinExperiment
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var I: Integer;
begin
  if CurUninstallStep = usPostUninstall then begin
    for I := GetArrayLength(DirectoryLocks) - 1 downto QaPinStart do CloseHandle(DirectoryLocks[I]);
    SetArrayLength(DirectoryLocks, QaPinStart);
    RemoveDir(ExpandConstant('{app}\App'));
  end;
end;
#endif

#ifndef QAAppId
  #if Role == "Host"
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Entry, Executable, RunKey: String;
begin
  if CurUninstallStep <> usUninstall then exit;
  RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
  Executable := '"' + ExpandConstant('{app}\App\NianLink.DiscoveryPortable.exe') + '"';
  if RegQueryStringValue(HKCU, RunKey, 'NianLinkMultiDevice', Entry) and
     ((CompareText(Entry, Executable) = 0) or (CompareText(Entry, Executable + ' --product') = 0)) then
    RegDeleteValue(HKCU, RunKey, 'NianLinkMultiDevice');
end;
  #endif
#endif

procedure DeinitializeUninstall;
begin
  ReleaseProductLock;
end;
