# FLM 관리 탭 회귀 검사

저장소 루트에서 .NET 8 SDK가 준비된 Linux 환경을 사용합니다.

```bash
bash tests/Flux.DesktopFlmUiSmoke/run.sh
```

기존 모델 설정 검사와 별도로 빌드합니다. 각 경우에 빈 HOME과 XDG 경로를 만들고 Avalonia Headless에서 기본 모델 버튼과 FLM 관리 탭을 엽니다. 실행 파일 입력에는 존재하지 않는 임시 경로만 사용합니다. 테스트는 전용 MainWindow 생성자에 IFlmManager 및 IManagedEngineCommands 대역을 전달하며 생성자를 찾지 못하면 실패합니다.

| 경우 | 검사 범위 |
| --- | --- |
| unsupported | 미지원 플랫폼 안내, 검사·로드·다운로드 비활성 |
| unknown | 장치 미확인과 미지원 구분, 설치된 버전·목록이 있어도 NPU 준비 상태가 미확인이면 실행 차단 |
| ready | 선택·검사·릴리스 조회·다운로드 승인과 거부, 수동 업데이트 안내, 다운로드 중 중복 방지·취소·재시도, 설치 모델 선택 후 엔진 입력값 |

릴리스 조회와 모델 가져오기는 메모리 안에서만 처리합니다. 실제 브라우저, 설치 프로그램, FLM 프로세스와 통신하지 않습니다. Core의 공식 릴리스 URL 구성과 프로세스 대역 검사는 별도 프로젝트에서 실행합니다.

```bash
dotnet run --project tests/Flux.FlmManagement.Tests -c Release
```
