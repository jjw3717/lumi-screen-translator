# 글자 읽기 엔진(lumi-ocr.exe) 만들기
# 만드는 PC 의 사용자 폴더 경로·작업 폴더 경로가 실행 파일에 박히지 않게 한다(--remap-path-prefix).
# 다 만든 뒤 실행 파일 속에 그 경로가 남았는지 검사하고, 남았으면 멈춘다.
#
# 쓰는 법
#   만들고 검사만:            .\build-ocr.ps1
#   만든 것을 engine 에 넣기: .\build-ocr.ps1 -Install
#   부품을 인터넷에서 받기:   .\build-ocr.ps1 -Online   (기본은 PC 에 받아 둔 부품만 씀)
param(
    [string]$TargetDir = "",
    [string]$Toolchain = "stable-x86_64-pc-windows-gnullvm",
    [switch]$Install,
    [switch]$Online
)
$ErrorActionPreference = 'Stop'
$proj = $PSScriptRoot
if (-not $TargetDir) { $TargetDir = Join-Path $env:TEMP 'lumi-ocr-target' }
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
$cargo = Join-Path $cargoHome 'bin\cargo.exe'
if (-not (Test-Path $cargo)) { Write-Host "[멈춤] cargo 가 없음: $cargo" -ForegroundColor Red; exit 1 }

# 경로 바꿔 적기: 사용자 폴더 → ~, 이 소스 폴더 → lumi-ocr, 만드는 폴더 → target
$sep = [string][char]0x1f
$flags = @(
    "--remap-path-prefix=$($env:USERPROFILE)=~",
    "--remap-path-prefix=$proj=lumi-ocr",
    "--remap-path-prefix=$TargetDir=target"
)
if ($cargoHome -notlike "$($env:USERPROFILE)*") { $flags += "--remap-path-prefix=$cargoHome=cargo" }
$env:CARGO_ENCODED_RUSTFLAGS = ($flags -join $sep)
$env:CARGO_TARGET_DIR = $TargetDir

$buildArgs = @()
if ($Toolchain) { $buildArgs += "+$Toolchain" }   # llvm-mingw 로 잇는 도구 묶음 (없으면 -Toolchain "" 로 기본 묶음 사용)
$buildArgs += @('build', '--release', '--manifest-path', (Join-Path $proj 'Cargo.toml'))
if (-not $Online) { $buildArgs += '--offline' }
$ErrorActionPreference = 'Continue'
& $cargo @buildArgs 2>&1 | ForEach-Object { Write-Host "  $_" }
$code = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($code -ne 0) { Write-Host "[멈춤] 만들기 실패 (끝 번호 $code)" -ForegroundColor Red; exit 1 }

$exe = Join-Path $TargetDir 'release\lumi-ocr.exe'
if (-not (Test-Path $exe)) { Write-Host "[멈춤] 결과 파일이 없음: $exe" -ForegroundColor Red; exit 1 }

# 검사: 사용자 이름·사용자 폴더 경로가 남았는가 (한 바이트 글자, 두 바이트 글자 모두)
$bytes = [IO.File]::ReadAllBytes($exe)
$latin = [Text.Encoding]::GetEncoding(28591).GetString($bytes)
$wide = [Text.Encoding]::Unicode.GetString($bytes)
# 경로 꼴은 이 도구 글에 그대로 적히지 않게 이어 붙인다
$needles = @($env:USERNAME, (Split-Path $env:USERPROFILE -Leaf), (':\' + 'Users\'), (':/' + 'Users/')) | Where-Object { $_ -and $_.Length -ge 3 } | Select-Object -Unique
$left = @()
foreach ($n in $needles) {
    if ($latin.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $wide.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $left += $n }
}
if ($left.Count -gt 0) { Write-Host "[멈춤] 실행 파일에 PC 경로·계정 이름이 남음 ($($left.Count)가지). engine 에 넣지 않음." -ForegroundColor Red; exit 1 }
Write-Host ("[통과] {0} ({1:N0} 바이트) · PC 경로·계정 이름 없음" -f $exe, $bytes.Length) -ForegroundColor Green

if ($Install) {
    $dst = Join-Path (Split-Path (Split-Path $proj -Parent) -Parent) 'engine\rust-ocr\lumi-ocr.exe'
    Copy-Item -Force $exe $dst
    Write-Host "[넣음] $dst" -ForegroundColor Green
}
