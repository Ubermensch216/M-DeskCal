# M-DeskCal 모바일 앱(M-MobileCal) 계획 — 같은 GitHub 저장소로 동기화

> 작성일: 2026-12-02 · 상태(2026-12-22): 데스크톱 준비(D0~D5) 완료, `M-MobileCal` 은 별도 저장소에서 개발 중(0.1.6, 2026-12-15). 진행 상황은 `docs/MOBILECAL_LINK.md`
> 전제: Android 앱은 **별도 프로젝트 `M-MobileCal`**(별도 저장소)로 만들고, M-DeskCal은 연동에 필요한 준비(공유 라이브러리·동기화 형식 명세·GitHub API 전송)를 맡는다. 모바일 앱도 **기기 안에 데이터를 저장**하고, 데스크톱과 **같은 GitHub 저장소·같은 폴더**(`my_calendar_sync/`)를 **주기적으로** 동기화한다. 별도 서버는 두지 않는다. 앱은 **스토어를 거치지 않고 APK로 직접 설치**하고, GitHub Releases를 통해 앱 안에서 업데이트한다.

---

## 0. 결론 요약

| 결정 | 권장안 | 핵심 이유 |
|---|---|---|
| 프로젝트 구성 | **M-MobileCal을 별도 저장소로** 만들고, 화면(UI)만 새로 작성 | 빌드 도구(Android SDK·JDK)·배포 주기·APK 릴리스가 데스크톱과 다름 (2.5절) |
| 코드 공유 | 도메인·저장·동기화 코드는 **M-DeskCal의 라이브러리를 NuGet 패키지로 받아 사용**(다시 만들지 않음) | 해시로 비교하는 동기화라 JSON 1바이트 차이도 커밋 핑퐁을 만듦. 음력·공휴일·반복 계산도 한 벌이어야 함 |
| 앱 기술 | **.NET MAUI (.NET 10, `net10.0-android`)** | `DeskCal.Core`·`DeskCal.Data`·병합 로직을 그대로 재사용. 특히 **동기화 파일의 JSON이 데스크톱과 바이트 단위로 같아야** 해서 재구현보다 재사용이 안전함 |
| GitHub 접근 | **git CLI 대신 GitHub REST API (Git Database API)** | Android에는 git이 없고, JGit·libgit2는 무겁다. 필요한 건 "폴더 하나 읽기 + 커밋 하나 만들기"뿐 |
| 인증 | 1단계: **세분화된 개인 액세스 토큰(fine-grained PAT)**, 저장소 1개·Contents 읽기/쓰기만 → Android Keystore 기반 보안 저장소<br>2단계(공개 배포 시): GitHub App + 기기 인증 흐름(device flow) | 개인 사용엔 PAT가 가장 단순. 공개 배포에선 토큰 직접 입력이 불편하므로 로그인 흐름 추가 |
| 주기 | WorkManager 15분(Android 최소값) + 앱 실행·복귀 시 + 편집 후 수 초 뒤 + 당겨서 새로고침 | 데스크톱 기본 주기(15분)와 맞춤 |
| 병합 규칙 | **데스크톱과 같은 코드**(`GitMerge.Plan`, 3-way, 기기별 base) | 규칙이 한 벌이어야 두 기기가 같은 결과로 수렴 |
| 배포 | **스토어 없이 APK 직접 설치**(GitHub Releases에 올리고 **앱 안에서 새 버전 확인·설치**). Play 스토어는 나중에 공개 배포할 때만 | 아래 8장 |

예상 기간(1인): M-DeskCal 준비 **약 3주** + M-MobileCal **약 7주** = **약 10주** (스토어 심사·비공개 테스트 기간 없음, 9장).

---

## 1. 현재 시스템에서 확인한 사실 (코드 근거)

| 항목 | 내용 | 근거 |
|---|---|---|
| 저장소 | SQLite 한 파일, 스키마 v11 (`PRAGMA user_version` 마이그레이션) | `src/DeskCal.Data/DeskCalDb.cs` |
| 동기화 단위 | 레코드 1개 = 정규화된 JSON 텍스트 1개. 키는 `items/<id>`, `events/<id>`, `countdowns/`, `notes/`, `series/`, `tags/` + 단일 레코드 `timetable`, `holidays` | `src/DeskCal.Data/CalendarSnapshot.cs` |
| 병합 | 순수 함수 `GitMerge.Plan(local, deletedAt, remote, base)`. 한쪽만 바뀌면 그쪽, 양쪽 다 바뀌면 `updated_at`이 늦은 쪽, 삭제-수정 충돌은 삭제가 더 늦을 때만 삭제 | `src/DeskCal.Core/GitMerge.cs` |
| 전송 | git CLI: 부분 클론(`--filter=blob:none`), sparse checkout으로 폴더만, 커밋 후 push. 누가 먼저 push했으면 최대 3회 처음부터 다시 | `src/DeskCal.Sync/GitCalendarSync.cs`, `GitCli.cs` |
| base | 기기마다 "지난번에 양쪽이 합의한 레코드별 해시"를 JSON 파일로 보관 | `GitCalendarSync.cs`의 `BaseStore` |
| 폴더 형식 | `format.json`(version 1), `README.md`, 레코드별 파일. 안전하지 않은 id는 해시 파일명 | `GitCalendarSync.PathFor` |
| 동기화 안 되는 것 | 창 위치·표시 설정·AI 설정·잠금 비밀번호, **알림 발송 여부(`fired_at`)** — 기기별 | `CalendarSnapshot` 주석, `RemindSpec`에 `fired_at` 없음 |
| 모르는 필드 보존 | 다른 버전이 추가한 JSON 필드는 `sync.extra.*` 설정에 보관했다가 다시 씀 | `CalendarSnapshot.Collect` |
| 플랫폼 의존성 | `DeskCal.Core`: Windows 의존 없음. `DeskCal.Data`: `StartupRegistration.cs`(레지스트리)만 Windows 전용. `DeskCal.Sync`: `GitCli`·`GitInstaller`가 데스크톱 전용 | grep 결과 |

