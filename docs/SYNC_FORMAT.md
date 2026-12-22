# M-DeskCal 동기화 폴더 형식 — v1

> 상태: **확정(v1)** · 2026-12-02 · 기준 구현: `src/DeskCal.Data/CalendarSnapshot.cs`, `src/DeskCal.Sync/CalendarFolderSync.cs`, `src/DeskCal.Core/GitMerge.cs`
> 정답 파일: `tests/DeskCal.Tests/fixtures/sync-format-v1/` · 계약 테스트: `tests/DeskCal.Tests/SyncFormatContractTests.cs`
>
> 같은 GitHub 저장소 폴더를 공유하는 모든 기기(데스크톱 M-DeskCal, Android M-MobileCal, 이후 버전)는 이 문서를 따른다.
> **이 문서와 정답 파일이 어긋나면 정답 파일이 맞다.** 구현을 바꿀 때는 세 가지(코드·정답 파일·이 문서)를 같은 커밋에서 갱신한다.

---

## 1. 왜 바이트 단위로 같아야 하는가

병합은 레코드 텍스트의 **SHA-256 해시**로 "바뀌었는가"를 판단한다(`GitMerge.Plan`). 같은 내용을 기기마다 다르게 쓰면(공백·필드 순서·이스케이프·숫자 표기 하나라도) 양쪽이 서로 "바뀌었다"고 보고 커밋을 끝없이 주고받는다. 그래서 모든 기기는 **같은 코드(`DeskCal.Data`)로** 레코드를 쓰고, 정답 파일로 그 결과를 고정한다.

---

## 2. 폴더 구조

저장소 안의 폴더 하나(기본 `my_calendar_sync`, 사용자가 바꿀 수 있음)만 쓴다. 저장소의 다른 파일은 건드리지 않는다.

```
my_calendar_sync/
├─ format.json          형식 버전
├─ README.md            사람용 안내 (내용 고정)
├─ items/<id>.json      날짜 칸의 할 일·주제 기록
├─ events/<id>.json     일정
├─ countdowns/<id>.json 디데이
├─ notes/<id>.json      메모
├─ series/<id>.json     할 일의 반복 규칙
├─ tags/<id>.json       주제(태그)
├─ timetable.json       시간표 (레코드 하나)
└─ holidays.json        휴일 보정 파일 (레코드 하나)
```

**메모 폴더 분리 (선택, 2026-12-22)**: 기기는 메모만 다른 폴더(예: `my_memo_sync`)로 동기화할 수 있다. 폴더 안의 구조·파일 형식·`format.json`·`README.md`는 위와 똑같고 형식 버전도 v1 그대로다. 기기가 폴더마다 다루는 종류(`FolderSyncOptions.Scope`)만 다르다.

| `Scope` | 다루는 레코드 |
|---|---|
| `Everything` (기본) | 전부 — 메모 폴더를 따로 두지 않은 기기 |
| `WithoutNotes` | `notes/`를 뺀 전부 — 일정 폴더 |
| `NotesOnly` | `notes/`만 — 메모 폴더 |

- 범위 밖의 파일은 읽지도, 쓰지도, 지우지도 않는다. 그래서 분리하기 전에 일정 폴더에 있던 `notes/`는 그대로 남는다.
- 메모 폴더 이름은 일정 폴더와 달라야 한다(대소문자만 다른 것도 같은 이름으로 봄, `CalendarFolderLayout.IsSeparateNotesFolder`).
- 메모를 분류하는 칸(요청 R-4의 `folder`)과는 관계없다. 여기서 폴더는 저장소 안의 동기화 폴더다.

| 규칙 | 내용 |
|---|---|
| 레코드 키 | `<종류>/<id>` (예: `items/todo-basic`), 단일 레코드는 `timetable`, `holidays` |
| 파일 이름 | id가 `^[A-Za-z0-9_-]{1,80}$`이면 `<id>.json`, 아니면 `x-` + SHA-256(id, UTF-8) 16진 소문자 앞 40자 + `.json` (`CalendarFolderLayout.PathFor`). 진짜 id는 파일 안의 `id` 필드 |
| 읽는 파일 | 종류 폴더 **바로 아래**의 `*.json`, 그리고 `timetable.json`·`holidays.json`. 하위 폴더·다른 이름의 파일은 무시하고 그대로 둔다(`CalendarFolderLayout.KindOfPath`) |
| 같은 키가 두 파일에 | 먼저 읽은 것만 쓰고 경고 |
| 읽을 수 없는 파일 | 경고를 남기고 그 레코드는 **양쪽 모두 건드리지 않는다**(지우지도, 덮어쓰지도 않음) |
| 지운 레코드 | 파일을 지운다 |
| 폴더 이름 | `/ \ : * ? " < > |` 금지, `.`·공백으로 시작하거나 `.`·공백으로 끝날 수 없음, 80자 이하 |

