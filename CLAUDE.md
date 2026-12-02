# M-DeskCal — 작업 규칙

Windows 바탕화면 달력(WPF, .NET 10). 사용자 문서와 설명은 한국어로 쓴다.

## 모바일 앱(M-MobileCal)과의 연동

- 별도 저장소 `D:\Dev\M-MobileCal`(Android, .NET MAUI)이 이 저장소의 `DeskCal.Core`·`DeskCal.Data`·`DeskCal.Sync`(·`DeskCal.Ai`)를 그대로 가져다 쓰고, 같은 GitHub 저장소 폴더(`my_calendar_sync/`)로 데이터를 동기화한다.
- 진행판과 규칙: `docs/MOBILECAL_LINK.md` — 공유 코드나 동기화 형식을 바꾸면 그 문서 5장에 기록하고 M-MobileCal 세션에 알린다.
- 동기화 형식의 기준: `docs/SYNC_FORMAT.md` + 정답 파일 `tests/DeskCal.Tests/fixtures/sync-format-v1/` + `SyncFormatContractTests`. 직렬화(`CalendarSnapshot`)를 바꾸면 계약 테스트가 깨지는 것이 정상이며, 정답 파일을 의도적으로 갱신해야 한다.
- 공유 라이브러리에 Windows 전용 API를 넣지 않는다(필요하면 `DeskCal.App` 또는 `DeskCal.Sync.Git`에 둔다).

## 빌드·테스트

```powershell
dotnet build M-DeskCal.slnx
```

```powershell
dotnet test tests/DeskCal.Tests/DeskCal.Tests.csproj
```

- 테스트 전체는 몇 분 걸린다. git 동기화 통합 테스트와 GitHub API 교차 시험(`FakeGitHub` — 실제 bare 저장소)은 이 PC의 git 프로그램을 쓴다. `DESKCAL_CROSS_ROUNDS=20`이면 교차 시험을 20라운드로 돌린다(기본 6).
- 공유 라이브러리 패키지(M-MobileCal용): `tools/pack-libs.ps1` → `D:\Dev\packages`. 공유 코드를 바꿨으면 `Directory.Build.props`의 `Version`을 올린 뒤 다시 만든다.
- 실제 GitHub 시험 저장소로 API 전송 점검: `tools/SyncProbe` (토큰은 환경 변수 `DESKCAL_PROBE_TOKEN`).
- 설계·진행 기록: `docs/DESIGN_AND_PLAN.md`, 모바일 계획: `docs/MOBILE_ANDROID_PLAN.md`.
