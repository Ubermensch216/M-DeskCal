# M-DeskCal ↔ M-MobileCal 연동 진행판

> 두 프로젝트의 개발 세션이 함께 보는 문서. **M-DeskCal 저장소가 주인**이고, M-MobileCal 세션은 아래 "4. 요청" 표에만 줄을 추가한다.
> 설계 근거: `docs/MOBILE_ANDROID_PLAN.md` (M-DeskCal) · 실행 계획: `D:\Dev\M-MobileCal\docs\BUILD_PLAN.md` (M-MobileCal)

---

## 1. 역할

| | M-DeskCal 세션 | M-MobileCal 세션 |
|---|---|---|
| 저장소 | `D:\Dev\M-DeskCal` | `D:\Dev\M-MobileCal` |
| 맡는 것 | 공유 라이브러리(`DeskCal.Core`·`Data`·`Sync`·`Ai`), 동기화 형식(`docs/SYNC_FORMAT.md`), GitHub API 전송, 패키지 배포, 데스크톱 앱 | Android 앱(MAUI), 앱 전용 로직(`MobileCal.Services`), 폰 시험, APK 배포 |
| 고치지 않는 것 | M-MobileCal 저장소의 파일 | M-DeskCal 저장소의 파일 (이 문서의 4장 표에 줄 추가만 허용) |

## 2. 규칙

1. **공유 코드는 M-DeskCal에서만 고친다.** 모바일에서 필요한 변경(버그, 공개 API 추가, Android 호환 문제)은 4장 표에 적거나 세션 메시지로 알린다. M-MobileCal에 복사해서 고치지 않는다.
2. **동기화 형식은 `docs/SYNC_FORMAT.md`가 기준이다.** 형식을 바꾸는 변경은 계약 테스트(`SyncFormatContractTests`)와 정답 파일(`tests/DeskCal.Tests/fixtures/sync-format-v1/`)을 같은 커밋에서 갱신한다. 필드 추가는 같은 형식 버전 안에서, 의미 변경·삭제·폴더 구조 변경은 `format.json` 버전을 올린다.
3. **공개 API나 형식이 바뀌면** M-DeskCal 세션이 5장 "변경 기록"에 적고, M-MobileCal 세션에 메시지를 보낸다.
4. **참조 방식**: 개발 중 M-MobileCal은 `UseLocalDeskCal=true`로 `..\M-DeskCal\src\DeskCal.*`를 직접 참조한다. 따라서 M-DeskCal의 **커밋되지 않은 변경도 모바일 빌드에 바로 반영**된다 — 공유 코드를 고치는 중에는 3장 상태를 "작업 중"으로 표시한다. D4 이후 릴리스 빌드는 로컬 피드 패키지(`D:\Dev\packages`)를 쓴다.
5. **커밋은 각 저장소에서 사용자 승인 후에만** 한다.

## 3. D 트랙 진행 상태 (M-DeskCal)

| 단계 | 상태 | 모바일에 주는 것 |
|---|---|---|
| D0 동기화 분리 | ✅ 구현·테스트 통과 (1003개) | `CalendarFolderSync`, `ICalendarFolderRemote`, `FolderSyncOptions`, `MemoryFolderRemote`(테스트용 계약 기준) |
| D1 동기화 형식 명세·계약 테스트 | ✅ 2026-12-02 | `docs/SYNC_FORMAT.md`, 정답 파일 `tests/DeskCal.Tests/fixtures/sync-format-v1/`, `SyncFormatContractTests` |
| D2 수정 시각 보완 (스키마 v12) | ✅ 2026-12-02 | 디데이·반복 규칙·시간표의 `updatedAt` (0이면 생략) |
| D3 GitHub API 전송 | ✅ 2026-12-02 | `GitHubApiFolder`, `GitHubFolderOptions`, `GitHubRepo`, `GitException.IsAuthError`; 실제 GitHub 수동 점검 `tools/SyncProbe` |
| D4 패키지화 | ✅ 2026-12-02 | `D:\Dev\packages`의 `DeskCal.Core`·`Data`·`Sync`·`Ai` **0.1.0-beta.1** (`tools/pack-libs.ps1`). 현재 패키지는 0.1.0-beta.4(5장) |
| D5 데스크톱 빠른 동기화 | ✅ 2026-12-02 | PC 편집이 30~60초 뒤 저장소에 올라감. `ChangeWatch`·`QuickSyncGate`(DeskCal.Data)를 모바일도 쓸 수 있음 |

