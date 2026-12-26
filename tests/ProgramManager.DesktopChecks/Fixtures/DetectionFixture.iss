; Sample setup programs for scripts\test-install-detection.ps1 (CI runners only).
; They install one existing Windows tool under another name for the current user, so the detection of
; installed programs can be checked against what a real Inno Setup installer writes. Nothing here is shipped.
#ifndef AppVersion
  #error AppVersion is required.
#endif
#ifndef OutputName
  #error OutputName is required.
#endif
#ifndef OutputDir
  #error OutputDir is required.
#endif
#ifndef Payload
  #error Payload is required.
#endif
#define AppName "Fixture Tool Suite"
#define AppExe "Fixture Tool.exe"

[Setup]
AppId={{6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A11}
AppName={#AppName}
AppVersion={#AppVersion}
#ifdef TitleWithWord
; The title Inno Setup 6 gives the uninstall record by default ("<name> version <version>" in the setup
; language), spelled out so that this form is checked whatever the compiler's own default is.
AppVerName={cm:NameAndVersion,{#AppName},{#AppVersion}}
#endif
AppPublisher=Program Manager checks
DefaultDirName={autopf}\Program Manager Detection Fixture
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir={#OutputDir}
OutputBaseFilename={#OutputName}
Compression=lzma2
#ifdef WithIcon
UninstallDisplayIcon={app}\{#AppExe}
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Files]
Source: "{#Payload}"; DestDir: "{app}"; DestName: "{#AppExe}"; Flags: ignoreversion
#ifdef Helper
Source: "{#Payload}"; DestDir: "{app}"; DestName: "Fixture Helper.exe"; Flags: ignoreversion
#endif

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
