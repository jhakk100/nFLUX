# nflux-node · v0.10.4 후보

선택 설치하는 포그라운드 호스트입니다. 기본 상태는 꺼짐이며 일반 데스크톱과 nflux-cli가 시작하거나 참조하지 않습니다. 별도 .NET 8 프로젝트로 Flux.RemoteHost의 ASP.NET Core 런타임을 사용합니다. 시작할 때마다 한 모델과 클라이언트 한 대를 직접 승인합니다. 기기 검색, 인증서 설치, 방화벽 변경, 다른 장치로 자동 전환은 지원하지 않습니다.

## 안전한 확인

저장소 루트에서 다음 두 명령으로 도움말과 모의 검사를 실행합니다.

```text
dotnet run --project src/Flux.Node -c Release -- help
dotnet run --project tests/Flux.Node.Tests -c Release
```

테스트는 실제 명령 처리 함수와 RemoteInferenceHost를 사용합니다. 인증서 발급과 키는 테스트 메모리에 한정됩니다. OS 인증서 저장소, 체인 신뢰 결정, 인터페이스, 모델, 리스너는 대역으로 바꿉니다. 별도 [리스너 테스트](../../docs/remote-https-listener.md)는 루프백에서 TLS를 검증합니다.

## 사용자가 직접 시작하는 경우

아래는 한 줄 입력 형식입니다. 꺾쇠는 자리 표시자입니다. 인증서 비밀번호나 개인키 파일을 명령줄에 입력하지 마세요. 셸 기록에는 실행 파일과 모델 경로, 공개 인증서 경로와 지문이 남을 수 있습니다.

```text
nflux-node start --node-id <GUID-D> --bind <IP> --port <port> --alias <alias> --kind <kind> --exe <absolute-path> --model <model> --server-sha256 <64hex> --client-der <absolute-path> --client-sha256 <64hex> --approve-model --approve-client --approve-listen
```

1. 로컬 기기에 할당된 사설 IPv4 또는 Tailscale IP와 포트 1~65535를 지정합니다. 주소는 정규 숫자 형식으로 입력합니다. IPv6는 소문자 축약형으로 괄호·범위 식별자 없이 입력합니다. 공개 포트 전달을 구성하지 마세요.
2. 노드 ID는 하이픈을 포함한 고유 GUID입니다. 공개 별칭은 ASCII 영숫자로 시작하는 1~80자이며 점, 하이픈, 밑줄을 포함할 수 있습니다. 연속된 점은 허용하지 않습니다. 민감한 경로나 사용자의 이름을 넣지 마세요.
3. `llama-cpp`는 Windows와 macOS의 로컬 llama-server 및 단일 GGUF 절대 경로를 사용합니다. `flm`은 Windows의 flm.exe 절대 경로와 설치된 NPU 모델 태그를 사용합니다. `mlx-lm`은 Apple Silicon macOS의 네이티브 ARM64 nflux-node 프로세스에서만 지원합니다. `--exe`에는 사용자가 신뢰하고 이미 공식 mlx-lm을 설치한 Python 원본 실행 파일(python, python3, python3.x)을, `--model`에는 내부 드라이브의 완전한 로컬 평면 safetensors 디렉터리 절대 경로를 지정합니다. 저장소 ID, 심볼릭 링크, 커스텀 코드, 자동 다운로드, 다른 런타임 전환은 지원하지 않습니다. Python과 설치된 패키지는 사용자가 신뢰해야 하며 별도의 보안 샌드박스는 아닙니다. MLX는 모델을 소유한 단일 stdio 워커로 로드하므로 별도 모델 포트를 열지 않습니다. 인증된 HTTPS 리스너만 동작합니다. 기본 컨텍스트는 4096이며 원격 요청별 출력 상한은 작업자 768, 조정자 1280 토큰입니다. MLX는 텍스트 전용이고 이미지, 도구 호출 및 사용자 지정 추론 옵션을 지원하지 않습니다. 실제 Mac 런타임, 모델 호환성과 기기 간 연결은 별도 승인된 환경에서 검증해야 합니다. 이 프로세스가 모델을 새로 시작합니다. 다른 프로세스에서 실행 중인 모델을 인수하거나 중복 실행을 감지하지 않습니다.
4. 서버는 CurrentUser/My에 개인키가 있는 인증서를 사용합니다. 선택 IP가 SAN에 있어야 합니다. 클라이언트에서 전달받은 공개 인증서만 로컬 DER 파일(.cer 또는 .der, 최대 64 KiB)로 선택합니다. 두 인증서의 키는 달라야 하며 각각 서버 인증과 클라이언트 인증 EKU 한 개만 허용합니다. 양쪽 지문은 각 인증서 DER 전체의 SHA-256으로, 별도 신뢰 경로로 대조한 구분자 없는 64자리 16진수입니다. OS 체인 검사와 오프라인 폐기 확인이 실패하면 시작하지 않습니다.
5. 클라이언트에서는 동일한 노드 ID, HTTPS 주소와 포트, 따로 확인한 서버 지문을 등록합니다. 승인된 클라이언트 인증서의 개인키는 해당 클라이언트에 보관합니다. 상태 확인 후 공개 별칭을 선택하고 전송을 승인합니다.

`starting` 중에는 Ctrl+C로 취소할 수 있습니다. `sharing` 후 같은 콘솔에서 `status`로 공유 중인 ID·주소·별칭을 확인합니다. `stop`, 입력 종료, Ctrl+C 또는 Unix SIGTERM으로 종료합니다. 알 수 없는 명령은 공유를 종료하고 오류를 반환합니다. 원격에는 기존 상태 조회와 추론 경로만 열립니다. 관리 명령은 로컬 콘솔에서만 받습니다.

`draining`이면 승인 철회와 요청 정리 중입니다. 추론이 취소에 응답하지 않으면 이 상태가 계속될 수 있습니다. 리스너와 호스트 정리를 기다린 후 소유 모델을 종료합니다. 강제 종료 시 정리를 보장하지 않습니다.

| 종료 코드 | 의미 |
| --- | --- |
| 0 | 도움말 또는 정상 종료 |
| 2 | 인수 오류 또는 승인 누락 |
| 3 | 인터페이스 또는 인증서 검증 실패 |
| 4 | 모델·리스너·세션·정리 오류 |
| 5 | 프로세스 또는 최종 자원 정리 실패 |
| 130 | 사용자 취소 |

## Aggregate usage
An explicitly approved client can manually request aggregate RAM/VRAM, the shared alias and active/queued request counts via the separate authenticated telemetry route. No local paths or session identities are transmitted. The old status/infer contract remains unchanged.
