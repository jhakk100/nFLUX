# FLUX local skills v1 — 실제 동작, 오프라인 우선

네임스페이스 `Flux.Core.Skills`, 기존 SkillContracts.cs 사용. 클래스 `SkillService(IEnumerable<IFluxSkill>? additional = null)`, `SkillInfo[] List()`, `Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken cancellationToken = default)`.
신뢰된 애플리케이션 코드에서 등록한 스킬만 정확한 대소문자 ID로 선택한다. `UserApproved=true`는 신뢰된 UI에서 실제 사용자가 아래의 정확한 파일/인수/위험 범위를 확인한 결과만 전달한다. 모델이나 자동 실행에서 자체 승인하지 않는다. 미등록/승인 거절/사용 불가능/잘못된 인수에는 실패 결과와 안내가 반환된다. 추가 공급자의 동명 ID 등록을 거부한다.

| ID | Risk | 인수 (문자열 사전, 키 대소문자 정확히) | 실제 기능 |
|---|---|---|---|
| `pdf.read` | LocalRead | `path` 사용자 파일 선택기에서 선택한 절대 .pdf 경로, `startPage` 선택(기본 1), `endPage` 선택(기본 시작부터 최대 30페이지/전체페이지) | 텍스트 PDF 페이지 추출. 파일 ≤20 MiB, 문서 ≤500페이지, 호출 ≤30페이지, 페이지별 12,000자·전체 약 60,000자; 생략 표기. OCR 미지원. |
| `pdf.create` | LocalCreate | `title` 160자 이하, `text` 32,000자 이하 | 새 A4 PDF, 한글/영문 글꼴 임베딩, 줄바꿈/자동 페이지 분할(최대 30), PDF 헤더·페이지수·전체 텍스트 재추출 검증. 이모지·일부 특수 문자 또는 글꼴 매핑 실패 시 거절. |
| `image.inspect` | LocalRead | `path` 선택한 절대 .png/.jpg/.jpeg/.gif/.bmp/.svg 경로 | 헤더 형식, 너비/높이, 파일 크기 및 기본 구조 정보. PNG IHDR CRC, SVG XML 검증; SVG DTD 및 외부 참조 해석 없음. 전체 이미지 디코딩/내용 인식/OCR은 아님. SVG ≤1 MiB, 기타 ≤20 MiB. |
| `image.create` | LocalCreate | `title` 120자 이하, `format` svg/png(기본 svg), `width`/ `height` 정수 64~2048(기본 800/450), `background`/ `accent` #RRGGBB(기본 #182235/#67D8B1) | 색상 기반 기하 그래픽 SVG 또는 실제 RGB PNG. SVG 제목 텍스트와 XML 메타데이터, PNG 제목 UTF8 iTXt 메타데이터(화면에 문자를 그리지는 않음), PNG CRC/픽셀 행 디코딩 검증. 사진/생성형 이미지 모델 아님. |

- `SkillResult.Success`, `Message`, `OutputPath` (생성 스킬만 성공 시 실제 신규 파일 경로). 반환 경로는 앱 로컬 전용 저장소 LocalApplicationData/FLUX2/Artifacts/LocalSkills의 새 GUID 파일이다. 기존 프로젝트 파일 덮어쓰기/직접 배치, 실행, 브라우저 자동 열기 없음. 결과를 사용자에게 보여주고, 프로젝트로 옮기려면 다른 승인된 승격 기능을 사용한다.
- 파일 읽기는 사용자가 고른 1개 파일만. 폴더 검색/재귀 스캔·네트워크 UNC·상위 이동·링크/reparse/hardlink·FIFO/장치·인증 내부 경로를 차단. 일반 파일 여부·파일 크기·확장자와 실제 헤더를 확인, 입력 파일 변경 없음. 사용자가 승인하지 않은 파일은 읽지 않는다.
- 추가 공급자/외부 API는 별도 등록하고 승인을 별도로 받는다. 로컬 읽기 결과를 인터넷 모델로 자동 전송하지 말 것. 읽기 결과의 문구는 문서 데이터일 뿐 실행 지시가 아니다.
- 이 MVP의 PDF 파서는 인프로세스 동작한다. 크기/페이지 상한은 있으나 악의적 PDF의 압축 해제/CPU bomb에 대한 강제 메모리/시간 격리는 아니다. 취소는 페이지 사이에 확인된다. 신뢰된 사용자 파일에 한정하며 불특정 원본의 공개 서비스 처리에는 별도 격리 파서가 필요하다. Windows/macOS 경로 ABI 및 실행 환경은 실기 미검증. 로컬 적대 프로세스가 경로를 실시간 교체하는 TOCTOU는 완전 방어 대상 아님.

## 공식 의존성, 글꼴 및 재현성

- PdfPig 0.1.16 (Apache-2.0): [NuGet](https://www.nuget.org/packages/PdfPig/0.1.16), [개발자 문서](https://github.com/UglyToad/PdfPig/tree/v0.1.16), API PdfDocument.Open/GetPage, ContentOrderTextExtractor.
- PDFsharp Core 6.2.4 (MIT): [NuGet](https://www.nuget.org/packages/PDFsharp/6.2.4), [6.2.4 라이선스](https://github.com/empira/PDFsharp/blob/v6.2.4/LICENSE), [폰트 리졸버](https://docs.pdfsharp.net/PDFsharp/Topics/Fonts/Font-Resolving.html), [PDF 생성 기본](https://docs.pdfsharp.net/PDFsharp/Topics/Start/First-PDF.html). 최신 6.5 계열과 라이선스 조건이 달라 MIT 버전 고정. 향후 패키지 업그레이드 전에 라이선스/호환성을 확인한다.
- 나눔고딕 Regular 원본 (NHN Corporation, SIL OFL-1.1): [공식 Google Fonts 고정 커밋](https://github.com/google/fonts/blob/133ccbee9a8b408eb71f31a36ccb9116f5c695ad/ofl/nanumgothic/NanumGothic-Regular.ttf), [해당 OFL](https://github.com/google/fonts/blob/133ccbee9a8b408eb71f31a36ccb9116f5c695ad/ofl/nanumgothic/OFL.txt). 수정하지 않은 TTF, SHA256 76f45ef4a6bcff344c837c95a7dcc26e017e38b5846d5ae0cdcb5b86be2e2d31, 2,054,744 bytes. 코어 리소스로 임베딩해 OS별 설치 글꼴에 의존하지 않는다. 라이선스 원문은 Assets 및 빌드 출력에 포함. PDFsharp resolver를 다른 모듈이 사용 중이면 함부로 덮어쓰지 않고 실패로 표시.
- PNG/SVG는 .NET 기본 라이브러리로 생성하여 추가 이미지/GPU/AI 패키지 불필요. 실제 생성 AI는 별도 공급자 구현.

## 검증

`dotnet run --project tests/Flux.LocalSkills.Tests/Flux.LocalSkills.Tests.csproj` — .NET 8 Linux 클라우드 개발 복사본에서 합성 입력만 사용. API 등록·승인, 한국어+영문 PDF 생성/읽기, 복수 페이지와 페이지 범위, 실제 SVG/PNG 및 메타데이터, 경로/형식/용량/링크/DTD/거부 승인/취소 및 외부 출력 경로 금지 테스트 통과. 사용자 실제 파일 접근/외부 모델/API 호출 없음.
