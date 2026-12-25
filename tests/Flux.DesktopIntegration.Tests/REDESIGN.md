# 메인 창 회귀 테스트

저장소 루트에서 .NET 8 SDK와 NuGet 복원이 가능한 Linux 환경을 사용한다.

```bash
bash -n tests/Flux.DesktopIntegration.Tests/run-redesign.sh
bash tests/Flux.DesktopIntegration.Tests/run-redesign.sh
```

스크립트는 기존 테스트 프로젝트를 Release로 빌드하고 두 개의 독립 프로세스를 순서대로 실행한다. 매 실행마다 임시 HOME 및 XDG 폴더를 만들며 종료 시 이 임시 폴더만 삭제한다. 실사용 프로필에서 실행하지 않도록 두 단계 모두 저장소 경로를 확인한다. 기본 인자 없는 기존 테스트는 그대로 유지한다. 빌드만 확인하려면 다음 명령을 사용한다.

```bash
dotnet build tests/Flux.DesktopIntegration.Tests/Flux.DesktopIntegration.Tests.csproj -c Release
```

- 첫 프로세스인 `--redesign`은 MainWindow에서 사이드바와 협업 패널을 열고 접는다. 빈 세션과 전송 이후 입력창 위치, 최소 창 크기에서 주요 버튼 영역, 모델 설정 진입, 열린 협업방의 한영 전환과 두 초안 보존을 검사한다. 데모 목표를 사용자가 교체하고 이전 승인 버튼이 사라지는지 확인한 다음 직접 결정한다. 검색과 필터 해제 후에도 결정이 한 번만 보이는지 검사한다.
- 메인 화면의 API 등록 버튼으로 합성 루프백 연결을 저장한다. 두 모델의 추론 강도와 출력량, 미설정과 명시적 none, 공백, 양쪽 경계값, 범위 밖 값과 소수점, 저장하지 않은 주소 변경을 검사한다. 저장 동작은 UI로만 수행하고 별도 레지스트리에서 저장 결과를 읽는다.
- 두 번째 프로세스인 `--redesign-reopen`은 같은 임시 프로필로 영어 설정, 사용자 결정, 모델 A와 B의 변경 사항 복원을 확인한다. A만 초기화하고 B 보존, 다음 작업 중지, 한국어 복귀를 검사한다.
- 각 프로세스에서 등록 API용 HTTP 처리기가 요청을 차단하고 요청 횟수가 0인지 확인한다. 실제 모델이나 API 키 없이 DEMO를 사용한다. 첫 실패는 예외와 0이 아닌 종료 코드로 드러난다. 두 프로세스가 모두 성공해야 통과다.

실제 창의 컨트롤 이벤트를 호출하는 Avalonia Headless 테스트다. 화면 좌표 클릭이나 실제 글꼴 렌더링, Windows EXE, 실제 추론, RAM·CPU는 별도 검증이 필요하다. 기존 `Flux.ProjectFolderUiSmoke`는 최소 창에서 협업 패널을 연 채 숨겨지는 탐색 버튼의 좌표까지 검사하므로 새 테스트와 가정이 다르다.
