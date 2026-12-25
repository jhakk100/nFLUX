# v0.8.1 이후 모델 응답 진단

## 등록 모델 설정과 최근 진단 조회

등록 API와 모델을 선택한 뒤 같은 `ApiConnectionRegistry` 인스턴스에서 아래 접근자를 사용합니다. 모델 ID는 인코딩한 협업방 참조가 아닌 서버의 원본 ID를 사용합니다. 조회와 저장은 모델을 호출하지 않습니다.

```csharp
ModelCompletionOptions? options = registry.GetModelOptions(connection.Id, modelId);
// 사용자가 저장할 때 현재 입력한 두 값을 함께 전달합니다.
registry.SetModelOptions(connection.Id, modelId, reasoningEffort: effort, maxTokens: budget);
IReadOnlyList<ModelCompletionDiagnostic> recent = registry.GetRecentDiagnostics(connection.Id, modelId);
```

`effort`는 `string?`, `budget`은 `int?`입니다. 한쪽만 생략하면 그 설정은 기본값으로 돌아갑니다. `registry.SetModelOptions(connection.Id, modelId)`로 둘 다 해제하면 `GetModelOptions`는 `null`을 반환합니다. 허용값과 한도는 아래 등록 API 계약과 같습니다.

- 등록 연결당 여러 모델을 합해 최근 완료된 채팅 요청 64건을 메모리에 보관합니다. 조회 결과는 선택한 모델만 최신순으로 복사한 목록입니다. 연결 테스트, 참여자, 중재자, 이미지 설명은 `Operation`으로 구별합니다. 등록 주소·인증 조건 변경, 키 교체·해제, 연결 삭제 또는 레지스트리 종료 시 해당 기록이 사라집니다. 세션별 재개 결정은 해당 협업방의 실패 정보로만 판단합니다.
- `OpenAiCompatibleProvider.GetRecentDiagnostics(string modelId)`는 인스턴스별로 계획·작업·종합 호출을 구분합니다. `Success`는 채팅 응답 검증까지 통과했다는 뜻입니다. 후속 계획 파싱, 협업 저장이나 승인 결과는 포함하지 않습니다. 모델 목록, 이미지 생성, 데모, 미등록 `RoomOpenAiProvider` 직접 호출과 전송 전 입력 검증 실패는 수집 대상에서 제외됩니다.
- `CompletedAtUtc`는 완료 시각이고 `Elapsed`는 전송 시작부터 응답 본문 수신과 공개 답변 검사까지 걸린 시간입니다. 협업방 대기열 시간은 포함하지 않습니다. `HttpStatusCode`는 상태 코드를 받지 못하면 `null`입니다. HTTP 200이라도 `Outcome`이 `TokenLimit` 또는 `EmptyFinalContent`일 수 있습니다. HTTP 408·504는 `Timeout`, 사용자 취소는 `Cancelled`로 분류합니다.
- `FinishReason`은 미제공 시 `Missing`, 인식하지 못한 값은 `Other`입니다. `RequestedMaxTokens`는 요청 한도입니다. `PromptTokens`, `CompletionTokens`, `TotalTokens`, `ReasoningTokens`는 서버가 보고한 0 이상의 32비트 정수만 사용합니다. 추론 사용량은 `usage.completion_tokens_details.reasoning_tokens`를 우선하고 `usage.reasoning_tokens`도 지원합니다. 누락되거나 유효하지 않은 수치는 `null`로 두며 합계나 원인을 추정하지 않습니다.
- 진단 레코드에는 임의 문자열, URL, 헤더, 프롬프트, 답변, 비공개 추론, 예외 원문을 담지 않습니다. 채팅 요청을 자동 재전송하지 않습니다.

## 변경 파일 및 검증 상태