---

## 3. 텍스트 공통 규칙 (정규 형태)

| 항목 | 규칙 |
|---|---|
| 인코딩 | UTF-8, **BOM 없음** |
| 줄바꿈 | `\n`(LF)만. 파일은 `\n` 하나로 끝난다 |
| 들여쓰기 | 공백 2칸 (`Utf8JsonWriter`, `Indented = true`) |
| 빈 배열 | `[]` (한 줄) |
| 이스케이프 | `System.Text.Json`의 `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`: `"` → `\"`, `\` → `\\`, 제어 문자 → `\n`·`\t`·`\r`·`\b`·`\f`·`\u00XX`. 한글 등 BMP 문자와 `< > & ' +`는 **그대로**. **BMP 밖 문자(이모지 등)는 서로게이트 쌍 `🛒`** |
| 숫자 | 정수는 그대로, 실수(`metricValue`)는 .NET 왕복 표기(예: `2.5`) |
| 필드 순서 | 종류별로 고정(4장 표의 순서). 모르는 필드는 그 뒤에 이름 순(서수 비교) |
| `null`을 쓰는 필드 | 4장 표에서 "null 가능"인 필드는 값이 없을 때 `null`로 **쓴다**(생략하지 않음) |
| 생략하는 필드 | 4장 표에서 "없으면 생략"인 필드는 기본값일 때 **쓰지 않는다** |

### 3.1 읽기 (관대하게 읽고, 정규 형태로 다시 쓴다)

- 필드 순서·공백·줄바꿈(CRLF 포함)·`\uXXXX` 표기는 상관없다. 읽은 뒤 정규 형태로 다시 쓴 텍스트로 비교한다(`CalendarSnapshot.ParseRemote`).
- 필수 필드가 없거나 형식이 틀리면 **그 파일 전체를 거부**한다(4장 "필수").
- 선택 필드의 타입이 틀리면 기본값으로 읽는다(문자열 → null, 숫자 → 0, 불리언 → false).
- 날짜(`day`, `date`, `startDay`, `exceptions[]`)는 `yyyy-MM-dd`만 허용한다. `exceptions`의 틀린 날짜는 버린다.
- 손으로 쓴 변형 예: `fixtures/sync-format-v1/noncanonical/` (읽으면 정답 파일과 같은 텍스트가 된다)

### 3.2 모르는 필드 (앞으로의 호환)

- 이 버전이 모르는 최상위 필드는 **버리지 않는다.** 기기 DB의 `settings`에 `sync.extra.<키>`로 보관했다가, 그 레코드를 다시 쓸 때 알려진 필드 뒤에 이름 순으로 붙인다.
- 그 안의 객체는 키를 이름 순으로 정렬하고, 배열은 순서를 유지한다.
- 따라서 새 버전이 필드를 **추가**해도 옛 버전은 그 값을 지키며 함께 동작한다.

---

## 4. 레코드 종류별 필드

표의 순서가 곧 파일 안의 필드 순서다.

### 4.1 `items/<id>.json` — 날짜 칸의 할 일·주제 기록

| 필드 | 타입 | 규칙 |
|---|---|---|
| `id` | string | **필수**, 빈 문자열 불가 |
| `day` | string `yyyy-MM-dd` | **필수** |
| `content` | string | **필수** |
| `done` | bool | |
| `sort` | int | 같은 날 안의 순서 |
| `bgColor` | string \| null | null 가능, `#RRGGBB` |
| `textColor` | string \| null | null 가능 |
| `seriesId` | string \| null | null 가능, 반복 할 일이면 `series/<id>` |
| `countdownId` | string \| null | null 가능, 연결된 디데이 |
| `createdAt` | long | Unix ms |
| `updatedAt` | long | Unix ms — **병합 시각(Stamp)** |
| `reminders` | array | 항상 씀(빈 배열 가능), 4.8 |
| `tags` | string[] | 없으면 생략, `tags/<id>` 목록(순서 유지, 중복 제거) |
| `kind` | int | 0(할 일)이면 생략, 1 = 주제 기록 |
| `rating` | int | 없으면 생략 |
| `metricValue` | number | 없으면 생략, 유한한 값만 |
| `sourceEventId` | string | 없으면 생략 |

