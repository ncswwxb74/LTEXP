#ifndef Distribution
#error Build with build.ps1 -Installer
#endif
#ifndef AppVersion
#define AppVersion "0.1.0"
#endif
[Setup]
AppId={{F78760B9-8D49-46F3-8229-D89767A31482}
AppName=LTEXP
AppVersion={#AppVersion}
AppPublisher=LTEXP contributors
DefaultDirName={localappdata}\Programs\LTEXP
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=LTEXP-{#AppVersion}-setup
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\LTEXP.exe
[Files]
Source: "{#Distribution}\*"; DestDir: "{app}"; Excludes: "out-test\*"; Flags: recursesubdirs createallsubdirs ignoreversion
[Icons]
Name: "{autoprograms}\LTEXP"; Filename: "{app}\LTEXP.exe"; WorkingDir: "{app}"

