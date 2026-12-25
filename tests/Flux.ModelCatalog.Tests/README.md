# 공개 모델 카탈로그

진입점은 `Flux.Core.Models.IModelCatalog`와 기본 구현 `new ModelCatalog()`다. UI에서는 검색과 상세 조회 전 전송 대상을 알리고, 다운로드 전 저장소·상대 경로·파일 크기·체크섬 제공 여부·라이선스·저장 폴더를 확인한다. 이 모듈은 계정 로그인, 이용 약관 수락, 엔진 실행을 수행하지 않는다.

## 검색과 파일 정보

- `SearchAsync(query, format, sort, limit, ct)`는 공개 Hub의 GGUF 또는 MLX 태그를 검색한다. 기본 정렬은 실제 downloads 내림차순이다. likes와 lastModified를 따로 정렬할 수 있다. 값이 없는 횟수는 -1이며 0회와 구분한다. 한 번에 1~100개를 요청한다.
- 빈 검색어는 인기 결과 중 허용한 배포자와 모델 계열만 추천한다. 명시한 검색어에는 추천 제한을 적용하지 않는다. 이 규칙은 모델 카드의 국적이나 원산지를 검증하는 절차가 아니다.
- `GetDetailsAsync(repoId, ct)`는 공개 [모델 API](https://huggingface.co/docs/huggingface_hub/package_reference/hf_api#huggingface_hub.HfApi.model_info)의 파일 메타데이터 요청에 해당한다. [HF 클라이언트 구현](https://github.com/huggingface/huggingface_hub/blob/main/src/huggingface_hub/hf_api.py)의 blobs 요청과 siblings 파일명을 사용한다. 각 파일의 실제 size 또는 LFS size를 바이트 단위로 반환한다. 누락되거나 서로 일치하지 않는 크기는 null이다. 개별 파일의 양자화 정보가 없으면 파일 경로에서 이름을 식별하고 QuantizationFromName을 표시한다. 이름에서도 판별할 수 없으면 null이다.
- 실행할 수 있는지와 다운로드할 수 있는지는 별개다. FE1은 동의를 받고 상위 저장소의 상세를 확인해 BE2의 `FitEstimator.Estimate(hardware, file.SizeBytes)`에 실제 바이트를 전달한다. 메모리 부족이 명확한 TooLarge만 기본 필터에서 제외하고 미확인은 표시한다. 이 모듈 자체는 가용 메모리를 측정하거나 값을 지어내지 않는다.
- 비공개 저장소는 거부한다. 공개·무제한 여부가 불확실하거나 분할 GGUF, 보조 가중치, MLX 다중 파일, 크기 누락 등은 다운로드를 허용하지 않는다. MLX는 safetensors 가중치 탐색 전용이다. FLM은 별도 런타임 서비스가 담당한다. README와 저장소 스크립트는 요청하거나 실행하지 않는다.

## 다운로드와 보관함

`DownloadAsync(file, userApproved: true, progress, ct)`에는 같은 인스턴스의 현재 폴더에서 상세 조회한 파일 객체를 전달한다. 임의 URL이나 복제·수정한 파일 객체는 받지 않는다. 검토한 커밋의 resolve URL만 생성하며 [HF 다운로드 호스트](https://huggingface.co/docs/hub/main/models-downloading) 중 명시한 HTTPS 호스트와 동일 파일의 캐시 경로로만 최대 4회 이동한다. 저장소 정보 조회는 리디렉션을 허용하지 않는다. 기존 NetworkGuard.PublicClient로 사설 IP 연결, 프록시, 쿠키와 자동 이동을 차단한다. 허용 목록 밖의 새 CDN은 검토 후 추가해야 한다.

기본 보관함은 Windows 문서 폴더의 nflux/models 또는 Mac ~/Documents/nflux/models다. `SetModelsDirectory(path, userApproved: true)`는 현재 인스턴스의 경로만 변경한다. 이전 폴더의 파일은 그대로 유지한다. 폴더 변경 후에는 파일 정보를 다시 확인한다. 접근 가능한 단일 GGUF를 바로 아래 파일명으로 저장한다. 하위 경로에 같은 파일명이 있더라도 기존 파일을 덮어쓰지 않는다.

- 실제 파일 크기와 64 MiB의 여유 공간을 확인하고, 한 인스턴스당 한 개를 128 KiB 버퍼로 스트리밍한다. 헤더 제한 시간은 30초, 본문 처리 중 무응답 제한 시간은 60초다.
- 검증 단계에서 GGUF 시작 바이트, 전체 크기 및 제공된 SHA256을 대조한다. LFS 해시가 없으면 Hub 응답의 64자리 X-Linked-Etag를 사용할 수 있다. 두 출처 모두 없으면 형식과 크기만 확인한다. 이는 서명 검증이나 실행 안전성 보증이 아니다.
- 전체 검증과 디스크 플러시가 끝난 뒤 같은 폴더에서 최종 이름으로 공개한다. 중단·실패 시 기존 파일은 건드리지 않고 생성한 부분 파일은 고유한 .part 이름으로 남긴다. 자동 삭제·이어받기는 없다. 재시도는 새 임시 파일을 사용한다.
- `ListLocalAsync`는 네트워크 없이 보관함 최상위에서 유효한 단일 GGUF 헤더를 가진 파일을 조회한다. .part, 링크, 분할·보조 파일은 표시하지 않는다. 폴더 조상과 결과 경로의 링크를 검사한다. 로컬에서 다른 사용자가 동시에 경로를 바꿀 수 있는 공유 폴더는 신뢰할 수 있는 전용 보관함과 같은 격리를 제공하지 않는다.

## 검증 명령

```sh
dotnet run --project tests/Flux.ModelCatalog.Tests -c Release
```

실제 모델이나 네트워크를 사용하지 않는다. 모의 HTTP 응답과 작은 합성 바이트, 격리된 임시 폴더로 검색 정렬, 대용량 크기 메타데이터, 승인, 경로 변경, 이동 제한, 체크섬, 중단, 공간 부족, 기존 파일 보존과 링크 거부를 검사한다. 링크 생성 권한이 없으면 해당 사례를 SKIP으로 표시한다. 실제 저장소 응답·CDN·수 GiB 파일과 Windows·Mac의 실제 폴더 동작은 별도 확인 대상이다.
