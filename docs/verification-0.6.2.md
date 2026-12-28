# Program Manager 0.6.2 검증 기록

Windows 10에서 배포 카탈로그의 프로그램을 설치할 때 인스톨러가 권한 부족으로 설치 폴더를 생성하지 못하던 문제를 수정했습니다.

## 원인

- Program Manager는 일반 사용자 권한(`asInvoker`)으로 실행됩니다.
- 0.6.1까지 배포 카탈로그에서 설치 프로그램을 실행할 때 `ProcessStartInfo`에 `Verb = "runas"`를 지정하지 않았습니다.
- 다운로드한 설치 파일은 `temp\installers\<id>-<version>-<platform>-<hash>.exe` 형식으로 저장되므로 파일명에 `setup`·`install`이 포함되지 않을 수 있고, 매니페스트가 `requireAdministrator`가 아닌 설치 프로그램이나 MSI는 일반 권한으로 실행되어 `Program Files` 등 보호된 경로에 폴더를 생성하지 못할 수 있습니다.

## 변경

- `MainForm.InstallerStartInfo`와 `MainForm.StartInstaller`를 추가해 배포 카탈로그의 `.exe` 및 `.msi`(`msiexec.exe /i "<경로>"`) 설치 파일을 모두 `UseShellExecute = true`, `Verb = "runas"`로 실행합니다.
- UAC 프롬프트에서 사용자가 취소한 경우(`Win32Exception.NativeErrorCode == 1223`) 한국어 안내(`InvalidOperationException`)로 변환하며 기존 설치 기록을 유지합니다. 그 외 실행 오류는 가리지 않고 그대로 전달합니다.
- 설치 확인 대화상자와 상태 표시줄에 관리자 권한 실행을 안내합니다.

## 확인한 범위

- `tools/build.ps1`로 .NET 8(`net8.0-windows`)과 .NET Framework 4.8(`net48`) 양쪽에서 빌드, 단위 검사(`ProgramManager.Checks`, `ProgramManager.DesktopChecks`), 레이아웃 검사, 크로스 런타임 검사, 양쪽 설치 파일(`ProgramManager-Setup-0.6.2.exe`, `ProgramManager-Setup-0.6.2-win7.exe`) 생성과 `SHA256SUMS.txt` 생성을 통과했습니다.
- `StabilityChecks.InstallerElevation`에서 `.exe`·`.msi`의 `UseShellExecute = true`, `Verb = "runas"`, 인자·작업 폴더 구성(한글·공백 경로 포함), 잘못된 경로·확장자 거부, UAC 취소(`1223`) 예외 변환, 기타 Win32 오류 보존, `null` 시작 결과 예외 처리를 두 런타임에서 확인했습니다.
- CI(`windows-2022`)의 `scripts/test-install-detection.ps1`에서 `InstallDetectionChecks.Setup`이 `MainForm.InstallerStartInfo`의 `UseShellExecute = true`, `Verb = "runas"` 경로로 실제 Inno Setup 설치 파일(현재 사용자용, 모든 사용자용 32비트·64비트)을 실행하고 종료 대기·종료 코드 확인·자동 등록까지 두 런타임에서 통과하는지 확인합니다.
- CI의 `scripts/test-installer-path.ps1`에서 Program Manager 자체 설치 파일 두 종의 경로 지정·재설치·데이터 보존을 확인합니다.

## 확인하지 않은 범위

- 일반 사용자(비관리자) 세션의 Windows 10에서 실제 UAC 승인 창이 표시된 뒤 승격된 설치 프로그램이 보호된 폴더를 생성하고, 종료 후 비관리자 Program Manager가 종료 코드와 설치 기록을 읽는 전체 대화형 흐름. CI 러너는 이미 관리자 권한으로 실행됩니다.
- 실제 MSI 설치 파일의 관리자 권한 실행 및 자동 등록. 단위 검사에서는 `msiexec.exe /i "<경로>"`와 `Verb = "runas"` 구성을 확인했습니다.
- Windows 7 실기기와 실제 여러 PC 사이의 배포·설치.
