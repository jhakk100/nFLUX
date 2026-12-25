# 관리형 로컬 엔진과 CLI 계약

독립 관리 모듈은 `src/Flux.Core/Connections/Managed/`에 있습니다. 앱이나 CLI 프로세스가 한 인스턴스를 소유합니다. 엔진 설치·다운로드·자동 시작·외부 네트워크 공유 기능은 제공하지 않습니다. 아래 코드는 사용자 선택과 승인을 마친 호스트의 통합 예시입니다.

```csharp
await using var engine = new ManagedLocalEngine();
IManagedEngineCommands commands = new ManagedEngineCommands(engine);
var adapters = commands.List();
var current = commands.Status();
var config = new ManagedEngineConfig(ManagedEngineKind.LlamaCpp, chosenExecutable, chosenGguf);
var info = await commands.StartAsync(config, approvedByUser, ct);
using var router = new RegisteredRoomProvider(registry, localFallback, true, approvedConnections)
{
    ManagedEngine = engine
};
// 사용자가 지정한 참여자에게만 info.RoomModel을 적용합니다.
var request = turn with { Speaker = turn.Speaker with { Model = info.RoomModel } };
var answer = await router.RespondAsync(request, ct);
await commands.StopAsync(info.RoomModel);
```

- `ManagedLocalEngine`은 `IChatRoomProvider`와 `IAsyncDisposable`입니다. 세션별 라우터는 공유 엔진을 빌려 씁니다. 호스트는 세션과 사용자 권한을 검토한 뒤 LIVE 모드에서만 연결하고 앱 종료 전 `DisposeAsync()`를 기다려야 합니다. 외부 API는 기존 등록·승인 경로를 유지합니다.
- `StartAsync(config, ct)`는 준비 상태를 확인한 후 `ManagedEngineInfo(Kind, ModelId, RoomModel, Port)`를 반환합니다. `Current`는 준비된 자식 프로세스가 살아 있을 때만 값을 제공합니다. `TestAsync(ct)`는 명시적인 추론 한 건입니다. `GetRecentDiagnostics()`는 현재 엔진의 메모리 진단만 조회합니다. 실제 데이터 경로가 들어 있는 설정 객체를 저장하거나 직렬화하지 마세요.
- `RoomModel`은 실행마다 새로 만드는 `managed:` 참조입니다. 만료된 참조나 미지정 엔진은 다른 모델로 전송하지 않습니다. `StopAsync()`는 대기·활성 요청에 취소를 전달하고 소유한 자식 프로세스의 종료를 확인합니다. 종료 확인에 실패하면 핸들과 실행 제한을 유지하므로 다시 종료할 수 있습니다.
- 이미 준비된 동일 설정의 재선택은 기존 서버를 돌려줍니다. 다른 설정으로 변경하려면 먼저 기존 엔진을 종료합니다. 앱 프로세스당 관리형 엔진 한 개와 동시 추론 한 건으로 제한합니다. 세션별 프롬프트, 이전 대화와 발언은 각 `RoomTurnRequest`만 따릅니다. 엔진 내부 캐시의 물리적인 삭제나 다른 앱 프로세스의 실행 제한은 보장하지 않습니다.
- 초기 준비는 최대 5분, 확인 요청은 각 3초, 재확인은 0.5초 간격입니다. 추론 대기와 실제 로컬 추론은 각각 최대 10분입니다. 준비 확인은 읽기 전용입니다. 추론 POST 재전송은 없습니다. 요청 취소 뒤 엔진이 연산을 즉시 중단했다는 보장은 없습니다.

## 엔진 선택과 제한

