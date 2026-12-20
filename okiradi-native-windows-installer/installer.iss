; オキラジ録音スタジオ Inno Setup 6 日本語インストーラー定義
[Setup]
AppId={{9F5D4A31-8540-4B1B-9F7A-0A1B4D185400}
AppName=オキラジ録音スタジオ
AppVersion=1.0.0
AppPublisher=Okiradi Desktop Studio
DefaultDirName={autopf}\OkiradiStudio
DefaultGroupName=オキラジ録音スタジオ
OutputDir=dist
OutputBaseFilename=Okiradi-Studio-Setup-1.0.0
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "デスクトップにショートカットを作成する"; GroupDescription: "追加アイコン:"

[Files]
Source: "build\OkiradiStudio.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "build\ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "build\ffplay.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\オキラジ録音スタジオ"; Filename: "{app}\OkiradiStudio.exe"
Name: "{autodesktop}\オキラジ録音スタジオ"; Filename: "{app}\OkiradiStudio.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\OkiradiStudio.exe"; Description: "オキラジ録音スタジオを起動する"; Flags: nowait postinstall skipifsilent
