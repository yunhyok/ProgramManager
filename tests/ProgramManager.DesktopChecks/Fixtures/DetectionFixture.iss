; Sample setup programs for scripts\test-install-detection.ps1 (CI runners only).
; They install one existing program file under another name, so the detection of installed programs can be
; checked against what a real Inno Setup installer writes. Nothing here is shipped.
;
; Without further defines the sample installs for the current user and records itself under HKEY_CURRENT_USER.
; AllUsers makes it require administrator rights, as Inno Setup does by default: it then installs under
; Program Files and records itself under HKEY_LOCAL_MACHINE, in the 32-bit view unless Bits64 is defined too.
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
#ifndef AppGuid
  #define AppGuid "6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A11"
#endif
#define AppIdValue "{{" + AppGuid + "}"
#define AppName "Fixture Tool Suite"
#define AppExe "Fixture Tool.exe"

[Setup]
AppId={#AppIdValue}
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
#ifdef AllUsers
PrivilegesRequired=admin
#else
PrivilegesRequired=lowest
#endif
#ifdef Bits64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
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
