#ifndef AppVersion
  #error AppVersion must be supplied by build.ps1
#endif

[Setup]
AppId={{4EC8F29E-392F-4BA2-8A6C-13A69DAE24F0}
AppName=MarkItDown Desktop
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}.0
DefaultDirName={localappdata}\Programs\MarkItDown Desktop
DefaultGroupName=MarkItDown Desktop
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\MarkItDown-Desktop.exe
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
ChangesAssociations=yes
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\src\app.ico

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.ExplorerVerb=Преобразовать в Markdown (.md)
english.ExplorerVerb=Convert to Markdown (.md)

[Files]
Source: "{#ProgramFile}"; DestDir: "{app}"; DestName: "MarkItDown-Desktop.exe"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\MarkItDown Desktop"; Filename: "{app}\MarkItDown-Desktop.exe"
Name: "{usersendto}\{cm:ExplorerVerb}"; Filename: "{app}\MarkItDown-Desktop.exe"; Parameters: "--convert-here"

[Registry]
#include RegistryFile