→ **GitHub 저장소가 허브** 역할을 하므로, PC가 꺼져 있어도 폰은 동기화된다. 데스크톱 쪽 동기화 방식은 그대로 둔다.

---

## 2. 핵심 설계 결정과 이유

### 2.1 왜 .NET MAUI인가 (vs Kotlin + Jetpack Compose)

동기화는 **레코드 텍스트의 SHA-256 해시**로 "바뀌었는가"를 판단한다. 모바일이 같은 레코드를 한 글자라도 다르게 직렬화하면(공백, 필드 순서, 이스케이프, 숫자 표기 등) 양쪽이 서로 "바뀌었다"고 보고 **커밋이 계속 오가는 현상(핑퐁)**이 생긴다. `CalendarSnapshot.Write`는 `UnsafeRelaxedJsonEscaping`, `\n` 줄바꿈, 들여쓰기, 모르는 필드 병합까지 세밀하게 맞춰져 있어 Kotlin으로 똑같이 다시 만들기가 까다롭다.

| | .NET MAUI (권장) | Kotlin + Compose |
|---|---|---|
| 재사용 | Core 전부(음력·절기·공휴일·반복 규칙·알림 계획·디데이·검색·빠른 입력 파서), Data(스키마·마이그레이션·저장소·`CalendarSnapshot`), `GitMerge`, 기존 테스트 941개 | 없음 — 음력/절기/공휴일/반복/직렬화/병합 모두 재작성 |
| 동기화 호환 위험 | 낮음 (같은 코드) | 높음 (교차 테스트로 계속 검증해야 함) |
| UI 품질·생태계 | 충분하지만 네이티브보다 약간 무거움. 홈 화면 위젯은 MAUI 컴포넌트가 없어 Android 네이티브 방식(C#)으로 작성 | 최고 (Glance 위젯, Material 3) |
| 언어 | C# 한 가지 | C# + Kotlin 두 벌 유지 |

`Microsoft.Data.Sqlite`는 Android에서도 동작(SQLitePCLRaw 번들)하고, `KoreanLunisolarCalendar`는 관리 코드라 Android에서도 같은 결과를 낸다(M2에서 테스트로 확인).

### 2.2 왜 GitHub REST API인가

| 방법 | 평가 |
|---|---|
| Android에서 git CLI | 기본 제공 안 됨, 바이너리 포함·관리 부담 |
| JGit / LibGit2Sharp | 크고, 부분 클론·sparse checkout 지원이 약함, .NET-Android용 libgit2 네이티브 빌드 직접 관리 필요 |
| **GitHub REST API (Git Database API)** | HTTPS 요청 몇 번이면 됨. **파일별 blob SHA로 바뀐 파일만** 내려받을 수 있음. 커밋·푸시도 "트리 생성 → 커밋 생성 → 브랜치 이동" 3번이면 끝 |

결과적으로 저장소에 남는 것은 데스크톱이 만든 것과 **똑같은 폴더 구조의 일반 git 커밋**이다. 데스크톱은 차이를 알 수 없다.

### 2.3 인증

- **1단계(개인 사용)**: GitHub → Settings → Developer settings → *Fine-grained tokens*에서
  - Repository access: **동기화 저장소 1개만** (앱 내 업데이트를 쓰면 앱 소스 저장소를 읽기 전용으로 추가 — 8.3)
  - Permissions: **Contents: Read and write**, Metadata: Read(자동)
  - 만료일 지정 → 앱이 만료 2주 전부터 갱신 안내
  - 앱은 MAUI `SecureStorage`(Android Keystore 기반 암호화)에 저장. 로그·오류 메시지에 절대 남기지 않음
- **2단계(공개 배포)**: GitHub App을 만들어 **device flow**(앱이 코드 표시 → 사용자가 github.com/login/device에서 입력)로 사용자 토큰 발급. 사용자가 저장소 1개에만 설치하게 하므로 권한 범위가 좁고, 앱 안에 비밀값을 넣지 않아도 됨.
- 연결 시 `GET /repos/{owner}/{repo}`로 **저장소가 비공개인지 확인**하고, 공개 저장소면 경고 후 중단(데스크톱 README도 비공개를 요구).

### 2.4 동기화 시점

| 트리거 | 방식 |
|---|---|
| 주기 | WorkManager `PeriodicWorkRequest` 15분, 조건: 네트워크 연결됨 (Doze 상태에선 늦어질 수 있음) |
| 앱 실행·전경 복귀 | 즉시 1회 |
| 편집 직후 | 마지막 편집 후 5~10초 지연(연속 편집은 묶음) → 즉시 실행 작업 |
| 사용자 | 당겨서 새로고침, 설정의 "지금 동기화" |
| 실패 | 네트워크 오류는 지수 백오프(데스크톱의 `IsTransientNetworkError` 판정 재사용) |

> "실시간"은 아니다. 최악의 경우 지연 = 폰 주기 + PC 주기(각 15분). 지연을 줄이려면 **데스크톱도 편집 후 1~2분 안에 한 번 동기화**하도록 개선하는 것을 권장(데스크톱 쪽 작은 변경).

### 2.5 프로젝트 구성: M-MobileCal을 별도 저장소로 (2026-12-02 결정)

**결론: 별도 프로젝트가 맞다. 단, "같은 기능을 처음부터 다시 만드는" 분리가 아니라 "화면만 새로 만들고, 계산·저장·동기화 코드는 M-DeskCal 것을 패키지로 받아 쓰는" 분리여야 한다.**

#### 별도 저장소가 나은 이유

| 항목 | 같은 저장소(모노레포) | **별도 저장소 M-MobileCal** |
|---|---|---|
| 빌드 환경 | 데스크톱 빌드·테스트에도 Android 워크로드·SDK·JDK가 필요해짐(또는 조건부 빌드로 복잡해짐) | 각자 필요한 도구만 |
| 배포 | 한 저장소의 Releases에 zip과 APK가 섞임 | M-MobileCal Releases = APK만 → 앱 내 업데이트(8.3)가 단순 |
| 배포 주기·버전 | 데스크톱 버전과 묶임 | 앱마다 독립 버전 |
| 이슈·이력 | 섞임 | 분리 |
| 공통 코드 변경 | 한 커밋으로 양쪽 반영(장점) | 패키지 버전 올리기 필요(단점 → 개발 중엔 로컬 소스 참조로 해결, 아래) |

#### "같은 기능을 다시 구현"하면 안 되는 이유

1. **동기화가 텍스트 해시로 비교한다.** 같은 할 일을 폰이 공백 하나라도 다르게 쓰면 양쪽이 서로 "바뀌었다"고 보고 커밋을 끝없이 주고받는다(1장, `GitMerge`).
2. **계산 결과가 같아야 한다.** 음력(윤달), 24절기, 대체공휴일, 반복 규칙(평일·월말·음력 매년·에빙하우스), 반복 할 일 생성 id(두 기기가 각자 만들어도 같은 id — `Repeating_items_made_on_two_computers_are_the_same_items` 테스트)가 하나라도 다르면 데이터가 갈라진다.
3. **버그를 두 번 고치게 된다.** 지금 테스트 1003개가 지키는 동작을 다시 만들고 다시 검증해야 한다.

확인 결과 공유할 라이브러리는 이미 거의 전부 `public`이라(Core 120개, Data 50개, Sync 17개 타입 중 internal은 마이그레이션·활동 로그 등 내부용뿐) 다른 저장소에서 그대로 쓸 수 있다. Windows 전용 코드는 Data의 `StartupRegistration`(이미 Windows 전용 표시)뿐이다.

#### 코드 공유 방식 비교

| 방식 | 장점 | 단점 | 판단 |
|---|---|---|---|
| **NuGet 패키지** (처음엔 로컬 폴더 피드 → 필요하면 GitHub Packages) | 버전이 명확("DeskCal.Sync 0.2.0 = 동기화 형식 v1"), 모바일 저장소가 데스크톱 저장소를 품지 않음 | 공통 코드 수정 시 pack·버전 올리기 | **권장** |
| git submodule (M-DeskCal을 하위 폴더로) | 소스 디버깅 쉬움, 설정 간단 | 데스크톱 전체(이미지·WPF 앱)를 끌고 옴, 고정 커밋 관리가 번거로움 | 차선 |
| 공통 라이브러리를 세 번째 저장소로 분리 | 가장 깔끔한 구조 | 저장소 3개 관리 — 1인 개발엔 과함 | 나중에 필요할 때 |
| 소스 복사 | — | 곧바로 갈라짐 | 사용 안 함 |

**개발 중 편의**: M-MobileCal의 `Directory.Build.props`에 스위치를 두어, `UseLocalDeskCal=true`면 패키지 대신 `..\M-DeskCal\src\*` 프로젝트를 직접 참조한다. 공통 코드를 고치면서 폰에서 바로 확인하고, 안정되면 패키지 버전을 올린다.

#### 두 프로젝트 사이의 약속 (계약)

| 약속 | 내용 | 관리 위치 |
|---|---|---|
| ① 동기화 폴더 형식 | 폴더 구조, 레코드별 JSON 필드, 정규화 규칙, 파일 이름 규칙, `format.json` 버전, 병합 규칙 | M-DeskCal `docs/SYNC_FORMAT.md` + 골든 픽스처(정답 파일 묶음) + 계약 테스트 |
| ② 공유 라이브러리 버전 | `DeskCal.Core` / `DeskCal.Data` / `DeskCal.Sync` 패키지 (M-DeskCal `Directory.Build.props`의 `Version`과 동일) | M-DeskCal이 배포, M-MobileCal이 참조 |
| ③ 호환 정책 | 필드 **추가**는 같은 형식 버전 안에서 허용(구버전은 모르는 필드를 `sync.extra.*`로 보존), 필드 의미 변경·삭제·폴더 구조 변경은 `format.json` 버전 올림(구버전은 동기화를 멈추고 업데이트 요청) | `SYNC_FORMAT.md` |

- **DB 스키마는 맞출 필요가 없다.** 각 기기의 SQLite 파일은 그 기기만 열기 때문이다. 기기 사이에서 맞아야 하는 것은 ① 동기화 형식뿐이다. 따라서 데스크톱과 모바일이 공유 라이브러리의 서로 다른 버전을 써도, 같은 형식 버전이면 함께 동작한다.

---

## 3. 동기화 한 라운드 — 모바일 프로토콜 상세

데스크톱 `GitCalendarSync.RunAsync`와 같은 흐름이고, git 명령 자리에 API 호출이 들어간다.

```
① GET  /repos/{o}/{r}                         (최초 1회) 기본 브랜치·비공개 여부
② GET  /repos/{o}/{r}/git/ref/heads/{branch}  If-None-Match: <지난 ETag>
     └ 304 이고 로컬 변경도 없으면 → 종료 (요청 1번, 304는 요청 한도에 거의 영향 없음)
③ GET  /git/commits/{headSha}                 → 루트 트리 SHA
④ GET  /git/trees/{rootTree}                  → my_calendar_sync 폴더의 트리 SHA
⑤ GET  /git/trees/{folderTree}?recursive=1    → 경로별 blob SHA 목록
⑥ 바뀐 파일만 GET /git/blobs/{sha}            (로컬 캐시: 경로 → blob SHA → 정규화 텍스트)
     └ 첫 동기화처럼 파일이 많으면 GET /zipball/{headSha} 한 번으로 일괄 수신
⑦ format.json 버전 확인 → CalendarSnapshot.ParseRemote → remote 사전
⑧ snapshot.Collect() + BaseStore.Load → GitMerge.Plan          ← 데스크톱과 같은 코드
⑨ 로컬 반영 전 DB 백업(최근 10개 유지) → snapshot.Apply
⑩ 원격에 쓸 것이 있으면
     POST /git/trees   { base_tree: rootTree,
                         tree: [ {path:"my_calendar_sync/items/abc.json", mode:"100644", type:"blob", content:"..."},
                                 {path:"my_calendar_sync/items/old.json", mode:"100644", type:"blob", sha:null} ] }  ← sha:null = 삭제
     POST /git/commits { message:"캘린더 동기화 (Galaxy S25): 올림 3, 지움 1", tree, parents:[headSha] }
     PATCH /git/refs/heads/{branch} { sha: newCommit, force:false }
       └ 422(fast-forward 아님) = 그 사이 PC가 먼저 올림 → ②부터 다시 (최대 3회)  ← 데스크톱의 "overtaken"과 동일
⑪ 성공하면 BaseStore.Save(합의 상태) · 마지막 동기화 시각·결과 기록 · 알림 재계획 · 위젯 갱신
```

- 요청 수: 변화 없음 1번, 변화 있을 때 대략 `5 + 바뀐 파일 수 + 3`. 인증된 요청 한도(시간당 5,000)에 비해 충분히 작다.
- 경로 규칙(`PathFor`), `format.json`·`README.md` 유지(`WriteHousekeeping`), 읽을 수 없는 파일 건너뛰기 등은 데스크톱 코드를 그대로 쓴다.
- 커밋 작성자는 토큰 주인(GitHub 계정), 메시지에 기기 이름을 넣어 데스크톱 커밋과 구분.

---

## 4. 코드 구조 변경 (데스크톱 포함)

### 4.1 리팩터링 (모바일 착수 전, 데스크톱 동작은 그대로) — ✅ M0 완료 (2026-12-02)

> **구현 결과**
> - `src/DeskCal.Sync/CalendarFolderSync.cs`: 전송과 무관한 병합 라운드 `CalendarFolderSync`, 전송 계약 `ICalendarFolderRemote`(`FetchAsync` / `PushAsync` → `Pushed`·`NothingToPush`·`Overtaken`), 폴더 규칙 `CalendarFolderLayout`(`PathFor`·`KindOfPath`·`format.json`·`README.md`), `BaseStore`, `GitException`·`GitSyncReport`(이동). 밀리면 최대 3회 재시도하고, 합의 상태(base)는 **올리기에 성공한 뒤에만** 저장.
> - `src/DeskCal.Sync.Git/` (신규 프로젝트): `GitCli`, `GitInstaller`, `GitCalendarSync`(작업 폴더 전송 `WorkTree`). 앱·테스트만 참조 → 모바일은 git 코드를 싣지 않음.
> - `StartupRegistration`은 **옮기지 않음**: 이미 `[SupportedOSPlatform("windows")]`가 붙어 있어 Android에서도 컴파일되고(호출만 안 하면 됨), App(WPF)으로 옮기면 net10.0 테스트 프로젝트가 시험할 수 없게 되기 때문.
> - 테스트: 메모리 저장소(`MemoryFolderRemote`)로 공통 라운드를 시험하는 16개 추가(두 기기 왕복·핑퐁 없음·밀림 후 재시도·3회 실패 시 base 미기록·읽을 수 없는 파일·새 형식 거부·범위 밖 파일 보존·경로 규칙) → 전체 1003개 통과. 기존 실제 git 저장소 통합 테스트도 그대로 통과.
> - M1의 `GitHubApiFolder`는 `ICalendarFolderRemote`만 구현하면 되고, `MemoryFolderRemote` 테스트가 그 계약의 기준이 된다.

계획 당시 내용:

1. **동기화 라운드를 전송 방식과 분리**: 지금 `GitCalendarSync.Merge`는 작업 폴더의 파일을 직접 읽고 쓴다. 이를
   - `CalendarSyncRound` (공통): remote 레코드 사전 + base → 병합 계획 → 로컬 반영 → "원격에 쓸 파일/지울 파일" 목록 반환
   - `IRemoteCalendarFolder` (전송): `ReadAsync()` / `CommitAsync(writes, deletes, message)`
   - 구현 ① `GitWorkTreeFolder`(현재 git CLI 방식) ② `GitHubApiFolder`(신규)
   로 나눈다.
2. **프로젝트 분리**
   - `DeskCal.Sync` → 공통(병합 라운드, BaseStore, GitHub API, CalDAV) — `net10.0`
   - `DeskCal.Sync.Git` (신규) → `GitCli`, `GitInstaller`, `GitWorkTreeFolder` — 데스크톱만 참조
3. `StartupRegistration.cs`를 `DeskCal.Data`에서 `DeskCal.App`으로 옮기기(레지스트리 의존 제거).
4. 기존 테스트(941개)가 그대로 통과하는지 확인.

### 4.2 두 저장소의 구성 (2.5절 결정 반영)

```
M-DeskCal/  (이 저장소 — 데스크톱 + 공유 라이브러리 + 동기화 형식의 주인)
├─ src/
│  ├─ DeskCal.Core        ─┐
│  ├─ DeskCal.Data         ├─ NuGet 패키지로 배포 (tools/pack-libs.ps1 → 로컬 피드 / GitHub Packages)
│  ├─ DeskCal.Sync        ─┘   (공통 병합 라운드 + GitHubApiFolder)
│  ├─ DeskCal.Ai               (2차: 빠른 입력 파서가 필요해질 때 패키지 추가)
│  ├─ DeskCal.Sync.Git         (데스크톱 전용 git CLI 전송)
│  ├─ DeskCal.App / DeskCal.Mcp
├─ tests/DeskCal.Tests         (+ 동기화 형식 계약 테스트, GitHubApiFolder 가짜 GitHub 서버 테스트)
│  └─ fixtures/sync-format-v1/ (골든 픽스처: 종류별 정답 레코드 파일)
└─ docs/SYNC_FORMAT.md         (동기화 형식 명세 — 두 앱의 약속)

M-MobileCal/  (새 저장소 — 비공개)
├─ M-MobileCal.slnx
├─ Directory.Build.props       (앱 버전, 참조할 DeskCal 패키지 버전, UseLocalDeskCal 스위치)
├─ nuget.config                (로컬 피드 D:\Dev\packages → 이후 GitHub Packages)
├─ src/MobileCal.App           (.NET MAUI, net10.0-android)
│  ├─ Pages/      월 달력 · 날짜 상세 · 일정 편집 · 디데이 · 메모 · 설정(동기화·업데이트)
│  ├─ Services/   SyncScheduler(WorkManager) · ReminderScheduler(AlarmManager) · SecureTokenStore · UpdateChecker
│  └─ Platforms/Android/  위젯(AppWidgetProvider + RemoteViews), BootReceiver, 알림 채널
├─ tests/MobileCal.Tests       (net10.0: 화면 로직·서비스 단위 테스트)
├─ tools/package-android.ps1   (APK + .sha256)
└─ docs/
```

- **GitHub API 전송(`GitHubApiFolder`)은 M-DeskCal의 `DeskCal.Sync`에 둔다.** 병합 코드 바로 옆에서 같은 계약 테스트(`MemoryFolderRemote`)로 검증할 수 있고, 나중에 데스크톱에도 "git 설치 없이 토큰으로 동기화" 옵션을 줄 수 있다. M-MobileCal은 이를 패키지로 받아 WorkManager에서 부르기만 한다.
- 패키지 이름·네임스페이스는 `DeskCal.*` 그대로 둔다(이름 변경은 비용만 크고 얻는 것이 없음).

### 4.3 데이터 형식 개선 (선택, 두 앱 동시 적용)

- `countdowns`, `item_series`, `timetable`에는 `updated_at`이 없어 Stamp가 0이다. 지금도 결과는 수렴하지만(마지막에 동기화한 기기 쪽이 남음) "나중에 고친 쪽이 이긴다"는 규칙이 적용되지 않는다. 폰과 PC를 번갈아 쓰면 체감될 수 있으므로 **스키마 v12에 `updated_at` 추가**를 권장.
- 새 필드는 기존 버전이 `sync.extra.*`로 보존하므로 깨지지 않지만, 처음 한 번 해당 파일 전체가 다시 써진다. 동기화 형식의 의미를 바꾸는 일이므로 **M-MobileCal 착수 전에(9장 D2) 끝내서** 형식을 일찍 고정한다.

---

## 5. 모바일 기능 범위

| 단계 | 기능 | 재사용 코드 |
|---|---|---|
| **MVP** | 월 달력(음력·공휴일·대체공휴일·절기·기념일 표시) | `Calendars/*`, `BoardLayout` 일부 |
| | 날짜별 할 일: 추가·수정·완료·색·반복·알림·삭제/복원 | `Repositories`, `ItemSeries`, `LineReconciler` |
| | 일정: 시간·종일·반복(RRULE+확장)·알림·이 날만 삭제 | `EventSeriesService`, `RecurrenceExpander` |
| | 디데이 목록 | `CountdownCalc` |
| | 동기화 설정(저장소 주소·토큰·폴더명 기본 `my_calendar_sync`)·상태·마지막 결과 | `GitSyncReport.Summary()` |
| | 알림(정시 알림) · 홈 화면 위젯(오늘 / 이번 주) | `ReminderPlanner` |
| **2차** | 메모, 시간표, 태그, 검색, 자연어 빠른 입력(규칙 기반 파서는 오프라인 동작), 생체 인증 잠금, 다크 모드 | `Search`, `Timetable`, `Tags`, `KoreanEventParser` |
| **제외** | 바탕화면 고정·표시 모드, MCP 서버, 로컬 LLM(Ollama), 인쇄·Excel, CalDAV(필요하면 이후) | — |

---

## 6. Android 플랫폼 세부 사항

| 주제 | 처리 |
|---|---|
| 정시 알림 | Android 14부터 `SCHEDULE_EXACT_ALARM`은 기본 거부. **캘린더 앱은 `USE_EXACT_ALARM`** 사용(설치 시 자동 허용). 직접 설치라 Play 용도 선언은 불필요하지만, 나중에 스토어에 올려도 그대로 통과하도록 캘린더 알림 용도로만 사용 |
| 앱 업데이트 설치 | `REQUEST_INSTALL_PACKAGES` 권한 — 사용자가 처음 한 번 "이 앱에서 설치 허용"을 켜야 함 (8.3) |
| 알림 권한 | Android 13+ `POST_NOTIFICATIONS` 런타임 권한 요청 |
| 알림 재등록 | 부팅(`BOOT_COMPLETED`), 시간·시간대 변경, 앱 업데이트, **동기화 후** — 다음 N개 알림을 `AlarmManager.setExactAndAllowWhileIdle`로 등록 |
| PC·폰 중복 알림 | `fired_at`은 기기별이라 양쪽에서 울림 → 기기별 설정 "이 기기에서 알림 받기"(기본 켬) 제공 |
| 시간대 | 일정 시각은 **현지 벽시계 문자열**로 저장됨(설계 문서 M5). 해외에서도 "오후 2시"로 보임 — 현재 동작과 동일하게 유지하고 문서화 |
| 저장 위치 | 앱 전용 저장소 `files/deskcal.db`, 동기화 작업 폴더·base 파일·백업도 앱 전용 저장소 |
| 백업 | `dataExtractionRules`로 토큰 제외. DB는 Google 백업 포함 여부를 설정에서 선택 |
| 백그라운드 | WorkManager(최소 15분, Doze 시 지연). 상단에 "마지막 동기화: n분 전" 표시 |
| 위젯 | MAUI에는 위젯 컴포넌트가 없어 `Platforms/Android`에 `AppWidgetProvider` + `RemoteViews`를 C#으로 작성 |
| 대상 SDK | **targetSdk 36 (Android 16)** 필수, minSdk 26(Android 8.0) 권장 |

---

## 7. 보안 체크리스트

- 토큰: 저장소 1개·Contents 권한만, Keystore 기반 저장, 로그·크래시 리포트·오류 메시지에서 제거
- 저장소 비공개 확인(공개면 동기화 차단)
- 휴대폰 분실 시: GitHub 설정에서 해당 토큰만 폐기하면 됨 → 설정 화면과 문서에 안내
- HTTPS만 허용(`network_security_config`로 평문 차단)
- 받은 파일은 `ParseRemote` 검증 후에만 반영(기존 동작), 경로는 `PathFor` 규칙만 허용(경로 조작 방지)
- 로컬 반영 전 DB 백업(데스크톱과 동일하게 최근 10개)
- 앱 업데이트 파일: 릴리스의 `.sha256`과 대조한 뒤에만 설치 화면을 띄움. Android도 설치 시 기존 앱과 **같은 서명 키인지** 확인하므로, 다른 키로 서명된 파일은 설치되지 않음

---

## 8. 배포 — 스토어 없이 직접 설치

본인·가족이 쓰는 앱이므로 **Play 스토어에 올리지 않고 APK 파일을 직접 설치**한다. 스토어 등록비, 비공개 테스트(12명·14일), 개인정보처리방침, 데이터 보안 양식, 권한 용도 신고, 심사가 모두 필요 없다.

### 8.1 빌드와 서명

| 항목 | 내용 |
|---|---|
| 형식 | 직접 설치용은 **APK**(AAB는 스토어 전용). MAUI 프로젝트에 `<AndroidPackageFormat>apk</AndroidPackageFormat>` |
| 빌드 | `dotnet publish src/DeskCal.Mobile -f net10.0-android -c Release` |
| 서명 키 | `keytool`로 만든 키 저장소(.keystore) 하나를 계속 사용. 업데이트는 **처음과 같은 키**로 서명해야만 설치됨 |
| 키 보관 | 키 파일·비밀번호는 **저장소에 올리지 않음**. 두 곳 이상에 백업(예: 외장 드라이브 + 비밀번호 관리자). 빌드 시 비밀번호는 환경 변수로 전달 |
| 키를 잃으면 | 앱을 지우고 새 키로 다시 설치해야 함. 데이터는 GitHub 저장소에 있으므로 다시 연결해 동기화하면 복구됨(마지막 동기화 이후 폰에서만 고친 것은 사라짐) |
| 버전 | M-MobileCal 자체 버전(데스크톱과 독립). 참조하는 DeskCal 패키지 버전은 설정 화면 "정보"에 함께 표시. Android `versionCode`는 계속 커져야 하므로 `주*10000 + 부*100 + 수` 등 규칙으로 계산 (예: 0.2.3 → 203) |
| 패키지 스크립트 | M-MobileCal의 `tools/package-android.ps1`: 빌드 → `M-MobileCal-<버전>.apk` + `.sha256` 생성 (데스크톱 `tools/package.ps1`과 같은 방식) |

### 8.2 처음 설치

| 방법 | 절차 | 용도 |
|---|---|---|
| **파일 전송** | APK를 구글 드라이브·USB·메신저로 폰에 보냄 → 파일 열기 → "이 출처의 앱 설치 허용"(파일을 연 앱에 1회) → 설치 | 가족 폰 등 일반 설치 |
| **adb** | 폰에서 개발자 옵션 → USB 디버깅 켜기 → PC에서 `adb install -r M-MobileCal-<버전>.apk` | 개발자 본인 폰 |
| **개발 중 실행** | Visual Studio 또는 `dotnet build -t:Run -f net10.0-android`로 연결된 폰에 바로 설치·실행 | 개발·디버깅 |

설치 시 걸릴 수 있는 것:
- **갤럭시 "자동 차단기"**(설정 → 보안 및 개인정보 보호): 켜져 있으면 스토어 밖 앱 설치가 막힘 → 설치할 때만 끄기
- **Play 프로텍트**: "알 수 없는 앱" 경고나 검사 화면이 나오면 "그래도 설치"

### 8.3 앱 안에서 업데이트 (GitHub Releases)

스토어가 자동 업데이트를 해 주지 않으므로, 앱이 직접 새 버전을 확인한다. 앱은 이미 GitHub에 접속하므로 같은 방식을 쓴다.

```
[배포] package-android.ps1 → gh release create v0.2.3 M-MobileCal-0.2.3.apk M-MobileCal-0.2.3.apk.sha256   (M-MobileCal 저장소)

[앱]   하루 1번(앱 실행 시) 또는 설정의 "업데이트 확인"
① GET /repos/{owner}/{app-repo}/releases/latest      (ETag로 304면 끝)
② 태그 버전 > 현재 버전이면 "새 버전 0.2.3 — 업데이트" 안내 (릴리스 노트 표시)
③ 사용자가 누르면 APK·.sha256 자산 다운로드 (Accept: application/octet-stream)
④ SHA-256 대조 → 일치할 때만 PackageInstaller 세션으로 설치 화면 띄움
   (처음 한 번 "이 앱에서 설치 허용" 안내 화면으로 이동)
⑤ 설치 후 앱 재시작 → DB 마이그레이션(Migrate)·다음 동기화 자동 진행
```

- **어느 저장소의 릴리스?** **M-MobileCal** 저장소의 Releases를 쓴다(APK만 올라오므로 단순). 비공개 저장소라면 동기화용 fine-grained 토큰의 저장소 범위에 **M-MobileCal을 추가(Contents: 읽기만)** 하면 같은 토큰으로 확인·다운로드 가능. 앱 저장소 주소는 설정에서 바꿀 수 있게 하고, 비워 두면 업데이트 확인을 끈다.
- **사전 배포 버전**(`-beta.N`)은 설정의 "베타 버전 받기"를 켠 경우에만 대상(`/releases` 목록에서 prerelease 포함 검색).
- 데스크톱은 M-DeskCal Releases, 모바일은 M-MobileCal Releases로 따로 배포한다. **동기화 형식 버전(`format.json`)이 올라가는 릴리스만 두 앱을 함께 배포**한다(2.5절 ③).
- 직접 만들기 전 임시 방법: GitHub 릴리스를 추적해 설치해 주는 오픈소스 앱 Obtainium 사용.

### 8.4 Android 개발자 인증 (2027년 대비)

Google은 **Android 개발자 인증**을 2026-09-30 브라질·인도네시아·싱가포르·태국에서 시행했고, **2027년 전 세계로 확대**할 예정이다. 한국에 적용되면 인증된 개발자와 연결되지 않은 앱은 일반 방식(파일 열기)으로 설치되지 않는다.

| 대응 | 내용 |
|---|---|
| **제한 배포 계정 등록**(권장) | 등록비 없음, 신분증 제출 없이 **기기 20대까지** 배포 가능 — 본인·가족용으로 충분. Android Developer Console에서 앱 패키지 이름(예: `com.mdeskcal.mobilecal`)과 서명 키를 등록 |
| adb 설치 | 인증 없이도 계속 가능(개발자 본인 폰) |
| 고급 설치 흐름 | 개발자 모드 → 재시작 → 24시간 대기 → 재인증 후 미인증 앱 설치 가능(불편해서 비권장) |

→ M6에서 패키지 이름을 확정하고, 한국 시행 일정이 발표되면 제한 배포 계정에 등록한다. **패키지 이름과 서명 키는 처음부터 바꾸지 않을 것을 전제로 정한다.**

### 8.5 (참고) 나중에 Play 스토어에 공개할 경우 — 2026-12 기준 요건

| 항목 | 내용 |
|---|---|
| 개발자 계정 | 1회 등록비 25달러, 본인 인증 |
| **비공개 테스트 의무** | 2023-11-13 이후 만든 **개인 계정**은 프로덕션 신청 전 **테스터 12명 이상이 14일 연속 참여한 비공개 테스트** 필요. 조직 계정(D-U-N-S 번호 필요)은 해당 없음 |
| 대상 API | 2026-08-31부터 신규 앱·업데이트 모두 **Android 16(API 36)** 이상 대상 |
| 형식 | AAB(App Bundle) + Play App Signing, 업로드 키 보관 |
| 개인정보처리방침 | 일정·메모 등 개인 데이터를 다루므로 URL 필수(GitHub Pages 등에 게시) |
| 데이터 보안 양식 | 개발자 서버로 수집하는 데이터 없음. 사용자가 지정한 GitHub 저장소로 일정 데이터가 전송됨을 정직하게 기재 |
| 계정 삭제 요건 | 앱이 **자체 계정을 만들지 않으므로 해당 없음**(나중에 계정 기능을 넣으면 앱 내 + 웹 삭제 경로 필요) |
| 권한 선언 | `USE_EXACT_ALARM` 용도(캘린더 알림) 선언 |
| 심사자 접근 | GitHub 연결 없이도 **로컬 모드로 모든 기능이 동작**하게 설계 → 심사용 계정 불필요 |
| 기타 | 콘텐츠 등급 설문, 타겟층, 스토어 등록정보(아이콘 512px, 그래픽 이미지, 스크린샷) |

- 중간 단계: 프로덕션 출시 없이 **내부 테스트 트랙**(최대 100명, 12명·14일 규칙 무관)으로도 Play를 통한 설치·자동 업데이트가 가능(등록비 25달러는 필요).
- 직접 설치하던 사용자가 Play 버전으로 넘어가려면 **서명 키가 같아야** 덮어 설치된다 → Play App Signing에 지금의 서명 키를 그대로 등록하는 방식을 택할 것. 그 경우 8.3의 앱 내 업데이트는 Play 빌드에서 끈다(Play 정책상 스토어 앱의 자체 업데이트 금지).

---

## 9. 단계별 일정 (1인 기준) — 두 저장소, 두 트랙

### 9.1 M-DeskCal 준비 작업 (D 트랙, 이 저장소)

| 단계 | 기간 | 산출물 | 완료 기준 |
|---|---|---|---|
| **D0. 동기화 분리** ✅ | (완료) | 병합 라운드/전송 분리, `DeskCal.Sync.Git` 분리 (4.1) | 테스트 1003개 통과 |
| **D1. 동기화 형식 명세·계약 테스트** ✅ | (2026-12-02) | `docs/SYNC_FORMAT.md`(폴더 구조, 종류별 필드, 정규화 규칙, 파일 이름, 병합·삭제 규칙, 호환 정책), `tests/fixtures/sync-format-v1/` 골든 픽스처, 계약 테스트(픽스처 → 읽기 → 다시 쓰기 = 원본 바이트, DB 왕복 후 동일) | 형식을 바꾸는 코드 변경이 있으면 계약 테스트가 실패함 |
| **D2. 수정 시각 보완 (스키마 v12)** ✅ | (2026-12-02) | `countdowns`·`item_series`·시간표에 `updated_at` → 동기화 레코드 `updatedAt`(Stamp) (4.3) | 두 기기에서 같은 디데이를 고치면 나중 것이 남음 (테스트) |
| **D3. GitHub API 전송** ✅ | (2026-12-02) | `DeskCal.Sync`에 `GitHubApiFolder`(3장: ETag, 바뀐 blob만 수신, 첫 수신 zipball, 트리·커밋·ref 갱신, 422 → `Overtaken`, 401·404·한도 오류 안내), 가짜 GitHub HTTP 서버 테스트, `MemoryFolderRemote`와 같은 계약 테스트 | **교차 시험**: 비공개 시험 저장소에서 git 전송(PC) ↔ API 전송(콘솔 도구로 폰 흉내)을 번갈아 돌려도 커밋 핑퐁 0, 양쪽 레코드 해시 일치 |
| **D4. 공유 라이브러리 패키지화** ✅ | (2026-12-02) | Core·Data·Sync에 패키지 정보(PackageId·설명), 앱·MCP·Sync.Git·테스트는 `IsPackable=false`, `tools/pack-libs.ps1` → 로컬 피드(`D:\Dev\packages`), 이후 태그 시 GitHub Packages 배포(선택) | 빈 net10.0 콘솔 프로젝트에서 패키지로 받아 DB 만들기·동기화 1회 성공 |
| **D5. 데스크톱 빠른 동기화** ✅ | (2026-12-02) | 편집 후 1~2분 지연 동기화(연속 편집은 묶음), 앱 시작 직후 1회 | 폰 ↔ PC 반영 지연이 대부분 수 분 이내 |

### 9.2 M-MobileCal (P 트랙, 새 저장소)

| 단계 | 기간 | 산출물 | 완료 기준 |
|---|---|---|---|
| **P0. 저장소·골격** | 0.5주 | 비공개 GitHub 저장소, MAUI 프로젝트(`net10.0-android`, targetSdk 36), `nuget.config`, `UseLocalDeskCal` 스위치, DB 생성·마이그레이션, 디버그용 "자체 점검" 화면(음력·절기·공휴일 표본을 데스크톱 테스트 값과 비교) | 실제 폰에서 점검 화면 전부 일치 |
| **P1. 동기화 연결** | 0.5~1주 | 동기화 설정(저장소 주소·토큰·폴더), `SecureStorage`, WorkManager 15분·앱 복귀·편집 후 동기화, 상태 표시 | 실제 저장소 내용이 폰 DB로 들어오고, 폰 편집이 PC에 반영 |
| **P2. 핵심 화면** | 2주 | 월 달력, 날짜 상세(할 일), 일정 편집기, 디데이 | 폰에서 편집 → PC 반영, 반대 방향도 |
| **P3. 알림·위젯** | 1주 | AlarmManager 알림, 부팅·시간 변경 재등록, "이 기기에서 알림 받기", 홈 위젯 | 재부팅 후 알림 유지, 위젯이 동기화 후 갱신 |
| **P4. 2차 기능** | 1~2주 | 메모·시간표·태그·검색·빠른 입력(`DeskCal.Ai` 패키지 추가)·생체 잠금 | 기능별 시험 |
| **P5. 배포·앱 내 업데이트** | 3~4일 | 서명 키 생성·백업, `tools/package-android.ps1`, M-MobileCal Releases, 앱 내 업데이트(8.3), 설치 안내 README | 실제 폰에서 0.x.0 → 0.x.1 업데이트가 앱 안에서 끝나고 데이터 유지 |

### 9.3 순서와 의존 관계

```
D1 형식 명세 ─┐
D2 수정 시각 ─┼─→ D3 GitHub API 전송 ─→ D4 패키지화 ─→ P1 동기화 연결 ─→ P2 ─→ P3 ─→ P4 ─→ P5
              │                                  ↑
              └── P0 골격(UseLocalDeskCal로 소스 직접 참조하면 D1과 동시에 시작 가능)
D5 데스크톱 빠른 동기화: 아무 때나 (P1 실사용 시험 전이면 좋음)
```

- **형식을 바꾸는 작업(D1·D2)을 모바일 동기화(P1)보다 먼저** 끝내 형식을 고정한다. 이후 형식 변경은 2.5절 ③ 호환 정책을 따른다.
- 진행 중 공통 코드(Core·Data·Sync)에 고칠 것이 생기면 **M-DeskCal에서 고치고 테스트한 뒤** 패키지 버전을 올려 M-MobileCal에서 받는다. M-MobileCal 안에서 공통 코드를 복사해 고치지 않는다.

---

## 10. 위험과 대응

| 위험 | 대응 |
|---|---|
| 직렬화 차이로 커밋 핑퐁 | 같은 코드 재사용 + M1 교차 시험을 CI 시험으로 고정 |
| 같은 항목을 두 기기에서 동시에 수정 | 나중 수정이 이김(기존 규칙). 기기 시계는 NTP라 대체로 정확. v12에서 Stamp 0 레코드 보완 |
| 동기화 지연(최대 ~30분) | 앱 복귀·편집 후 즉시 동기화, 데스크톱도 편집 후 빠른 동기화 추가 |
| PC와 폰이 동시에 push | 브랜치 이동이 fast-forward 전용(422) → 다시 받아 병합 후 재시도(데스크톱과 같은 방식) |
| 토큰 만료 | 만료일 저장·사전 안내, 401이면 동기화 중단하고 재입력 요청 |
| 요청 한도·네트워크 | 304 활용, 바뀐 파일만 수신, 지수 백오프 |
| 스키마 버전 차이 | `Migrate()`가 더 새 DB를 거부, `format.json` 버전 확인 → "앱을 업데이트하세요" 안내 |
| Doze로 주기 지연 | 정상 동작으로 간주, 마지막 동기화 시각 표시 |
| 두 저장소의 공통 코드가 갈라짐 | 공통 코드는 M-DeskCal에서만 수정, M-MobileCal은 패키지(또는 개발 중 소스 참조)로만 사용 |
| 패키지 버전 차이로 동작이 어긋남 | 기기 간 약속은 동기화 형식뿐(2.5절) — 형식 버전이 같으면 공존. 계약 테스트(D1)가 형식 변경을 잡아냄 |
| 서명 키 분실 | 두 곳 이상 백업. 잃으면 재설치 후 GitHub에서 재동기화(8.1) |
| 직접 설치가 막힘(자동 차단기·Play 프로텍트·개발자 인증) | 설치 안내 문서에 해제 방법 명시, 2027년 대비 제한 배포 계정 등록(8.4) |
| 업데이트를 안 해서 버전이 갈림 | 앱 내 업데이트 안내, 스키마가 더 새 DB·`format.json`이면 동기화를 멈추고 업데이트 요청 |

---

## 참고 자료

- Google Play 대상 API 요건: https://developer.android.com/google/play/requirements/target-sdk , https://support.google.com/googleplay/android-developer/answer/11926878
- 개인 계정 테스트 요건(12명·14일): https://support.google.com/googleplay/android-developer/answer/14151465
- 앱 계정 삭제 요건: https://support.google.com/googleplay/android-developer/answer/13327111
- 정확한 알람 권한 변경(Android 14): https://developer.android.com/about/versions/14/changes/schedule-exact-alarms
- Android 개발자 인증 일정: https://support.google.com/android-developer-console/answer/16561738 , https://android-developers.googleblog.com/2026/06/android-developer-verification.html , https://www.helpnetsecurity.com/2026/06/19/android-developer-verification-rollout-markets/
- GitHub Git 트리 API(`sha: null` 삭제, `base_tree`): https://docs.github.com/en/rest/git/trees
- GitHub REST API 모범 사례(조건부 요청·304): https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api
- .NET MAUI로 Android 위젯 만들기: https://devblogs.microsoft.com/dotnet/how-to-build-android-widgets-with-dotnet-maui/
