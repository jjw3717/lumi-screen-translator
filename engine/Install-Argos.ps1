# Lumi Overlay - Argos Translate (CTranslate2 Direct Batch) 1-Click Installer
# Reference: https://github.com/argosopentech/argos-translate

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$Host.UI.RawUI.WindowTitle = "루미 (Lumi) - Argos Translate (CTranslate2 고속 오프라인) 설치"

Write-Host "================================================================" -ForegroundColor Cyan
Write-Host "  루미 (Lumi) - Argos Translate (CTranslate2 고속 오프라인 번역) 자동 설치" -ForegroundColor Cyan
Write-Host "  (설치 후 모든 문장 번역은 인터넷 없이 100% 내 컴퓨터 안에서만 고속 작동합니다)" -ForegroundColor Gray
Write-Host "================================================================" -ForegroundColor Cyan
Write-Host ""

$lumiLocalDir = Join-Path $env:LOCALAPPDATA "Lumi"
$venvDir = Join-Path $lumiLocalDir "paddlex-venv"
$venvPy = Join-Path $venvDir "Scripts\python.exe"
$workerScript = Join-Path $PSScriptRoot "argos_worker.py"

function Find-CompatiblePython {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Lumi\paddlex-venv\Scripts\python.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python312\python.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python311\python.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python310\python.exe"),
        "C:\Python312\python.exe",
        "C:\Python311\python.exe",
        "C:\Python310\python.exe"
    )
    foreach ($p in $candidates) {
        if (Test-Path -LiteralPath $p) { return $p }
    }

    $allPy = @(where.exe python 2>$null)
    foreach ($p in $allPy) {
        if (-not $p -or -not (Test-Path -LiteralPath $p)) { continue }
        if ($p -like "*WindowsApps*") { continue }
        try {
            $ver = & $p -c "import sys; print('%d.%d' % (sys.version_info.major, sys.version_info.minor))" 2>$null
            if ($ver -in @("3.10", "3.11", "3.12")) { return $p }
        } catch { }
    }
    return $null
}

$basePy = Find-CompatiblePython
if (-not $basePy) {
    Write-Host "[1/4] CTranslate2 호환 Python 3.11 환경을 준비하고 있습니다..." -ForegroundColor Yellow
    try {
        & winget install -e --id Python.Python.3.11 --scope user --accept-package-agreements --accept-source-agreements
    } catch { }
    $basePy = Find-CompatiblePython
}

if (-not $basePy) {
    Write-Host ""
    Write-Host "[오류] CTranslate2 / Argos Translate 공식 호환 버전인 Python 3.11 (또는 3.12)을 찾지 못했습니다." -ForegroundColor Red
    Write-Host "       https://www.python.org/downloads/ 에서 Python 3.11 또는 3.12 (64-bit) 설치 후 다시 실행해 주세요." -ForegroundColor Yellow
    Write-Host ""
    Read-Host "종료하려면 Enter 키를 누르세요"
    exit 1
}

if (-not (Test-Path -LiteralPath $venvPy)) {
    Write-Host "[2/4] 루미 로컬 AI 가상환경 생성 중 ($venvDir)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $lumiLocalDir -Force | Out-Null
    & $basePy -m venv $venvDir
}

if (-not (Test-Path -LiteralPath $venvPy)) {
    $venvPy = $basePy
}

Write-Host "[3/4] CTranslate2, SentencePiece 및 Argos Translate 설치 중..." -ForegroundColor Cyan
& $venvPy -m pip install --upgrade pip
& $venvPy -m pip install ctranslate2 sentencepiece argostranslate

Write-Host "[4/4] Argos 영한(en -> ko) 오프라인 신경망 번역 모델 다운로드 및 설치 중..." -ForegroundColor Cyan
& $venvPy -c "import argostranslate.package as pkg; pkg.update_package_index(); avail = pkg.get_available_packages(); p = next(filter(lambda x: x.from_code == 'en' and x.to_code == 'ko', avail)); print('Downloading en->ko model...'); pkg.install_from_path(p.download()); print('en->ko 모델 설치 완료!')"
& $venvPy $workerScript --check

Write-Host ""
Write-Host "================================================================" -ForegroundColor Green
Write-Host "  Argos Translate (CTranslate2 고속 배치) 로컬 설치가 완료되었습니다!" -ForegroundColor Green
Write-Host "  이제 루미 환경설정 -> [1단계 · 빠르게]에서 Argos Translate를 바로 사용할 수 있습니다." -ForegroundColor Green
Write-Host "================================================================" -ForegroundColor Green
Write-Host ""
Read-Host "창을 닫으려면 Enter 키를 누르세요"
