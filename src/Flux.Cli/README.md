# nflux-cli

.NET 8 기반의 독립 실행형 CLI다. Core의 프로젝트·세션과 협업방 저장 및 승인 절차를 사용한다. 협업방은 오프라인 데모로 실행한다. 실제 엔진은 별도로 승인한 `engine start` 세션에서만 실행한다. 원격 실행·API 등록·자동 승인은 지원하지 않는다. 실행 파일 이름은 `nflux-cli`다.

## 시작

저장소 루트에서 아래 명령을 실행한다. 빌드 후 배포한 경우 `dotnet run --project src/Flux.Cli -c Release --` 부분을 `nflux-cli`로 바꿔 실행한다.

```sh
dotnet run --project src/Flux.Cli -c Release -- help
dotnet run --project src/Flux.Cli -c Release -- status
dotnet run --project src/Flux.Cli -c Release -- project create "설계 검토"
dotnet run --project src/Flux.Cli -c Release -- project list
```

기본 저장 위치는 사용자 LocalApplicationData 아래 `nflux-cli` 폴더다. 별도 프로필은 명령 앞에 `--data-dir <절대경로>`를 붙인다. 모든 명령에서 같은 프로필을 사용한다. 초기화 시 기본 프로젝트와 세션이 만들어진다. 저장 파일은 `cli-state.json`과 `cli-rooms.json`이다. 대화 내용은 로컬에 저장되므로 비밀을 입력하지 않는다. 데스크톱 저장 파일은 열지 않는다.

## 협업

아래 예시의 P와 S는 `project create`가 반환한 projectId와 sessionId로, R은 `room status`의 최신 revision 숫자로 교체한다. 처음에는 0이다. 협업 명령은 JSON 한 건을 출력한다. 목표·수정·직접 결정은 실행한 뒤 표준입력에 한 줄을 입력한다.

| 명령 | 동작 |
| --- | --- |
| `list`, `project`, `project list` | 프로젝트와 각 세션의 ID 및 이름을 표시한다. |
| `room status P` | 상태와 revision, 중재안 또는 최종 결정, 해당 작업의 식별자를 확인한다. |
| `room start P S R` | 새 리비전으로 데모 토론을 시작한다. 승인 대기까지 실행하고 종료한다. |
| `room revise P S R` | 기존 목표를 사용자가 입력한 전체 목표로 대체한다. |
| `room cancel P S R` | 승인 대기 또는 재개 가능한 실패를 취소한다. 진행 중에는 실행한 터미널에서 Ctrl+C로 중단한다. |
| `room resume P S R` | 앱 중단 시 완료한 차례를 이어간다. 취소 후에는 새 리비전으로 시작한다. |
| `room resume P S R failureId` | 상태에 failureId가 있으면 검토한 ID로 실패한 차례만 다시 요청한다. |
| `room approve P S R proposalId` | 사용자가 검토한 현재 중재안만 승인한다. |
| `room override P S R [decisionId]` | 사용자가 직접 결정한다. 이미 확정된 결정을 바꿀 때에는 검토한 decisionId가 필요하다. |
| `engine list`, `engine status` | 어댑터와 OS 지원 여부, 현재 CLI 프로세스가 소유한 엔진 상태만 조회한다. 설치 여부나 데스크톱의 실행 상태를 검색하지 않는다. |

프로필 잠금을 획득한 명령만 협업 저장소를 연다. 동시에 실행한 다른 협업 명령은 종료 코드 4로 중단된다. 별도 터미널에서 실행 중인 프로세스를 강제 종료하지 않는다. 협업방에서 기존 모델 구성이 데모가 아니거나 자율 결정이 켜져 있으면 실행을 거부한다.

## 관리형 모델 세션

신뢰할 수 있는 실행 파일과 이미 설치한 모델만 선택한다. 파일 이름과 헤더 검사로 배포자의 신뢰성을 확인할 수 없다. 경로는 운영체제 인자와 셸 기록에 남을 수 있으며 FLM 자체가 통신할 수 있다. 사용자 승인 전에는 실행하지 않는다. 다음 중 하나를 선택하고 예시 경로와 태그를 실제 값으로 바꾼다.