## 4. 요청 (M-MobileCal → M-DeskCal)

| # | 날짜 | 요청 | 이유 | 상태 |
|---|---|---|---|---|
| R-1 | 2026-12-02 | D3 `GitHubApiFolder`: 생성자에서 `HttpClient`(주입), 저장소(owner/repo 또는 URL), 브랜치(생략 시 기본 브랜치), 폴더, 토큰, blob 캐시 폴더를 받게 해 주세요. 인증 실패(401·403 권한 없음)는 `GitException`으로 구분할 수 있게(예: `IsAuthError` 속성 또는 `Detail`에 상태 코드) 해 주세요. | 모바일 `SyncCoordinator`가 인증 실패 시 자동 동기화를 멈추고 토큰 재입력을 요청함(지금은 메시지에 "401"/"토큰"이 있는지로 판단). 연결 지점: M-MobileCal `src/MobileCal.App/Platforms/Android/GitHubTransport.cs` 한 줄 | ✅ 반영 (D3): `GitHubFolderOptions(..., Branch)`, `GitException.IsAuthError` |
| R-2 | 2026-12-02 | **실제 GitHub에서 `GitHubApiFolder.FetchAsync`가 `NullReferenceException`으로 실패하고(안드로이드 크래시 로그: `GitHubApiFolder+<FetchAsync>d__14.MoveNext +0x2cd`), 그 뒤 같은 설정에서 "GitHub 응답이 너무 늦습니다"(시간 초과)가 반복됩니다.** 조건: 개인 비공개 저장소 `Memo`(폴더 `my_calendar_sync`는 아직 없음, 기본 브랜치 사용), fine-grained 토큰(Contents 읽기/쓰기), 안드로이드 에뮬레이터(API 36, net10.0-android)에서 `HttpClient` 1개 재사용·Timeout 2분. 인증은 통과함(401·404 단계는 지나감). 확인해 주세요: (1) `Json!`·`Str(...)`가 null일 수 있는 응답(빈 저장소, 브랜치 없음, 예상 밖 JSON) 처리, (2) 오류를 `GitException`으로 감싸 NRE가 밖으로 새지 않게, (3) 시간 초과가 어느 요청에서 나는지 구분되는 메시지(요청 주소·상태)를 `Detail`에 | 모바일은 `SyncCoordinator`가 모든 예외를 잡아 앱이 죽지는 않게 고쳤음(26개 테스트 통과). 실제 GitHub 첫 동기화가 막혀 있음 — 토큰은 사용자가 앱에만 입력했고 제게 없습니다. `tools/SyncProbe`로 사용자가 같은 저장소를 시험해 재현하는 것도 방법 | ✅ 반영 (2026-12-02): 아래 변경 기록 참고. 실제 GitHub에서의 원인은 재현하지 못했으므로 모바일에서 다시 시험 후 결과를 알려 주세요 |
| R-4 | 2026-12-21 | **(M-MobileMemo) 메모에 폴더·고정 칸 추가.** `Note`에 `Folder`(문자열, null=폴더 없음)와 `Pinned`(bool); `notes` 테이블 열(스키마 v13)과 `NoteRepository`(`Add`/`Update`는 두 값을 건드리지 않고, `SetFolder`·`SetPinned` 추가); `notes/<id>.json`에 `folder`·`pinned` 필드 — 기본값(null·false)이면 **생략**해서 기존 정답 파일이 바이트 그대로 유지되게; `docs/SYNC_FORMAT.md` 4.4와 계약 테스트 갱신. 같은 형식 버전 안의 필드 추가로 봅니다 | M-MobileMemo가 폴더·고정을 지금은 폰의 `SettingsStore`(`memo.folder.<id>`·`memo.pin.<id>`·`memo.folders`)에만 저장해 다른 기기와 공유되지 않음. 연결 지점: M-MobileMemo `MemoServices.SetPinned`·`SetFolder`·`Folders`·`ToMemo`. **주의:** 필드를 모르는 옛 클라이언트(옛 M-DeskCal·M-MobileCal)가 메모를 다시 쓰면 두 필드가 사라질 수 있으므로, 반영 시 M-MobileCal에도 알려 주세요 | ✅ 반영 (2026-12-22): 5장 참고 |
| R-5 | 2026-12-21 | `NoteRepository.SetColor`(`DeskCal.Data/Repositories.cs`, `UPDATE notes SET color=$col WHERE id=$i AND deleted=0`)가 `updated_at`을 올리지 않음. 항목의 `SetColor`처럼 `updated_at=$u`(`Clock.NowMs`)도 갱신해 주세요 | 병합은 두 기기가 같은 메모를 바꾸면 더 큰 `updatedAt`을 이깁니다. 색만 바꾸면 시각이 그대로라 다른 기기의 오래된 값에 질 수 있음. 모바일 임시 대응: `MemoServices.SetColor`가 `SetColor` 뒤 같은 글로 `Update`를 한 번 더 불러 시각을 올림 — 반영되면 그 두 번째 호출을 지울 수 있음 | ✅ 반영 (2026-12-22): 5장 참고 |
| R-6 | 2026-12-21 | (선택, 급하지 않음) 모바일 메모는 서식을 일반 글자로 저장합니다: 체크리스트 줄 `- [ ] `·`- [x] `, 강조 `==글==`, 굵게 `**글**`. 데스크톱 메모 화면이 이 표기를 서식으로 보여줄지 정해 주세요 | 형식 변경은 없음(`content` 안의 글자일 뿐). 데스크톱에서 표기가 그대로 보여도 데이터는 안전하지만 읽기 불편할 수 있음 | 일부 반영 (2026-12-22): 달력 왼쪽 메모 패널이 서식으로 보여 줌(`NoteText`). 메모 편집 창은 글자 그대로 |

