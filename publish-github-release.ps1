# 루미 릴리스 올리기 도구 (지침: RELEASE.md)
# 하는 일: 점검 → 캐시·개인 파일을 비운 ZIP 만들기 → ZIP 내용 검사(캐시·개인 파일, 개인정보) → 코드를 저장소로 복사 → 커밋·푸시 → GitHub 릴리스
# 원본 작업 폴더(-SourceAppDir)의 파일은 고치거나 지우지 않는다. 캐시 비우기는 복사본(임시 폴더)에서만 한다.
#
# 쓰는 법
#   미리 보기(ZIP 만들고 검사만, GitHub 에 안 올림):
#     .\publish-github-release.ps1 -Version 5.3.36 -SourceAppDir "D:\...\Lumi-Overlay-v5.3.36" -DryRun
#   실제 올리기:
#     .\publish-github-release.ps1 -Version 5.3.36 -SourceAppDir "D:\...\Lumi-Overlay-v5.3.36" -CommitMessage "v5.3.36: 한 일" -NotesFile notes.md
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$SourceAppDir,
    [string]$CommitMessage = "",
    [string]$NotesFile = "",
    [string]$ZipDir = "",
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoDir = $PSScriptRoot
$tag = if ($Version.StartsWith('v')) { $Version } else { "v$Version" }
$verNum = $tag.TrimStart('v')
if (-not $ZipDir) { $ZipDir = Split-Path -Parent $repoDir }
$ZipDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ZipDir)
$zipPath = Join-Path $ZipDir "Lumi-Overlay-$tag.zip"
# 릴리스 설명 파일은 지금 있는 폴더 기준으로 읽어 둔다. 뒤에서 저장소 폴더로 옮겨 가므로, 상대 경로를 그대로 두면 못 찾고 기본 설명으로 올라갔다(v6.0.4)
if ($NotesFile) {
    $NotesFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($NotesFile)
    if (-not [IO.File]::Exists($NotesFile)) { Write-Host "[멈춤] 릴리스 설명 파일이 없음: $NotesFile" -ForegroundColor Red; exit 1 }
}

# 묶음에 절대 들어가면 안 되는 캐시·개인 파일 (앱 폴더 기준 경로 또는 이름 규칙)
$cacheFiles = @('settings.txt', 'settings.txt.tmp', 'translation-cache.tsv', 'translation-cache.tsv.tmp', 'region-memory.tsv', 'region-memory.tsv.tmp')
$cacheNamePatterns = @('*.tmp', '*.log', '*.bak', 'error-log.txt', 'update-log.txt', '.lumi-write-test-*')
# 사용자 사전 견본. 저장소에는 올리지만 ZIP 에는 넣지 않는다(v6.0.4): ZIP 을 루미 폴더에 직접 덮어쓰면 쓰던 사전이 견본으로 바뀐다. 없으면 루미가 만든다
$sampleFiles = @('user-phrases.tsv', 'user-glossary.tsv')
$cacheDirNames = @('__pycache__', 'target', 'data-*', 'paddlex-venv')
# 저장소에만 두는 소개 글과 그림. 작업 폴더 맨 위에 있어도 ZIP 에는 넣지 않는다(v6.1.0)
$repoOnlyItems = @('README.md', 'docs')
# 라이선스 글. 작업 폴더에 없으면 멈춘다. ZIP 에 반드시 들어가야 한다(v6.1.0)
$licenseFiles = @('LICENSE.txt', 'licenses\NOTICE.txt')

function Fail([string]$msg) { Write-Host "[멈춤] $msg" -ForegroundColor Red; exit 1 }

# 이 도구가 놓인 저장소의 GitHub 주소(origin)를 계정과 저장소 이름으로 나눈다. 못 읽으면 $null
function Get-OriginAddress {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $url = (& git -C $repoDir remote get-url origin 2>$null)
    $ErrorActionPreference = $old
    if ("$url".Trim() -match 'github\.com[:/]+([^/\s]+)/([^/\s]+?)(?:\.git)?/?$') { return [pscustomobject]@{ Owner = $Matches[1]; Repo = $Matches[2]; Full = $Matches[1] + '/' + $Matches[2] } }
    return $null
}