```text
nflux-cli engine start --kind llama-cpp --exe "/absolute/path/llama-server" --model "/absolute/path/model.gguf" --approve-start
nflux-cli engine start --kind flm --exe "C:\absolute\path\flm.exe" --model "installed-tag:1b" --approve-start
nflux-cli engine start --kind mlx-lm --exe "/absolute/path/python3" --model "/absolute/path/local-mlx-model" --approve-start
```

MLX-LM은 Apple Silicon macOS ARM64에 이미 설치된 공식 MLX-LM Python 원본과 완전한 로컬 safetensors 모델 폴더를 선택하세요. 신뢰 및 로컬 경로 검증은 Core 관리형 어댑터에서 수행합니다. 컨텍스트 4096, 출력 상한 768, 텍스트 전용이며 별도 포트 없이 비공개 표준입출력(transport=private-stdio)을 사용합니다. 자동 설치·다운로드·서버 공개·대체 공급자는 없습니다. 실제 Mac/Python/모델 호환성은 별도 검증이 필요합니다.

시작하면 `ready` JSON의 instance 필드를 복사한다. 같은 터미널의 같은 프로세스에서 아래 ID를 복사한 값으로 교체하고 한 줄씩 입력한다.

```text
engine status
engine run --instance ID --approve-run
오늘 회의에서 검토할 항목 세 가지를 알려 주세요.
engine stop --instance ID --approve-stop
```

질문은 `awaiting-input`이 표시된 다음 줄에 최대 32,000자로 입력한다. `answered`의 answer가 결과다. 각 질문마다 run 승인과 ID가 필요하다. 모델은 그대로 사용하고 질문 간 대화 기록은 전송하지 않는다. 실행 세션은 협업방 이력에 저장하지 않는다. 잘못된 명령·승인 누락·오류·EOF·Ctrl+C로 세션이 종료돼도 소유한 엔진 정리를 시도한다. 별도 프로세스에서 run/stop만 호출하거나 PID를 지정할 수 없다.

기본 CLI 데이터 폴더의 engine.lock은 `--data-dir`에 관계없이 같은 사용자의 CLI 엔진 중복 실행을 제한한다. 데스크톱 및 다른 앱이 실행한 모델은 이 잠금에 참여하지 않는다.

| 종료 코드 | 의미 |
| --- | --- |
| 0 | 성공 또는 사용자 승인 대기 |
| 1 | 예상하지 못한 오류 |
| 2 | 명령 형식 또는 입력 오류 |
| 3 | 리비전·세션·승인 대상 불일치 또는 지원하지 않는 실행 구성 |
| 4 | 저장소 접근, 잠금 또는 저장 실패 |
| 5 | 실행한 협업이 실패 상태로 종료 |
| 6 | 엔진 실행·잠금·추론·종료 실패 또는 미지원 플랫폼 |
| 130 | 실행 중 취소 |

## 테스트

```sh
dotnet run --project tests/Flux.Cli.Tests -c Release
```

테스트는 독립된 임시 프로필에서 콘솔 입출력을 교체하고 실제 `CliEntryPoint.Main`을 호출한다. 진행 중 취소는 동일한 명령 처리기에 취소 토큰을 전달한다. 실제 엔진 시작 경로는 `IManagedEngineCommands` 모의 구현을 주입해 검사한다. OS 신호 전달과 실제 설치 패키지 검증은 별도로 필요하다.

CLI streams are UTF-8 (no BOM), including on Windows. An engine run with a
completed HTTP reply but exhausted output budget or absent final content emits
`state: turn-failed`, with a typed reason, bounded diagnostic if available, and
`canRunAgain: true` only while the same managed HTTP engine is still owned.
Send a new explicitly approved run to continue; the failed request is never
replayed. EOF/stop after the last failed turn reports exit code 6. Transport,
timeout and unexpected errors remain fail-closed (`canRunAgain: false`).
Completion diagnostic fields contain no prompt, response, hidden reasoning
text, endpoint or credential.