- `src/Flux.Core/Connections/`의 `ModelDiagnostics.cs`, `ModelHttp.cs`, `ApiConnectionRegistry.cs`, `RegisteredRoomProvider.cs`, `ApiConnectionImages.cs`와 `src/Flux.Core/Providers/OpenAiCompatibleProvider.cs`에 진단을 연결했습니다.
- `tests/Flux.Network.Tests/Program.cs`에 등록 테스트와 세션을 지정한 `RoomService.StartAsync` 경로를 추가했습니다. 두 번째 참여자가 출력 한도에 도달하면 첫 답변만 남고 자동 재전송이나 중재자 호출이 없는지 검사합니다. 잘못된 메타데이터, 키 노출 차단, 취소, 시간 초과, 기록 제한과 초기화도 검사합니다.
- `tests/Flux.Registered.Local.Check/Program.cs`의 `--mock` 경로에서 승인까지 네 요청의 순서·예산·지연을 검사합니다. `tests/Flux.Room.Provider.Tests/Program.cs`와 같은 폴더의 `Flux.Room.Provider.Tests.csproj`에 기존 로컬 제공자 진단 검사를 연결했습니다. 이 문서는 `tests/Flux.Room.Provider.Tests/README.md`입니다.
- 이 Mac에는 SDK가 없어 빌드, 앱 실행, 모의 테스트는 미실행입니다. 아래 조정자용 세 명령으로 실행 검증이 필요합니다. 정적 검사에서 v0.8.1 공개 선언과 모델 옵션, 전송 JSON 구성, 재시도 조건, 앱의 세션 시작·연결 테스트 호출 경로, 프로젝트 XML과 참조, C# 구분자, JSON 예시 11건을 확인했습니다.

# v0.8 모델별 출력 설정과 응답 검증

## 등록 API 계약

`ApiConnectionRegistry.SetModelOptions`는 등록 연결 ID와 원본 모델 ID 한 쌍의 설정을 한 번에 교체합니다. 두 인자를 생략하거나 모두 `null`로 전달하면 초기화합니다. 다음 코드는 사용자가 해당 설정을 직접 선택한 경우의 예시입니다.

```csharp
registry.SetModelOptions(connection.Id, "gemma4-it:12b", reasoningEffort: "none", maxTokens: 2048);
ModelCompletionOptions? current = registry.GetModelOptions(connection.Id, "gemma4-it:12b");
```