- Windows의 `llama-server.exe` 또는 Mac의 `llama-server`와 단일 GGUF 원본을 절대 경로로 선택합니다. 링크·분할 모델·일반 네트워크 경로는 거부합니다. Windows는 고정 드라이브로 제한하며 Mac의 /Volumes 및 /Network 경로는 제외합니다. 파일명과 기본 헤더 확인은 게시자 서명 또는 파일 진위 검증을 대체하지 않습니다. 사용자가 신뢰하는 공식 빌드를 선택해야 합니다.
- [llama.cpp 서버 문서](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md)에 따라 로컬 파일, 오프라인 모드, 단일 슬롯, 임의 별칭, 루프백 주소를 지정합니다. 웹 UI와 자동 프로젝터 로딩을 끕니다. `/health`와 `/v1/models`의 실행별 별칭을 함께 확인합니다.
- Windows AMD NPU는 `new ManagedEngineConfig(ManagedEngineKind.Flm, chosenFlmExe, "gemma4-it:12b", 8192, "none", 2048)`처럼 **설치된 모델의 정확한 태그**를 지정합니다. 예시의 추론 설정과 예산은 기본값이 아닙니다. [FLM CLI 문서](https://fastflowlm.com/docs/instructions/cli/)의 `list --json`에서 설치 여부가 확인되고 `check`가 정상 종료되어야만 `serve`를 시작합니다. [공식 서버 문서](https://fastflowlm.com/docs/instructions/server/basics/)에 따라 적재 모델은 `/api/ps`에서 확인합니다. [서버 실행 옵션](https://github.com/ROCm/FastFlowLM/blob/main/docs/docs/instructions/cli.md)에 맞춰 호스트 주소와 포트를 명시합니다.
- FLM의 실제 버전별 설치 목록 형식과 종료 코드는 실기 검증 대상입니다. 지원하지 않는 출력은 거부합니다. nflux는 모델 가져오기 명령을 실행하지 않습니다. FLM 자체의 외부 통신을 OS에서 차단하는 샌드박스는 없으므로 검증 후 모델이 삭제되는 경우까지 자동 다운로드를 막는다는 보장은 없습니다.
- 두 엔진 모두 직접 실행과 개별 인자를 사용합니다. 사용자가 추가 실행 인자나 주소를 지정할 수 없습니다. Windows에서는 [TCP 리스너 소유 PID](https://learn.microsoft.com/en-us/windows/win32/api/tcpmib/ns-tcpmib-mib_tcprow_owner_pid)도 확인합니다. 외부 프록시와 리디렉션을 끕니다. 서버는 루프백에만 바인딩하며 같은 컴퓨터의 다른 프로세스에 대한 접근 제어를 제공하지 않습니다.
- 컨텍스트는 4096, 8192, 16384 중 선택합니다. 선택적 `MaxTokens`는 128~4096이며 컨텍스트보다 작아야 합니다. 미설정 시 테스트 64, 참여자 768, 중재자 1280을 유지합니다. `ReasoningEffort`는 등록 모델과 같은 허용값을 사용하며 생략 시 전송하지 않습니다.

## CLI와 모의 검증

BE1의 초기 CLI는 `engine list`와 `engine status`만 연결합니다. 각각 지원 어댑터와 현재 CLI 프로세스의 상태를 반환합니다. 설치 목록 검색, 다른 프로세스 제어와 장기 실행 데몬은 없습니다. 아래 서비스는 향후 같은 프로세스에서 명시적인 승인 후 사용할 수 있습니다.

- `IManagedEngineCommands.StartAsync(config, approved, ct)`와 `RunAsync(turn, approved, ct)`는 승인되지 않은 요청을 거부합니다. 승인 여부는 신뢰할 수 있는 호스트가 판단해야 합니다. 모델 출력이나 자유 형식 인자를 승인으로 사용하지 않습니다. `turn.Speaker.Model`은 현재 실행의 `RoomModel`과 일치해야 합니다.
- `StopAsync(expectedRoomModel)`은 해당 실행만 중지합니다. CLI에서 종료할 때는 `await using`으로 엔진을 닫습니다. 실행 파일·모델 경로를 원격 요청이나 모델 출력에서 받지 않습니다.

```sh
dotnet run --project tests/Flux.Room.Provider.Tests -c Release
```

위 프로젝트의 `ManagedEngineTests.cs`는 임시 디렉터리의 비실행 테스트 데이터, 메모리 프로세스 대역과 HTTP 핸들러를 사용합니다. 어댑터 인자, 비승인·잘못된 모델 거부, FLM 설치 및 검사 실패, 준비 시간 초과, 가짜 포트와 모델 불일치, 동일 모델 재사용, 두 세션의 격리, 취소·재전송 금지, 종료 실패 후 재시도, CLI 계약을 검사합니다.

현재 Mac에서 SDK가 없어 실행은 미검증입니다. 실제 엔진이 정상 가동되는지, NPU 및 Apple Silicon에서 자원이 해제되는지, 호스트 강제 종료 시 자식이 남는지는 확인하지 않았습니다. UI 연결과 실제 장비에서의 검증은 별도 작업입니다.