### 4.2 `events/<id>.json` — 일정

| 필드 | 타입 | 규칙 |
|---|---|---|
| `id` | string | **필수** |
| `title` | string | **필수** |
| `body` | string | 없으면 `""` |
| `start` | string | **필수**, 현지 벽시계 시각 `yyyy-MM-ddTHH:mm` 또는 종일이면 `yyyy-MM-dd` (시간대 변환 없음) |
| `end` | string \| null | null 가능, `start`와 같은 형식 |
| `allDay` | bool | |
| `tz` | string \| null | null 가능 (현재 쓰지 않음) |
| `rrule` | string \| null | null 가능, RFC 5545 부분집합: `FREQ=DAILY\|WEEKLY\|MONTHLY\|YEARLY`, `INTERVAL`, `BYDAY`(`MO,WE` 또는 월별 `2TU`·`-1FR`), `COUNT`, `UNTIL=yyyyMMdd` |
| `extRule` | string \| null | null 가능, 표준 밖 반복: `weekday`, `monthlast`, `season`, `legalworkday`, `lunaryear`, `ebbinghaus` (+ `;INTERVAL=`·`;COUNT=`·`;UNTIL=`). `rrule`과 `extRule` 중 하나만 쓴다 |
| `status` | int | 0 = 진행, 0 아님 = 완료 |
| `color` | string \| null | null 가능 |
| `countdownId` | string | 없으면 생략 |
| `createdAt` | long | |
| `updatedAt` | long | **병합 시각** |
| `exceptions` | string[] | 항상 씀, 반복에서 건너뛴 날, 중복 제거·오름차순 |
| `reminders` | array | 항상 씀, 4.8 |
| `tags` | string[] | 없으면 생략 |

### 4.3 `countdowns/<id>.json` — 디데이

| 필드 | 타입 | 규칙 |
|---|---|---|
| `id` | string | **필수** |
| `title` | string | **필수** |
| `date` | string `yyyy-MM-dd` | **필수** (`lunar`이면 음력 날짜) |
| `type` | int | 0 사용자, 1 생일, 2 기념일, 3 명절, 4 시험 |
| `showCard` | bool | |
| `showBottom` | bool | |
| `lunar` | bool | |
| `updatedAt` | long | **병합 시각**. 0(모름 — v12 이전에 만든 것)이면 **생략**. 실제 값이 바뀔 때만 움직인다 |

### 4.4 `notes/<id>.json` — 메모

| 필드 | 타입 | 규칙 |
|---|---|---|
| `id` | string | **필수** |
| `title` | string | 없으면 `""` |
| `content` | string | 없으면 `""` |
| `color` | string \| null | null 가능 |
| `status` | int | |
| `createdAt` | long | |
| `updatedAt` | long | **병합 시각**. 색·폴더·고정을 바꿀 때도 움직인다 |
| `folder` | string | 폴더 이름. 폴더가 없으면(null·`""`) **생략** |
| `pinned` | bool | 고정(데스크톱에서는 "달력에 표시"). `false`면 **생략** |

### 4.5 `series/<id>.json` — 할 일의 반복 규칙

| 필드 | 타입 | 규칙 |
|---|---|---|
| `id` | string | **필수** |
| `rrule` | string \| null | null 가능, 4.2와 같은 문법 |
| `extRule` | string \| null | null 가능 |
| `startDay` | string `yyyy-MM-dd` | **필수** |
| `remind` | string | 없으면 `""`. `분@HH:mm`을 `;`로 이음 (예: `10@07:00;0@09:00`) |
| `updatedAt` | long | **병합 시각**. 0이면 생략. 반복을 설정·변경할 때 움직이고, 앞날의 할 일을 더 만드는 것(기기별)으로는 움직이지 않는다 |

- 반복으로 만들어진 할 일 하나하나는 `items/`의 보통 레코드다(`seriesId`로 연결). 각 기기가 독자적으로 앞날의 할 일을 만들어도 **같은 id**가 나오도록 되어 있다(`ItemSeriesRepository`).
- 어디까지 만들었는지(`generated_until`)는 기기별이라 레코드에 없다. 다른 기기에서 받은 규칙은 함께 받은 마지막 할 일 다음부터 이어 만든다.

