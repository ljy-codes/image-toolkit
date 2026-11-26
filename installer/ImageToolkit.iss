#ifndef MyAppVersion
  #define MyAppVersion "3.2.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif
#ifndef InstallerOutput
  #define InstallerOutput "..\artifacts\installer"
#endif
#ifndef SourceRoot
  #define SourceRoot ".."
#endif

#define MyAppName "苏影枢"
#define MyAppPublisher "ljy-codes"
#define MyAppExeName "ImageToolkit.App.exe"

[Setup]
AppId={{8A3B086E-61AF-4EAC-B3F8-E7CB35A0F11D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\ImageToolkit
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir={#InstallerOutput}
OutputBaseFilename=ImageToolkitSetup
Compression=lzma2
SolidCompression=yes
; Inno Setup 6.7+ built-in dark style covers Setup and Uninstall controls.
WizardStyle=modern dark polar includetitlebar
WizardBackColor=#141D26
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoProductName={#MyAppName}
SetupIconFile={#SourceRoot}\src\ImageToolkit.App\Assets\ImageToolkit.ico
#ifdef SignToolCommand
SignTool={#SignToolCommand}
SignedUninstaller=yes
#endif

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\docs\licenses\*"; DestDir: "{app}\docs\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\docs\assistant-model.md"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "{#SourceRoot}\docs\assistant-knowledge-storage.md"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "{#SourceRoot}\docs\releases\v3.0.0*.md"; DestDir: "{app}\docs\releases"; Flags: ignoreversion
Source: "{#SourceRoot}\docs\releases\v3.2.0*.md"; DestDir: "{app}\docs\releases"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
type
  TCleanupScope = (cleanupNone, cleanupAssistant, cleanupAll);
  { WIN32_FIND_DATAW: fixed-width UTF-16 buffers, not managed Pascal strings. }
  TCleanupFindData = record
    Attributes: LongWord;
    CreationTime, LastAccessTime, LastWriteTime: TFileTime;
    SizeHigh, SizeLow, Reserved0, Reserved1: LongWord;
    FileName: array[0..259] of Word;
    AlternateFileName: array[0..13] of Word;
  end;

const
  INVALID_FILE_ATTRIBUTES = $FFFFFFFF;
  CleanupFileNotFound = 2;
  CleanupPathNotFound = 3;
  CleanupNoMoreFiles = 18;
  MaxCleanupDepth = 64;
  MaxCleanupEntries = 100000;

var
  SelectedCleanup: TCleanupScope;
  AssistantCheck, AllDataCheck: TNewCheckBox;
  CleanupSummary: TNewStaticText;

function CleanupGetFileAttributes(const FileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';
{ Inno 6.7.3's Setup/Uninstall process is 32-bit, even in x64 install mode. }
function CleanupFindFirst(const Pattern: String; var Data: TCleanupFindData): Longint;
  external 'FindFirstFileW@kernel32.dll stdcall';
function CleanupFindNext(Handle: Longint; var Data: TCleanupFindData): Boolean;
  external 'FindNextFileW@kernel32.dll stdcall';
function CleanupFindClose(Handle: Longint): Boolean;
  external 'FindClose@kernel32.dll stdcall';

function CleanupDirectory(Scope: TCleanupScope): String;
begin
  Result := '';
  case Scope of
    cleanupAssistant: Result := ExpandConstant('{localappdata}\ImageToolkit\assistant');
    cleanupAll: Result := ExpandConstant('{localappdata}\ImageToolkit');
  end;
end;

function NewCleanupForm(const Title: String; Height: Integer): TSetupForm;
begin
  { CreateCustomForm inherits the uninstall font and modern dark polar style,
    including titlebar/borders. Do not override the high-contrast accessibility
    fallback or /NOSTYLE. No external theme DLL is loaded. Inno Setup 6.7.3+. }
  Result := CreateCustomForm(ScaleX(620), ScaleY(Height), False, False);
  Result.Caption := Title;
  Result.BorderStyle := bsDialog;
  Result.Position := poScreenCenter;
end;

function CleanupText(Form: TSetupForm; const Text: String;
  Top, Height: Integer; Heading: Boolean): TNewStaticText;
begin
  Result := TNewStaticText.Create(Form);
  Result.Parent := Form;
  Result.AutoSize := False;
  Result.WordWrap := True;
  Result.SetBounds(ScaleX(28), ScaleY(Top), ScaleX(564), ScaleY(Height));
  Result.Caption := Text;
  if Heading then
  begin
    Result.Font.Size := 16;
    Result.Font.Style := [fsBold];
  end;
end;

function CleanupButton(Form: TSetupForm; const Text: String;
  Left, Top, ModalResult: Integer): TNewButton;
begin
  Result := TNewButton.Create(Form);
  Result.Parent := Form;
  Result.SetBounds(ScaleX(Left), ScaleY(Top), ScaleX(164), ScaleY(34));
  Result.Caption := Text;
  Result.ModalResult := ModalResult;
end;

function CleanupDetails(Form: TSetupForm; const Text: String): TNewMemo;
begin
  { Scrollable/read-only so long profile paths and failure details remain visible. }
  Result := TNewMemo.Create(Form);
  Result.Parent := Form;
  Result.SetBounds(ScaleX(28), ScaleY(86), ScaleX(564), ScaleY(182));
  Result.ReadOnly := True;
  Result.ScrollBars := ssVertical;
  Result.WordWrap := True;
  Result.Text := Text;
end;

function ShowCleanupConfirmation(Scope: TCleanupScope): Boolean;
var
  Form: TSetupForm;
  CancelButton: TNewButton;
  Description: String;
begin
  Result := False;
  if Scope = cleanupNone then exit;
  Form := NewCleanupForm('苏影枢 · 确认不可恢复的清理', 336);
  try
    CleanupText(Form, '请再次确认删除范围', 26, 36, True);
    if Scope = cleanupAssistant then
      Description := '仅清除AI助手知识与记录。保留助手模型、抠图模型和其他配置。'
    else
      Description := '清除全部用户数据（包含助手知识与记录、配置、方案、日志及应用目录内的模型副本）。';
    CleanupDetails(Form, Description + #13#10 + #13#10 +
      '即将永久删除以下整个目录及内容，不进入回收站，不可恢复：' + #13#10 +
      CleanupDirectory(Scope) + #13#10 + #13#10 +
      '不会根据配置或对话中记录的路径删除外部原图或模型源文件。' + #13#10 +
      '请先关闭苏影枢及相关助手进程；若仍需备份，请返回并取消卸载。');
    CleanupButton(Form, '确认永久删除', 428, 282, mrOk);
    CancelButton := CleanupButton(Form, '返回，不确认删除', 252, 282, mrCancel);
    CancelButton.Default := True;
    CancelButton.Cancel := True;
    Form.ActiveControl := CancelButton;
    Result := Form.ShowModal = mrOk;
  finally
    Form.Free;
  end;
end;

procedure ShowCleanupFailure(const Directory, Reason: String);
var
  Form: TSetupForm;
  CloseButton: TNewButton;
begin
  Log('User data cleanup incomplete: ' + Directory + ' - ' + Reason);
  if UninstallSilent then exit;
  Form := NewCleanupForm('苏影枢 · 数据清理未完成', 336);
  try
    CleanupText(Form, '未能彻底清除所选数据', 26, 36, True);
    CleanupDetails(Form, Reason + #13#10 + #13#10 +
      '目标目录：' + #13#10 + Directory + #13#10 + #13#10 +
      '可能已删除部分数据，其余数据仍保留；程序卸载完成不代表数据已清空。' + #13#10 +
      '请关闭占用文件的程序，再检查此固定目录。若存在符号链接或目录联接，' +
      '请勿进入其目标目录或直接递归删除。不会安排重启后删除。');
    CloseButton := CleanupButton(Form, '我知道了', 428, 282, mrOk);
    CloseButton.Default := True;
    CloseButton.Cancel := True;
    Form.ActiveControl := CloseButton;
    Form.ShowModal;
  finally
    Form.Free;
  end;
end;

function IsSafeDirectoryChain(const Directory: String): Boolean;
var
  Parent: String;
  Attributes: LongWord;
begin
  Result := False;
  { Only a local absolute drive path. Inspect parents BEFORE accessing children;
    reject redirected profiles, junctions, mount points and unknown attributes. }
  if Length(Directory) < 3 then exit;
  if (Directory[2] <> ':') or (Directory[3] <> '\') then exit;
  if Length(Directory) > 3 then
  begin
    Parent := ExtractFileDir(Directory);
    if (Parent = Directory) or (Parent = '') then exit;
    if not IsSafeDirectoryChain(Parent) then exit;
  end;
  Attributes := CleanupGetFileAttributes(Directory);
  if Attributes = INVALID_FILE_ATTRIBUTES then exit;
  if (Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then exit;
  Result := (Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0;
end;

function IsSafeCleanupTree(const Directory: String; Depth: Integer;
  var Entries: Integer): Boolean;
var
  Data: TCleanupFindData;
  Handle: Longint;
  Name, Child: String;
  Index, ErrorCode: Integer;
begin
  Result := False;
  if (Depth > MaxCleanupDepth) or (Entries > MaxCleanupEntries) then exit;
  if not IsSafeDirectoryChain(Directory) then exit;
  Handle := CleanupFindFirst(AddBackslash(Directory) + '*', Data);
  if Handle = -1 then
  begin
    ErrorCode := DLLGetLastError;
    { ERROR_FILE_NOT_FOUND is a successful empty search only after the path
      itself was validated, and must be revalidated before allowing deletion. }
    if ErrorCode = CleanupFileNotFound then
      Result := IsSafeDirectoryChain(Directory);
    exit;
  end;
  try
    while True do
    begin
      Name := '';
      for Index := 0 to 259 do
      begin
        if Data.FileName[Index] = 0 then break;
        Name := Name + Chr(Data.FileName[Index]);
      end;
      if (Name <> '.') and (Name <> '..') then
      begin
        Entries := Entries + 1;
        if Entries > MaxCleanupEntries then exit;
        if Name = '' then exit;
        { Reject Win32-ambiguous names instead of deleting an aliased path. }
        if (Pos('\', Name) <> 0) or (Pos('/', Name) <> 0) or
           (Pos(':', Name) <> 0) then exit;
        if (Name[Length(Name)] = '.') or (Name[Length(Name)] = ' ') then exit;
        if (Data.Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then exit;
        Child := AddBackslash(Directory) + Name;
        if (Data.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          if not IsSafeCleanupTree(Child, Depth + 1, Entries) then exit;
      end;
      if not CleanupFindNext(Handle, Data) then
      begin
        { Unlike the Boolean script FindNext, the native call lets us
          distinguish normal EOF from access/I/O errors without losing errno. }
        ErrorCode := DLLGetLastError;
        Result := ErrorCode = CleanupNoMoreFiles;
        exit;
      end;
    end;
  finally
    CleanupFindClose(Handle);
  end;
end;

procedure DeleteSelectedUserData(Scope: TCleanupScope);
var
  Directory, UserRoot: String;
  Attributes: LongWord;
  Entries, ErrorCode: Integer;
begin
  Directory := CleanupDirectory(Scope);
  if Directory = '' then exit;
  UserRoot := CleanupDirectory(cleanupAll);
  try
    if not IsSafeDirectoryChain(ExtractFileDir(UserRoot)) then
    begin
      ShowCleanupFailure(Directory, '上级路径含重解析点、不可访问或不是受支持的本地目录，已拒绝清理。');
      exit;
    end;
    Attributes := CleanupGetFileAttributes(UserRoot);
    if Attributes = INVALID_FILE_ATTRIBUTES then
    begin
      ErrorCode := DLLGetLastError;
      if (ErrorCode = CleanupFileNotFound) or (ErrorCode = CleanupPathNotFound) then exit;
      ShowCleanupFailure(Directory, '无法读取用户数据目录属性，已拒绝清理。');
      exit;
    end;
    if not IsSafeDirectoryChain(UserRoot) then
    begin
      ShowCleanupFailure(Directory, '用户数据路径含重解析点或不可访问，已拒绝清理。');
      exit;
    end;
    Attributes := CleanupGetFileAttributes(Directory);
    if Attributes = INVALID_FILE_ATTRIBUTES then
    begin
      ErrorCode := DLLGetLastError;
      if (ErrorCode = CleanupFileNotFound) or (ErrorCode = CleanupPathNotFound) then exit;
      ShowCleanupFailure(Directory, '无法读取所选目录属性，已拒绝清理。');
      exit;
    end;
    Entries := 0;
    if not IsSafeCleanupTree(Directory, 0, Entries) then
    begin
      ShowCleanupFailure(Directory, '目录检查未通过：可能存在重解析点、访问错误、异常名称或超出安全扫描上限。');
      exit;
    end;
    { Recheck ancestors at the destructive boundary. Inno DelTree itself does
      not recurse into reparse directories. Path preflight is not an atomic
      defense against a hostile process changing the tree concurrently. }
    if not IsSafeDirectoryChain(Directory) then
    begin
      ShowCleanupFailure(Directory, '清理前路径状态已变化，已拒绝清理。');
      exit;
    end;
    if not DelTree(Directory, True, True, True) then
    begin
      ShowCleanupFailure(Directory, '文件被占用、权限不足或删除过程中发生错误。');
      exit;
    end;
    Attributes := CleanupGetFileAttributes(Directory);
    ErrorCode := DLLGetLastError;
    if (Attributes <> INVALID_FILE_ATTRIBUTES) or
       ((ErrorCode <> CleanupFileNotFound) and (ErrorCode <> CleanupPathNotFound)) then
      ShowCleanupFailure(Directory, '删除后目录仍存在、被重新创建或无法确认其已移除。');
  except
    ShowCleanupFailure(Directory, '清理发生异常：' + GetExceptionMessage);
  end;
end;

procedure CleanupSelectionChanged(Sender: TObject);
begin
  if (Sender = AssistantCheck) and AssistantCheck.Checked then
    AllDataCheck.Checked := False;
  if (Sender = AllDataCheck) and AllDataCheck.Checked then
    AssistantCheck.Checked := False;
  if AllDataCheck.Checked then
    CleanupSummary.Caption := '当前选择：清除全部用户数据，包含AI助手知识与记录；需要再次确认。'
  else if AssistantCheck.Checked then
    CleanupSummary.Caption := '当前选择：只清除AI助手知识与记录，保留模型和其他配置；需要再次确认。'
  else
    CleanupSummary.Caption := '当前选择：保留全部用户数据，仅卸载程序。';
end;

function ShowCleanupSelection: Boolean;
var
  Form: TSetupForm;
  CancelButton: TNewButton;
  PendingScope: TCleanupScope;
begin
  Result := False;
  SelectedCleanup := cleanupNone;
  Form := NewCleanupForm('苏影枢 · 卸载与数据保留', 510);
  try
    CleanupText(Form, '卸载程序，数据由你决定', 26, 38, True);
    CleanupText(Form, '默认清除全部应用数据。可取消勾选以保留数据；删除不进入回收站、不可恢复。' +
      '请先备份并关闭应用。两项互斥，“全部”覆盖助手清理范围。', 78, 54, False);
    AssistantCheck := TNewCheckBox.Create(Form);
    AssistantCheck.Parent := Form;
    AssistantCheck.SetBounds(ScaleX(28), ScaleY(144), ScaleX(564), ScaleY(26));
    AssistantCheck.Caption := '清除AI助手知识与记录';
    AssistantCheck.Checked := False;
    AssistantCheck.OnClick := @CleanupSelectionChanged;
    CleanupText(Form, '仅删除 ImageToolkit\assistant 整个目录：knowledge、.db/journal/temp/json、' +
      '偏好、对话和开关。保留 assistant-models、原图、其他配置及抠图模型。', 178, 66, False);
    AllDataCheck := TNewCheckBox.Create(Form);
    AllDataCheck.Parent := Form;
    AllDataCheck.SetBounds(ScaleX(28), ScaleY(258), ScaleX(564), ScaleY(26));
    AllDataCheck.Caption := '清除全部用户数据';
    AllDataCheck.Checked := True;
    AllDataCheck.OnClick := @CleanupSelectionChanged;
    CleanupText(Form, '删除当前用户 LocalAppData\ImageToolkit 内的全部数据：助手知识与记录、配置、方案、日志、' +
      '助手模型副本及抠图模型。不会沿配置中的路径删除外部原图或模型源文件。', 292, 68, False);
    CleanupSummary := CleanupText(Form, '', 380, 48, False);
    CleanupSelectionChanged(nil);
    CleanupButton(Form, '继续卸载', 428, 452, mrOk);
    CancelButton := CleanupButton(Form, '取消卸载', 252, 452, mrCancel);
    CancelButton.Default := True;
    CancelButton.Cancel := True;
    Form.ActiveControl := CancelButton;
    while Form.ShowModal = mrOk do
    begin
      PendingScope := cleanupNone;
      if AllDataCheck.Checked then PendingScope := cleanupAll
      else if AssistantCheck.Checked then PendingScope := cleanupAssistant;
      if PendingScope <> cleanupNone then
      begin
        if not ShowCleanupConfirmation(PendingScope) then continue;
      end;
      SelectedCleanup := PendingScope;
      Result := True;
      exit;
    end;
  finally
    Form.Free;
  end;
end;

function HasPurgeUserDataFlag: Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
    if CompareText(ParamStr(Index), '/PURGEUSERDATA') = 0 then
    begin
      Result := True;
      exit;
    end;
end;

function InitializeUninstall: Boolean;
begin
  SelectedCleanup := cleanupNone;
  Result := True;
  if UninstallSilent then
  begin
    { Only an explicit flag opts unattended uninstall into fixed-root cleanup. }
    if HasPurgeUserDataFlag then SelectedCleanup := cleanupAll;
    exit;
  end;
  { Inno applies WizardStyle before this event. Its remaining built-in
    uninstall confirmation/result dialogs also inherit that dark style. }
  Result := ShowCleanupSelection;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Scope: TCleanupScope;
begin
  if (CurUninstallStep = usPostUninstall) and
     (SelectedCleanup <> cleanupNone) then
  begin
    Scope := SelectedCleanup;
    SelectedCleanup := cleanupNone;
    DeleteSelectedUserData(Scope);
  end;
end;
