#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Lumi Overlay - GPU (DirectML) + Parallel CPU PaddleOCR / PaddleX Local In-Memory OCR Worker
100% Local & In-Memory (RAM):
- Receives base64-encoded PNG image bytes over stdin JSON Lines.
- Decodes image directly in RAM (io.BytesIO -> PIL -> numpy BGR array) with zero disk writes.
- Tier 1 (GPU Fast Path - Windows DirectML for AMD / Intel / NVIDIA GPUs):
    * PP-OCRv4 Mobile Det (~120-135ms) + Batched PP-OCRv4 EN Mobile Rec (batch=16, ~140-180ms/chunk)
    * In-memory Crop-Hash LRU cache (512 entries) + UIA skipBoxes + Priority-first streaming emit
- Tier 2 (CPU Fast Path - Multi-Core AVX2):
    * 4-thread Det + Data-parallel pool of N=4 single-threaded Rec workers
- Tier 3 (Fallback Path):
    * PaddleX mobile OCR pipeline (PP-OCRv5_mobile_det + PP-OCRv5_mobile_rec)
"""

import base64
from collections import OrderedDict
import concurrent.futures
import hashlib
import importlib.util
import io
import json
import os
import struct
import sys

# Suppress noisy Paddle C++ logs and disable buggy Windows CPU oneDNN PIR path in PaddlePaddle 3.3.x.
os.environ.setdefault("GLOG_minloglevel", "3")
os.environ.setdefault("FLAGS_allocator_strategy", "auto_growth")
os.environ.setdefault("PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK", "True")
os.environ["FLAGS_use_mkldnn"] = "0"
os.environ["PADDLE_PDX_ENABLE_MKLDNN_BYDEFAULT"] = "False"
os.environ.pop("OMP_THREAD_LIMIT", None)

CROP_CACHE_LIMIT = 512


def emit(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def parse_png_size(png_bytes):
    if len(png_bytes) >= 24 and png_bytes[:8] == b"\x89PNG\r\n\x1a\n":
        w, h = struct.unpack(">II", png_bytes[16:24])
        return int(w), int(h)
    return 200, 60


def has_module(name):
    try:
        return importlib.util.find_spec(name) is not None
    except Exception:
        return False


def has_directml_provider():
    if os.environ.get("LUMI_DISABLE_GPU", "0") == "1":
        return False
    try:
        import onnxruntime as ort
        return "DmlExecutionProvider" in ort.get_available_providers()
    except Exception:
        return False


def check_environment():
    py_ver = "%d.%d.%d" % (sys.version_info.major, sys.version_info.minor, sys.version_info.micro)
    base_missing = [m for m in ("PIL", "numpy") if not has_module(m)]
    has_rapid_onnx = has_module("rapidocr") and has_module("onnxruntime")
    has_paddlex = has_module("paddlex") and has_module("paddle")

    if base_missing or (not has_rapid_onnx and not has_paddlex):
        missing = list(base_missing)
        if not has_rapid_onnx and not has_paddlex:
            missing.append("paddlex/rapidocr")
        emit({
            "available": False,
            "python": py_ver,
            "exe": sys.executable,
            "reason": "필수 패키지 미설치: " + ", ".join(missing)
        })
        return 1

    if has_rapid_onnx:
        engine_name = "PaddleOCR-DirectML-GPU" if has_directml_provider() else "PaddleOCR-ONNX-Parallel"
    else:
        engine_name = "PaddleX-Mobile"

    emit({
        "available": True,
        "engine": engine_name,
        "python": py_ver,
        "exe": sys.executable
    })
    return 0


def clamp_box_line(text, x1, y1, x2, y2, score, img_w, img_h):
    x1 = max(0, min(img_w - 1, int(round(x1))))
    y1 = max(0, min(img_h - 1, int(round(y1))))
    x2 = max(x1 + 1, min(img_w, int(round(x2))))
    y2 = max(y1 + 1, min(img_h, int(round(y2))))
    w = x2 - x1
    h = y2 - y1
    if w >= 4 and h >= 4:
        return {
            "text": text,
            "x": x1,
            "y": y1,
            "w": w,
            "h": h,
            "conf": round(float(score) * 100.0, 1)
        }
    return None


def compute_crop_hash(crop):
    # Hash every pixel: sampling a coarse grid returned another row's text when only one digit differed.
    h, w = crop.shape[0], crop.shape[1]
    digest = hashlib.blake2b(crop.tobytes(), digest_size=12).digest()
    return (h, w, digest)


def is_covered_by_skip_boxes(x1, y1, x2, y2, skip_boxes):
    if not skip_boxes:
        return False
    bw = x2 - x1
    bh = y2 - y1
    area = bw * bh
    if area <= 0:
        return False
    for sb in skip_boxes:
        sx1, sy1, sx2, sy2 = sb
        ix1 = x1 if x1 > sx1 else sx1
        iy1 = y1 if y1 > sy1 else sy1
        ix2 = x2 if x2 < sx2 else sx2
        iy2 = y2 if y2 < sy2 else sy2
        if ix2 <= ix1 or iy2 <= iy1:
            continue
        inter = (ix2 - ix1) * (iy2 - iy1)
        if inter * 100 >= area * 72 and (sy2 - sy1) <= max(bh * 2 + 12, 56):
            return True
    return False


def extract_lines_from_paddlex_result(res, img_w, img_h):
    data = None
    if isinstance(res, dict):
        data = res.get("res", res)
    elif hasattr(res, "get"):
        data = res.get("res", res)
    elif hasattr(res, "json") and isinstance(res.json, dict):
        data = res.json.get("res", res.json)
    else:
        try:
            data = dict(res)
            if "res" in data and isinstance(data["res"], dict):
                data = data["res"]
        except Exception:
            data = {}

    rec_texts = data.get("rec_texts") if hasattr(data, "get") else None
    rec_scores = data.get("rec_scores") if hasattr(data, "get") else None
    rec_boxes = data.get("rec_boxes") if hasattr(data, "get") else None
    dt_polys = data.get("dt_polys") if hasattr(data, "get") else None

    if rec_texts is None:
        return []

    lines = []
    for i in range(len(rec_texts)):
        raw_text = rec_texts[i]
        if not raw_text:
            continue
        text = str(raw_text).strip()
        if not text:
            continue

        score = 0.90
        if rec_scores is not None and i < len(rec_scores):
            try:
                score = float(rec_scores[i])
            except Exception:
                score = 0.90

        x1 = y1 = x2 = y2 = 0.0
        got_box = False
        if rec_boxes is not None and i < len(rec_boxes):
            box = rec_boxes[i]
            try:
                if len(box) >= 4:
                    x1, y1, x2, y2 = float(box[0]), float(box[1]), float(box[2]), float(box[3])
                    got_box = True
            except Exception:
                got_box = False

        if not got_box and dt_polys is not None and i < len(dt_polys):
            poly = dt_polys[i]
            try:
                xs = [float(pt[0]) for pt in poly]
                ys = [float(pt[1]) for pt in poly]
                x1, y1, x2, y2 = min(xs), min(ys), max(xs), max(ys)
                got_box = True
            except Exception:
                got_box = False

        if not got_box:
            continue
        entry = clamp_box_line(text, x1, y1, x2, y2, score, img_w, img_h)
        if entry is not None:
            lines.append(entry)
    return lines


class BaseCachedRapidEngine:
    """Shared Crop-Hash LRU cache, skipBoxes filtering, and priority-first streaming driver."""

    def __init__(self):
        self.crop_cache = OrderedDict()

    def _cache_put(self, hkey, val):
        self.crop_cache[hkey] = val
        self.crop_cache.move_to_end(hkey)
        while len(self.crop_cache) > CROP_CACHE_LIMIT:
            self.crop_cache.popitem(last=False)

    def _detect_boxes(self, arr_bgr):
        raise NotImplementedError()

    def _run_rec_batch(self, tasks):
        raise NotImplementedError()

    def recognize(self, arr_bgr, img_w, img_h, skip_boxes=None, stream_cb=None, focus_y=None):
        boxes = self._detect_boxes(arr_bgr)
        if boxes is None or len(boxes) == 0:
            return []

        cached_lines = []
        pending_tasks = []

        for idx, poly in enumerate(boxes):
            try:
                xs = [float(pt[0]) for pt in poly]
                ys = [float(pt[1]) for pt in poly]
                x1 = max(0, min(img_w - 1, int(round(min(xs)))))
                y1 = max(0, min(img_h - 1, int(round(min(ys)))))
                x2 = max(x1 + 1, min(img_w, int(round(max(xs)))))
                y2 = max(y1 + 1, min(img_h, int(round(max(ys)))))
                if (x2 - x1) < 4 or (y2 - y1) < 4:
                    continue
                if skip_boxes and is_covered_by_skip_boxes(x1, y1, x2, y2, skip_boxes):
                    continue

                crop = arr_bgr[y1:y2, x1:x2]
                if crop.size == 0:
                    continue
                hkey = compute_crop_hash(crop)
                cached = self.crop_cache.get(hkey)
                if cached is not None:
                    self.crop_cache.move_to_end(hkey)
                    txt, sc = cached
                    if txt:
                        entry = clamp_box_line(txt, x1, y1, x2, y2, sc, img_w, img_h)
                        if entry is not None:
                            cached_lines.append((idx, entry))
                else:
                    pending_tasks.append((idx, x1, y1, x2, y2, crop, hkey))
            except Exception:
                continue

        if not pending_tasks:
            cached_lines.sort(key=lambda pair: pair[0])
            return [pair[1] for pair in cached_lines]

        # Priority-first streaming when there are many uncached lines (>10):
        # Recognize the 10 lines closest to focus_y first and emit an immediate partial preview!
        if stream_cb is not None and len(pending_tasks) > 10:
            fy = int(focus_y) if focus_y is not None else (img_h // 4)
            pending_tasks.sort(key=lambda t: abs(((t[2] + t[4]) // 2) - fy))
            first_chunk = pending_tasks[:10]
            rest_chunk = pending_tasks[10:]

            first_out = self._run_rec_batch(first_chunk)
            all_lines = list(cached_lines)
            for idx, x1, y1, x2, y2, hkey, txt, sc in first_out:
                self._cache_put(hkey, (txt, sc))
                if txt:
                    entry = clamp_box_line(txt, x1, y1, x2, y2, sc, img_w, img_h)
                    if entry is not None:
                        all_lines.append((idx, entry))

            if all_lines:
                partial_sorted = sorted(all_lines, key=lambda pair: pair[0])
                stream_cb([pair[1] for pair in partial_sorted])

            rest_out = self._run_rec_batch(rest_chunk)
            for idx, x1, y1, x2, y2, hkey, txt, sc in rest_out:
                self._cache_put(hkey, (txt, sc))
                if txt:
                    entry = clamp_box_line(txt, x1, y1, x2, y2, sc, img_w, img_h)
                    if entry is not None:
                        all_lines.append((idx, entry))

            all_lines.sort(key=lambda pair: pair[0])
            return [pair[1] for pair in all_lines]

        # Single fast batch for small/medium frames
        rec_out = self._run_rec_batch(pending_tasks)
        all_lines = list(cached_lines)
        for idx, x1, y1, x2, y2, hkey, txt, sc in rec_out:
            self._cache_put(hkey, (txt, sc))
            if txt:
                entry = clamp_box_line(txt, x1, y1, x2, y2, sc, img_w, img_h)
                if entry is not None:
                    all_lines.append((idx, entry))

        all_lines.sort(key=lambda pair: pair[0])
        return [pair[1] for pair in all_lines]


class DirectMLRapidOcrEngine(BaseCachedRapidEngine):
    """
    Windows DirectML GPU-accelerated PaddleOCR engine (AMD Radeon / Intel Arc / NVIDIA).
    Uses GPU-batched Det (~120ms) and GPU-batched TextRecInput Rec (batch=16, ~140-200ms/chunk).
    """

    def __init__(self, np_mod):
        super().__init__()
        from rapidocr import RapidOCR, LangRec, OCRVersion, ModelType
        from rapidocr.ch_ppocr_rec import TextRecInput

        self.np = np_mod
        self.TextRecInput = TextRecInput
        self.engine = RapidOCR(params={
            "Global.use_cls": False,
            "Det.ocr_version": OCRVersion.PPOCRV4,
            "Det.model_type": ModelType.MOBILE,
            "Det.limit_side_len": 736,
            "Rec.ocr_version": OCRVersion.PPOCRV4,
            "Rec.lang_type": LangRec.EN,
            "Rec.model_type": ModelType.MOBILE,
            "Rec.rec_batch_num": 16,
            "EngineConfig.onnxruntime.use_dml": True,
        })

        # Warm up both Det and Rec on GPU and verify DmlExecutionProvider actually activated.
        warm = self.np.full((64, 240, 3), 255, dtype=self.np.uint8)
        warm[20:44, 24:180, :] = 30
        _ = self.engine(warm, use_det=True, use_cls=False, use_rec=True)
        _ = self.engine.text_rec(self.TextRecInput(img=[warm[16:48, 20:200, :]]))

        det_eps = self.engine.text_det.session.session.get_providers()
        rec_eps = self.engine.text_rec.session.session.get_providers()
        if "DmlExecutionProvider" not in det_eps and "DmlExecutionProvider" not in rec_eps:
            raise RuntimeError("DmlExecutionProvider did not activate on ONNX sessions.")

    def _detect_boxes(self, arr_bgr):
        det_res = self.engine(arr_bgr, use_det=True, use_cls=False, use_rec=False)
        return getattr(det_res, "boxes", None) if det_res is not None else None

    def _run_rec_batch(self, tasks):
        if not tasks:
            return []
        crops = [t[5] for t in tasks]
        rec_res = self.engine.text_rec(self.TextRecInput(img=crops))
        txts = list(rec_res.txts) if rec_res is not None and getattr(rec_res, "txts", None) is not None else []
        scores = list(rec_res.scores) if rec_res is not None and getattr(rec_res, "scores", None) is not None else []
        out = []
        for i, (idx, x1, y1, x2, y2, _crop, hkey) in enumerate(tasks):
            txt = str(txts[i]).strip() if i < len(txts) and txts[i] else ""
            sc = float(scores[i]) if i < len(scores) and scores[i] is not None else 0.92
            out.append((idx, x1, y1, x2, y2, hkey, txt, sc))
        return out


class ParallelRapidOcrEngine(BaseCachedRapidEngine):
    """
    CPU fallback: Separates Det (4-thread ONNX) and Rec (data-parallel pool of 4 x 1-thread ONNX workers)
    with the same in-memory Crop-Hash LRU cache and priority-first streaming partial emit.
    """

    def __init__(self, np_mod):
        super().__init__()
        from rapidocr import RapidOCR, LangRec, OCRVersion, ModelType

        self.np = np_mod
        cpu_cnt = os.cpu_count() or 4
        det_threads = min(4, max(2, cpu_cnt // 4))
        self.num_rec_workers = min(4, max(2, cpu_cnt // 4))

        self.det_engine = RapidOCR(params={
            "Global.use_cls": False,
            "Det.ocr_version": OCRVersion.PPOCRV4,
            "Det.model_type": ModelType.MOBILE,
            "Det.limit_side_len": 736,
            "Rec.ocr_version": OCRVersion.PPOCRV4,
            "Rec.lang_type": LangRec.EN,
            "Rec.model_type": ModelType.MOBILE,
            "EngineConfig.onnxruntime.intra_op_num_threads": det_threads,
        })

        self.rec_workers = [
            RapidOCR(params={
                "Global.use_cls": False,
                "Rec.ocr_version": OCRVersion.PPOCRV4,
                "Rec.lang_type": LangRec.EN,
                "Rec.model_type": ModelType.MOBILE,
                "Rec.rec_batch_num": 6,
                "EngineConfig.onnxruntime.intra_op_num_threads": 1,
            })
            for _ in range(self.num_rec_workers)
        ]
        self.pool = concurrent.futures.ThreadPoolExecutor(max_workers=self.num_rec_workers)

        warm = self.np.full((64, 240, 3), 255, dtype=self.np.uint8)
        warm[20:44, 24:180, :] = 30
        _ = self.det_engine(warm, use_det=True, use_cls=False, use_rec=False)
        warm_strip = warm[16:48, 20:200, :]

        def warm_one(w):
            _ = w(warm_strip, use_det=False, use_cls=False, use_rec=True)

        list(self.pool.map(warm_one, self.rec_workers))

    def _detect_boxes(self, arr_bgr):
        det_res = self.det_engine(arr_bgr, use_det=True, use_cls=False, use_rec=False)
        return getattr(det_res, "boxes", None) if det_res is not None else None

    def _run_rec_batch(self, tasks):
        if not tasks:
            return []
        n = min(self.num_rec_workers, len(tasks))
        if n <= 1:
            return self._exec_worker_chunk((self.rec_workers[0], tasks))
        chunks = [tasks[i::n] for i in range(n)]
        results = []
        for sub in self.pool.map(self._exec_worker_chunk, zip(self.rec_workers[:n], chunks)):
            results.extend(sub)
        return results

    @staticmethod
    def _exec_worker_chunk(args):
        worker, chunk = args
        out = []
        for idx, x1, y1, x2, y2, crop, hkey in chunk:
            try:
                res = worker(crop, use_det=False, use_cls=False, use_rec=True)
                if res is not None and getattr(res, "txts", None):
                    txt = str(res.txts[0]).strip()
                    scores = getattr(res, "scores", None)
                    sc = float(scores[0]) if scores is not None and len(scores) > 0 else 0.92
                    out.append((idx, x1, y1, x2, y2, hkey, txt, sc))
                else:
                    out.append((idx, x1, y1, x2, y2, hkey, "", 0.0))
            except Exception:
                out.append((idx, x1, y1, x2, y2, hkey, "", 0.0))
        return out


def run_mock_worker():
    emit({"ready": True, "engine": "PaddleX-Mock"})
    for raw_line in sys.stdin:
        raw_line = raw_line.strip()
        if not raw_line:
            continue
        req_id = 0
        try:
            req = json.loads(raw_line)
            req_id = int(req.get("id", 0))
            b64 = req.get("png", "")
            png_bytes = base64.b64decode(b64) if b64 else b""
            w, h = parse_png_size(png_bytes)
            hint_text = req.get("mockText", "Save changes")
            emit({
                "id": req_id,
                "lines": [
                    {
                        "text": hint_text,
                        "x": max(4, min(20, w // 6)),
                        "y": max(4, min(18, h // 4)),
                        "w": max(16, min(140, w - 12)),
                        "h": max(10, min(24, h - 8)),
                        "conf": 97.5
                    }
                ]
            })
        except Exception as err:
            emit({"id": req_id, "error": str(err)})


def init_ocr_backend(np_mod):
    cpu_threads = min(8, max(2, (os.cpu_count() or 4) // 2))

    # Tier 1: DirectML GPU-accelerated RapidOCR (Windows AMD/Intel/NVIDIA GPUs)
    if has_module("rapidocr") and has_directml_provider():
        try:
            real_stdout = sys.stdout
            sys.stdout = sys.stderr
            try:
                engine = DirectMLRapidOcrEngine(np_mod)
            finally:
                sys.stdout = real_stdout
            return "rapidocr_dml", engine, "PaddleOCR-DirectML-GPU"
        except Exception as dml_err:
            sys.stderr.write("[PaddleOcrWorker] DirectML GPU init fallback to CPU: %s\n" % dml_err)
            sys.stderr.flush()

    # Tier 2: Multi-core 4-worker data-parallel CPU RapidOCR
    if has_module("rapidocr") and has_module("onnxruntime"):
        try:
            real_stdout = sys.stdout
            sys.stdout = sys.stderr
            try:
                engine = ParallelRapidOcrEngine(np_mod)
            finally:
                sys.stdout = real_stdout
            return "rapidocr_parallel", engine, "PaddleOCR-ONNX-Parallel"
        except Exception as rapid_err:
            sys.stderr.write("[PaddleOcrWorker] Parallel RapidOCR init fallback: %s\n" % rapid_err)
            sys.stderr.flush()

    # Tier 3: PaddleX mobile pipeline fallback
    from paddlex import create_pipeline
    real_stdout = sys.stdout
    sys.stdout = sys.stderr
    try:
        pipeline = None
        try:
            from paddlex.inference.pipelines import load_pipeline_config
            from paddlex.inference.models import PaddlePredictorOption
            cfg = load_pipeline_config("OCR")
            cfg["use_doc_preprocessor"] = False
            cfg["use_textline_orientation"] = False
            if "SubModules" in cfg:
                if "TextDetection" in cfg["SubModules"]:
                    cfg["SubModules"]["TextDetection"]["model_name"] = "PP-OCRv5_mobile_det"
                if "TextRecognition" in cfg["SubModules"]:
                    cfg["SubModules"]["TextRecognition"]["model_name"] = "PP-OCRv5_mobile_rec"
                    cfg["SubModules"]["TextRecognition"]["batch_size"] = 16
            pp_opt = PaddlePredictorOption(run_mode="paddle", cpu_threads=cpu_threads)
            pipeline = create_pipeline(config=cfg, device="cpu", pp_option=pp_opt)
        except Exception:
            try:
                pipeline = create_pipeline(pipeline="OCR", use_hpi=False)
            except TypeError:
                pipeline = create_pipeline(pipeline="OCR")
    finally:
        sys.stdout = real_stdout
    return "paddlex", pipeline, "PaddleX-Mobile"


def parse_skip_boxes(raw_list):
    if not isinstance(raw_list, list) or not raw_list:
        return None
    out = []
    for item in raw_list:
        try:
            if isinstance(item, list) and len(item) >= 4:
                x, y, w, h = int(item[0]), int(item[1]), int(item[2]), int(item[3])
                if w >= 4 and h >= 4:
                    out.append((x, y, x + w, y + h))
        except Exception:
            continue
    return out if out else None


def run_paddlex_worker():
    try:
        import numpy as np
        from PIL import Image

        backend_kind, engine, engine_label = init_ocr_backend(np)
        emit({"ready": True, "engine": engine_label})
    except Exception as init_err:
        emit({"ready": False, "error": str(init_err)})
        return 1

    for raw_line in sys.stdin:
        raw_line = raw_line.strip()
        if not raw_line:
            continue
        req_id = 0
        try:
            req = json.loads(raw_line)
            req_id = int(req.get("id", 0))
            b64 = req.get("png", "")
            if not b64:
                emit({"id": req_id, "lines": []})
                continue

            skip_boxes = parse_skip_boxes(req.get("skipBoxes"))
            want_stream = bool(req.get("stream", False))
            focus_y = req.get("focusY")

            # Decode PNG completely in RAM (never writes captured screen content to disk)
            png_bytes = base64.b64decode(b64)
            with Image.open(io.BytesIO(png_bytes)) as pil_img:
                rgb = pil_img.convert("RGB")
                img_w, img_h = rgb.size
                arr_rgb = np.asarray(rgb)
                arr_bgr = arr_rgb[:, :, ::-1].copy()

            real_stdout = sys.stdout

            def emit_partial(partial_lines):
                prev = sys.stdout
                sys.stdout = real_stdout
                try:
                    emit({"id": req_id, "partial": True, "lines": partial_lines})
                finally:
                    sys.stdout = prev

            sys.stdout = sys.stderr
            try:
                if backend_kind in ("rapidocr_dml", "rapidocr_parallel"):
                    collected = engine.recognize(
                        arr_bgr, img_w, img_h,
                        skip_boxes=skip_boxes,
                        stream_cb=emit_partial if want_stream else None,
                        focus_y=focus_y
                    )
                else:
                    try:
                        output = engine.predict(
                            input=arr_bgr,
                            use_doc_orientation_classify=False,
                            use_doc_unwarping=False,
                            use_textline_orientation=False,
                        )
                    except TypeError:
                        output = engine.predict(input=arr_bgr)
                    collected = []
                    for res in output:
                        collected.extend(extract_lines_from_paddlex_result(res, img_w, img_h))
            finally:
                sys.stdout = real_stdout

            emit({"id": req_id, "lines": collected})
        except Exception as err:
            emit({"id": req_id, "error": str(err)})
    return 0


if __name__ == "__main__":
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")

    args = sys.argv[1:]
    if "--check" in args:
        sys.exit(check_environment())
    if "--mock" in args:
        run_mock_worker()
        sys.exit(0)
    sys.exit(run_paddlex_worker())
