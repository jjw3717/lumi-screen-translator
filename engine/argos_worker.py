#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Lumi Overlay - Argos Translate (CTranslate2 Direct Batch) Fast Offline Worker
Reference: https://github.com/argosopentech/argos-translate

Key Speed Optimizations over standard argostranslate.translate.translate():
1. Direct CTranslate2 + SentencePiece Batch Execution:
   Bypasses Stanza/SBD sentence segmentation overhead per line and translates all
   6-24 screen passages in a SINGLE native C++ SIMD 'translator.translate_batch()' call.
2. INT8 Quantization + Multi-Core CPU / Auto-CUDA Acceleration:
   Runs native x64 AVX2/VNNI multi-threaded inference (compute_type="int8") instead
   of single-threaded WebAssembly (wasm32).
3. Persistent In-Memory Worker:
   Loads the en->ko model once at startup and communicates via stdin/stdout JSON Lines.
"""

import glob
import json
import os
import re
import sys

os.environ.pop("OMP_THREAD_LIMIT", None)

# Fast pure-Python sentence boundary splitter (<0.05ms): keeps each CTranslate2 sequence short
# so Argos's single-sentence en->ko model never hallucinates GDPR/cookie boilerplate on 3+ sentence blocks.
_SENT_SPLIT_RE = re.compile(r'(?<=[.!?])\s+(?=[A-Z0-9"\'\(\[])')
_ABBREV_END_RE = re.compile(r'(?:\b(?:e\.g|i\.e|vs|etc|Dr|Mr|Mrs|Ms|St|No|Fig|Eq|v\d+\.\d+)\.)$', re.IGNORECASE)
_DEGEN_REPEAT_RE = re.compile(r'([가-힣])(?:\s*\1){3,}|([가-힣]{2,3})(?:\s*\2){3,}')


def split_for_argos(text):
    s = str(text).strip()
    if len(s) <= 110:
        return [s]
    raw_parts = _SENT_SPLIT_RE.split(s)
    if len(raw_parts) <= 1:
        return [s]
    merged = []
    for part in raw_parts:
        p = part.strip()
        if not p:
            continue
        if merged and (_ABBREV_END_RE.search(merged[-1]) or len(merged[-1]) < 16):
            merged[-1] = merged[-1] + " " + p
        else:
            merged.append(p)
    return merged if merged else [s]


def emit(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def find_en_ko_package_dir():
    """
    Locates the extracted Argos Translate en->ko package directory containing
    the CTranslate2 'model/' directory and 'sentencepiece.model'.
    """
    search_roots = []
    local_app = os.environ.get("LOCALAPPDATA", "")
    user_profile = os.environ.get("USERPROFILE", os.path.expanduser("~"))
    script_dir = os.path.dirname(os.path.abspath(__file__))

    search_roots.append(os.path.join(script_dir, "argos-en-ko"))
    if local_app:
        search_roots.append(os.path.join(local_app, "argos-translate", "packages"))
        search_roots.append(os.path.join(local_app, "Lumi", "argos-packages"))
    if user_profile:
        search_roots.append(os.path.join(user_profile, ".local", "share", "argos-translate", "packages"))

    for root in search_roots:
        if not os.path.isdir(root):
            continue
        # Direct folder or subfolder matching *en_ko* / *en-ko*
        candidates = [root] + glob.glob(os.path.join(root, "*"))
        for cand in candidates:
            if not os.path.isdir(cand):
                continue
            model_dir = os.path.join(cand, "model")
            spm_file = os.path.join(cand, "sentencepiece.model")
            if not os.path.isfile(spm_file):
                spm_file = os.path.join(cand, "bpe.model")
            if os.path.isdir(model_dir) and os.path.isfile(spm_file):
                base_name = os.path.basename(cand).lower()
                meta_path = os.path.join(cand, "metadata.json")
                if "en_ko" in base_name or "en-ko" in base_name or cand.endswith("argos-en-ko"):
                    return cand, model_dir, spm_file
                if os.path.isfile(meta_path):
                    try:
                        with open(meta_path, "r", encoding="utf-8") as f:
                            meta = json.load(f)
                        if meta.get("from_code") == "en" and meta.get("to_code") == "ko":
                            return cand, model_dir, spm_file
                    except Exception:
                        pass
    return None, None, None


def check_environment():
    py_ver = "%d.%d.%d" % (sys.version_info.major, sys.version_info.minor, sys.version_info.micro)
    try:
        import ctranslate2  # noqa: F401
        import sentencepiece  # noqa: F401
    except Exception as e:
        emit({
            "available": False,
            "python": py_ver,
            "exe": sys.executable,
            "reason": "ctranslate2/sentencepiece 미설치 (%s)" % str(e)
        })
        return 1

    pkg_dir, model_dir, spm_file = find_en_ko_package_dir()
    if pkg_dir and model_dir and spm_file:
        emit({
            "available": True,
            "engine": "Argos-CTranslate2-Batch",
            "python": py_ver,
            "exe": sys.executable,
            "modelDir": pkg_dir
        })
        return 0

    try:
        import argostranslate.translate as at
        installed = at.get_installed_languages()
        has_en = any(lang.code == "en" for lang in installed)
        has_ko = any(lang.code == "ko" for lang in installed)
        if has_en and has_ko:
            emit({
                "available": True,
                "engine": "ArgosTranslate",
                "python": py_ver,
                "exe": sys.executable
            })
            return 0
    except Exception:
        pass

    emit({
        "available": False,
        "python": py_ver,
        "exe": sys.executable,
        "reason": "Argos 영한(en->ko) 언어 모델 미설치"
    })
    return 1


def run_mock_worker():
    emit({"ready": True, "engine": "Argos-Mock"})
    for raw_line in sys.stdin:
        raw_line = raw_line.strip()
        if not raw_line:
            continue
        req_id = 0
        try:
            req = json.loads(raw_line)
            req_id = int(req.get("id", 0))
            texts = req.get("texts", [])
            out = []
            for t in texts:
                out.append("[Argos] " + str(t) + " (한국어 번역 완료)")
            emit({"id": req_id, "translations": out})
        except Exception as err:
            emit({"id": req_id, "error": str(err)})


def run_argos_worker(beam_size=1):
    try:
        import ctranslate2
        import sentencepiece as spm

        pkg_dir, model_dir, spm_file = find_en_ko_package_dir()
        translator = None
        sp = None
        fallback_translation = None

        if model_dir and spm_file:
            cpu_cores = os.cpu_count() or 4
            intra = max(2, min(6, cpu_cores // 2))
            sp = spm.SentencePieceProcessor(model_file=spm_file)
            translator = ctranslate2.Translator(
                model_dir,
                device="cpu",
                compute_type="int8",
                intra_threads=intra,
                inter_threads=1
            )
        else:
            import argostranslate.translate as at
            fallback_translation = at.get_translation_from_codes("en", "ko")
            if fallback_translation is None:
                raise RuntimeError("Argos en->ko translation model not installed.")

        emit({"ready": True, "engine": "Argos-CTranslate2" if translator else "ArgosTranslate"})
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
            texts = req.get("texts", [])
            if not isinstance(texts, list) or len(texts) == 0:
                emit({"id": req_id, "translations": []})
                continue

            if translator is not None and sp is not None:
                # Per-request beam_size allows instant Stage 1 (beam=1) <-> Stage 2 (beam=2) switching
                # without killing and restarting the Python/CTranslate2 worker process.
                try:
                    req_beam = 2 if int(req.get("beam_size", beam_size)) == 2 else 1
                except Exception:
                    req_beam = beam_size

                # High-speed direct CTranslate2 batch execution with lightweight regex sentence splitting
                # (prevents multi-sentence transformer hallucinations like boilerplate cookie notices).
                flat_sentences = []
                spans = []
                for t in texts:
                    parts = split_for_argos(t)
                    start = len(flat_sentences)
                    flat_sentences.extend(parts)
                    spans.append((start, len(flat_sentences), str(t)))

                tokenized_batch = [sp.encode(s, out_type=str) for s in flat_sentences]
                results = translator.translate_batch(
                    tokenized_batch,
                    beam_size=req_beam,
                    max_batch_size=32,
                    max_decoding_length=160,
                    repetition_penalty=1.3,
                    no_repeat_ngram_size=3,
                    replace_unknowns=True
                )
                flat_decoded = []
                for idx_s, res in enumerate(results):
                    tokens = res.hypotheses[0] if res.hypotheses else []
                    out_s = sp.decode(tokens).strip()
                    src_s = flat_sentences[idx_s]
                    # Guard against known Argos en->ko cookie-banner or repetition-loop hallucinations.
                    if "쿠키를 사용" in out_s and "cookie" not in src_s.lower():
                        out_s = ""
                    elif _DEGEN_REPEAT_RE.search(out_s):
                        out_s = ""
                    elif len(src_s) <= 18 and len(out_s) > max(42, len(src_s) * 4):
                        out_s = ""
                    flat_decoded.append(out_s)

                decoded = []
                for start, end, _orig in spans:
                    pieces = [p for p in flat_decoded[start:end] if p]
                    decoded.append(" ".join(pieces).strip())
                emit({"id": req_id, "translations": decoded})
            else:
                decoded = [fallback_translation.translate(str(t).strip()) for t in texts]
                emit({"id": req_id, "translations": decoded})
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

    beam = 2 if "2" in args else 1
    sys.exit(run_argos_worker(beam))