### 4.6 `tags/<id>.json` — 주제(태그)

| 필드 | 타입 | 규칙 |
|---|---|---|
| `id` | string | **필수** |
| `name` | string | **필수**, 태그 이름 규칙으로 정규화. 받은 이름이 이 기기의 다른 태그와 겹치면 이 기기에서만 `이름_<id 앞 4자>`로 저장 |
| `color` | string | 틀리면 `#4C8DFF` |
| `icon` | string \| null | null 가능 |
| `sort` | int | |
| `archived` | bool | |
| `private` | bool | |
| `goal` | string | 없으면 생략, 목표 설정 JSON을 **문자열로** 담음 |
| `journal` | string | 없으면 생략, 기록 설정 JSON 문자열 |
| `rules` | string | 없으면 생략, 자동 분류 규칙 JSON 문자열 |
| `updatedAt` | long | **병합 시각** |

### 4.7 `timetable.json` — 시간표 (단일 레코드)

```json
{
  "config": { "timetable.class_min": "45", "timetable.first_start": "09:00", "timetable.periods": "6" },
  "cells": [ { "dow": 1, "period": 1, "subject": "수학", "room": "301", "color": "#74C0FC" } ]
}
```

- `config`: 문자열 값만, 키는 `timetable.periods`·`first_start`·`class_min`·`break_min`·`lunch_after`·`lunch_min`·`weekend` 중에서만, 키 이름 순.
- `cells`: `dow`(0=일~6=토, 범위 밖이면 파일 거부)·`period`·`subject`(**필수**)·`room`(없으면 `""`)·`color`(null 가능). `period` 순, 같으면 `dow` 순.
- `updatedAt`(long, 맨 뒤): **병합 시각**, 0이면 생략. 기기 DB의 `settings`에 `timetable.updated_at`으로 보관한다(시간표 설정 키에는 포함되지 않음). 설정이나 칸이 실제로 바뀔 때만 움직인다.
- 시간표가 비어 있으면 파일이 없다.

### 4.8 `reminders` 배열 (items·events 공통)

```json
{ "offsetMinutes": 30, "time": "09:00", "sound": null }
```

- `offsetMinutes`(int, 0 이상만 쓴다 — 음수를 받으면 기기에는 0으로 저장되고 다음 동기화에서 0으로 다시 올라간다), `time`(`HH:mm` | null, 할 일은 그 날의 이 시각 기준), `sound`(string | null).
- 정렬: `offsetMinutes` **내림차순** → `time` → `sound` (서수 비교).
- 알림을 "이미 울렸는지"(`fired_at`)는 **기기별**이라 레코드에 없다. 다른 기기에서 받은 알림은 받은 시점 이후부터 울린다(받자마자 지난 알림이 몰려 울리지 않음).

### 4.9 `holidays.json` — 휴일 보정 (단일 레코드)

- JSON 파싱 없이 **텍스트 그대로** 동기화한다. 정규화는 CRLF → LF, 맨 앞 BOM 제거뿐(`CalendarSnapshot.NormalizeText`).
- 내용 형식(주석 `//` 허용): `{ "date": "2026-10-10", "name": "임시공휴일", "dayOff": true }`, `{ "date": "2026-06-03", "remove": true }` 의 배열 (`HolidayOverrideFile`).
- 각 기기에서는 앱 데이터 폴더의 `holidays.json`으로 저장된다. 병합 시각 없음(Stamp 0).

### 4.10 `format.json`, `README.md`

- `format.json`은 정확히 다음 텍스트다: `{\n  "format": "M-DeskCal-sync",\n  "version": 1\n}\n`. `version`이 이 프로그램이 아는 것보다 크면 **동기화 전체를 멈추고** 업데이트를 요청한다. 깨진 `format.json`은 다시 쓴다.
- `README.md`는 `CalendarFolderLayout.ReadmeText`와 같아야 하며, 다르면 다시 쓴다.
- 두 파일 모두 **줄 끝(CRLF·CR·LF)만 다른 것은 같은 것으로 보고** 다시 쓰지 않는다. 새로 쓸 때는 LF.

---

## 5. 병합 규칙 (`GitMerge.Plan`)

각 기기는 "지난 동기화에서 양쪽이 합의한 레코드별 해시"(base)를 **기기별 파일**로 보관한다(저장소 주소·브랜치·폴더가 바뀌면 첫 동기화로 취급). 레코드마다:

