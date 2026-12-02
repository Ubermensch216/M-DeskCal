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

- 테스트 전체는 약 2~3분 걸린다. git 동기화 통합 테스트는 이 PC의 git 프로그램을 쓴다.
- 설계·진행 기록: `docs/DESIGN_AND_PLAN.md`, 모바일 계획: `docs/MOBILE_ANDROID_PLAN.md`.
