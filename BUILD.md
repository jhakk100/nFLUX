# nflux 데스크톱 빌드

## 실행 (Windows x64)

`artifacts/nflux-win-x64.zip`의 압축을 풀고 `nflux.exe`를 실행합니다.
Windows x64용 GUI 실행 파일이며 .NET 8 런타임과 Avalonia 의존성을 포함합니다.
Windows용 빌드는 코드 서명 전 내부 테스트 버전입니다. 경고가 나오면 파일의 SHA-256과 출처를 확인하세요.

첫 실행은 데모 모드입니다. 실제 모델 호출은 설정에서 로컬 모델 엔드포인트와 모델을 명시적으로 선택하여 실행해야 합니다.
새 앱의 작업 데이터는 `%LOCALAPPDATA%\FLUX2\`에 저장되며, 이전 FLUX 프로젝트를 직접 변경하지 않습니다.
동일 저장소를 동시에 두 번 열지 않도록 실행 중에는 파일 잠금이 유지됩니다.

## 소스에서 빌드

.NET 8 SDK 필요. SDK 다운로드는 [Microsoft 공식 사이트](https://dotnet.microsoft.com/download/dotnet/8.0)를 이용합니다.
프로젝트는 Avalonia 11.3.24 버전을 사용하며 NuGet 패키지 복원이 필요합니다.

PowerShell, 프로젝트 루트:

```powershell
dotnet build nflux.sln -c Release
dotnet run --project tests/Flux.Core.Tests -c Release
dotnet run --project tests/Flux.Checks -c Release
./scripts/publish.ps1 -Runtime win-x64
```

Linux/macOS에서 Windows x64로 교차 빌드:

```bash
./scripts/publish.sh win-x64
```

빌드 결과는 `artifacts/win-x64/`에, ZIP은 `artifacts/nflux-win-x64.zip`에 생성됩니다. 각 스크립트는 ZIP의 SHA-256도 출력합니다.
GUI 실행은 Windows 실제 환경에서 별도로 확인해야 합니다.

## v0.6 빌드 출력
`scripts/publish.sh win-x64` 또는 Windows PowerShell에서 `scripts/publish.ps1 -Runtime win-x64`을 사용한다. 이제 빌드마다 버전과 UTC 시각이 포함된 새 `artifacts/v<version>-<timestamp>/` 디렉터리를 만들고 기존 릴리스를 덮어쓰지 않는다. 실제 모델과 격리 컨테이너는 빌드에 포함되지 않는다. 로컬 실제 모델 검증 harness는 모델이 따로 실행 중인 경우에만 사용자가 요청하여 실행한다.