| 경우 | 결과 |
|---|---|
| 양쪽 해시가 같음 | 그대로 |
| 이 기기 = base (여기서 안 바뀜) | 저장소 것을 받음 (저장소에서 지워졌으면 여기서도 지움) |
| 저장소 = base (저기서 안 바뀜) | 이 기기 것을 올림 (여기서 지웠으면 저장소에서도 지움) |
| 양쪽 다 바뀜 | **`updatedAt`(Stamp)이 큰 쪽**. 같거나 모르면(0) **이 기기 쪽**. base가 있었으면 충돌 1건으로 셈 |
| 한쪽은 지우고 한쪽은 고침 | **고친 쪽을 살린다.** 단, 여기서 지운 시각이 저장소 쪽 수정 시각보다 늦으면 지운다 |
| 첫 동기화(base 없음) | 합집합 |

- **지운 시각**: 할 일·일정·메모·태그는 소프트 삭제되어 `updated_at`에 지운 시각이 남는다. 디데이·반복 규칙은 행을 지우므로 지운 시각을 모른다.
- **base는 그 기록을 만든 DB에만 유효하다.** 합의 상태가 바뀔 때마다 새 값을 DB 설정 `foldersync.base_id`와 base 파일의 `calendar`에 함께 적는다. 둘이 다르면(옛 사본·복원한 백업·새 DB) base를 버리고 첫 동기화로 합친다 — 그 DB에 없는 것을 "지움"으로 보지 않는다. `calendar`가 없는 옛 base 파일은 그대로 믿고 다음 저장 때 붙인다.
- **폴더마다 base를 따로 둔다.** `NotesOnly` 라운드는 자기 base 파일과 DB 설정 `foldersync.base_id.notes`를 쓴다. 범위에서 빠진 레코드는 base에서도 빼고, 메모 폴더 설정을 비우면 데스크톱은 메모 base 파일을 지운다(`GitSyncOptions.Rounds`). 따라서 메모 폴더를 처음 지정하거나, 바꾸거나, 비우거나, 다시 지정하는 것은 모두 메모의 첫 동기화(합집합)이며 폴더에 없는 메모를 "지움"으로 보지 않는다.
- **위험한 라운드는 묻는다** (`FolderSyncOptions.AskBeforeRisk`, 데스크톱은 켬): 위의 DB 불일치이거나, 한쪽에서 지우는 레코드가 10개 이상이면서 전체의 4분의 1 이상이면 아무것도 바꾸지 않고 `GitException.NeedsConfirmation`으로 멈춘다. 사용자가 동의하면 `Confirmed`로 다시 돌린다. 메모 폴더를 따로 두면 폴더마다 따로 세고 따로 묻는다.
- 병합 중에 사용자가 고친 레코드는 이번 반영에서 빼고 다음 동기화로 미룬다(base도 옛 값 유지).
- 받은 내용으로 덮어쓰기 전, 바뀌는 할 일·일정·메모의 옛 내용은 기록(history)에 남는다. 이 기기에 반영하기 전 DB를 백업한다(최근 10개).

---

## 6. 저장소에 올리는 방법 (전송 계약)

전송 방식은 `ICalendarFolderRemote`만 구현한다: 데스크톱은 git 프로그램(`DeskCal.Sync.Git`의 `GitCalendarSync`), 폰·git 없는 PC는 GitHub REST API(`DeskCal.Sync`의 `GitHubApiFolder` — 트리 생성 → 커밋 → `force:false` 브랜치 이동, 422면 `Overtaken`). 두 방식은 같은 저장소에서 섞어 써도 된다(교차 시험: `GitHubApiFolderTests`).

| 규칙 | 내용 |
|---|---|
| 브랜치 | 저장소의 기본 브랜치 (빈 저장소면 `main`으로 시작) |
| 한 라운드 | 폴더 읽기 → 병합 → 이 기기 반영 → 바뀐 파일을 **커밋 하나**로 올림 |
| 올리기 | 읽은 커밋 바로 위에만 올린다(fast-forward). 그 사이 다른 기기가 올렸으면 `Overtaken` → 처음부터 다시, 최대 3회 |
| 합의 상태 저장 | 올리기에 **성공한 뒤에만** base를 저장 (바뀐 게 없으면 바로 저장) |
| 커밋 메시지 | `캘린더 동기화 (<기기 이름>): 올림 <n>, 지움 <m>` |
| 커밋 범위 | 동기화 폴더 안의 파일만. 저장소의 다른 파일은 그대로 |
| 빈 커밋 | 만들지 않는다 |

