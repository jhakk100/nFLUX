# nflux macOS · Apple Silicon

Windows와 같은 [Flux.Desktop](../src/Flux.Desktop/Flux.Desktop.csproj)과 [Flux.Core](../src/Flux.Core/Flux.Core.csproj)를 빌드한다. 결과물은 .NET 런타임과 Avalonia 라이브러리를 포함하는 내부 테스트용 `nflux.app`이다. 모델 실행 파일·가중치·계정 정보는 넣지 않는다. 빌드와 검증 명령은 실제 앱, 모델, 원격 호스트를 시작하지 않는다.

## 빌드

Apple Silicon Mac의 기본 아키텍처 터미널에서 프로젝트 루트를 연다. Xcode 또는 Command Line Tools, `net8.0`을 빌드할 수 있는 .NET SDK 8 이상이 필요하다. PATH에 없는 SDK는 `DOTNET`에 실행 파일 절대경로를 지정한다.

| 명령 | 동작 |
| --- | --- |
| `./scripts/publish-macos.sh --check` | 아키텍처, 프로젝트 버전, 번들 설정, 도구와 SDK 확인. 패키지 복원과 컴파일은 생략한다. |
| `./scripts/publish-macos.sh` | 로컬 NuGet 캐시를 패키지 원본으로 사용한다. 기본 경로는 `~/.nuget/packages`이며 `NUGET_PACKAGES` 설정을 우선한다. |
| `./scripts/publish-macos.sh --restore` | 캐시가 없거나 불완전하고 다운로드가 허용된 경우에 사용한다. 구성된 NuGet 원본에서 런타임 팩과 의존성을 복원할 수 있다. |

