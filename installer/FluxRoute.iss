; ═══ Ревью 2: версия обязательна. Раньше при ручной сборке без /DAppVersion получался
; installer с версией 0.0.0 — молчаливо неверный артефакт. Теперь сборка падает с подсказкой.
#ifndef AppVersion
  #error AppVersion не задан. Соберите installer командой: ISCC.exe /DAppVersion=X.Y.Z installer\FluxRoute.iss
#endif

#define AppName "FluxRoute"
#define AppPublisher "klondike0x"
#define AppExeName "FluxRoute.exe"

[Setup]
AppId={{7F3D6B3D-2E77-4A86-9E65-7A9E14A1D7F0}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/klondike0x/FluxRoute
AppSupportURL=https://github.com/klondike0x/FluxRoute/issues
AppUpdatesURL=https://github.com/klondike0x/FluxRoute/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\installer-output
OutputBaseFilename=FluxRoute-v{#AppVersion}-installer
SetupIconFile=..\FluxRoute\Resources\FluxRoute.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
ChangesAssociations=no
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany={#AppPublisher}
VersionInfoDescription=FluxRoute installer
VersionInfoCopyright=Copyright (c) {#AppPublisher}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные ярлыки:"; Flags: unchecked

[Files]
; ═══ v1.7.2 (issue #100): installer обновляет ровно тот же набор файлов, что и portable-заменщик.
; Папки engine/ (движок Flowseal, он же bin\WinDivert64.sys) и mods/ принадлежат пользователю:
; их файлы нельзя перезаписывать при обновлении приложения — подмена драйвера у ещё загруженного
; WinDivert ломала запуск winws.exe до перезагрузки Windows, а установленные моды терялись.
; Bundled engine\flowseal-pin.txt обновляется отдельно как метаданные доверия релиза. Моды ставит
; пользователь. Тот же список каталогов
; используется в AppUpdateCopyPolicy.PreservedDirectories; расхождение ловит тест
; InstallerPackageContractTests.
;
; 1. Корневые файлы приложения (без вложенных каталогов, поэтому engine/ и mods/ сюда не попадают).
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion
; 2. Ресурсные каталоги локализаций: перечислены явно, чтобы никакой wildcard не затронул engine/ и mods/.
;    skipifsourcedoesntexist — в single-file публикации эти каталоги могут быть пустыми, и компилятор
;    не должен падать из-за отсутствия файлов.
Source: "..\publish\cs\*"; DestDir: "{app}\cs"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\de\*"; DestDir: "{app}\de"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\es\*"; DestDir: "{app}\es"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\fr\*"; DestDir: "{app}\fr"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\it\*"; DestDir: "{app}\it"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\ja\*"; DestDir: "{app}\ja"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\ko\*"; DestDir: "{app}\ko"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\pl\*"; DestDir: "{app}\pl"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\pt-BR\*"; DestDir: "{app}\pt-BR"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\ru\*"; DestDir: "{app}\ru"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\sv\*"; DestDir: "{app}\sv"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\tr\*"; DestDir: "{app}\tr"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\zh-CN\*"; DestDir: "{app}\zh-CN"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\zh-Hans\*"; DestDir: "{app}\zh-Hans"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\publish\zh-Hant\*"; DestDir: "{app}\zh-Hant"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
; 3. Файлы движка и моды — только для НОВОЙ установки. На обновлении каталоги уже существуют,
;    и Check пропускает вложенный набор; только bundled pin выше копируется отдельно.
Source: "..\publish\engine\*"; DestDir: "{app}\engine"; Check: EngineDirectoryMissing; Flags: ignoreversion recursesubdirs createallsubdirs onlyifdoesntexist skipifsourcedoesntexist
Source: "..\publish\mods\*"; DestDir: "{app}\mods"; Check: ModsDirectoryMissing; Flags: ignoreversion recursesubdirs createallsubdirs onlyifdoesntexist skipifsourcedoesntexist
; Pin — метаданные доверия Fluxseal, а не пользовательский файл движка: обновляется отдельно,
; остальные файлы существующего engine/ остаются нетронутыми.
Source: "..\publish\engine\flowseal-pin.txt"; DestDir: "{app}\engine"; Flags: ignoreversion skipifsourcedoesntexist

[Registry]
Root: HKLM; Subkey: "Software\FluxRoute"; ValueType: string; ValueName: "InstallLocation"; ValueData: "{app}"; Flags: uninsdeletekey

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Запустить {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
{ ═══ v1.7.2 (issue #100): движок и моды ставим только в НОВУЮ установку.
  Inno Setup вызывает Check для каждого файла записи, поэтому состояние каталога замеряем один раз
  (до копирования первого файла) и запоминаем: иначе первый же скопированный файл создавал бы
  каталог, и остальные файлы записи пропускались бы. При обновлении каталог уже существует —
  пользовательские engine/ и mods/ не трогаем вообще (как /XD engine mods в portable-заменщике). }
var
  EngineDirectoryAbsent: Boolean;
  EngineDirectoryProbed: Boolean;
  ModsDirectoryAbsent: Boolean;
  ModsDirectoryProbed: Boolean;

function EngineDirectoryMissing: Boolean;
begin
  if not EngineDirectoryProbed then
  begin
    EngineDirectoryProbed := True;
    EngineDirectoryAbsent := not DirExists(ExpandConstant('{app}\engine'));
  end;

  Result := EngineDirectoryAbsent;
end;

function ModsDirectoryMissing: Boolean;
begin
  if not ModsDirectoryProbed then
  begin
    ModsDirectoryProbed := True;
    ModsDirectoryAbsent := not DirExists(ExpandConstant('{app}\mods'));
  end;

  Result := ModsDirectoryAbsent;
end;