---

## 7. 호환 정책과 버전

| 변경 | 처리 |
|---|---|
| 레코드에 **새 필드 추가** (옛 버전이 몰라도 되는 것) | `format.json` 버전 유지. 옛 버전은 3.2에 따라 보존 |
| 필드 의미 변경, 필드 삭제, 파일 이름·폴더 구조 변경, 정규화 규칙 변경 | `format.json`의 `version`을 올림 → 옛 버전은 동기화를 멈추고 업데이트 요청 |
| 정답 파일 | 형식 버전마다 폴더(`sync-format-v1/`, `v2/` …). 같은 버전 안의 필드 추가는 그 폴더를 갱신 |

**적용된 변경 (2026-12-02, DB 스키마 v12, 형식 v1 유지)**: `countdowns`·`series`·`timetable`에 `updatedAt` 추가. 기존 행은 0(모름)으로 시작하고 0이면 필드를 쓰지 않으므로, **업그레이드만으로는 저장소 파일이 바뀌지 않는다.** 옛 버전은 이 필드를 모르는 필드로 보존한다.

**적용된 변경 (2026-12-22, DB 스키마 v13, 형식 v1 유지)**: `notes`에 `folder`·`pinned` 추가. 기본값이면 쓰지 않으므로 기존 파일은 바뀌지 않는다. v12 기기가 모르는 필드로 보관하던 값(`sync.extra.notes/<id>`)은 **v13 이행 단계에서 새 열로 옮긴다** — 옮기지 않으면 기기가 값을 지운 것으로 보여 두 필드가 빠진 파일을 올리게 된다. 앞으로 필드를 추가할 때도 같은 이행이 필요하다.

---

## 8. 정답 파일과 계약 테스트

| 파일 | 내용 |
|---|---|
| `fixtures/sync-format-v1/my_calendar_sync/` | 모든 종류 + 까다로운 사례(파일 이름으로 못 쓰는 id, 새 버전 필드, 주제 기록, 따옴표·줄바꿈·탭, 이모지, 음력 반복, 종일 여러 날, 시간표 정렬) |
| `fixtures/sync-format-v1/additional/` | 나중에 추가된 필드의 사례(메모 `folder`·`pinned`). 모바일 테스트가 `my_calendar_sync/`의 레코드 수를 세므로 따로 둔다 |
| `fixtures/sync-format-v1/noncanonical/` | 손으로 쓴 변형(필드 순서·CRLF·`\u` 표기·중복·생략) → 읽으면 정답과 같아야 함 |

계약 테스트(`SyncFormatContractTests`)가 확인하는 것:

1. 정답 파일은 BOM 없는 UTF-8, LF만, `\n`으로 끝남 (git이 줄바꿈을 바꾸지 않도록 `.gitattributes`에서 `-text`)
2. 각 레코드를 읽어 다시 쓰면 **원본과 바이트 단위로 같음**, 파일 위치도 `PathFor`와 같음
3. `format.json`·`README.md`가 상수와 같음
4. 모든 종류와 까다로운 사례가 들어 있음
5. 빈 DB에 반영한 뒤 다시 모으면 텍스트·해시가 같음
6. 손으로 쓴 변형을 읽으면 정답과 같음
7. 정답과 똑같은 데이터를 가진 기기가 동기화하면 받을 것도 올릴 것도 없음

**의도적으로 형식을 바꿀 때**: 코드를 고친 뒤 정답 파일을 다시 만든다 → diff를 검토 → 이 문서와 `docs/MOBILECAL_LINK.md` 5장을 갱신.

```powershell
$env:DESKCAL_REGEN_SYNC_FIXTURES = "1"; dotnet test tests/DeskCal.Tests --filter "FullyQualifiedName~SyncFormatContractTests.Regenerate"; Remove-Item Env:DESKCAL_REGEN_SYNC_FIXTURES
```

**모바일(M-MobileCal)에서의 사용**: 같은 `DeskCal.Data`를 쓰므로 정규 형태는 코드 수준에서 같다. 다만 Android 런타임에서도 같은 결과가 나오는지 확인하려고, 앱의 자체 점검 화면이 이 정답 파일로 2·5번을 기기에서 다시 실행한다.