스크립트는 [dotnet publish](https://learn.microsoft.com/dotnet/core/tools/dotnet-publish)의 `-c Release -r osx-arm64 --self-contained true`와 `UseAppHost=true`를 사용한다. 단일 파일 압축과 트리밍은 끈다. 각 빌드는 별도 `--artifacts-path`에서 진행하며 기존 Windows 산출물이나 공용 프로젝트를 편집하지 않는다.

빌드가 성공하면 출력한 `App` 경로의 상위 폴더에 아래 세 항목이 생긴다.

```text
artifacts/v<Desktop 버전>-<UTC>-osx-arm64.<난수>/
  nflux.app
  nflux-osx-arm64.zip
  nflux-osx-arm64.zip.sha256
```

폴더에는 프로젝트 버전 전체를, 두 번들 버전 필드에는 숫자 세 부분을 쓴다. 예를 들어 `0.9.1-preview`는 번들에서 `0.9.1`로 표시한다. 내부용 식별자는 `local.nflux.desktop`이다. 네이티브 코드와 번들에 로컬 ad hoc 서명을 한다. 외부 배포용 Developer ID 서명과 Apple 공증은 별도 단계다. [Apple 서명 안내](https://developer.apple.com/documentation/xcode/creating-distribution-signed-code-for-the-mac/)와 [Avalonia macOS 배포 안내](https://docs.avaloniaui.net/docs/deployment/macos/)를 참고한다.

공용 프로젝트의 .NET 8은 [Microsoft 지원 정책](https://dotnet.microsoft.com/platform/support/policy/dotnet-core)에 따라 2026년 11월 10일 지원이 종료됐다. SDK 버전을 올려도 이 빌드에 포함하는 앱 런타임은 8이다. 외부 배포와 원격 호스트 활성화 전에 공용 프로젝트의 런타임 전환을 함께 검토한다.

## 검증

- **SDK 없이** `./tests/macos/run.sh`를 실행한다. 임시 경로에서 SDK 명령만 대역으로 바꾸고 실제 패키징 스크립트를 두 번 호출한다. Clang으로 만든 작은 ARM64 프로그램과 동적 라이브러리로 ZIP 복원, 서명, 번들 진입점과 리소스 로딩을 검사한다. 실패 입력, 변조 거부, 연속 빌드와 기존 파일 보존도 검사한다. 테스트 산출물은 종료 시 정리한다.
- **실제 빌드 후** `./tests/macos/verify.sh "빌드 결과 폴더 경로"`를 실행한다. 같은 소스 버전에서 ZIP 체크섬과 원본·복원본 서명, 실행 권한, 버전, 런타임 경로, 라이선스, 공용 아이콘을 검사한다. 앱을 열지 않는다.
- **ZIP만 있는 경우** `./tests/macos/verify.sh artifacts/v0.9.1-preview/nflux-v091-osx-arm64-signed.zip`으로 검사한다. 원본 폴더와 별도 체크섬이 없으면 SHA-256을 출력하고 압축을 푼 번들을 검사한다. 이 방식은 ZIP을 배포한 주체의 신원을 확인하지 않는다.
- **Mac mini 실기** 조정팀은 별도 테스트 계정에서 Finder로 `nflux.app`을 연다. Dock의 검정 바탕 빨간 `nFU`, 한글 입력, 한영 전환, 데모 세션 생성·재시작 복원 및 정상 종료를 확인한다. 모델을 선택하지 않은 상태에서 엔진·호스트가 시작되지 않는지 확인한다.

시작 오류를 진단할 때는 GUI 세션에서 앱을 종료하고 `nflux.app`이 있는 폴더에서 다음 명령으로 별도 프로필을 연다. 이 단계는 실제 GUI를 시작하므로 패키지 검증에 포함되지 않는다.

```bash
profile="$(mktemp -d)" || exit 1
./nflux.app/Contents/MacOS/nflux --data-dir "$profile" --startup-diagnostics 2>"$profile/diagnostics.txt"
```

`Program.Main`에서 GUI 시작 예외는 종료 코드 1, 프로필 잠금·접근 또는 인수 오류는 2다. 진단 옵션은 예외 형식과 메서드 이름을 기록한다. `Main` 진입 전의 네이티브 로딩 문제는 이 처리기에서 볼 수 없다. 별도 프로필은 OS 격리 환경이 아니므로 시작 점검에서는 모델 실행이나 실제 파일 생성 기능을 사용하지 않는다.

앱은 [Program.cs](../src/Flux.Desktop/Program.cs)의 단일 실행 잠금과 공용 저장 경로를 유지한다. [macOS의 .NET 8 LocalApplicationData](https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/8.0/getfolderpath-unix)는 일반적으로 `~/Library/Application Support`에 해당하며 앱은 그 아래 `FLUX2`를 사용한다. 테스트를 위해 기존 프로필이나 잠금 파일을 지우지 않는다.

## 번들과 아이콘

실행 파일은 `Contents/MacOS`, 네이티브 라이브러리는 `Contents/Frameworks`, 관리 어셈블리·JSON·라이선스는 `Contents/Resources/runtime`에 둔다. 게시 폴더의 외부 링크는 거부한다. 내부 상대 링크로 [apphost가 해석한 DLL 경로](https://github.com/dotnet/runtime/blob/v8.0.0/src/native/corehost/corehost.cpp)와 [CoreCLR 옆의 CoreLib 경로](https://github.com/dotnet/runtime/blob/v8.0.0/src/native/corehost/hostpolicy/hostpolicy_context.cpp)를 유지한다. 앱을 옮길 때는 링크와 실행 권한이 유지되도록 번들 전체 또는 생성된 ZIP을 사용한다.

[공용 PNG](../src/Flux.Desktop/Assets/nFU-1024.png)가 바뀌면 아래 명령으로 [Mac 아이콘](../packaging/macos/nflux.icns)을 갱신한다. 원본은 그대로 두고 16~1024픽셀 표현 10개를 만든다. `Info.plist`의 `CFBundleIconFile`이 `Contents/Resources/nflux.icns`를 가리킨다.

```bash
swift packaging/macos/icon.swift src/Flux.Desktop/Assets/nFU-1024.png packaging/macos/nflux.icns
./tests/macos/run.sh
```

## 향후 Mac mini 추론 호스트

**현재 기본값은 꺼짐이다.** 공용 Core에는 [RemoteInferenceHost](../src/Flux.Core/RemoteNodes/RemoteInferenceHost.cs) 처리기가 있다. 아래는 [BE1 원격 기기 v1](../tests/Flux.RemoteNodes.Tests/README.md)과 [BE2 관리형 엔진](../src/Flux.Core/Connections/Managed/ManagedLocalEngine.cs)을 Mac 앱에 연결할 때의 계획이다. 이 패키지에는 호스트 리스너, 기기 탐색, 로그인 항목, 백그라운드 서비스, 방화벽 변경이 없다.

1. **Mac에서 승인** — 사용자가 열린 앱에서 직접 선택하고 시작한 `LlamaCpp` 한 개만 대상으로 한다. `llama-server`와 단일 GGUF 경로는 Mac에만 남기며 엔진은 루프백을 유지한다. FLM은 Windows 전용이다. 호스트 사용은 별도로 승인한다. 일반 768, 중재 1280 토큰 한도를 지키기 위해 초기에는 `ManagedEngineConfig.MaxTokens`가 미설정인 경우만 허용한다.
2. **기기와 모델 연결** — 양쪽에서 승인한 사설망 또는 Tailscale 숫자 IP의 HTTPS와 상호 TLS를 사용한다. 키는 OS의 인증서 핸들로만 다룬다. 서버 신뢰 체인·IP SAN·지문 및 실제 클라이언트 인증서를 확인한다. Mac은 승인한 클라이언트별로 공개 별칭과 현재 `ManagedEngineInfo.RoomModel`의 대응만 메모리에 보관한다. 경로, 내부 ID, 포트, 실행 인자는 공개하지 않는다.
3. **원격 기기에서 선택** — 예를 들어 HP의 사용자에게 기기·별칭·전송 내용을 제시하고 승인 후 참여자별로 `RemoteModelTarget(nodeId, alias)`를 선택한다. `RoomMember.Model`은 같은 별칭을 사용한다. `POST /nflux/v1/status`에는 대화를 싣지 않는다. `POST /nflux/v1/infer`에서 기기, 인증서, 새 요청 ID, 승인, 별칭, 실행 인스턴스와 한도를 다시 확인한다. 별칭을 승인된 현재 `RoomModel`로 치환한 내부 요청만 `IManagedEngineCommands.RunAsync`에 전달한다. 원격 명령으로 엔진·도구·파일·셸을 실행할 수 없다.
4. **중단과 종료** — 동시에 한 건만 허용한다. 연결 종료·취소·승인 철회는 진행 중인 요청을 취소하고 늦은 응답은 폐기한다. 실제 연산 종료가 확인될 때까지 다음 요청을 막는다. 엔진 변경·종료나 앱 종료 때 기존 공유 승인을 무효화한다. 오프라인, 절전, 거부, 시간 초과 시 자동 재전송·다른 모델이나 외부 API로의 전환은 없다. 엔진 소유자가 언로드 시 `StopAsync()`, 앱 종료 시 `DisposeAsync()`를 기다린다.

Mac에서 연결할 때 실행 소유자가 `RemoteInferenceHost.Enable`에 해당 실행의 실제 설정을 넘기고 `ApproveDevice`로 인증서를 승인한다. 향후 어댑터가 `HandleAsync`에 실제 TLS 스트림, 상대 IP, 제한된 요청 본문, 연결 종료 토큰을 넘긴다. 기기별 철회는 `RevokeDeviceAsync`, 공유 종료는 호스트의 `StopAsync`로 처리한다. 엔진 수명은 계속 앱이 관리한다.

후속 검증은 승인 전 요청 차단, 실행 중 취소, 이전 별칭 재사용 거부, 절전·복귀와 권한 철회를 모의 전송으로 먼저 확인한다. 실제 기기 간 연결과 모델 실행은 별도 승인 후에 검증한다.
