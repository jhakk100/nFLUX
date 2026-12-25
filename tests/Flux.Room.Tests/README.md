# 협업방 엔진 회귀 검증

저장소 루트에서 .NET 8 SDK로 실행한다.

```sh
dotnet run --project tests/Flux.Room.Tests/Flux.Room.Tests.csproj -c Release
```

실행형 테스트 14개가 각각 완료되면 `PASS`와 시나리오 이름을 출력한다. 실패 시 예외와 함께 종료한다. 시나리오별 제한 시간은 10초다. 실행 파일 아래 임시 폴더를 사용하고 종료 시 정리한다. 기존 대화 DB, 사용자 설정, 네트워크 연결은 사용하지 않는다.

| 시나리오 | 확인 대상 |
| --- | --- |
| Defaults | 기본방 중복 생성 방지, 저장 후 동일한 참여자 ID, 배열 격리, 잘못된 설정 거부 |
| ScheduleAndApproval | 4명·2라운드에서 6회 발언과 마지막 중재 1회, 순서와 문맥, 대기 이벤트, 재시작 후 사용자 승인 |
| Autonomy | 2명·1라운드, 중재자 자율 결정과 사용자 재결정, 새 목표 문맥 분리 |
| Revision | 취소를 무시하는 중재자, 3개 연속 버전, 이전 제안 배제, 승인 대기 중 수정과 중지 |
| CancelAndOverride | 늦은 실패와 성공 응답, 중지 후 재실행, 중재 중 사용자 직접 결정 |
| Projects | 두 프로젝트의 요청 직렬화, 대기열 취소, 외부 취소 토큰과 문맥 격리 |
| Recovery | 실행 중 저장본 복원, 중단 후 재실행, 손상 파일 보존 |
| FailedRevisionSave | 저장 대상 경로를 임시로 디렉터리로 바꿔 교체 실패 유도, 기존 실행 유지 |
| FailedCancelSave | 취소 상태를 저장하지 못해도 요청 중단 및 늦은 응답 차단, 저장 재개 |
| Failures | 빈 발언, 길이 초과, 동기 예외, 예외 원문 노출 방지, 실패 후 재실행 |
| SafeOutputFailures | 세션에서 로컬 제공자를 모의 HTTP로 호출해 토큰 한도와 빈 중재안, 저장·재개 후 요청 순서 및 승인 확인 |
| TurnRecovery | 2라운드 시간 초과, 잘못된 참여자와 실패 ID 거부, 연속 실패와 같은 차례 재개 |
| RecoveryActions | 재개 전 취소·수정, 중복 재개 차단, 사용자 결정 후 늦은 오류, 프로젝트 간 대기와 설정 변경 |
| OfflineDemo | 기본 데모 제공자의 발언과 사용자 승인 |

## v0.6 백엔드 회귀 검증과 인계

아래 명령은 테스트 프로젝트의 가짜 제공자와 합성 파일만 사용한다. 실제 모델 또는 사용자 데이터가 필요하지 않다.

```sh
dotnet run --project tests/Flux.Room.Tests -c Release
dotnet run --project tests/Flux.Room.Session.Tests -c Release
dotnet run --project tests/Flux.Core.Tests -c Release
dotnet run --project tests/Flux.Checks -c Release
```

- Room.Session.Tests는 중재 직전 종료, 재개 중 재개 요청, 설정 변경 후 재실행, 승인 직후 늦은 수정, 늦은 중재 응답, 손상된 중재안과 백업, 이전 서비스의 저장 거부, 2,000개 리비전의 세션별 문맥과 발언 상한을 검사한다.
- Core.Tests는 두 번째 워커와 최종 통합 단계의 재개, 이전 작업 ID와 리비전 거부, 제공자 재사용, 취소 후 재시도, 6,000개 메시지의 문맥 제한, 백업 복원과 쓰기 실패 후 재시도를 검사한다.
- Checks는 재시작한 서비스에서 취소된 작업을 다시 실행하고 질문 중복과 최종 메시지를 확인한다.
- 조정팀 통합 빌드에서는 기존 Flux.ProjectWorkspace.Tests 및 Flux.RoomUiGuards도 함께 확인한다. Windows와 Unix의 파일 교체, 잠금, 권한 동작은 실제 런타임에서 검증해야 한다.

## 재개와 기록

실행 중 앱이 종료되면 다시 열 때 Interrupted로 기록한다. 자동으로 모델을 호출하지 않는다. 기존 StartAsync는 항상 새 목표를 시작한다.