## 5. 변경 기록 (M-DeskCal → M-MobileCal)

| 날짜 | 변경 | 모바일 영향 |
|---|---|---|
| 2026-12-02 | D0: 병합 라운드를 전송과 분리 (`DeskCal.Sync`), git CLI 전송은 `DeskCal.Sync.Git`으로 이동 | 모바일은 `DeskCal.Sync.Git`을 참조하지 않는다 |
| 2026-12-02 | D1: 동기화 형식 v1 명세(`docs/SYNC_FORMAT.md`)와 정답 파일·계약 테스트 추가. 공개 API 추가: `CalendarFolderLayout.KindOfPath` 등 | P0 자체 점검 화면이 정답 파일을 쓸 수 있음 (경로는 명세 8장) |
| 2026-12-02 | D2: **DB 스키마 v12** — `countdowns.updated_at`, `item_series.updated_at`, 설정 `timetable.updated_at`. 동기화 레코드에 `updatedAt`(0이면 생략). `TimetableRepository.UpdatedAtKey` 추가, `CountdownRepository.Upsert`·`TimetableRepository.SetCell/SaveConfig/Clear`는 값이 바뀔 때만 시각을 올림 | 모바일 DB도 `Migrate()`로 v12가 됨. v12 DB는 v11 이하 프로그램이 열지 못함(데스크톱 구버전과 같은 DB 파일을 공유하지 말 것 — 기기별 DB라 보통 해당 없음) |
| 2026-12-02 | D3: `GitHubApiFolder`(`DeskCal.Sync`) — `new GitHubApiFolder(HttpClient, new GitHubFolderOptions(repo, folder, token, cacheDir, apiBase, branch))`. 인스턴스를 재사용하면 변화 없을 때 요청 1회(ETag/304), 받을 파일이 40개 넘으면 zip 1회. 공개 저장소 거부. `GitException.IsAuthError`(401·권한 없는 403), `IsTransientNetwork`(네트워크·5xx·한도) | P1 연결 가능. 교차 시험(PC git ↔ API, 실제 bare 저장소 위 가짜 GitHub) 20라운드 핑퐁 0 |
| 2026-12-02 | D4: 패키지 0.1.0-beta.1을 `D:\Dev\packages`에 배포. 같은 버전 재배포는 NuGet 캐시 때문에 반영되지 않으므로 공유 코드가 바뀌면 `Version`을 올려 다시 배포 | 릴리스 빌드(`UseLocalDeskCal=false`)에서 사용 |
| 2026-12-02 | D5: `ChangeWatch`(DB 변경 지문)·`QuickSyncGate`(편집이 멈추면 한 번 동기화) 추가, 데스크톱에 연결 | 모바일 "편집 후 동기화"에 그대로 쓸 수 있음(선택) |
| 2026-12-02 | `CalendarSnapshot.WriteFileAtomic`: 파일 교체가 백신·색인기 때문에 잠깐 거부되면(Windows "Access denied") 최대 8번, 1초 안에서 다시 시도 | 동작 변화 없음. Android에서는 거의 해당 없지만 같은 코드가 들어감 (패키지 0.1.0-beta.1에 포함) |
| 2026-12-02 | R-2: `GitHubApiFolder`가 모든 응답을 검증함 — 본문이 비었거나(`null`·`[]`·숫자 등) 예상 밖 JSON이면 `NullReferenceException` 대신 `GitException`(메시지에 어느 단계인지, `Detail`에 `METHOD 전체주소 → 상태코드 (ms)`와 본문 앞부분). 예상 못 한 예외도 모두 `GitException`으로 감쌈(`Detail`에 마지막 요청과 스택). 시간 초과 메시지에 요청 경로·경과 초, `Detail`에 전체 주소와 `HttpClient.Timeout`. 실패 응답의 `Detail`에도 요청 주소 포함. 토큰은 어디에도 넣지 않음. 폴더 목록이 예상과 다르면(`tree` 배열 없음) 빈 폴더로 읽음 | `GitException.Detail`을 화면에 보여 주면 원인을 바로 확인 가능. 앱 크래시 방지는 모바일 쪽 catch가 이미 있으므로 그대로 두세요 |
| 2026-12-02 | R-3(모바일 실측): zipball은 폴더가 아니라 **저장소 전체**를 받아 큰 저장소에서 시간 초과. `GitHubApiFolder`: zip은 받을 파일이 40개 넘고 저장소 크기(`size`)가 20 MB 이하일 때만 쓰고, 그 외에는 파일을 **동시에 8개씩** 받음. `GitHubApiFolder.Progress`(`IProgress<string>`) 추가 — "파일 받는 중 12/130" 등 | 모바일 화면에 진행 메시지를 연결할 수 있음. HttpClient.Timeout은 요청 하나 기준이므로 2분이면 충분 |
| 2026-12-03 | `BoardSettings.BugiSchedule`·`BugiScheduleTitles`(기본 켜짐) 추가, `BoardSettingsStore` 키 `board.bugi_schedule`·`board.bugi_schedule_titles`. 데스크톱이 deskPet_Bugi 로컬 API(`PUT /api/schedule`)로 오늘·내일 일정을 보내는 데 씀(`DeskCal.App/BugiSchedule.cs`). 동기화 형식·DB 스키마 변화 없음 | 영향 없음(데스크톱 전용 설정, 모바일은 무시). 패키지 재배포 불필요 — 다음 배포 때 함께 들어감 |
| 2026-12-02 | 데스크톱 즉시 CRUD 동기화: `ChangeWatch(db, holidaysPath)`(기존 1인자 생성자 유지)·`ChangeWatch.EventFingerprint()`·`QuickSyncGate.IsDirty()`·`CalendarSnapshot.HolidaysPath`·`GitSyncReport.SyncedFingerprint` 추가. `ChangeWatch` 지문에 `SUM(updated_at & 2147483647)` 및 알림/예외 상세 반영해 기기 간 시계 오차나 교체 편집도 누락하지 않음. 데스크톱은 DB/WAL·`holidays.json` 파일 감시로 변경 후 약 1.5초 만에 Git·양방향 CalDAV 즉시 동기화 | 기존 API와 100% 하위 호환. 모바일도 `GitSyncReport.SyncedFingerprint`와 `QuickSyncGate.IsDirty()`로 동기화 도중 편집 누락 방지 가능 |
| 2026-12-03 | `CalendarFolderLayout.ReadmeText`를 항상 LF로 고정(`ReplaceLineEndings("\n")`). `core.autocrlf=true`로 받은 소스에서 빌드하면 CRLF가 들어가 계약 테스트 2개가 실패하고, LF 빌드 기기와 동기화 폴더의 `README.md`를 서로 덮어쓰던 문제. `const` → `static readonly`. 동기화 형식 자체는 그대로(형식 v1), 전체 테스트 1052개 통과. **패키지는 다시 만들지 않음** (`Version` 0.1.0-beta.1 그대로) | `UseLocalDeskCal=true`면 다시 빌드하면 반영. `ReadmeText`를 상수 자리(`const`, `case`, 특성 인수)에 쓴 곳이 있으면 고쳐야 함(현재 M-MobileCal 소스에는 사용처 없음). 패키지 참조 빌드는 다음 버전 배포 때 반영 |
| 2026-12-03 | `GitHubApiFolder`: 브랜치 끝 조회에 `Cache-Control: no-cache`를 보냄. 읽기가 중간에 실패하면 새 ETag를 저장하지 않음(다음 번에 304로 옛 목록을 돌려주던 문제), 푸시가 밀려도(`Overtaken`) ETag를 버림. 공개 메서드 `GitHubApiFolder.ClearRefCache()` 추가(blob 캐시는 유지). `format.json`·`README.md`는 줄 끝만 다르면 다시 쓰지 않음(`docs/SYNC_FORMAT.md` 4.10, 형식 v1 그대로). **패키지는 다시 만들지 않음** (`Version` 0.1.0-beta.1 그대로) | 수동 동기화에서 `ClearRefCache()`를 부르면 항상 새로 확인. `UseLocalDeskCal=true`면 다시 빌드하면 반영. **패키지 참조 빌드(`UseLocalDeskCal=false`)는 `ClearRefCache`가 없어 컴파일되지 않으므로**, 그 전에 `Version`을 올려 패키지를 다시 배포해야 함 |
| 2026-12-04 | `TagSyntax`(`DeskCal.Core`): 주제 이름에 특수문자(`C++`, `C#`, `.NET`, `R&D`, `[긴급]`, `업무(A)`, `★중요` 등) 허용 — 공백·제어문자·`,`·`;`·`//`·시작 숫자/시작 `#`/시작 `/` 만 제외. 인라인 파싱에서 문장 괄호(`(#업무)`)와 이름 안 괄호(`#업무(A)`)를 균형 판별로 구분하고, `FindActiveHashToken`·`IcsExchange`·`CsvExchange`도 이에 맞춤. 동기화 형식 v1 그대로. **패키지는 다시 만들지 않음** (`Version` 0.1.0-beta.1 그대로) | `UseLocalDeskCal=true`면 다시 빌드하면 반영. 구버전 패키지(`0.1.0-beta.1`)에서는 특수문자가 들어간 `tags/<id>.json`을 `ReadTag`가 거부할 수 있으므로 릴리스 전 패키지 재배포 필요 |
| 2026-12-05 | **동기화 삭제 사고 대응 — 모바일 작업 필요.** PC가 옛 DB로 동기화해 저장소의 57건을 지웠고 폰이 확인 없이 반영한 뒤, 복구본까지 다시 지움(폰의 지운 시각이 더 늦어서). `CalendarFolderSync`: base는 그것을 만든 DB에만 유효(DB 설정 `foldersync.base_id` = base 파일 `calendar`, 다르면 첫 동기화로 합침). 추가 API: `FolderSyncOptions.AskBeforeRisk`·`Confirmed`(init, 기본 꺼짐), `GitException.NeedsConfirmation`, `CalendarFolderSync.BaseIdKey`. 형식 v1 그대로, 패키지 **0.1.0-beta.2** | DB·base 대조는 다시 빌드하면 자동 적용. **대량 삭제 확인은 모바일에서 켜야 보호됨**: `SyncCoordinator`에서 `new FolderSyncOptions(...) { AskBeforeRisk = true }`, `NeedsConfirmation`이면 자동 동기화를 멈추고, 사용자 동기화 때 메시지를 보여 준 뒤 동의하면 `Confirmed = true`로 다시 실행 |
| 2026-12-04 | `ClockInput`(`DeskCal.Core`) 추가: 유연한 시각 문자열 파싱(`1430`·`930`·`오후 2시 반`·`2:30pm` 등), 증감(`Step`), 길이 계산(`AddDuration`). 데스크톱 일정 편집기의 시각 선택기 팝업·빠른 길이 칩과 함께 사용. 동기화 형식·기존 API 변화 없음. **패키지는 다시 만들지 않음** (`Version` 0.1.0-beta.1 그대로) | 기존 코드에 영향 없음(추가 전용). 모바일에서도 원하면 재사용 가능 |
| 2026-12-22 | R-5: `NoteRepository.SetColor`가 `updated_at`도 올림(할 일의 `SetColor`와 같음). 메모 색만 바꿔도 변경 감지(`ChangeWatch`)에 잡히고 병합에서 최신으로 취급됨. 동기화 형식·스키마 변화 없음 | M-MobileMemo `MemoServices.SetColor`의 두 번째 `Update` 호출을 지울 수 있음(남아 있어도 해 없음). M-MobileCal은 할 일 없음 |
| 2026-12-22 | R-4: **DB 스키마 v13** — `notes.folder`(null=없음)·`notes.pinned`. `Note.Folder`·`Note.Pinned`, `NoteRepository.SetFolder`·`SetPinned` 추가(값이 실제로 바뀔 때만 `true`를 돌려주고 `updated_at`을 올림, 빈 이름은 폴더 없음). `Add`·`Update`·`SetColor`는 두 값을 건드리지 않음. `notes/<id>.json`에 `folder`·`pinned`(기본값이면 생략), 형식 v1 그대로. v12가 `sync.extra`에 보관하던 값은 이행 때 새 열로 옮김. 백업 JSON(`ExNote`)에도 포함. 데스크톱 메모 창의 핀 아이콘이 `Pinned`를 켜고 끄며, 핀을 꽂은 메모만 달력 왼쪽 메모 패널에 보임(`NotePanel.Shows`) — 폰에서 고정한 메모도 PC 패널에 나타남. **패키지는 아직 다시 만들지 않음** | 모바일 DB도 `Migrate()`로 v13이 되며, v13 DB는 v12 이하 프로그램이 열지 못함. M-MobileMemo: 폰의 `memo.folder.<id>`·`memo.pin.<id>` 값을 새 필드로 한 번 옮기고 `SetFolder`·`SetPinned`를 쓰도록 변경(폴더 목록·순서 `memo.folders`는 계속 기기별). M-MobileCal: 다시 빌드하면 되고 코드 변경은 없음. 모르는 필드를 보존하지 않는 2026-11-30 이전 빌드는 먼저 갱신 |
| 2026-12-22 | **메모 전용 동기화 폴더(선택).** 데스크톱 설정에 "메모 폴더" 추가: 지정하면 메모는 그 폴더로만, 나머지는 일정 폴더로만 동기화. 추가 API(`DeskCal.Sync`): `FolderSyncScope`(`Everything` 기본·`WithoutNotes`·`NotesOnly`), `FolderSyncOptions.Scope`, `CalendarFolderLayout.IsSeparateNotesFolder`, `CalendarFolderSync.NotesBaseIdKey`, `GitSyncReport.Plus`. 규칙은 `docs/SYNC_FORMAT.md` 2·5장. 형식 v1·정답 파일·DB 스키마 그대로. **패키지는 다시 만들지 않음** (`Version` 0.1.0-beta.2 그대로 — 배포할 때 올려야 함) | 기본값이면 동작 변화 없음. **M-MobileMemo**: 메모 폴더를 쓰려면 `Scope = NotesOnly`로 바꿔야 함 — 지금은 전체를 동기화하므로 폴더 이름만 바꾸면 폰 DB의 일정까지 메모 폴더에 올라감(데스크톱은 무시하지만 섞임). `BaseFile`도 새 이름(예: `base-notes.json`)으로: 같은 파일을 쓰면 첫 라운드에서 확인을 물음. **M-MobileCal**: 바꾸지 않으면 일정 폴더에 남은 옛 메모를 계속 보고 고치며 PC와 어긋남 — 메모 폴더 설정을 추가해 두 라운드(`WithoutNotes` → `NotesOnly`, base 파일 따로)로 돌리거나 메모 화면을 숨길지 정해야 함 |
| 2026-12-22 | `NoteText`(`DeskCal.Core`) 추가: M-MobileMemo `MemoText`의 읽기 부분(`Parse`·`DisplayTitle`)과 같은 규칙. `NotePanel`(`DeskCal.Core`)은 데스크톱 메모 패널의 메모 선택·배치 계산. 동기화 형식·DB 스키마·기존 API 변화 없음. **패키지는 다시 만들지 않음** (`Version` 그대로) | 기존 코드에 영향 없음(추가 전용, 이름도 `MemoText`와 겹치지 않음). **서식 표기를 바꾸거나 더하면** M-MobileMemo `MemoText`와 `NoteText`를 함께 고쳐야 함 |
| 2026-12-22 | `BoardSettings.NoteOpacity`(기본 0.85) 추가, `BoardSettingsStore` 키 `board.note_opacity`. `DeskCal.Core`에 `Rgb`, `NotePanel.Paper`·`Ink`·`TitleSize`·`TitleLine`·`NoteHeight` 추가(데스크톱 메모 패널의 종이 색·글자색·높이 계산). 메모에 저장된 색 값, 동기화 형식, DB 스키마 변화 없음. **패키지는 다시 만들지 않음** (`Version` 그대로) | 영향 없음(데스크톱 전용 설정, 추가 전용). 데스크톱 패널의 종이 색은 이제 M-MobileMemo 카드보다 어둡고 차분함(표시만 다름) |
| 2026-12-22 | 메모 창의 폴더·여러 개 삭제용으로 `NoteFolders`(`DeskCal.Data`)와 `NoteRepository`의 여러 건 메서드 `SoftDelete(ids)`·`Undelete(ids)`·`SetFolder(ids, folder)`(한 트랜잭션, 실제로 바뀐 id를 돌려줌) 추가. `NoteFolders`는 M-MobileMemo `MemoServices.Folders`·`AddFolder`·`ChangeFolder`와 같은 이름 규칙이고 설정 키도 같은 `memo.folders`(기기별, 동기화 안 함). 동기화 형식·DB 스키마·기존 API 변화 없음. **패키지는 다시 만들지 않음** (`Version` 그대로) | 기존 코드에 영향 없음(추가 전용). **폴더 이름 규칙을 바꾸면** M-MobileMemo `MemoServices`와 `NoteFolders`를 함께 고쳐야 함 |
| 2026-12-22 | **패키지 0.1.0-beta.3 생성** (`D:\Dev\packages`, `tools/pack-libs.ps1`). 위 2026-12-22 변경(`Version` 그대로라고 적힌 것 포함)이 모두 들어감 | 패키지 참조 빌드는 0.1.0-beta.3으로 올리면 반영. DB가 v13이 되므로 이전 패키지로는 열 수 없음 |
| 2026-12-22 | **상태 확인 (두 모바일 저장소를 읽어서 대조).** M-MobileMemo 0.1.1: 메모만 동기화(`NotesOnly`, 동기화 기준 파일 `notes-base.json`), 핀·폴더를 데스크톱과 공유하고 휴대폰의 옛 값을 새 열로 옮김. 서명 APK를 만들었고 DeskCal 0.1.0-beta.3을 기준으로 함. 휴대폰 설치 여부는 확인하지 않음 | M-MobileCal 0.1.6은 패키지 버전이 0.1.0-beta.2이고 `NotesOnly`·`WithoutNotes`를 쓰지 않음. **M-MobileCal이 메모를 어떻게 다룰지는 사용자가 아직 정하지 않음** |
| 2026-12-22 | **패키지 0.1.0-beta.4 생성** (`D:\Dev\packages`, `tools/pack-libs.ps1`). `DeskCal.Data`에 `NoteFolders`와 메모 일괄 이동·삭제·되살리기 추가. DB 스키마(v13)·동기화 형식은 beta.3과 같음 | 기존 API 사용에는 영향 없음(추가 전용) |
