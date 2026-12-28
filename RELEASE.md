# 루미 릴리스 지침

공개 저장소에 코드를 올리고 릴리스(다른 PC 자동 업데이트용 ZIP)를 낼 때 따르는 순서임. 핵심은 **릴리스 ZIP 에 번역 기억(캐시)·개인 설정·개인정보(계정 이름, PC 경로, 이름)를 넣지 않는 것**임. 올린 것은 누구나 보고 받을 수 있고, 지워도 이미 받아 간 것은 되돌릴 수 없음.

## 1. 원칙

- 릴리스 ZIP 에는 번역 기억·개인 설정이 0개여야 함. 작업 PC 에서 쌓인 번역 기억(`translation-cache.tsv`)과 설정(`settings.txt`, API 키·토큰 암호문 포함)은 다른 PC 로 나가면 안 됨.
- 캐시 비우기는 **복사본(임시 폴더)에서만** 함. 작업 폴더(`Lumi-Overlay-v*.*.*`)의 파일은 지우거나 고치지 않음.
- 받는 PC 의 기존 번역 기억·설정·사용자 사전은 업데이트 때 그대로 유지됨(업데이트 스크립트의 유지 목록: `settings.txt`, `user-phrases.tsv`, `user-glossary.tsv`, `translation-cache.tsv`, `region-memory.tsv`).
- 코드·주석·문서·실행 파일에 계정 이름(Windows·GitHub), PC 경로(`C:\Users\이름\…`, 작업 폴더 경로), 사람 이름을 적지 않음. 예외는 공개 저장소 주소 하나뿐임(v6.1.0): 업데이트 주소와 안내 글에 `계정/저장소` 꼴 그대로만 적음. 계정 이름만 따로 적거나 다른 계정·다른 저장소를 적지 않음. README.md 에서는 되도록 상대 링크(`../../releases/latest`, `../../issues`)를 씀.
- 커밋에는 git 의 이름과 메일이 함께 공개됨. 이 저장소에는 본명이 아닌 이름과 GitHub 의 noreply 메일을 먼저 설정함.
- 이미 올라간 판 번호(태그)는 덮어쓰지 않음. 고칠 것이 생기면 판 번호를 올려 새로 냄.
- 강제 푸시(`git push --force`)는 하지 않음.

## 2. 묶음에서 빼는 것 (도구가 자동으로 비움)

| 구분 | 대상 |
|---|---|
| 번역 기억·영역 기억 | `translation-cache.tsv`, `region-memory.tsv` 와 그 `.tmp` |
| 개인 설정 | `settings.txt`, `settings.txt.tmp` |
| 임시·기록 파일 | `*.tmp`, `*.log`, `*.bak`, `error-log.txt`, `update-log.txt`, `.lumi-write-test-*` |
| 실행 중 생긴 폴더 | `__pycache__`, `source\rust-ocr\target`, `data-*`, `paddlex-venv` |
| 사용자 사전 견본(v6.0.4) | `user-phrases.tsv`, `user-glossary.tsv` |
| 저장소에만 두는 것(v6.1.0) | 맨 위의 `README.md`, `docs` 폴더 |

- `user-phrases.tsv`, `user-glossary.tsv` 는 설명(`#`) 줄만 있는 견본이어야 함. 개인 항목이 한 줄이라도 있으면 도구가 멈춤.
- 이 견본 두 개는 저장소에만 올리고 ZIP 에는 넣지 않음(v6.0.4). ZIP 을 루미 폴더에 직접 덮어쓰면 쓰던 사전이 견본으로 바뀌기 때문임. 파일이 없으면 루미가 켜질 때 만듦. 견본의 글을 바꾸면 `source\TextFilters.cs` 의 `EnsureUserFiles` 도 같게 고침.
- 반대로 `LICENSE.txt` 와 `licenses\NOTICE.txt` 는 ZIP 에 꼭 들어가야 함(v6.1.0). 작업 폴더에 없으면 도구가 멈춤. 함께 넣는 남의 프로그램이 바뀌면 `licenses` 의 글도 고침.

### 저장소에 올라가는 파일

| 구분 | 대상 |
|---|---|
| 도구가 작업 폴더에서 복사 | `source`, `dict`, `licenses`, `engine` 의 스크립트, `LICENSE.txt`, 사전(`*.tsv`), `사용법.md`, `설명서.md` |
| 저장소 폴더에서 직접 고침 | `README.md`, `docs`(그림), `RELEASE.md`, `publish-github-release.ps1`, `.gitignore` |

- 실행 파일·DLL·번역 모델은 저장소에 올리지 않고 릴리스 ZIP 에만 넣음(`.gitignore`).

### 개인정보 검사 (v5.3.47)

