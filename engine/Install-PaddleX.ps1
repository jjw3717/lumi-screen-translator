# Lumi Overlay - PaddleX Local OCR 1-Click Installer
# Reference: https://paddlepaddle.github.io/PaddleX/latest/en/pipeline_usage/tutorials/ocr_pipelines/OCR.html#222-python-script-integration

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$Host.UI.RawUI.WindowTitle = "루미 (Lumi) - PaddleX 로컬 딥러닝 OCR 설치"

Write-Host "================================================================" -ForegroundColor Cyan
Write-Host "  루미 (Lumi) - PaddleX 딥러닝 OCR 로컬 환경 자동 설치" -ForegroundColor Cyan
Write-Host "  (설치 후 모든 캡처 및 글자 인식은 100% 내 컴퓨터 안에서만 작동합니다)" -ForegroundColor Gray
Write-Host "================================================================" -ForegroundColor Cyan
Write-Host ""

$lumiLocalDir = Join-Path $env:LOCALAPPDATA "Lumi"
$venvDir = Join-Path $lumiLocalDir "paddlex-venv"
$venvPy = Join-Path $venvDir "Scripts\python.exe"
$workerScript = Join-Path $PSScriptRoot "paddle_ocr_worker.py"

function Find-CompatiblePython {
    $candidates = @(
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
    Write-Host "[1/4] PaddlePaddle 호환 Python 3.11 환경을 확인하고 있습니다..." -ForegroundColor Yellow
    Write-Host "      (현재 Python 3.15 등 최신 버전만 있는 경우 PaddleX 구동용 Python 3.11을 함께 설치합니다)" -ForegroundColor Gray
    try {
        & winget install -e --id Python.Python.3.11 --scope user --accept-package-agreements --accept-source-agreements
    } catch { }
    $basePy = Find-CompatiblePython
}

if (-not $basePy) {
    Write-Host ""
    Write-Host "[오류] PaddlePaddle 공식 호환 버전인 Python 3.11 (또는 3.12)을 찾지 못했습니다." -ForegroundColor Red
    Write-Host "       https://www.python.org/downloads/ 에서 Python 3.11 또는 3.12 (64-bit) 설치 후 다시 실행해 주세요." -ForegroundColor Yellow
    Write-Host ""
    Read-Host "종료하려면 Enter 키를 누르세요"
    exit 1
}

Write-Host "[1/4] 호환 Python 확인됨: $basePy" -ForegroundColor Green

if (-not (Test-Path -LiteralPath $venvPy)) {
    Write-Host "[2/4] 루미 전용 PaddleX 가상환경 생성 중 ($venvDir)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $lumiLocalDir -Force | Out-Null
    & $basePy -m venv $venvDir
}

if (-not (Test-Path -LiteralPath $venvPy)) {
    $venvPy = $basePy
}

Write-Host "[3/4] PaddleOCR DirectML GPU 가속 엔진 및 PaddleX OCR 패키지 설치 중..." -ForegroundColor Cyan
& $venvPy -m pip install --upgrade pip
& $venvPy -m pip uninstall -y onnxruntime 2>$null | Out-Null
& $venvPy -m pip install rapidocr onnxruntime-directml pillow numpy
if ($LASTEXITCODE -ne 0) {
    & $venvPy -m pip install rapidocr onnxruntime pillow numpy
}
& $venvPy -m pip install paddlepaddle "paddlex[ocr]"
if ($LASTEXITCODE -ne 0) {
    & $venvPy -m pip install paddlepaddle paddlex
}

Write-Host "[4/4] 고속 PaddleOCR ONNX 모델 로컬 캐시 초기화 및 검증 중..." -ForegroundColor Cyan
$env:FLAGS_use_mkldnn = "0"
$env:PADDLE_PDX_ENABLE_MKLDNN_BYDEFAULT = "False"
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK = "True"
& $venvPy $workerScript --check
& $venvPy -c "from rapidocr import RapidOCR, LangRec, OCRVersion, ModelType; import numpy as np; o = RapidOCR(params={'Global.use_cls': False, 'Det.ocr_version': OCRVersion.PPOCRV4, 'Det.model_type': ModelType.MOBILE, 'Rec.ocr_version': OCRVersion.PPOCRV4, 'Rec.lang_type': LangRec.EN, 'Rec.model_type': ModelType.MOBILE}); o(np.full((64,240,3),255,dtype=np.uint8), use_det=True, use_cls=False, use_rec=True); print('PaddleOCR ONNX 고속 모델 로컬 준비 완료!')"

Write-Host ""
Write-Host "================================================================" -ForegroundColor Green
Write-Host "  PaddleX 딥러닝 OCR 로컬 설치가 완료되었습니다!" -ForegroundColor Green
Write-Host "  이제 루미 환경설정 -> [1단계 · 빠르게]에서 PaddleX OCR을 바로 사용할 수 있습니다." -ForegroundColor Green
Write-Host "================================================================" -ForegroundColor Green
Write-Host ""
Read-Host "창을 닫으려면 Enter 키를 누르세요"
