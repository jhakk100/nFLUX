# 원격 추론 기기 v1

이 단계는 메모리에만 등록하는 클라이언트와 추론 전용 호스트 처리기를 제공한다. 실제 리스너, 자동 탐색, 방화벽 조정, OS·파일·셸 제어와 모델 시작 기능은 없다. 앱에서 기기를 고르는 화면과 실제 호스트 연결은 후속 범위다.

## 실행과 승인

1. 앱 수명 동안 `RemoteNodeRegistry` 하나를 사용한다. 상대 기기에서 직접 확인한 기기 UUID, 이름, 숫자 IP의 HTTPS 주소와 서버 인증서 SHA256 지문 64자리를 `Register`에 전달한다. 등록 시 통신하지 않는다. 기본 상태는 Disabled다.
2. 사용자가 선택한 클라이언트 인증서와 키 핸들을 `Enable(nodeId, certificate, userApproved: true)`에 넘긴다. 자격 증명을 명령줄·설정에 기록하지 않는다. 서버 인증서의 IP SAN과 신뢰 체인·로컬 해지 정보 및 지문을 확인하며 TLS 상호 인증을 요구한다. 사설 IPv4와 100.64.0.0/10, fd7a:115c:a1e0::/48만 허용한다. 주소 범위만으로 Tailscale 소속을 보증할 수 없어 양쪽 승인과 기기 인증을 함께 요구한다.
3. 호스트 사용자가 인증된 클라이언트에 공유할 별칭을 직접 승인해야 한다. `CheckAsync`가 반환한 Online 기기의 Models에서 선택한다. `List()`는 마지막 확인 결과만 반환한다. 연결 거부·인증 실패·오프라인·시간 초과 시 모델 목록을 비운다.
4. 전송 대상과 목표·공개 발언·같은 세션의 완료 대화 일부를 사용자에게 알리고 승인 후 `CreateRoomProvider(targets, userApproved: true)`를 호출한다. 참여자 ID마다 `RemoteModelTarget(nodeId, alias)`를 지정한다. `RoomMember.Model`도 해당 별칭이어야 한다. 결과를 `RoomService.StartAsync(project, session, goal, provider, ct)`에 넘긴다. 재개 시 다시 검토한다. 매 차례 추론 전 별칭과 승인 상태를 재조회한다. 선택된 노드가 사라지거나 거부하면 중단한다. 다른 실행 경로로 넘기지 않는다.
5. `Disable`은 사용 중인 요청을 취소하고 기존 제공자를 무효화한다. 요청이 끝난 후 `Remove`로 등록을 삭제한다. 앱 종료 시 레지스트리를 Dispose한다. 개인 키를 내보내거나 비밀을 저장하지 않는다.

## 호스트용 계약

UTF-8 JSON의 고정 POST 두 개만 사용한다. 프록시·리디렉션·쿠키·압축을 사용하지 않는다. 연결 5초, 상태 8초, 추론 10분이며 요청 최대 128 KiB, 응답은 상태 16 KiB·추론 64 KiB다. 노드마다 한 건만 처리한다. HTTP 401/403은 승인 필요, 408/504는 시간 초과다. 승인 거부 시 본문을 노출하지 않는다.