- 도구가 ZIP 안 모든 파일(실행 파일 속 글자 포함)과 커밋 메시지·릴리스 설명에서 아래 글자를 찾고, 한 곳이라도 있으면 ZIP 을 지우고 멈춤. 미리 보기(`-DryRun`)에서도 같은 검사를 함.
  - 이 PC 의 Windows 계정 이름, 사용자 폴더 이름, PC 이름
  - git 에 설정된 이름·메일, 저장소 주인(GitHub 계정) 이름. 저장소 주소(`origin`)에서 알아냄
  - 사용자 폴더 경로 꼴(`:\Users\`, `:/Users/`)
  - 저장소 폴더의 `release-private-words.txt` 에 적은 낱말(한 줄에 하나, `#` 줄은 설명). 이 파일은 git 에 올리지 않음. 영문·숫자로만 된 낱말은 4글자 이상, 한글이 든 낱말은 2글자 이상만 찾음
- 공개 저장소 주소는 예외임(v6.1.0). `origin` 과 똑같은 `계정/저장소` 꼴이면 통과하고(대소문자는 안 가림, `https://github.com/` 뒤에 있어도 됨), 계정 이름만 있거나 다른 저장소 이름이 붙으면 멈춤. 파일 이름에는 이 예외가 없음.
- 찾을 글자는 실행할 때 PC 에서 알아냄. 도구 안에는 이름을 적어 두지 않음.
- 저장소 폴더에서 커밋에 들어갈 파일도 같은 검사를 함(v6.0.4). README.md·docs·RELEASE.md 처럼 ZIP 에 없는 파일과 두고 잊은 메모가 검사 없이 올라가는 것을 막음. 미리 보기에서는 저장소의 모든 파일을(첫 커밋 전에도), 실제로 올릴 때는 커밋 직전에 한 번 더 봄. 걸리면 커밋하지 않고 멈춤.
- 글자 읽기 엔진(`engine\rust-ocr\lumi-ocr.exe`)은 `source\rust-ocr\build-ocr.ps1` 로 만듦. 만드는 PC 의 경로가 실행 파일에 남지 않게 바꿔 적고(`--remap-path-prefix`), 남았으면 멈춤. 새로 만든 뒤에는 옛 엔진과 같은 화면 그림을 읽혀 결과가 같은지 확인함.

## 3. 순서

1. 작업 폴더에서 `source\Program.cs` 의 `AssemblyVersion` 과 `source\SelfTest.cs` 의 판 번호 확인을 새 판으로 올림.
2. `source\Build.ps1` 로 빌드함.
3. 자체 점검 `Lumi.exe --self-test 보고서경로` 를 돌려 실패 0개를 확인함.
4. 사용법.md·설명서.md 에 바뀐 내용을 적음. 첫 화면 설명이 달라졌으면 저장소의 README.md 와 docs 그림도 고침.
5. 미리 보기를 실행함(GitHub 에 안 올림):

   ```powershell
   .\publish-github-release.ps1 -Version 6.1.0 -SourceAppDir "작업폴더\Lumi-Overlay-v6.1.0" -DryRun
   ```

   - "비움: …" 줄에서 빠진 캐시·개인 파일을 확인함.
   - "통과: … 캐시·개인 파일 0개" 와 "통과: 개인정보 검사" 가 나와야 함.
6. 릴리스 설명 파일(바뀐 내용, 확인 안 된 부분)을 만든 뒤 실제로 올림:

   ```powershell
   .\publish-github-release.ps1 -Version 6.1.0 -SourceAppDir "작업폴더\Lumi-Overlay-v6.1.0" -CommitMessage "v6.1.0: 한 일" -NotesFile notes.md
   ```

7. 로그인하지 않은 브라우저로 릴리스 화면을 열어 ZIP 이름·크기와 "Latest" 표시를 확인함.

## 4. 도구가 멈추는 경우

| 멈춘 이유 | 할 일 |
|---|---|
| git 저장소가 아니거나 `origin` 주소를 못 읽음 | `git init -b main`, `git remote add origin 주소` 로 맞춤 |
| `LICENSE.txt` 또는 `licenses\NOTICE.txt` 가 없음 | 작업 폴더에 넣은 뒤 다시 실행 |
| Lumi.exe 판 번호와 `-Version` 이 다름 | `AssemblyVersion` 확인 후 다시 빌드 |
| Lumi.exe 가 최신 코드보다 오래됨 | 다시 빌드 |
| 사용자 사전에 개인 항목이 있음 | 견본(설명 줄만)으로 바꿈 |
| 같은 이름 ZIP 또는 같은 릴리스가 이미 있음 | 판 번호를 올림(기존 것은 지우지 않음) |
| ZIP 에 캐시·개인 파일이 남음 | 빼는 목록(2절)에 추가한 뒤 다시 실행 |
| 개인정보가 들어 있음 | 표시된 파일에서 그 글자를 뺀 뒤 다시 빌드·실행. 저장소 주소라면 `origin` 과 똑같은지 봄. 실행 파일이면 경로를 바꿔 적어 다시 만듦 |
| `gh` 가 없거나 로그인이 안 됨 | `gh` 를 설치하거나 `gh auth login` 을 먼저 실행 |
| 커밋·푸시·릴리스 만들기 실패 | 원인을 고친 뒤 같은 명령을 다시 실행함(판 번호 그대로. 만들던 ZIP 은 도구가 지움). 강제 푸시 금지. 개인정보 때문에 파일을 고쳤다면 아직 올리지 않은 커밋을 먼저 되돌림(그대로 두면 고치기 전 내용이 커밋 기록에 남아 함께 올라감) |

## 5. 커밋 메시지

- 한 줄로 `v판번호: 한 일` 형식으로 씀. 예: `v6.1.0: 트레이 메뉴 번역 범위 빠른 전환`
- 작성 도구 이름이나 공동 작성자 줄은 넣지 않음.
- 커밋 메시지도 공개되므로 개인정보를 적지 않음.