- `reasoningEffort`를 생략하면 JSON에서 `reasoning_effort`를 제외합니다. 허용값은 소문자 `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`입니다. 지원 여부와 의미는 서버마다 다릅니다. [FastFlowLM 문서](https://fastflowlm.com/docs/instructions/server/reasoning_and_tools/)에서 Gemma 4의 `none`은 추론을 끄는 값입니다. 제품은 모델명이나 포트로 옵션을 자동 선택하지 않습니다.
- `maxTokens`는 128~4096 사이 정수입니다. 생략하면 기존 `max_tokens` 기본값인 연결 테스트 64, 참여자 768, 중재자 1280, 이미지 설명 1024를 유지합니다. 지정하면 같은 연결과 모델의 모든 `chat/completions` 요청에 적용합니다. 응답 글자 수와 바이트 제한은 유지합니다. 이미지 생성과 미등록 로컬 제공자에는 적용하지 않습니다.
- 선택값은 기존 버전 1 연결 파일의 선택 항목 `modelOptions`에 저장합니다. 등록 이름 변경 시 유지하고 주소·외부 허용·인증 요구 조건 변경 또는 등록 삭제 시 제거합니다. API 키는 메모리에만 보관합니다.
- `ModelOutputException.Reason`은 `finish_reason=length`이면 `TokenLimit`, 공개 메시지의 내용이 누락되거나 null 또는 공백이면 `EmptyFinalContent`입니다. `RequestedMaxTokens`는 전송한 한도입니다. 실제 사용량이나 추론 토큰 수를 뜻하지 않습니다. 완료 사유가 길이 제한이면 부분 답변도 폐기합니다. `reasoning_content`는 답변과 오류에 포함하지 않습니다. 시간 초과는 `TimeoutException`, 사용자 취소는 `OperationCanceledException`입니다. 기존 `OpenAiCompatibleProvider`는 출력 오류와 시간 초과를 `ModelProviderException.InnerException`으로 전달합니다. 추론은 자동 재전송하지 않습니다.
- v0.8.1의 협업방은 `ModelOutputException`에서 정제된 출력 오류를 표시합니다. HTTP 200만으로 이전 Windows 실행의 실패 원인을 확정할 수 없습니다.

## v0.8 변경 파일과 검증

- `src/Flux.Core/Connections/ApiConnectionRegistry.cs`, `src/Flux.Core/Connections/ApiConnectionImages.cs`에 모델별 설정과 요청 직렬화를 적용했습니다.
- `src/Flux.Core/Connections/ModelHttp.cs`, `src/Flux.Core/Providers/OpenAiCompatibleProvider.cs`, `src/Flux.Core/Rooms/RoomOpenAiProvider.cs`에서 공개 답변 검증과 안전한 오류 분류를 공유합니다.
- `tests/Flux.Network.Tests/Program.cs`와 `tests/Flux.Room.Provider.Tests/Program.cs`에 모의 핸들러 회귀 검사를 추가하고 이 문서 `tests/Flux.Room.Provider.Tests/README.md`에 계약을 기록했습니다.
- 이 Mac에는 .NET SDK가 없어 빌드와 회귀 실행은 미검증입니다. 기존 소스 ZIP과 대조해 공개 선언, 요청 제한과 문맥, 재시도 조건, 이미지 생성 경로를 확인했습니다. 프로젝트 XML과 참조 파일, 변경 C# 구분자, 모의 응답 JSON 여섯 건을 정적으로 확인했습니다. 아래 실행 명령은 v0.8에도 적용됩니다. 실제 모델과 API는 호출하지 않았습니다.

# v0.6 모델 연결 회귀 검증

## 조정자용 실행 방법

.NET 8 SDK가 있는 환경에서 프로젝트 루트에서 실행합니다. 첫 번째 프로젝트는 공급자·계약·전송 소스를 직접 컴파일하며 별도 패키지가 필요 없습니다. 나머지 두 프로젝트는 Flux.Core를 참조하므로 Core의 기존 패키지와 복원 결과가 필요합니다. 이미 복원된 환경에서는 다음 명령에 각 프로젝트의 `--no-restore` 옵션을 추가해 재복원을 생략할 수 있습니다.

```sh
dotnet run --project tests/Flux.Room.Provider.Tests -c Release
dotnet run --project tests/Flux.Network.Tests -c Release
dotnet run --project tests/Flux.Registered.Local.Check -c Release -- --mock
```

마지막 명령에는 **`-- --mock`을 유지**합니다. 인자를 생략하면 기존 실서버 점검 모드가 로컬 FLM에 연결하며, `--web`은 공개 웹 요청도 수행합니다. 모의 모드에서는 두 옵션을 함께 사용할 수 없습니다. 세 회귀 명령의 모델 및 HTTP 응답은 모두 가짜 핸들러가 제공합니다. 각 프로세스의 종료 코드가 0이어야 합니다.

- `Flux.Room.Provider.Tests`는 모델별 라우팅, 프롬프트와 문맥, 토큰·용량 제한, 느린 응답, 요청 전·진행 중 취소, 응답 헤더 및 본문 대기 시간 초과, 취소를 무시한 늦은 응답, HTTP 오류, 인증값 차단, 기존 제공자의 예외 호환성을 검사합니다.
- `Flux.Network.Tests`는 등록 API 경로에서 일시적 목록 조회 실패와 복구, 재시도 상한, 긴 Retry-After, 인증 오류, 잘린 응답, 손상된 JSON, 대기 중 취소 및 주소·키 변경, 추론·테스트·이미지 생성 요청의 전송 횟수를 검사합니다.
- `Flux.Registered.Local.Check --mock`은 임시 저장소에 가짜 연결을 등록한 뒤 503 후 목록 조회 성공, 연결 테스트, 참여자 두 명과 중재자 순차 응답, 최종 승인과 복원을 검사합니다. GET 2회와 서로 다른 POST 4회를 기대합니다. 실제 모델 이름, 개수, 응답 시간이나 품질에 대한 측정값으로 사용할 수 없습니다.

## 전송 기준

- 로컬 추론 기본 한도는 요청당 10분입니다. 최초 모델 로딩 시간을 고려한 설정입니다. 로컬 제공자 생성자에 직접 지정한 제한 시간은 우선하며 최대 20분입니다. 외부 등록 API의 연결 테스트 2분, 협업 발언 5분, 이미지 요청 3분을 유지합니다. 등록 목록은 20초, 기존 로컬 목록은 15초입니다. 실제 FLM 점검 프로그램의 전체 시간 한도는 4회 추론을 고려해 42분, 모의 점검은 15초입니다.
- 모델 목록 GET만 응답 헤더 전 연결·DNS·응답 종료 오류나 HTTP 408, 429, 502, 503, 504에서 최대 한 번 재조회합니다. 대기 시간은 최소 250ms이며 유효한 Retry-After가 더 길면 따릅니다. 2초 초과 또는 해석할 수 없는 지시는 재시도를 생략합니다. 대기와 재조회는 최초 요청의 시간 한도를 공유합니다. 각 전송 직전에 등록 상태와 인증값을 다시 확인합니다.
- 모델 추론, 연결 테스트, 이미지 설명 및 생성 POST는 앱에서 자동 재전송하지 않습니다. 잘린 응답, JSON 오류, 인증 실패, TLS 실패, 크기 초과에도 재전송하지 않습니다. HTTP 상태 코드와 고정된 안내만 사용하고 서버 오류 본문·헤더·전송 예외 원문을 전달하지 않습니다.
- 사용자 취소는 호출자 토큰의 `OperationCanceledException`으로 반환합니다. 제공자 시간 제한 및 HTTP 408·504는 `TimeoutException`으로 구분합니다. 기존 `OpenAiCompatibleProvider`는 공개 호환성을 위해 `ModelProviderException`의 내부 원인으로 정제된 시간 초과 예외를 전달합니다. 취소 요청이나 시간 초과가 없는 별도 전송 중단은 연결 실패입니다.
- 협업방 목표 32,000자, 최근 발언 12건 이내, 발언당 1,500자, 합계 9,000자와 완료된 같은 세션 문맥 두 쌍 제한을 유지합니다. 참여자 출력 768토큰, 중재자 1,280토큰입니다. 협업방 텍스트 요청은 128 KiB, 직접 로컬 응답은 128 KiB, 등록 API 기본 응답은 512 KiB입니다.

## 이 작업의 변경 파일

| 파일 | 변경 내용 |
| --- | --- |
| src/Flux.Core/Connections/ModelHttp.cs | 모델 전송, 공유 시간 한도, GET 재시도, 오류 정제 |
| src/Flux.Core/Connections/NetworkGuard.cs | 연결 실패와 용량 초과 구분, 본문 읽기 취소 확인 |
| src/Flux.Core/Connections/ApiConnectionRegistry.cs | 등록 목록과 추론에 전송 규칙 적용, 연결 및 키 재확인 |
| src/Flux.Core/Connections/ApiConnectionImages.cs | 이미지 POST 전송 경로와 취소 확인 |
| src/Flux.Core/Providers/OpenAiCompatibleProvider.cs | 기존 제공자 전송 경로, 예외 호환성, 인증값 차단 |
| src/Flux.Core/Rooms/RoomOpenAiProvider.cs | 로컬 협업방 전송 및 인증값 차단 |
| tests/Flux.Room.Provider.Tests/Flux.Room.Provider.Tests.csproj | 독립 테스트용 연결 소스 포함 |
| tests/Flux.Room.Provider.Tests/Program.cs | 직접 제공자와 기존 제공자 회귀 검사 |
| tests/Flux.Network.Tests/Program.cs | 등록 API 요청과 재시도 회귀 검사 |
| tests/Flux.Registered.Local.Check/Program.cs | 오프라인 모의 실행 옵션과 호출 횟수 검사 |
| tests/Flux.Room.Provider.Tests/README.md | 실행 명령, 변경 기록과 검증 범위 |

## Mac에서 확인한 범위

이 작업에서는 dotnet, csc, msbuild, mono를 찾지 못했습니다. SDK 설치, 복원, C# 컴파일, 회귀 실행과 실제 HTTP 연결은 하지 않았습니다. v0.6 백업 ZIP과 대조해 변경한 기존 공급자의 공개 메서드 선언, 제한 상수, 프롬프트와 문맥 처리 부분, 등록 협업방 라우터 유지 여부를 확인했습니다. 세 테스트 프로젝트 XML과 참조 파일 존재, 변경한 C# 파일의 구분자 짝, HTTP 요청 위치와 재시도 조건을 정적으로 점검했습니다. 실행 검증은 조정자 빌드에 남아 있습니다.

서버가 이미 받은 요청을 중단했거나 과금하지 않았다는 보장은 없습니다. 요청이 끊기면 사용자가 다시 실행하기 전에 서버의 처리 상태를 확인해야 합니다. 취소를 무시하는 사용자 정의 핸들러는 실제 작업이 종료될 때까지 추론 슬롯을 점유할 수 있습니다. 제한 시간이 지난 결과는 사용하지 않습니다. 기존 협업방 서비스와 UI의 오류 표시 정책은 변경하지 않았습니다.