- `RoomService.ResumeFailedTurnAsync(projectId, expectedRevision, expectedFailureId, provider, ct)`는 시작 세션과 전송 권한을 다시 확인한 호출자가 현재 `RoomState.FailedTurn.Id`를 전달할 때만 해당 차례를 다시 요청한다. 토큰 한도, 빈 최종 답변, 시간 초과에서는 같은 리비전에 완료한 발언을 보존한다. 자동 재전송은 없다. 사용자는 취소하거나 목표를 수정하거나 직접 결정할 수 있다. 실패 ID는 매번 바뀌고 `RoomRevisionInfo.LastFailure`에는 리비전별 마지막 실패 한 건만 남는다.
- `RoomService.ResumeAsync(projectId, expectedRevision, provider, ct)`는 설정이 그대로이고 CanContinue가 참인 Interrupted 또는 Failed 상태에서 저장된 참여자 발언을 같은 리비전으로 유지한다. 취소·그 밖의 실패·설정 변경 후에는 원래 세션과 목표로 새 리비전을 시작한다. 승인을 기다리는 제안은 재실행하지 않는다.
- 저장 형식 v2의 CanContinue 값은 기존 Interrupted 전용이다. 실패한 차례를 재개할 권한은 PendingFailureId가 현재 리비전의 마지막 실패와 일치하고 참여자·라운드·발언 순서가 검증될 때만 복원한다. 예전 앱으로 다시 저장하면 새 필드가 사라져 처음부터 다시 실행해야 할 수 있다.
- `FluxService.ResumeAsync(sessionId, expectedJobId, expectedRevision, provider, ct)`는 같은 작업의 리비전을 올린다. Interrupted 상태이고 저장된 제공자 표시명이 일치할 때만 이전 계획과 완료한 결과를 재사용한다. 표시명은 모델 또는 엔드포인트의 동일성을 보증하지 않는다. 호출 측에서 원래 모델과 전송 권한을 확인해야 한다. 그 외 재시도는 처음부터 계획하며 같은 사용자 메시지를 중복해서 추가하지 않는다.
- 협업방은 현재 리비전 발언을 6개, 각 1,500자 이내로 전달하며 같은 세션에서 완료한 최근 두 쌍만 합계 1,200자까지 덧붙인다. 기존 대화 엔진은 완료된 질문과 답변만 최대 8쌍, 생략 표시 포함 64,000자까지 전달한다. 저장된 원문은 잘라내지 않는다.
- 협업방은 이전 제공자가 취소를 무시하면 실제 제공자 작업이 완료될 때까지 다음 요청이 기다린다. 기존 대화 엔진은 같은 제공자 객체의 재진입을 막되 교체된 제공자는 독립적으로 실행할 수 있다. 서버에서 실제 추론이 끝난 시점은 알 수 없다.

## 파일 복구

저장은 같은 디렉터리의 임시 파일을 디스크에 플러시한 뒤 원자적으로 교체한다. 이전 세대 하나를 원본 옆 `.nflux-recovery/<원본 파일명>.bak`에 유지한다. 첫 파일 생성 직후에는 이전 세대가 없다. v1 최초 전환 백업은 별도 보존한다. 쓰기 잠금과 직전 내용 비교로 뒤늦은 다른 서비스의 덮어쓰기를 거부한다. 상태 전체를 읽고 다시 쓰는 비용은 이력 크기에 비례한다.

원본이 손상됐거나 백업만 남은 경우 자동 초기화하지 않는다. 앱과 다른 작성자가 모두 종료된 상태에서만 파일별로 `RoomService.RestoreBackup(storagePath)` 또는 `FluxService.RestoreBackup(storagePath)`를 명시적으로 호출한다. 정상 원본과 알 수 없는 상위 스키마는 복원 대상으로 허용하지 않는다. 후보 파일을 검증한 뒤 복원하며 손상된 원본은 별도 경로에 보관하고 그 경로를 반환한다. 원본이 없었다면 null을 반환한다. 이후 새 서비스를 생성한다. 직전 저장 이후 변경은 복원되지 않으므로 두 파일의 프로젝트·세션 연결과 최근 승인 상태를 다시 확인한다.

## 검증 상태

Mac 작업 환경에 dotnet과 C# 컴파일러가 없으며 SDK를 설치하지 않았다. 위 실행 테스트와 실제 Windows 동작은 미검증이다. v0.6 원본 ZIP과 기존 메서드 선언 30개 유지, 네 테스트 프로젝트의 XML·참조 경로, 추가 회귀 테스트 진입점, 변경 소스의 괄호와 열거형 참조를 정적으로 대조했다.

변경 파일은 src/Flux.Core 아래 FluxService.cs, FluxStore.cs, Rooms/RoomService.cs, Rooms/RoomStore.cs, Rooms/RoomContracts.cs와 위 네 테스트 프로젝트의 Program.cs, Flux.Room.Session.Tests/RoomRecoveryTests.cs, Flux.Core.Tests/CoreRecoveryTests.cs, 이 README.md다.