- `/nflux/v1/status` 요청은 nodeId와 매번 새 requestId(UUID)만 포함한다. 200 응답은 이 두 필드, clientSha256(서버가 TLS에서 확인한 클라이언트 인증서 지문, 대문자 64자리), approved(boolean), models(중복 없는 최대 64개 별칭)로 구성한다. 별칭은 첫 문자가 ASCII 영숫자이고 이후 영숫자와 점·밑줄·하이픈만 허용하며 연속 점을 제외하고 최대 80자다.
- `/nflux/v1/infer` 요청은 nodeId, requestId, model, maxTokens(일반 768, 중재 1280), goal, round, isModerator, name, role, decisionMode, history(공개 author·content 최대 6건), sessionContext(같은 세션의 goal·finalDecision 최대 2쌍)다. 응답은 nodeId, requestId, clientSha256, approved, model, finishReason(stop 또는 length), content만 포함한다. 추가 키·중복 키·잘못된 기기/요청/모델 식별자를 거부한다. 부분 출력과 빈 응답은 협업방 복구 대상으로 처리한다.
- 호스트는 매 요청마다 실제 인증된 클라이언트·기기·공유 별칭·사용자가 승인한 동일 엔진의 실행 상태를 재검사하고 중복 요청 ID를 거부해야 한다. 공개 별칭만 서버의 현재 엔진에 매핑하고 모델 경로·서버 인자·비공개 추론은 노출하지 않는다. 입력은 신뢰하지 않는 텍스트로 처리하고 도구를 실행하지 않는다. 원격 명령으로 모델을 새로 로딩하지 않는다. 취소·연결 종료·권한 철회 시 연산을 중단하고 기존 연산이 끝나기 전에 중복 실행하지 않는다. 클라이언트만으로 실제 서버 종료를 보증할 수 없다.

## 호스트 수명과 인증 경계

1. 엔진 소유자가 직접 시작한 `ManagedLocalEngine`을 `ManagedEngineCommands`로 감싸서 `RemoteInferenceHost(nodeId, commands)`에 전달한다. 호스트는 처음에 꺼져 있다. `Enable(alias, expectedRoomModel, activeConfig, userApproved: true)`에 실제 실행 설정을 전달한다. 현재 BE2 상태 조회는 실행 ID와 종류만 확인할 수 있으므로 소유자가 실제 설정을 보증해야 한다. 출력 한도 재정의가 있으면 거부한다.
2. 클라이언트 공개 인증서를 별도로 확인해 `ApproveDevice(clientCertificate, userApproved: true)`로 기기별 승인한다. 최대 16개 기기를 허용한다. 호스트가 저장하는 정보는 승인한 인증서 지문 및 요청 ID다. 단일 승인 기간에 기기별 4,096건에 도달하면 추가 요청을 거부한다.
3. 향후 네트워크 어댑터는 `ServerOptions(serverCertificate)`를 사용해 실제 서버 TLS 연결을 인증해야 한다. `HandleAsync(stream, peerIp, request, ct)`에 해당 연결의 서버 스트림, 실제 소켓의 상대 IP, 제한된 스트리밍 HTTP 본문과 연결 종료 토큰을 전달한다. 헤더에서 클라이언트 신원을 유추하지 않는다. 어댑터 자체에도 헤더·본문·연결 수 제한을 적용해야 한다. 이 모듈은 소켓을 열지 않는다.
4. 호스트는 본문 처리 6초, 추론 9분을 기본으로 한다. 협업방 입력만 재구성해 현 실행의 RoomModel을 사용한다. 호스트는 대화 기록을 보관하지 않는다. 409는 중복 또는 처리 중, 413은 본문 한도 초과, 429는 승인별 요청 한도 초과, 503은 비활성 또는 엔진 변경이다. 엔진이 바뀌면 공유를 종료하고 다시 승인한다.
5. `RevokeDeviceAsync`는 해당 기기의 작업만 취소한다. `StopAsync`와 `DisposeAsync`는 전체 승인을 철회하고 연산이 실제 종료되기까지 기다린다. 기존 엔진 정리는 실행 소유자가 담당한다.

## 회귀 검사

```sh
dotnet run --project tests/Flux.RemoteNodes.Tests -c Release
```

임시 인증서로 전송 설정과 지문 검사를 확인하고, 인메모리 HTTP 처리기로 승인·입력 제한·잘못된 응답·오프라인·취소·시간 초과·중복 요청과 두 기기의 세션 시작 및 실패 재개를 검사한다. HostTests는 협업방에서 클라이언트와 실제 호스트 처리기를 거쳐 모의 엔진에 도달하는 경로, 세션 분리, 승인 철회, 종료 대기를 검사한다. 실제 TLS 핸드셰이크, 기기 간 연결, OS 인증서 저장소와 실제 모델은 이 검사에서 다루지 않는다.