# 앱 폴더 기준 경로가 위의 캐시·개인 파일 규칙에 걸리는가. ZIP 과 저장소 복사가 같은 규칙을 쓴다(v6.0.4)
function Test-Excluded([string]$rel) {
    $n = $rel.Replace('/', '\')
    if ($cacheFiles -contains $n) { return $true }
    $parts = @($n -split '\\')
    foreach ($pat in $cacheNamePatterns) { if ($parts[-1] -like $pat) { return $true } }
    for ($i = 0; $i -lt $parts.Count - 1; $i++) { foreach ($dn in $cacheDirNames) { if ($parts[$i] -like $dn) { return $true } } }
    return $false
}

Write-Host "[1/6] 점검" -ForegroundColor Cyan
# 저장소가 아니거나 주소를 모르면 올릴 파일과 계정 이름을 검사할 수 없으므로, 미리 보기에서도 멈춘다(v6.1.0)
if (-not (Test-Path -LiteralPath (Join-Path $repoDir '.git'))) { Fail "이 도구가 있는 폴더가 git 저장소가 아님: $repoDir (git init -b main 먼저)" }
$origin = Get-OriginAddress
if (-not $origin) { Fail "저장소 주소(origin)를 읽지 못함. git remote -v 로 GitHub 주소를 확인." }
$exe = Join-Path $SourceAppDir 'Lumi.exe'
if (-not (Test-Path $exe)) { Fail "Lumi.exe 가 없음: $SourceAppDir" }
$exeVer = [Reflection.AssemblyName]::GetAssemblyName($exe).Version
foreach ($lf in $licenseFiles) { if (-not (Test-Path -LiteralPath (Join-Path $SourceAppDir $lf) -PathType Leaf)) { Fail "작업 폴더에 라이선스 파일이 없음: $lf (넣은 뒤 다시 실행)" } }
if ($exeVer.ToString(3) -ne $verNum) { Fail "Lumi.exe 판 번호($($exeVer.ToString(3)))와 -Version($verNum)이 다름. source\Program.cs 의 AssemblyVersion 을 확인하고 다시 빌드." }
$newestCs = Get-ChildItem (Join-Path $SourceAppDir 'source') -Filter *.cs | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($newestCs -and $newestCs.LastWriteTime -gt (Get-Item $exe).LastWriteTime.AddSeconds(2)) { Fail "Lumi.exe 가 최신 코드($($newestCs.Name))보다 오래됨. 다시 빌드." }
foreach ($u in $sampleFiles) {
    $uf = Join-Path $SourceAppDir $u
    if (Test-Path $uf) {
        $real = @(Get-Content $uf -Encoding UTF8 | Where-Object { $_.Trim() -and -not $_.TrimStart().StartsWith('#') })
        if ($real.Count -gt 0) { Fail "$u 에 개인 항목 $($real.Count)줄이 있음. 설명(#) 줄만 남긴 견본으로 바꾼 뒤 다시 실행." }
    }
}
if (-not $DryRun) {
    if (Test-Path $zipPath) { Fail "같은 이름 ZIP 이 이미 있음: $zipPath (지우지 않음. 판 번호를 올리거나 직접 확인)" }
    # git·gh 는 정상 안내도 오류 통로(stderr)로 내보내므로, 이 구간은 멈추지 않게 하고 끝 번호(LASTEXITCODE)로 판단한다
    $ErrorActionPreference = 'Continue'
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { Fail "gh(GitHub 명령 도구)가 없음. 설치한 뒤 다시 실행." }
    $null = & gh auth status --hostname github.com 2>&1
    if ($LASTEXITCODE -ne 0) { Fail "gh 로그인이 안 됨. gh auth login 을 먼저 실행." }
    $null = & gh release view $tag --repo $origin.Full 2>&1
    $releaseExists = ($LASTEXITCODE -eq 0)
    $ErrorActionPreference = 'Stop'
    if ($releaseExists) { Fail "GitHub 에 $tag 릴리스가 이미 있음 (덮어쓰지 않음)" }
    if (-not $CommitMessage) { Fail "-CommitMessage 필요 (예: `"v$verNum`: 한 일`")" }
}
Write-Host "  판 $verNum, Lumi.exe 최신, 사용자 사전 견본 상태 확인"

Write-Host "[2/6] 캐시·개인 파일을 비운 복사본 만들기 (원본 폴더는 그대로)" -ForegroundColor Cyan
$stage = Join-Path $env:TEMP ("LumiPkg_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $stage | Out-Null
try {
    Copy-Item -Recurse -Force (Join-Path $SourceAppDir '*') $stage
    $removed = New-Object System.Collections.Generic.List[string]
    foreach ($f in $cacheFiles + $sampleFiles) {
        $p = Join-Path $stage $f
        if (Test-Path $p) { $removed.Add($f + " (" + (Get-Item $p).Length + " 바이트)"); Remove-Item -Force $p }
    }
    foreach ($pat in $cacheNamePatterns) {
        Get-ChildItem $stage -Recurse -Force -File -Filter $pat -ErrorAction SilentlyContinue | ForEach-Object { $removed.Add($_.FullName.Substring($stage.Length + 1)); Remove-Item -Force $_.FullName }
    }
    foreach ($dn in $cacheDirNames) {
        Get-ChildItem $stage -Recurse -Force -Directory -Filter $dn -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
            if (Test-Path $_.FullName) { $removed.Add($_.FullName.Substring($stage.Length + 1) + "\"); Remove-Item -Recurse -Force $_.FullName }
        }
    }
    foreach ($r in $repoOnlyItems) {
        $p = Join-Path $stage $r
        if (Test-Path $p) { $removed.Add("$r (저장소에만 둠)"); Remove-Item -Recurse -Force $p }
    }
    if ($removed.Count -gt 0) { $removed | ForEach-Object { Write-Host "  비움: $_" } } else { Write-Host "  비울 것 없음" }

    Write-Host "[3/6] ZIP 만들기: $zipPath" -ForegroundColor Cyan
    $target = if ($DryRun) { Join-Path $env:TEMP ("Lumi-Overlay-$tag-미리보기-" + [Guid]::NewGuid().ToString('N').Substring(0, 6) + ".zip") } else { $zipPath }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $target, [System.IO.Compression.CompressionLevel]::Optimal, $false)
}
finally {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $stage
}

Write-Host "[4/6] ZIP 내용 검사 (캐시·개인 파일이 남았으면 멈춤)" -ForegroundColor Cyan
$z = [System.IO.Compression.ZipFile]::OpenRead($target)
try {
    $bad = @($z.Entries | Where-Object {
        $n = $_.FullName.Replace('/', '\')
        $leaf = Split-Path $n -Leaf
        (($cacheFiles + $sampleFiles) -contains $n) -or ($n -match '(^|\\)(__pycache__|data-[^\\]*|paddlex-venv)\\') -or ($n -match '^source\\rust-ocr\\target\\') -or
        ($leaf -like '*.tmp') -or ($leaf -like '*.log') -or ($leaf -like '*.bak') -or ($repoOnlyItems -contains ($n -split '\\')[0])
    } | ForEach-Object { $_.FullName })
    $zipNames = @($z.Entries | ForEach-Object { $_.FullName.Replace('/', '\') })
    $noLicense = @($licenseFiles | Where-Object { $zipNames -notcontains $_ })
    $hasExe = @($z.Entries | Where-Object { $_.FullName -eq 'Lumi.exe' }).Count -eq 1
    $count = $z.Entries.Count
}
finally { $z.Dispose() }
if ($bad.Count -gt 0) { Remove-Item -Force $target; Fail ("ZIP 에 캐시·개인 파일이 남음: " + ($bad -join ', ')) }
if (-not $hasExe) { Remove-Item -Force $target; Fail "ZIP 맨 위에 Lumi.exe 가 없음" }
if ($noLicense.Count -gt 0) { Remove-Item -Force $target; Fail ("ZIP 에 라이선스 파일이 없음: " + ($noLicense -join ', ')) }
Write-Host ("  통과: 파일 {0}개, 크기 {1:N1}MB, 캐시·개인 파일 0개" -f $count, ((Get-Item $target).Length / 1MB))

# 개인정보 검사 (v5.3.47): 이 PC 의 계정 이름·사용자 폴더 경로·PC 이름·git 이름과 메일·저장소 주인 이름이
# ZIP 안 어느 파일에든(실행 파일 속 포함) 들어 있으면 멈춘다.
# 찾을 글자는 실행할 때 이 PC 에서 알아낸다. 도구 안에는 이름을 적어 두지 않는다.
# 공개 주소(origin 의 계정/저장소)만은 정확히 그 꼴일 때 허용한다(v6.1.0). 계정 이름만 있거나 다른 저장소 이름이 붙으면 멈춘다.
# 더 찾을 낱말은 저장소 폴더의 release-private-words.txt 에 한 줄에 하나씩 적는다(이 파일은 git 에 올리지 않음).
function Get-PrivateWords {
    $w = New-Object System.Collections.Generic.List[string]
    foreach ($v in @($env:USERNAME, (Split-Path $env:USERPROFILE -Leaf), $env:COMPUTERNAME)) { if ($v) { $w.Add($v) } }
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
        foreach ($scope in @('', '--global')) {
            $a = @('-C', $repoDir, 'config'); if ($scope) { $a += $scope }
            $gn = (& git @a user.name 2>$null); if ($gn) { $w.Add(("$gn").Trim()) }
            $ge = (& git @a user.email 2>$null); if ($ge) { $w.Add(("$ge").Trim()); $w.Add(((("$ge").Trim()) -split '@')[0]) }
        }
        $w.Add($origin.Owner)
    } catch {}
    $ErrorActionPreference = $old
    $extra = Join-Path $repoDir 'release-private-words.txt'
    if (Test-Path $extra) { Get-Content $extra -Encoding UTF8 | ForEach-Object { $t = $_.Trim(); if ($t -and -not $t.StartsWith('#')) { $w.Add($t) } } }
    $w.Add(':\Users\'); $w.Add(':/Users/')
    # 영문·숫자는 4글자부터(짧은 글자는 아무 데나 걸림), 한글 같은 글자는 2글자부터 찾는다
    @($w | Where-Object { $_ -and ($_.Length -ge 4 -or ($_.Length -ge 2 -and $_ -match '[^\x00-\x7f]')) } | Sort-Object -Unique)
}
# 공개 주소(계정/저장소)를 같은 길이의 빈 글자로 가린다. 앞뒤에 이름 글자가 더 붙으면(다른 계정·다른 저장소) 가리지 않는다. 끝의 .git 은 같은 주소로 본다.
# $text 는 바이트를 한 글자씩 옮긴 것이다. UTF-8 꼴과 UTF-16 꼴(글자마다 뒤에 0)을 따로 본다
function Hide-PublicAddress([string]$text) {
    foreach ($zero in '', '\x00') {
        $literal = if ($zero) { ($origin.Full.ToCharArray() | ForEach-Object { "$_`0" }) -join '' } else { $origin.Full }
        if ($text.IndexOf($literal, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
        $c = "[A-Za-z0-9_-]$zero"; $dot = "\.$zero"
        $git = "${dot}g${zero}i${zero}t${zero}(?!$c|$dot$c)"
        $body = ($origin.Full.ToCharArray() | ForEach-Object { [regex]::Escape([string]$_) + $zero }) -join ''
        $text = [regex]::Replace($text, "(?<!$c|$dot)$body(?=$git|(?!$c|$dot$c))", ("`0" * $literal.Length), 'IgnoreCase, CultureInvariant')
    }
    $text
}
# 한 바이트 글자·UTF-8·두 바이트 글자(UTF-16) 어느 꼴로 들어 있어도 찾는다. 파일 이름을 볼 때는 -AllowAddress 를 쓰지 않는다
function Find-PrivateWords([byte[]]$bytes, [string[]]$words, [switch]$AllowAddress) {
    $latin = [Text.Encoding]::GetEncoding(28591)
    $text = $latin.GetString($bytes)
    if ($AllowAddress) { $text = Hide-PublicAddress $text }
    $hit = New-Object System.Collections.Generic.List[string]
    foreach ($word in $words) {
        $forms = @($latin.GetString([Text.Encoding]::UTF8.GetBytes($word)), $latin.GetString([Text.Encoding]::Unicode.GetBytes($word)))
        foreach ($f in $forms) {
            if ($text.IndexOf($f, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $hit.Add($word); break }
        }
    }
    , @($hit)
}
# 저장소 폴더의 파일 가운데 개인정보가 든 것을 찾는다. 커밋(git add -A)에는 ZIP 에 없는 파일(README.md, RELEASE.md, 이 도구, 두고 잊은 메모)도 들어간다(v6.0.4)
function Find-RepoPrivate([string[]]$gitArgs) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $enc = [Console]::OutputEncoding
    try {
        try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch {}   # 한글 파일 이름
        $names = @(& git -C $repoDir -c core.quotepath=off @gitArgs 2>$null | Where-Object { $_ } | Sort-Object -Unique)
        $listed = ($LASTEXITCODE -eq 0)
    }
    finally { try { [Console]::OutputEncoding = $enc } catch {}; $ErrorActionPreference = $old }
    if (-not $listed) { "저장소  ←  파일 목록을 읽지 못해 검사하지 못함 (git -C 저장소폴더 status 로 확인)"; return }
    foreach ($name in $names) {
        $path = Join-Path $repoDir $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }   # 지운 파일
        if (Test-Excluded $name) { "저장소 $name  ←  캐시·개인 파일"; continue }
        # 이 도구와 RELEASE.md 는 무엇을 찾는지 설명하느라 경로 꼴(":\Users\")을 적어 둔다. 그 두 파일에서는 이름만 찾는다
        $look = if ($name -in @('publish-github-release.ps1', 'RELEASE.md')) { @($privateWords | Where-Object { $_ -notlike ':?Users?' }) } else { $privateWords }
        $found = @((Find-PrivateWords ([Text.Encoding]::UTF8.GetBytes($name)) $look) + (Find-PrivateWords ([IO.File]::ReadAllBytes($path)) $look -AllowAddress) | Sort-Object -Unique)
        if ($found.Count -gt 0) { "저장소 $name  ←  " + ($found -join ', ') }
    }
}
$privateWords = Get-PrivateWords
$privHits = New-Object System.Collections.Generic.List[string]
$z = [System.IO.Compression.ZipFile]::OpenRead($target)
try {
    foreach ($e in $z.Entries) {
        if ($e.FullName.EndsWith('/')) { continue }
        $nameHit = Find-PrivateWords ([Text.Encoding]::UTF8.GetBytes($e.FullName)) $privateWords
        $ms = New-Object IO.MemoryStream
        $st = $e.Open(); try { $st.CopyTo($ms) } finally { $st.Dispose() }
        $bodyHit = Find-PrivateWords $ms.ToArray() $privateWords -AllowAddress
        $ms.Dispose()
        $all = @($nameHit + $bodyHit | Sort-Object -Unique)
        if ($all.Count -gt 0) { $privHits.Add($e.FullName + "  ←  " + ($all -join ', ')) }
    }
}
finally { $z.Dispose() }
foreach ($pair in @(@('커밋 메시지', $CommitMessage), @('릴리스 설명 파일', $(if ($NotesFile) { [IO.File]::ReadAllText($NotesFile) } else { '' })))) {
    if (-not $pair[1]) { continue }
    $h = Find-PrivateWords ([Text.Encoding]::UTF8.GetBytes([string]$pair[1])) $privateWords -AllowAddress
    if ($h.Count -gt 0) { $privHits.Add($pair[0] + "  ←  " + ($h -join ', ')) }
}
# 저장소의 모든 파일(이미 올린 것, git add 만 한 것, 새 것)을 본다. 첫 커밋에서도 README.md·docs 가 빠지지 않는다(v6.1.0)
foreach ($line in @(Find-RepoPrivate @('ls-files', '-c', '-o', '--exclude-standard'))) { $privHits.Add($line) }
if ($privHits.Count -gt 0) {
    Remove-Item -Force $target
    $privHits | ForEach-Object { Write-Host "  개인정보: $_" -ForegroundColor Red }
    Fail ("개인정보(계정 이름·PC 경로 등)가 $($privHits.Count)곳에 들어 있음. 고친 뒤 다시 실행. (RELEASE.md 2절)")
}
Write-Host ("  통과: 개인정보 검사 (찾은 낱말 {0}가지 → 0곳)" -f $privateWords.Count)

if ($DryRun) {
    Write-Host "[미리 보기 끝] GitHub 에는 아무것도 올리지 않음. 미리 보기 ZIP: $target" -ForegroundColor Green
    exit 0
}

Write-Host "[5/6] 코드를 저장소로 복사하고 커밋·푸시" -ForegroundColor Cyan
foreach ($d in 'source', 'dict', 'licenses') {
    $src = Join-Path $SourceAppDir $d
    if (-not (Test-Path $src)) { continue }
    Get-ChildItem $src -Recurse -File | ForEach-Object {
        $rel = $d + $_.FullName.Substring((Get-Item $src).FullName.TrimEnd('\').Length)
        if (Test-Excluded $rel) { return }
        $dst = Join-Path $repoDir $rel
        New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
        Copy-Item -Force $_.FullName $dst
    }
}
$engDst = Join-Path $repoDir 'engine'
New-Item -ItemType Directory -Force -Path $engDst | Out-Null
Get-ChildItem -Path (Join-Path $SourceAppDir 'engine') -File | Where-Object {
    $_.Extension -in @('.py', '.cjs', '.js', '.ps1', '.cmd', '.md', '.txt') -and -not (Test-Excluded ('engine\' + $_.Name))
} | ForEach-Object { Copy-Item -Force $_.FullName $engDst }
foreach ($f in 'LICENSE.txt', 'glossary.tsv', 'user-glossary.tsv', 'phrases.tsv', 'panel-phrases.tsv', 'user-phrases.tsv', '사용법.md', '설명서.md') {
    $sf = Join-Path $SourceAppDir $f
    if (Test-Path $sf) { Copy-Item -Force $sf (Join-Path $repoDir $f) }
}
$ErrorActionPreference = 'Continue'
try {
    git -C $repoDir add -A 2>&1 | Out-Null
    # 커밋하기 직전에 실제로 올라갈 파일을 한 번 더 본다
    $stagedHits = @(Find-RepoPrivate @('diff', '--cached', '--name-only', '--diff-filter=ACMR'))
    if ($stagedHits.Count -gt 0) {
        git -C $repoDir reset -q 2>&1 | Out-Null
        Remove-Item -Force $target
        $stagedHits | ForEach-Object { Write-Host "  개인정보: $_" -ForegroundColor Red }
        Fail "커밋할 파일 $($stagedHits.Count)개에 개인정보나 캐시가 있음. 커밋하지 않음."
    }
    if (git -C $repoDir status --porcelain) { git -C $repoDir commit -q -m $CommitMessage; if ($LASTEXITCODE -ne 0) { Remove-Item -Force $target; Fail "커밋 실패" } }
    git -C $repoDir push origin main 2>&1 | ForEach-Object { Write-Host "  $_" }
    # 만든 ZIP 을 지워 두어야 원인을 고친 뒤 같은 명령을 다시 실행할 수 있다(v6.1.0)
    if ($LASTEXITCODE -ne 0) { Remove-Item -Force $target; Fail "푸시 실패 (강제 푸시는 하지 않음)" }
}
finally { $ErrorActionPreference = 'Stop' }

Write-Host "[6/6] GitHub 릴리스 $tag 올리기" -ForegroundColor Cyan
$ErrorActionPreference = 'Continue'
try {
    if ($NotesFile) {
        gh release create $tag $zipPath --repo $origin.Full --target main --title "Lumi Overlay $tag" --notes-file $NotesFile
    } else {
        gh release create $tag $zipPath --repo $origin.Full --target main --title "Lumi Overlay $tag" --notes "Lumi Overlay $tag 릴리스 패키지. Lumi.exe [업데이트] 버튼으로 자동 패치 가능함 (settings.txt, user-phrases.tsv, user-glossary.tsv, translation-cache.tsv, region-memory.tsv 는 그대로 유지됨)."
    }
    if ($LASTEXITCODE -ne 0) { Remove-Item -Force $target; Fail "릴리스 만들기 실패" }
}
finally { $ErrorActionPreference = 'Stop' }
Write-Host "[끝] $tag 올림 → $zipPath" -ForegroundColor Green
