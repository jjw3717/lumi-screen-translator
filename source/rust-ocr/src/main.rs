use base64::Engine as _;
use ort::environment::Environment;
use ort::ep;
use ort::session::{builder::GraphOptimizationLevel, Session};
use ort::value::Tensor;
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, VecDeque};
use std::env;
use std::ffi::c_void;
use std::fs;
use std::io::{self, BufRead, BufReader, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::Instant;

const CROP_CACHE_LIMIT: usize = 512;
const DET_THRESH: f32 = 0.30;
const DET_BOX_THRESH: f32 = 0.50;
const DET_UNCLIP_RATIO: f32 = 1.60;
const REC_HEIGHT: usize = 48;
const REC_BATCH_SIZE: usize = 16;

// 손잡이: 시험할 때 환경 변수로 바꿔 볼 수 있는 값(없으면 기본값)
struct Tun {
    det_max_side: f32, // 글 자리 찾기 때 그림의 긴 변을 이 크기까지만 줄인다
    rec_batch: usize,  // 글자 읽기 한 묶음의 줄 수
    rec_max_w: usize,  // 글자 읽기 그림의 가장 큰 너비(높이 48 기준)
    split_w: usize,    // 이보다 긴 줄은 낱말 사이에서 잘라 따로 읽는다(0 = 자르지 않음)
    timing: bool,      // 결과에 걸린 시간을 붙인다(시험용)
    bottom_pct: f32,   // 줄 상자 아래쪽을 넓히는 정도(위쪽 대비 %)
    cpu_help: bool,    // 그래픽 카드로 읽을 때 CPU 도 같이 읽는다
    cpu_batch: usize,  // CPU 일꾼 하나가 한 번에 읽는 줄 수
    cpu_workers: usize, // CPU 일꾼 수(여러 개로 나누면 오히려 느렸다 → 기본 1)
    cpu_threads: usize, // CPU 일꾼 하나의 스레드 수(0 = 코어 수의 절반, 2~8)
    no_cache: bool,    // 조각 기억을 쓰지 않는다(시험용: 같은 그림을 다시 읽는 시간을 재려고)
}

fn env_num(name: &str, default: usize) -> usize {
    env::var(name).ok().and_then(|v| v.trim().parse::<usize>().ok()).unwrap_or(default)
}

fn tun() -> &'static Tun {
    static T: OnceLock<Tun> = OnceLock::new();
    T.get_or_init(|| Tun {
        det_max_side: env_num("LUMI_DET_MAX_SIDE", 1600).clamp(320, 4096) as f32,
        rec_batch: env_num("LUMI_REC_BATCH", REC_BATCH_SIZE).clamp(1, 128),
        rec_max_w: env_num("LUMI_REC_MAX_W", 1280).clamp(64, 4096),
        split_w: env_num("LUMI_REC_SPLIT_W", 480),
        timing: env::var("LUMI_OCR_TIMING").unwrap_or_default() == "1",
        bottom_pct: env_num("LUMI_DET_BOTTOM_PCT", 35).clamp(0, 200) as f32 / 100.0,
        cpu_help: env_num("LUMI_REC_CPU_HELP", 1) != 0,
        cpu_batch: env_num("LUMI_REC_CPU_BATCH", 4).clamp(1, 32),
        cpu_workers: env_num("LUMI_REC_CPU_WORKERS", 1).clamp(1, 32),
        cpu_threads: env_num("LUMI_REC_CPU_THREADS", 0).min(64),
        no_cache: env_num("LUMI_REC_NOCACHE", 0) != 0,
    })
}

#[derive(Default, Clone, Copy)]
struct Stat {
    det_ms: f32,
    det_run_ms: f32,
    rec_ms: f32,
    rec_run_ms: f32,
    boxes: usize,
    pieces: usize,
    batches: usize,
    cpu_batches: usize,
}

#[derive(Serialize, Clone)]
struct OcrLine {
    text: String,
    x: i32,
    y: i32,
    w: i32,
    h: i32,
    conf: f32,
}

#[derive(Deserialize)]
struct JsonRequest {
    id: u32,
    #[serde(default)]
    png: String,
    #[serde(default, rename = "mockText")]
    mock_text: Option<String>,
    #[serde(default)]
    stream: bool,
    #[serde(default, rename = "focusY")]
    focus_y: Option<i32>,
    #[serde(default, rename = "skipBoxes")]
    skip_boxes: Option<Vec<Vec<i32>>>,
}

#[derive(Clone, Copy)]
struct RectBox {
    x1: i32,
    y1: i32,
    x2: i32,
    y2: i32,
}

// ============================================================================
// DXGI Best-GPU Auto-Selector (AMD / NVIDIA / Intel - highest Dedicated VRAM)
// Automatically picks the fastest discrete/integrated hardware GPU on any PC,
// skipping software renderers and virtual display adapters (e.g. Parsec).
// ============================================================================
#[repr(C)]
struct Guid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

#[repr(C)]
struct Luid {
    low_part: u32,
    high_part: i32,
}

#[repr(C)]
struct DxgiAdapterDesc1 {
    description: [u16; 128],
    vendor_id: u32,
    device_id: u32,
    sub_sys_id: u32,
    revision: u32,
    dedicated_video_memory: usize,
    dedicated_system_memory: usize,
    shared_system_memory: usize,
    adapter_luid: Luid,
    flags: u32,
}

fn select_best_dxgi_gpu() -> (i32, String) {
    const IID_IDXGIFACTORY1: Guid = Guid {
        data1: 0x770aae78,
        data2: 0xf26f,
        data3: 0x4dba,
        data4: [0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87],
    };
    const DXGI_ADAPTER_FLAG_SOFTWARE: u32 = 2;

    unsafe {
        let lib = match libloading::Library::new("dxgi.dll") {
            Ok(l) => l,
            Err(_) => return (0, "Default GPU".to_string()),
        };
        let create_fn: libloading::Symbol<
            unsafe extern "system" fn(*const Guid, *mut *mut c_void) -> i32,
        > = match lib.get(b"CreateDXGIFactory1\0") {
            Ok(f) => f,
            Err(_) => return (0, "Default GPU".to_string()),
        };

        let mut factory: *mut c_void = std::ptr::null_mut();
        if create_fn(&IID_IDXGIFACTORY1, &mut factory) < 0 || factory.is_null() {
            return (0, "Default GPU".to_string());
        }

        // IDXGIFactory1 vtable:
        // 0: QI, 1: AddRef, 2: Release, ..., 12: EnumAdapters1
        let f_vtable = *(factory as *const *const *const c_void);
        let enum_adapters1: unsafe extern "system" fn(*mut c_void, u32, *mut *mut c_void) -> i32 =
            std::mem::transmute(*f_vtable.add(12));
        let release_factory: unsafe extern "system" fn(*mut c_void) -> u32 =
            std::mem::transmute(*f_vtable.add(2));

        let mut best_id: i32 = 0;
        let mut best_score: u128 = 0;
        let mut best_name = "Default GPU".to_string();

        for idx in 0u32..16u32 {
            let mut adapter: *mut c_void = std::ptr::null_mut();
            let hr = enum_adapters1(factory, idx, &mut adapter);
            if hr < 0 || adapter.is_null() {
                break;
            }
            let a_vtable = *(adapter as *const *const *const c_void);
            // IDXGIAdapter1 vtable: 2: Release, 10: GetDesc1
            let get_desc1: unsafe extern "system" fn(*mut c_void, *mut DxgiAdapterDesc1) -> i32 =
                std::mem::transmute(*a_vtable.add(10));
            let release_adapter: unsafe extern "system" fn(*mut c_void) -> u32 =
                std::mem::transmute(*a_vtable.add(2));

            let mut desc: DxgiAdapterDesc1 = std::mem::zeroed();
            if get_desc1(adapter, &mut desc) >= 0 {
                let end = desc
                    .description
                    .iter()
                    .position(|&c| c == 0)
                    .unwrap_or(desc.description.len());
                let name = String::from_utf16_lossy(&desc.description[..end]).trim().to_string();
                let lower = name.to_lowercase();
                let is_software = (desc.flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0
                    || lower.contains("microsoft basic")
                    || lower.contains("parsec")
                    || lower.contains("virtual");
                if !is_software {
                    // Prioritize DedicatedVideoMemory heavily, break ties with SharedSystemMemory.
                    let score = (desc.dedicated_video_memory as u128) * 1000
                        + (desc.shared_system_memory as u128);
                    if score > best_score {
                        best_score = score;
                        best_id = idx as i32;
                        best_name = name;
                    }
                }
            }
            release_adapter(adapter);
        }
        release_factory(factory);
        (best_id, best_name)
    }
}

// ============================================================================
// Fast In-Memory Crop-Hash LRU Cache (512 entries, <0.01ms lookup)
// ============================================================================
struct CropCache {
    map: HashMap<(u32, u32, u64), (String, f32)>,
    order: VecDeque<(u32, u32, u64)>,
}

impl CropCache {
    fn new() -> Self {
        Self {
            map: HashMap::with_capacity(CROP_CACHE_LIMIT + 16),
            order: VecDeque::with_capacity(CROP_CACHE_LIMIT + 16),
        }
    }

    fn get(&self, key: &(u32, u32, u64)) -> Option<&(String, f32)> {
        self.map.get(key)
    }

    fn put(&mut self, key: (u32, u32, u64), val: (String, f32)) {
        if !self.map.contains_key(&key) {
            if self.order.len() >= CROP_CACHE_LIMIT {
                if let Some(old) = self.order.pop_front() {
                    self.map.remove(&old);
                }
            }
            self.order.push_back(key);
        }
        self.map.insert(key, val);
    }
}

#[inline]
fn compute_crop_hash(bgra: &[u8], stride_px: usize, x1: usize, y1: usize, x2: usize, y2: usize) -> (u32, u32, u64) {
    let w = x2 - x1;
    let h = y2 - y1;
    let step_y = (h / 8).max(1);
    let step_x = (w / 28).max(1);
    // FNV-1a 64-bit over strided BGR pixels
    let mut hash: u64 = 0xcbf29ce484222325;
    let mut y = y1;
    while y < y2 {
        let row_base = y * stride_px;
        let mut x = x1;
        while x < x2 {
            let off = (row_base + x) * 4;
            let b = bgra[off] as u64;
            let g = bgra[off + 1] as u64;
            let r = bgra[off + 2] as u64;
            let packed = b | (g << 8) | (r << 16);
            hash ^= packed;
            hash = hash.wrapping_mul(0x100000001b3);
            x += step_x;
        }
        y += step_y;
    }
    (w as u32, h as u32, hash)
}

// ============================================================================
// Pure-Rust Fast Image Preprocessing & DBNet Box Extraction
// ============================================================================
fn preprocess_det_bgra(bgra: &[u8], w: usize, h: usize) -> (Vec<f32>, usize, usize) {
    // 긴 변을 det_max_side(기본 1600)까지만 줄인다. 1280 으로 줄였을 때는 작은 회색 글의 끝이 잘렸다.
    // 크기는 32 의 배수로 맞춘다(가장 작게는 64).
    let max_side = w.max(h) as f32;
    let limit = tun().det_max_side;
    let ratio = if max_side > limit {
        limit / max_side
    } else if (w.min(h) as f32) < 480.0 && max_side < 960.0 {
        // Gentle boost only for tiny regions while capping max side at 960
        (480.0 / (w.min(h) as f32)).min(960.0 / max_side).min(1.5)
    } else {
        1.0
    };

    let dst_w = (((w as f32 * ratio) / 32.0).round() as usize).max(2) * 32;
    let dst_h = (((h as f32 * ratio) / 32.0).round() as usize).max(2) * 32;

    let plane = dst_w * dst_h;
    let mut out = vec![0.0f32; 3 * plane];
    let scale_x = w as f32 / dst_w as f32;
    let scale_y = h as f32 / dst_h as f32;
    let norm = 2.0f32 / 255.0f32;

    // Parallel row bilinear resize + BGR normalization: (v / 255 - 0.5) / 0.5
    let (ch_b, rest) = out.split_at_mut(plane);
    let (ch_g, ch_r) = rest.split_at_mut(plane);

    ch_b.par_chunks_mut(dst_w)
        .zip(ch_g.par_chunks_mut(dst_w))
        .zip(ch_r.par_chunks_mut(dst_w))
        .enumerate()
        .for_each(|(dy, ((row_b, row_g), row_r))| {
            let fy = ((dy as f32 + 0.5) * scale_y - 0.5).clamp(0.0, (h - 1) as f32);
            let y0 = fy as usize;
            let y1 = (y0 + 1).min(h - 1);
            let wy1 = fy - y0 as f32;
            let wy0 = 1.0 - wy1;
            let r0 = y0 * w;
            let r1 = y1 * w;

            for dx in 0..dst_w {
                let fx = ((dx as f32 + 0.5) * scale_x - 0.5).clamp(0.0, (w - 1) as f32);
                let x0 = fx as usize;
                let x1 = (x0 + 1).min(w - 1);
                let wx1 = fx - x0 as f32;
                let wx0 = 1.0 - wx1;

                let o00 = (r0 + x0) * 4;
                let o01 = (r0 + x1) * 4;
                let o10 = (r1 + x0) * 4;
                let o11 = (r1 + x1) * 4;

                let w00 = wy0 * wx0;
                let w01 = wy0 * wx1;
                let w10 = wy1 * wx0;
                let w11 = wy1 * wx1;

                let b = bgra[o00] as f32 * w00
                    + bgra[o01] as f32 * w01
                    + bgra[o10] as f32 * w10
                    + bgra[o11] as f32 * w11;
                let g = bgra[o00 + 1] as f32 * w00
                    + bgra[o01 + 1] as f32 * w01
                    + bgra[o10 + 1] as f32 * w10
                    + bgra[o11 + 1] as f32 * w11;
                let r = bgra[o00 + 2] as f32 * w00
                    + bgra[o01 + 2] as f32 * w01
                    + bgra[o10 + 2] as f32 * w10
                    + bgra[o11 + 2] as f32 * w11;

                row_b[dx] = b * norm - 1.0;
                row_g[dx] = g * norm - 1.0;
                row_r[dx] = r * norm - 1.0;
            }
        });

    (out, dst_w, dst_h)
}

fn postprocess_det_boxes(prob: &[f32], map_w: usize, map_h: usize, orig_w: usize, orig_h: usize) -> Vec<RectBox> {
    let total = map_w * map_h;
    if prob.len() < total {
        return Vec::new();
    }

    let mut visited = vec![0u8; total];
    let mut queue: VecDeque<usize> = VecDeque::with_capacity(512);
    let mut boxes = Vec::new();
    let sx = orig_w as f32 / map_w as f32;
    let sy = orig_h as f32 / map_h as f32;

    for y in 0..map_h {
        let row = y * map_w;
        for x in 0..map_w {
            let idx = row + x;
            if visited[idx] != 0 || prob[idx] <= DET_THRESH {
                continue;
            }
            visited[idx] = 1;
            queue.clear();
            queue.push_back(idx);

            let mut min_x = x;
            let mut max_x = x;
            let mut min_y = y;
            let mut max_y = y;
            let mut count = 0usize;
            let mut sum_prob = 0.0f32;

            while let Some(cur) = queue.pop_front() {
                let cy = cur / map_w;
                let cx = cur - cy * map_w;
                if cx < min_x { min_x = cx; }
                if cx > max_x { max_x = cx; }
                if cy < min_y { min_y = cy; }
                if cy > max_y { max_y = cy; }
                count += 1;
                sum_prob += prob[cur];

                if cx > 0 {
                    let n = cur - 1;
                    if visited[n] == 0 && prob[n] > DET_THRESH {
                        visited[n] = 1;
                        queue.push_back(n);
                    }
                }
                if cx + 1 < map_w {
                    let n = cur + 1;
                    if visited[n] == 0 && prob[n] > DET_THRESH {
                        visited[n] = 1;
                        queue.push_back(n);
                    }
                }
                if cy > 0 {
                    let n = cur - map_w;
                    if visited[n] == 0 && prob[n] > DET_THRESH {
                        visited[n] = 1;
                        queue.push_back(n);
                    }
                }
                if cy + 1 < map_h {
                    let n = cur + map_w;
                    if visited[n] == 0 && prob[n] > DET_THRESH {
                        visited[n] = 1;
                        queue.push_back(n);
                    }
                }
            }

            let bw = (max_x - min_x + 1) as f32;
            let bh = (max_y - min_y + 1) as f32;
            if bw < 3.0 || bh < 3.0 || count < 6 {
                continue;
            }
            let mean_score = sum_prob / count as f32;
            if mean_score < DET_BOX_THRESH {
                continue;
            }

            // DBNet axis-aligned unclip expansion: keep horizontal generous for crisp first/last chars,
            // but keep vertical tight so tightly-spaced web body lines / lists never bleed into neighbors.
            let area = bw * bh;
            let perim = 2.0 * (bw + bh);
            let expand = (area * DET_UNCLIP_RATIO / perim).clamp(1.2, bh * 0.90);
            let ex_x = expand * 1.00;
            let ex_y = (expand * 0.55).min(bh * 0.45);

            let ox1 = (((min_x as f32 - ex_x) * sx).floor() as i32).clamp(0, orig_w as i32 - 1);
            let oy1 = (((min_y as f32 - ex_y) * sy).floor() as i32).clamp(0, orig_h as i32 - 1);
            let ox2 = (((max_x as f32 + 1.0 + ex_x) * sx).ceil() as i32).clamp(ox1 + 1, orig_w as i32);
            let oy2 = (((max_y as f32 + 1.0 + ex_y * tun().bottom_pct) * sy).ceil() as i32).clamp(oy1 + 1, orig_h as i32);

            if (ox2 - ox1) >= 6 && (oy2 - oy1) >= 6 {
                boxes.push(RectBox {
                    x1: ox1,
                    y1: oy1,
                    x2: ox2,
                    y2: oy2,
                });
            }
        }
    }

    // Strict total-order reading sort (100% panic-free on Rust 1.81+ driftsort):
    // 1) Sort strictly by (y1, x1)
    // 2) Group into visual rows using a stable anchor y1 and sort each row strictly by x1.
    boxes.sort_by_key(|b| (b.y1, b.x1));
    let mut ordered: Vec<RectBox> = Vec::with_capacity(boxes.len());
    let mut row_buf: Vec<RectBox> = Vec::new();
    let mut row_anchor_y: i32 = 0;
    let mut row_anchor_h: i32 = 16;

    for b in boxes {
        let bh = (b.y2 - b.y1).max(8);
        if row_buf.is_empty() {
            row_anchor_y = b.y1;
            row_anchor_h = bh;
            row_buf.push(b);
        } else {
            let row_tol = (row_anchor_h.min(bh) / 2).max(8);
            if (b.y1 - row_anchor_y).abs() <= row_tol {
                row_buf.push(b);
            } else {
                row_buf.sort_by_key(|r| r.x1);
                ordered.append(&mut row_buf);
                row_anchor_y = b.y1;
                row_anchor_h = bh;
                row_buf.push(b);
            }
        }
    }
    if !row_buf.is_empty() {
        row_buf.sort_by_key(|r| r.x1);
        ordered.append(&mut row_buf);
    }
    ordered
}

fn is_covered_by_skip_boxes(b: RectBox, skips: &[RectBox]) -> bool {
    let bw = (b.x2 - b.x1) as i64;
    let bh = (b.y2 - b.y1) as i64;
    let area = bw * bh;
    if area <= 0 {
        return false;
    }
    for s in skips {
        let ix1 = b.x1.max(s.x1);
        let iy1 = b.y1.max(s.y1);
        let ix2 = b.x2.min(s.x2);
        let iy2 = b.y2.min(s.y2);
        if ix2 <= ix1 || iy2 <= iy1 {
            continue;
        }
        let inter = (ix2 - ix1) as i64 * (iy2 - iy1) as i64;
        if inter * 100 >= area * 72 && ((s.y2 - s.y1) as i64) <= (bh * 2 + 12).max(56) {
            return true;
        }
    }
    false
}

fn prepare_rec_batch(
    bgra: &[u8],
    img_w: usize,
    batch_boxes: &[RectBox],
) -> (Vec<f32>, usize, usize) {
    let batch_len = batch_boxes.len();
    let mut target_ws = Vec::with_capacity(batch_len);
    let mut max_w = 48usize;
    for b in batch_boxes {
        let cw = (b.x2 - b.x1).max(1) as f32;
        let ch = (b.y2 - b.y1).max(1) as f32;
        let tw = ((cw * (REC_HEIGHT as f32) / ch).ceil() as usize).clamp(16, tun().rec_max_w);
        if tw > max_w {
            max_w = tw;
        }
        target_ws.push(tw);
    }
    // Quantize width to multiple of 32 so DirectML shader cache hits maximize!
    let padded_w = ((max_w + 31) / 32) * 32;
    let sample_stride = 3 * REC_HEIGHT * padded_w;
    let plane = REC_HEIGHT * padded_w;
    // Zero-padded (normalized value 0.0 matches RapidOCR padding)
    let mut tensor = vec![0.0f32; batch_len * sample_stride];
    let norm = 2.0f32 / 255.0f32;

    tensor
        .par_chunks_mut(sample_stride)
        .enumerate()
        .for_each(|(bi, sample)| {
            let b = batch_boxes[bi];
            let tw = target_ws[bi].min(padded_w);
            let x1 = b.x1 as usize;
            let y1 = b.y1 as usize;
            let cw = (b.x2 - b.x1) as usize;
            let ch = (b.y2 - b.y1) as usize;
            let sx = cw as f32 / tw as f32;
            let sy = ch as f32 / REC_HEIGHT as f32;

            let (ch_b, rest) = sample.split_at_mut(plane);
            let (ch_g, ch_r) = rest.split_at_mut(plane);

            for dy in 0..REC_HEIGHT {
                let fy = ((dy as f32 + 0.5) * sy - 0.5).clamp(0.0, (ch - 1) as f32);
                let y0 = y1 + fy as usize;
                let y1_c = (y0 + 1).min(y1 + ch - 1);
                let wy1 = fy - (fy as usize) as f32;
                let wy0 = 1.0 - wy1;
                let r0 = y0 * img_w;
                let r1 = y1_c * img_w;
                let dst_row = dy * padded_w;

                for dx in 0..tw {
                    let fx = ((dx as f32 + 0.5) * sx - 0.5).clamp(0.0, (cw - 1) as f32);
                    let x0 = x1 + fx as usize;
                    let x1_c = (x0 + 1).min(x1 + cw - 1);
                    let wx1 = fx - (fx as usize) as f32;
                    let wx0 = 1.0 - wx1;

                    let o00 = (r0 + x0) * 4;
                    let o01 = (r0 + x1_c) * 4;
                    let o10 = (r1 + x0) * 4;
                    let o11 = (r1 + x1_c) * 4;

                    let w00 = wy0 * wx0;
                    let w01 = wy0 * wx1;
                    let w10 = wy1 * wx0;
                    let w11 = wy1 * wx1;

                    let vb = bgra[o00] as f32 * w00
                        + bgra[o01] as f32 * w01
                        + bgra[o10] as f32 * w10
                        + bgra[o11] as f32 * w11;
                    let vg = bgra[o00 + 1] as f32 * w00
                        + bgra[o01 + 1] as f32 * w01
                        + bgra[o10 + 1] as f32 * w10
                        + bgra[o11 + 1] as f32 * w11;
                    let vr = bgra[o00 + 2] as f32 * w00
                        + bgra[o01 + 2] as f32 * w01
                        + bgra[o10 + 2] as f32 * w10
                        + bgra[o11 + 2] as f32 * w11;

                    ch_b[dst_row + dx] = vb * norm - 1.0;
                    ch_g[dst_row + dx] = vg * norm - 1.0;
                    ch_r[dst_row + dx] = vr * norm - 1.0;
                }
            }
        });

    (tensor, batch_len, padded_w)
}

// 긴 줄을 낱말 사이 빈칸에서 잘라 여러 조각으로 나눈다.
// 글자 읽기 그림은 너비에 한도가 있어, 아주 긴 줄을 통째로 넣으면 가로로 찌그러져 못 읽는다.
// 돌려주는 값: (조각 상자, 앞 조각과 이을 때 빈칸을 넣는가)
fn split_wide_box(bgra: &[u8], img_w: usize, b: RectBox, split_w: usize) -> Vec<(RectBox, bool)> {
    let cw = (b.x2 - b.x1).max(1) as usize;
    let ch = (b.y2 - b.y1).max(1) as usize;
    let tw = (cw * REC_HEIGHT + ch - 1) / ch;
    if split_w == 0 || tw <= split_w || ch < 6 {
        return vec![(b, false)];
    }
    let max_src = ((split_w * ch) / REC_HEIGHT).max(ch * 4); // 한 조각의 가장 큰 너비(원래 그림 픽셀)
    let x1 = b.x1 as usize;
    let y1 = b.y1 as usize;
    // 세로로 색이 한결같은 칸 = 글자가 없는 칸. 가운데 띠(밑줄·쉼표 높이를 뺀 곳)와 전체 높이를 따로 본다
    let zt = y1 + ch * 10 / 100;
    let zb = (y1 + ch * 72 / 100).max(zt + 2).min(y1 + ch);
    let mut zone_blank = vec![false; cw];
    let mut full_blank = vec![false; cw];
    for dx in 0..cw {
        let x = x1 + dx;
        let (mut lo_z, mut hi_z, mut lo_f, mut hi_f) = (255i32, 0i32, 255i32, 0i32);
        for y in y1..(y1 + ch) {
            let off = (y * img_w + x) * 4;
            let l = (bgra[off] as i32 + 2 * bgra[off + 1] as i32 + bgra[off + 2] as i32) >> 2;
            if l < lo_f { lo_f = l; }
            if l > hi_f { hi_f = l; }
            if y >= zt && y < zb {
                if l < lo_z { lo_z = l; }
                if l > hi_z { hi_z = l; }
            }
        }
        zone_blank[dx] = hi_z - lo_z <= 24;
        full_blank[dx] = hi_f - lo_f <= 24;
    }
    let gap_min = ((ch * 20 + 50) / 100).max(4); // 낱말 사이 빈칸으로 볼 가장 작은 너비(글자 사이 틈 2~3px 보다 넓게)
    let mut out: Vec<(RectBox, bool)> = Vec::new();
    let mut start = 0usize;
    let mut space_before = false;
    while cw - start > max_src {
        let rem = cw - start;
        let n = (rem + max_src - 1) / max_src;
        let ideal = rem / n.max(1);
        let win_lo = start + ideal * 3 / 4;
        let win_hi = (start + max_src).min(start + ideal * 5 / 4).min(cw - 1);
        let target = start + ideal;
        // blank 에서 [lo, hi] 안의 빈칸 띠를 훑어: (알맞은 자리에 가장 가까운 넓은 띠, 가장 넓은 좁은 띠)
        let scan = |blank: &[bool], lo: usize, hi: usize| -> (Option<(usize, usize)>, Option<(usize, usize)>) {
            let mut best: Option<(usize, usize)> = None;
            let mut best_dist = usize::MAX;
            let mut any: Option<(usize, usize)> = None;
            let mut x = lo;
            while x <= hi {
                if !blank[x] {
                    x += 1;
                    continue;
                }
                let rs = x;
                while x <= hi && blank[x] {
                    x += 1;
                }
                let re = x;
                if re - rs >= gap_min {
                    let mid = (rs + re) / 2;
                    let d = if mid > target { mid - target } else { target - mid };
                    if d < best_dist {
                        best_dist = d;
                        best = Some((rs, re));
                    }
                }
                match any {
                    Some((s, e)) if e - s >= re - rs => {}
                    _ => any = Some((rs, re)),
                }
            }
            (best, any)
        };
        let wide_lo = start + ideal / 2;
        let wide_hi = (start + max_src).min(cw - 1);
        let (full_best, full_any) = scan(&full_blank, win_lo, win_hi);
        let (cut, spaced) = if let Some((rs, re)) = full_best {
            ((rs + re) / 2, true) // 낱말 사이 빈칸
        } else if let (Some((rs, re)), _) = scan(&full_blank, wide_lo, wide_hi) {
            ((rs + re) / 2, true) // 조금 더 넓게 찾은 낱말 사이 빈칸
        } else if let Some((rs, re)) = full_any {
            ((rs + re) / 2, false) // 글자 사이 좁은 틈(빈칸 없이 잇는다)
        } else if let (Some((rs, re)), _) = scan(&zone_blank, win_lo, win_hi) {
            ((rs + re) / 2, true) // 밑줄 그어진 줄: 가운데 띠만 보고 찾은 빈칸
        } else {
            (target, false)
        };
        let cut = cut.max(start + 1).min(cw - 1);
        out.push((
            RectBox { x1: b.x1 + start as i32, y1: b.y1, x2: b.x1 + cut as i32, y2: b.y2 },
            space_before,
        ));
        start = cut;
        space_before = spaced;
    }
    out.push((RectBox { x1: b.x1 + start as i32, y1: b.y1, x2: b.x2, y2: b.y2 }, space_before));
    out
}

fn ctc_decode(probs: &[f32], batch_len: usize, time_steps: usize, num_classes: usize, dict: &[String]) -> Vec<(String, f32)> {
    let mut results = Vec::with_capacity(batch_len);
    for b in 0..batch_len {
        let mut text = String::new();
        let mut conf_sum = 0.0f32;
        let mut conf_cnt = 0usize;
        let mut prev_idx: usize = 0;
        let base_b = b * time_steps * num_classes;

        for t in 0..time_steps {
            let base_t = base_b + t * num_classes;
            let mut best_idx = 0usize;
            let mut best_val = f32::NEG_INFINITY;
            for c in 0..num_classes {
                let v = probs[base_t + c];
                if v > best_val {
                    best_val = v;
                    best_idx = c;
                }
            }
            if best_idx != 0 && best_idx != prev_idx {
                if let Some(ch) = dict.get(best_idx) {
                    text.push_str(ch);
                    conf_sum += best_val;
                    conf_cnt += 1;
                }
            }
            prev_idx = best_idx;
        }
        let trimmed = text.trim().to_string();
        let score = if conf_cnt > 0 {
            (conf_sum / conf_cnt as f32).clamp(0.0, 1.0) * 100.0
        } else {
            0.0
        };
        // Drop pure symbol/caret/icon noise (e.g. "^^^^^", "~^~", "---") that has zero alphanumeric characters.
        if trimmed.is_empty() || !trimmed.chars().any(|c| c.is_alphanumeric()) {
            results.push((String::new(), 0.0));
        } else {
            results.push((trimmed, (score * 10.0).round() / 10.0));
        }
    }
    results
}

// ============================================================================
// OCR Runtime: DirectML GPU (Best DXGI Adapter) + Multi-Session CPU Fallback
// ============================================================================
enum RecBackend {
    DirectMl(Session),
    CpuPool(Vec<Mutex<Session>>),
}

struct RustOcrEngine {
    _ort_env: Environment,
    det_session: Session,
    rec_backend: RecBackend,
    dict: Vec<String>,
    cache: CropCache,
    engine_name: String,
    gpu_name: String,
    stat: Stat,
    rec_cpu_aux: Vec<Session>, // 그래픽 카드로 읽을 때 CPU 로 같이 읽는 일꾼들
}

impl RustOcrEngine {
    fn new(asset_dir: &Path) -> Result<Self, String> {
        let ort_dll = asset_dir.join("onnxruntime.dll");
        let det_path = asset_dir.join("ch_PP-OCRv4_det_mobile.onnx");
        let rec_path = asset_dir.join("en_PP-OCRv4_rec_mobile.onnx");
        let dict_path = asset_dir.join("en_dict.json");

        if !ort_dll.is_file() || !det_path.is_file() || !rec_path.is_file() || !dict_path.is_file() {
            return Err("Missing ONNX runtime or model files in engine\\rust-ocr".to_string());
        }

        let dict_text = fs::read_to_string(&dict_path).map_err(|e| format!("dict read: {}", e))?;
        let dict: Vec<String> = serde_json::from_str(&dict_text).map_err(|e| format!("dict parse: {}", e))?;

        let ort_env = ort::init_from(&ort_dll)
            .map_err(|e| format!("ort init_from: {}", e))?
            .build()
            .map_err(|e| format!("ort env build: {}", e))?;

        let disable_gpu = env::var("LUMI_DISABLE_GPU").unwrap_or_default() == "1";
        let (gpu_id, gpu_name) = select_best_dxgi_gpu();

        if !disable_gpu {
            if let Ok(mut engine) = Self::try_init_directml(ort_env.clone(), &det_path, &rec_path, dict.clone(), gpu_id, &gpu_name) {
                if engine.warmup().is_ok() {
                    return Ok(engine);
                }
            }
        }

        // Safe automatic multi-core CPU fallback (4 x 1-thread sessions)
        let mut cpu_engine = Self::init_cpu(ort_env, &det_path, &rec_path, dict)?;
        cpu_engine.warmup()?;
        Ok(cpu_engine)
    }

    fn try_init_directml(
        ort_env: Environment,
        det_path: &Path,
        rec_path: &Path,
        dict: Vec<String>,
        device_id: i32,
        gpu_name: &str,
    ) -> Result<Self, String> {
        let det_session = Session::builder(&ort_env)
            .map_err(|e| format!("det builder: {}", e))?
            .with_optimization_level(GraphOptimizationLevel::Level3)
            .map_err(|e| format!("det opt: {}", e))?
            .with_parallel_execution(false)
            .map_err(|e| format!("det par: {}", e))?
            .with_memory_pattern(false)
            .map_err(|e| format!("det mem: {}", e))?
            .with_execution_providers([
                ep::DirectML::default().with_device_id(device_id).build(),
                ep::CPU::default().build(),
            ])
            .map_err(|e| format!("det dml ep: {}", e))?
            .commit_from_file(det_path)
            .map_err(|e| format!("det load: {}", e))?;

        let rec_session = Session::builder(&ort_env)
            .map_err(|e| format!("rec builder: {}", e))?
            .with_optimization_level(GraphOptimizationLevel::Level3)
            .map_err(|e| format!("rec opt: {}", e))?
            .with_parallel_execution(false)
            .map_err(|e| format!("rec par: {}", e))?
            .with_memory_pattern(false)
            .map_err(|e| format!("rec mem: {}", e))?
            .with_execution_providers([
                ep::DirectML::default().with_device_id(device_id).build(),
                ep::CPU::default().build(),
            ])
            .map_err(|e| format!("rec dml ep: {}", e))?
            .commit_from_file(rec_path)
            .map_err(|e| format!("rec load: {}", e))?;

        // 그래픽 카드가 느린 PC(내장 그래픽)에서는 CPU 가 더 빨리 읽는다 → CPU 일꾼을 따로 두고 일을 나눠 읽는다
        let mut rec_cpu_aux: Vec<Session> = Vec::new();
        if tun().cpu_help {
            let cpus = std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4);
            let threads = if tun().cpu_threads > 0 { tun().cpu_threads } else { (cpus / 2).clamp(2, 8) };
            for _ in 0..tun().cpu_workers {
                match Self::build_cpu_rec(&ort_env, rec_path, threads) {
                    Ok(s) => rec_cpu_aux.push(s),
                    Err(_) => break,
                }
            }
        }

        Ok(Self {
            _ort_env: ort_env,
            det_session,
            rec_backend: RecBackend::DirectMl(rec_session),
            dict,
            cache: CropCache::new(),
            engine_name: "Rust-DirectML-GPU".to_string(),
            gpu_name: gpu_name.to_string(),
            stat: Stat::default(),
            rec_cpu_aux,
        })
    }

    fn build_cpu_rec(ort_env: &Environment, rec_path: &Path, threads: usize) -> Result<Session, String> {
        Session::builder(ort_env)
            .map_err(|e| format!("rec aux builder: {}", e))?
            .with_optimization_level(GraphOptimizationLevel::Level3)
            .map_err(|e| format!("rec aux opt: {}", e))?
            .with_intra_threads(threads)
            .map_err(|e| format!("rec aux thr: {}", e))?
            .with_execution_providers([ep::CPU::default().build()])
            .map_err(|e| format!("rec aux ep: {}", e))?
            .commit_from_file(rec_path)
            .map_err(|e| format!("rec aux load: {}", e))
    }

    fn init_cpu(ort_env: Environment, det_path: &Path, rec_path: &Path, dict: Vec<String>) -> Result<Self, String> {
        let cpus = std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4);
        let det_threads = (cpus / 4).clamp(2, 4);
        let num_workers = (cpus / 4).clamp(2, 4);

        let det_session = Session::builder(&ort_env)
            .map_err(|e| format!("det cpu builder: {}", e))?
            .with_optimization_level(GraphOptimizationLevel::Level3)
            .map_err(|e| format!("det cpu opt: {}", e))?
            .with_intra_threads(det_threads)
            .map_err(|e| format!("det cpu thr: {}", e))?
            .with_execution_providers([ep::CPU::default().build()])
            .map_err(|e| format!("det cpu ep: {}", e))?
            .commit_from_file(det_path)
            .map_err(|e| format!("det cpu load: {}", e))?;

        let mut pool = Vec::with_capacity(num_workers);
        for _ in 0..num_workers {
            let s = Session::builder(&ort_env)
                .map_err(|e| format!("rec cpu builder: {}", e))?
                .with_optimization_level(GraphOptimizationLevel::Level3)
                .map_err(|e| format!("rec cpu opt: {}", e))?
                .with_intra_threads(1)
                .map_err(|e| format!("rec cpu thr: {}", e))?
                .with_execution_providers([ep::CPU::default().build()])
                .map_err(|e| format!("rec cpu ep: {}", e))?
                .commit_from_file(rec_path)
                .map_err(|e| format!("rec cpu load: {}", e))?;
            pool.push(Mutex::new(s));
        }

        Ok(Self {
            _ort_env: ort_env,
            det_session,
            rec_backend: RecBackend::CpuPool(pool),
            dict,
            cache: CropCache::new(),
            engine_name: "Rust-ONNX-CPU-Parallel".to_string(),
            gpu_name: "CPU".to_string(),
            stat: Stat::default(),
            rec_cpu_aux: Vec::new(),
        })
    }

    fn warmup(&mut self) -> Result<(), String> {
        let warm = vec![255u8; 256 * 64 * 4];
        let (det_in, dw, dh) = preprocess_det_bgra(&warm, 256, 64);
        let tensor = Tensor::from_array(([1usize, 3, dh, dw], det_in))
            .map_err(|e| format!("warm det tensor: {}", e))?;
        let _ = self
            .det_session
            .run(ort::inputs![tensor])
            .map_err(|e| format!("warm det run: {}", e))?;

        let warm_box = [RectBox { x1: 8, y1: 8, x2: 200, y2: 48 }];
        let _ = self.run_rec_boxes(&warm, 256, &warm_box)?;
        Ok(())
    }

    fn run_det(&mut self, bgra: &[u8], w: usize, h: usize) -> Result<Vec<RectBox>, String> {
        let (det_in, dw, dh) = preprocess_det_bgra(bgra, w, h);
        let tensor = Tensor::from_array(([1usize, 3, dh, dw], det_in))
            .map_err(|e| format!("det tensor: {}", e))?;
        let t_run = Instant::now();
        let outputs = self
            .det_session
            .run(ort::inputs![tensor])
            .map_err(|e| format!("det run: {}", e))?;
        self.stat.det_run_ms += t_run.elapsed().as_secs_f32() * 1000.0;
        let (_, prob) = outputs[0]
            .try_extract_tensor::<f32>()
            .map_err(|e| format!("det extract: {}", e))?;
        Ok(postprocess_det_boxes(prob, dw, dh, w, h))
    }

    // 줄 상자들을 읽는다. 아주 긴 줄은 낱말 사이에서 잘라 조각마다 읽은 뒤 다시 잇는다.
    fn run_rec_boxes(&mut self, bgra: &[u8], img_w: usize, boxes: &[RectBox]) -> Result<Vec<(String, f32)>, String> {
        if boxes.is_empty() {
            return Ok(Vec::new());
        }
        let t_all = Instant::now();
        let split_w = tun().split_w;
        let mut flat: Vec<RectBox> = Vec::with_capacity(boxes.len() + 8);
        let mut spaces: Vec<bool> = Vec::with_capacity(boxes.len() + 8);
        let mut spans: Vec<(usize, usize)> = Vec::with_capacity(boxes.len());
        for b in boxes {
            let first = flat.len();
            for (piece, spaced) in split_wide_box(bgra, img_w, *b, split_w) {
                flat.push(piece);
                spaces.push(spaced);
            }
            spans.push((first, flat.len() - first));
        }
        self.stat.pieces += flat.len();
        let flat_res = self.run_rec_flat(bgra, img_w, &flat)?;
        let mut out: Vec<(String, f32)> = Vec::with_capacity(boxes.len());
        for (first, count) in spans {
            if count == 1 {
                out.push(flat_res[first].clone());
                continue;
            }
            let mut text = String::new();
            let (mut wsum, mut csum) = (0.0f32, 0.0f32);
            for k in first..(first + count) {
                let (t, c) = &flat_res[k];
                if t.is_empty() {
                    continue;
                }
                if !text.is_empty() && spaces[k] {
                    text.push(' ');
                }
                text.push_str(t);
                let n = t.chars().count() as f32;
                wsum += n;
                csum += c * n;
            }
            let conf = if wsum > 0.0 { ((csum / wsum) * 10.0).round() / 10.0 } else { 0.0 };
            out.push((text, conf));
        }
        self.stat.rec_ms += t_all.elapsed().as_secs_f32() * 1000.0;
        Ok(out)
    }

    fn run_rec_flat(&mut self, bgra: &[u8], img_w: usize, boxes: &[RectBox]) -> Result<Vec<(String, f32)>, String> {
        if boxes.is_empty() {
            return Ok(Vec::new());
        }
        let rec_batch = tun().rec_batch;
        let mut batches = 0usize;
        let mut cpu_batches = 0usize;
        let mut run_ms = 0.0f32;

        // Sort by aspect ratio (width/height) using strict f32::total_cmp so GPU batches have minimal padding waste.
        let mut order: Vec<usize> = (0..boxes.len()).collect();
        order.sort_by(|&a, &b| {
            let ra = (boxes[a].x2 - boxes[a].x1) as f32 / (boxes[a].y2 - boxes[a].y1).max(1) as f32;
            let rb = (boxes[b].x2 - boxes[b].x1) as f32 / (boxes[b].y2 - boxes[b].y1).max(1) as f32;
            ra.total_cmp(&rb)
        });

        let sorted_boxes: Vec<RectBox> = order.iter().map(|&i| boxes[i]).collect();
        let mut sorted_results: Vec<(String, f32)> = vec![(String::new(), 0.0); boxes.len()];

        match &mut self.rec_backend {
            RecBackend::DirectMl(session) => {
                // 일 나눠 읽기: 줄을 너비 차례로 세워 두고, 그래픽 카드는 넓은 쪽 끝에서 큰 묶음으로,
                // CPU 는 좁은 쪽 끝에서 작은 묶음으로 가져가 동시에 읽는다. 빠른 쪽이 저절로 더 많이 읽는다.
                let n = sorted_boxes.len();
                let dict_ref = &self.dict;
                let boxes_ref: &[RectBox] = &sorted_boxes;
                let cpu_batch = tun().cpu_batch;
                let aux: Vec<&mut Session> = if n >= 12 { self.rec_cpu_aux.iter_mut().collect() } else { Vec::new() };
                // 얼마 안 남았으면 그래픽 카드는 더 가져가지 않는다(큰 묶음 하나가 끝나기를 기다리느라 늦어지지 않게)
                let gpu_min_left = if aux.is_empty() { 1 } else { aux.len() * cpu_batch / 2 + 1 };
                let range = Mutex::new((0usize, n));
                let run_one = |sess: &mut Session, s: usize, e: usize| -> Result<(Vec<(String, f32)>, f32), String> {
                    let (data, b_len, pw) = prepare_rec_batch(bgra, img_w, &boxes_ref[s..e]);
                    let tensor = Tensor::from_array(([b_len, 3usize, REC_HEIGHT, pw], data))
                        .map_err(|e| format!("rec tensor: {}", e))?;
                    let t_run = Instant::now();
                    let outputs = sess.run(ort::inputs![tensor]).map_err(|e| format!("rec run: {}", e))?;
                    let ms = t_run.elapsed().as_secs_f32() * 1000.0;
                    let (shape, probs) = outputs[0]
                        .try_extract_tensor::<f32>()
                        .map_err(|e| format!("rec extract: {}", e))?;
                    Ok((ctc_decode(probs, b_len, shape[1] as usize, shape[2] as usize, dict_ref), ms))
                };
                let take_lo = |k: usize| -> Option<(usize, usize)> {
                    let mut r = range.lock().unwrap();
                    if r.0 >= r.1 {
                        return None;
                    }
                    let s = r.0;
                    let e = (s + k).min(r.1);
                    r.0 = e;
                    Some((s, e))
                };
                let take_hi = |k: usize, min_left: usize| -> Option<(usize, usize)> {
                    let mut r = range.lock().unwrap();
                    if r.1 <= r.0 || r.1 - r.0 < min_left {
                        return None;
                    }
                    let e = r.1;
                    let s = e.saturating_sub(k).max(r.0);
                    r.1 = s;
                    Some((s, e))
                };
                type Part = Vec<(usize, Vec<(String, f32)>)>;
                let run_ref = &run_one;
                let take_lo_ref = &take_lo;
                let (gpu_res, cpu_res): (Result<(Part, f32), String>, Result<Part, String>) = std::thread::scope(|sc| {
                    let helpers: Vec<_> = aux
                        .into_iter()
                        .map(|cpu| {
                            sc.spawn(move || -> Result<Part, String> {
                                let mut out: Part = Vec::new();
                                while let Some((s, e)) = take_lo_ref(cpu_batch) {
                                    let (dec, _ms) = run_ref(cpu, s, e)?;
                                    out.push((s, dec));
                                }
                                Ok(out)
                            })
                        })
                        .collect();
                    let mut out: Part = Vec::new();
                    let mut ms_sum = 0.0f32;
                    let mut gpu_err: Option<String> = None;
                    while let Some((s, e)) = take_hi(rec_batch, gpu_min_left) {
                        match run_ref(session, s, e) {
                            Ok((dec, ms)) => {
                                out.push((s, dec));
                                ms_sum += ms;
                            }
                            Err(er) => {
                                gpu_err = Some(er);
                                break;
                            }
                        }
                    }
                    let mut cpu_res: Result<Part, String> = Ok(Vec::new());
                    for h in helpers {
                        match h.join().unwrap_or_else(|_| Err("rec cpu thread".to_string())) {
                            Ok(mut part) => {
                                if let Ok(acc) = cpu_res.as_mut() {
                                    acc.append(&mut part);
                                }
                            }
                            Err(er) => cpu_res = Err(er),
                        }
                    }
                    (match gpu_err { Some(er) => Err(er), None => Ok((out, ms_sum)) }, cpu_res)
                });
                let (gpu_part, gpu_ms) = gpu_res?;
                let cpu_part = cpu_res?;
                batches += gpu_part.len() + cpu_part.len();
                cpu_batches += cpu_part.len();
                run_ms += gpu_ms;
                for (s, dec) in gpu_part.into_iter().chain(cpu_part.into_iter()) {
                    for (k, val) in dec.into_iter().enumerate() {
                        sorted_results[s + k] = val;
                    }
                }
            }
            RecBackend::CpuPool(pool) => {
                let n_workers = pool.len();
                let dict_ref = &self.dict;
                let chunks: Vec<(usize, &[RectBox])> = sorted_boxes
                    .chunks(4)
                    .enumerate()
                    .map(|(ci, ch)| (ci * 4, ch))
                    .collect();

                let batch_outputs: Result<Vec<(usize, Vec<(String, f32)>)>, String> = chunks
                    .par_iter()
                    .enumerate()
                    .map(|(job_i, &(base, chunk))| {
                        let (data, b_len, pw) = prepare_rec_batch(bgra, img_w, chunk);
                        let tensor = Tensor::from_array(([b_len, 3usize, REC_HEIGHT, pw], data))
                            .map_err(|e| format!("rec cpu tensor: {}", e))?;
                        let mut sess = pool[job_i % n_workers].lock().unwrap();
                        let outputs = sess
                            .run(ort::inputs![tensor])
                            .map_err(|e| format!("rec cpu run: {}", e))?;
                        let (shape, probs) = outputs[0]
                            .try_extract_tensor::<f32>()
                            .map_err(|e| format!("rec cpu extract: {}", e))?;
                        let decoded = ctc_decode(probs, b_len, shape[1] as usize, shape[2] as usize, dict_ref);
                        Ok((base, decoded))
                    })
                    .collect();

                for (base, decoded) in batch_outputs? {
                    for (k, val) in decoded.into_iter().enumerate() {
                        sorted_results[base + k] = val;
                    }
                }
            }
        }

        self.stat.batches += batches;
        self.stat.cpu_batches += cpu_batches;
        self.stat.rec_run_ms += run_ms;

        // Unsort back to original order
        let mut final_res = vec![(String::new(), 0.0f32); boxes.len()];
        for (sorted_pos, &orig_idx) in order.iter().enumerate() {
            final_res[orig_idx] = std::mem::take(&mut sorted_results[sorted_pos]);
        }
        Ok(final_res)
    }

    fn recognize_bgra<F>(
        &mut self,
        bgra: &[u8],
        w: usize,
        h: usize,
        skip_boxes: &[RectBox],
        stream: bool,
        focus_y: Option<i32>,
        mut emit_partial: F,
    ) -> Result<Vec<OcrLine>, String>
    where
        F: FnMut(&[OcrLine]),
    {
        self.stat = Stat::default();
        let t_det = Instant::now();
        let boxes = self.run_det(bgra, w, h)?;
        self.stat.det_ms = t_det.elapsed().as_secs_f32() * 1000.0;
        self.stat.boxes = boxes.len();
        if boxes.is_empty() {
            return Ok(Vec::new());
        }

        let mut cached_lines: Vec<(usize, OcrLine)> = Vec::new();
        let mut pending: Vec<(usize, RectBox, (u32, u32, u64))> = Vec::new();

        for (idx, b) in boxes.into_iter().enumerate() {
            if !skip_boxes.is_empty() && is_covered_by_skip_boxes(b, skip_boxes) {
                continue;
            }
            let hkey = compute_crop_hash(bgra, w, b.x1 as usize, b.y1 as usize, b.x2 as usize, b.y2 as usize);
            if let Some((txt, conf)) = if tun().no_cache { None } else { self.cache.get(&hkey) } {
                if !txt.is_empty() {
                    cached_lines.push((
                        idx,
                        OcrLine {
                            text: txt.clone(),
                            x: b.x1,
                            y: b.y1,
                            w: b.x2 - b.x1,
                            h: b.y2 - b.y1,
                            conf: *conf,
                        },
                    ));
                }
            } else {
                pending.push((idx, b, hkey));
            }
        }

        if pending.is_empty() {
            cached_lines.sort_by_key(|p| p.0);
            return Ok(cached_lines.into_iter().map(|p| p.1).collect());
        }

        if stream && pending.len() > 10 {
            let fy = focus_y.unwrap_or((h / 4) as i32);
            pending.sort_by_key(|p| (((p.1.y1 + p.1.y2) / 2) - fy).abs());
            let rest = pending.split_off(10);

            let first_boxes: Vec<RectBox> = pending.iter().map(|p| p.1).collect();
            let first_res = self.run_rec_boxes(bgra, w, &first_boxes)?;
            let mut all_lines = cached_lines;
            for ((idx, b, hkey), (txt, conf)) in pending.into_iter().zip(first_res.into_iter()) {
                self.cache.put(hkey, (txt.clone(), conf));
                if !txt.is_empty() {
                    all_lines.push((
                        idx,
                        OcrLine {
                            text: txt,
                            x: b.x1,
                            y: b.y1,
                            w: b.x2 - b.x1,
                            h: b.y2 - b.y1,
                            conf,
                        },
                    ));
                }
            }
            if !all_lines.is_empty() {
                let mut partial = all_lines.clone();
                partial.sort_by_key(|p| p.0);
                let out_partial: Vec<OcrLine> = partial.into_iter().map(|p| p.1).collect();
                emit_partial(&out_partial);
            }

            let rest_boxes: Vec<RectBox> = rest.iter().map(|p| p.1).collect();
            let rest_res = self.run_rec_boxes(bgra, w, &rest_boxes)?;
            for ((idx, b, hkey), (txt, conf)) in rest.into_iter().zip(rest_res.into_iter()) {
                self.cache.put(hkey, (txt.clone(), conf));
                if !txt.is_empty() {
                    all_lines.push((
                        idx,
                        OcrLine {
                            text: txt,
                            x: b.x1,
                            y: b.y1,
                            w: b.x2 - b.x1,
                            h: b.y2 - b.y1,
                            conf,
                        },
                    ));
                }
            }

            all_lines.sort_by_key(|p| p.0);
            return Ok(all_lines.into_iter().map(|p| p.1).collect());
        }

        let all_boxes: Vec<RectBox> = pending.iter().map(|p| p.1).collect();
        let rec_res = self.run_rec_boxes(bgra, w, &all_boxes)?;
        let mut all_lines = cached_lines;
        for ((idx, b, hkey), (txt, conf)) in pending.into_iter().zip(rec_res.into_iter()) {
            self.cache.put(hkey, (txt.clone(), conf));
            if !txt.is_empty() {
                all_lines.push((
                    idx,
                    OcrLine {
                        text: txt,
                        x: b.x1,
                        y: b.y1,
                        w: b.x2 - b.x1,
                        h: b.y2 - b.y1,
                        conf,
                    },
                ));
            }
        }
        all_lines.sort_by_key(|p| p.0);
        Ok(all_lines.into_iter().map(|p| p.1).collect())
    }
}

// ============================================================================
// PNG Decoder (for JSON-Lines backward compatibility & --check/--test)
// ============================================================================
fn decode_png_to_bgra(png_bytes: &[u8]) -> Result<(Vec<u8>, usize, usize), String> {
    let mut decoder = png::Decoder::new(io::Cursor::new(png_bytes));
    decoder.set_transformations(png::Transformations::EXPAND | png::Transformations::STRIP_16);
    let mut reader = decoder.read_info().map_err(|e| format!("png header: {}", e))?;
    let mut buf = vec![0u8; reader.output_buffer_size()];
    let info = reader.next_frame(&mut buf).map_err(|e| format!("png frame: {}", e))?;
    let w = info.width as usize;
    let h = info.height as usize;
    let bytes = &buf[..info.buffer_size()];
    let mut bgra = vec![255u8; w * h * 4];

    match info.color_type {
        png::ColorType::Rgb => {
            for i in 0..(w * h) {
                bgra[i * 4] = bytes[i * 3 + 2];
                bgra[i * 4 + 1] = bytes[i * 3 + 1];
                bgra[i * 4 + 2] = bytes[i * 3];
            }
        }
        png::ColorType::Rgba => {
            for i in 0..(w * h) {
                bgra[i * 4] = bytes[i * 4 + 2];
                bgra[i * 4 + 1] = bytes[i * 4 + 1];
                bgra[i * 4 + 2] = bytes[i * 4];
                bgra[i * 4 + 3] = bytes[i * 4 + 3];
            }
        }
        png::ColorType::Grayscale => {
            for i in 0..(w * h) {
                let g = bytes[i];
                bgra[i * 4] = g;
                bgra[i * 4 + 1] = g;
                bgra[i * 4 + 2] = g;
            }
        }
        png::ColorType::GrayscaleAlpha => {
            for i in 0..(w * h) {
                let g = bytes[i * 2];
                bgra[i * 4] = g;
                bgra[i * 4 + 1] = g;
                bgra[i * 4 + 2] = g;
                bgra[i * 4 + 3] = bytes[i * 2 + 1];
            }
        }
        _ => return Err("Unsupported PNG color type".to_string()),
    }
    Ok((bgra, w, h))
}

fn emit_json<T: Serialize>(val: &T) {
    let mut out = io::stdout().lock();
    if let Ok(s) = serde_json::to_string(val) {
        let _ = writeln!(out, "{}", s);
        let _ = out.flush();
    }
}

fn emit_lines(req_id: u32, lines: &[OcrLine], stat: &Stat) {
    if tun().timing {
        emit_json(&serde_json::json!({
            "id": req_id, "lines": lines,
            "detMs": stat.det_ms.round(), "detRunMs": stat.det_run_ms.round(),
            "recMs": stat.rec_ms.round(), "recRunMs": stat.rec_run_ms.round(),
            "boxes": stat.boxes, "pieces": stat.pieces, "batches": stat.batches, "cpuBatches": stat.cpu_batches
        }));
    } else {
        emit_json(&serde_json::json!({ "id": req_id, "lines": lines }));
    }
}

fn resolve_asset_dir() -> PathBuf {
    env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(|d| d.to_path_buf()))
        .unwrap_or_else(|| PathBuf::from("."))
}

fn read_u32_le<R: Read>(r: &mut R) -> io::Result<u32> {
    let mut b = [0u8; 4];
    r.read_exact(&mut b)?;
    Ok(u32::from_le_bytes(b))
}

fn read_i32_le<R: Read>(r: &mut R) -> io::Result<i32> {
    let mut b = [0u8; 4];
    r.read_exact(&mut b)?;
    Ok(i32::from_le_bytes(b))
}

fn run_check(asset_dir: &Path) -> i32 {
    let required = [
        "onnxruntime.dll",
        "ch_PP-OCRv4_det_mobile.onnx",
        "en_PP-OCRv4_rec_mobile.onnx",
        "en_dict.json",
    ];
    let missing: Vec<&str> = required
        .iter()
        .copied()
        .filter(|f| !asset_dir.join(f).is_file())
        .collect();

    if !missing.is_empty() {
        emit_json(&serde_json::json!({
            "available": false,
            "engine": "Rust-Native",
            "reason": format!("필수 파일 누락: {}", missing.join(", "))
        }));
        return 1;
    }

    let has_dml = asset_dir.join("DirectML.dll").is_file();
    let (_, gpu_name) = select_best_dxgi_gpu();
    let engine_label = if has_dml {
        format!("Rust-DirectML-GPU ({})", gpu_name)
    } else {
        "Rust-ONNX-CPU".to_string()
    };

    emit_json(&serde_json::json!({
        "available": true,
        "engine": engine_label,
        "python": "Native Rust (Python 불필요)",
        "gpu": gpu_name
    }));
    0
}

fn main() {
    let args: Vec<String> = env::args().collect();
    let asset_dir = resolve_asset_dir();

    if args.iter().any(|a| a == "--check") {
        std::process::exit(run_check(&asset_dir));
    }

    let mut engine = match RustOcrEngine::new(&asset_dir) {
        Ok(e) => e,
        Err(err) => {
            emit_json(&serde_json::json!({ "ready": false, "error": err }));
            std::process::exit(1);
        }
    };

    emit_json(&serde_json::json!({
        "ready": true,
        "engine": engine.engine_name,
        "gpu": engine.gpu_name,
        "binaryIpc": true
    }));

    let stdin = io::stdin();
    let mut reader = BufReader::with_capacity(2 * 1024 * 1024, stdin.lock());
    let mut bgra_buf: Vec<u8> = Vec::new();

    loop {
        let first_byte = {
            let buf = match reader.fill_buf() {
                Ok(b) if !b.is_empty() => b,
                _ => break,
            };
            buf[0]
        };

        // Skip leading whitespace/newlines
        if first_byte == b'\n' || first_byte == b'\r' || first_byte == b' ' || first_byte == b'\t' {
            reader.consume(1);
            continue;
        }

        // Path A: Ultra-fast Raw Binary BGRA IPC (Header: "LUMI" + id + w + h + flags + focusY + skipCount + skips + BGRA)
        if first_byte == b'L' {
            let mut magic = [0u8; 4];
            if reader.read_exact(&mut magic).is_err() || &magic != b"LUMI" {
                break;
            }
            let req_id = match read_u32_le(&mut reader) { Ok(v) => v, Err(_) => break };
            let w = match read_u32_le(&mut reader) { Ok(v) => v as usize, Err(_) => break };
            let h = match read_u32_le(&mut reader) { Ok(v) => v as usize, Err(_) => break };
            let flags = match read_u32_le(&mut reader) { Ok(v) => v, Err(_) => break };
            let focus_y_raw = match read_i32_le(&mut reader) { Ok(v) => v, Err(_) => break };
            let skip_cnt = match read_u32_le(&mut reader) { Ok(v) => v as usize, Err(_) => break };

            let mut skips = Vec::with_capacity(skip_cnt.min(512));
            let mut read_ok = true;
            for _ in 0..skip_cnt {
                let sx = match read_i32_le(&mut reader) { Ok(v) => v, Err(_) => { read_ok = false; break; } };
                let sy = match read_i32_le(&mut reader) { Ok(v) => v, Err(_) => { read_ok = false; break; } };
                let sw = match read_i32_le(&mut reader) { Ok(v) => v, Err(_) => { read_ok = false; break; } };
                let sh = match read_i32_le(&mut reader) { Ok(v) => v, Err(_) => { read_ok = false; break; } };
                if sw >= 4 && sh >= 4 {
                    skips.push(RectBox { x1: sx, y1: sy, x2: sx + sw, y2: sy + sh });
                }
            }
            if !read_ok {
                break;
            }

            let byte_len = w.saturating_mul(h).saturating_mul(4);
            if bgra_buf.len() < byte_len {
                bgra_buf.resize(byte_len, 0);
            }
            if reader.read_exact(&mut bgra_buf[..byte_len]).is_err() {
                break;
            }

            let stream = (flags & 1) != 0;
            let focus_y = if focus_y_raw >= 0 { Some(focus_y_raw) } else { None };
            match engine.recognize_bgra(&bgra_buf[..byte_len], w, h, &skips, stream, focus_y, |partial| {
                emit_json(&serde_json::json!({ "id": req_id, "partial": true, "lines": partial }));
            }) {
                Ok(lines) => emit_lines(req_id, &lines, &engine.stat),
                Err(err) => emit_json(&serde_json::json!({ "id": req_id, "error": err })),
            }
            continue;
        }

        // Path B: JSON-Lines (backward compatibility)
        let mut line = String::new();
        match reader.read_line(&mut line) {
            Ok(0) => break,
            Ok(_) => {}
            Err(_) => break,
        }
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let req: JsonRequest = match serde_json::from_str(trimmed) {
            Ok(r) => r,
            Err(err) => {
                emit_json(&serde_json::json!({ "id": 0, "error": format!("json: {}", err) }));
                continue;
            }
        };
        if req.png.is_empty() {
            emit_json(&serde_json::json!({ "id": req.id, "lines": [] }));
            continue;
        }
        let png_bytes = match base64::engine::general_purpose::STANDARD.decode(&req.png) {
            Ok(b) => b,
            Err(err) => {
                emit_json(&serde_json::json!({ "id": req.id, "error": format!("b64: {}", err) }));
                continue;
            }
        };
        let (bgra, w, h) = match decode_png_to_bgra(&png_bytes) {
            Ok(v) => v,
            Err(err) => {
                emit_json(&serde_json::json!({ "id": req.id, "error": err }));
                continue;
            }
        };
        let mut skips = Vec::new();
        if let Some(raw_skips) = req.skip_boxes {
            for sb in raw_skips {
                if sb.len() >= 4 && sb[2] >= 4 && sb[3] >= 4 {
                    skips.push(RectBox { x1: sb[0], y1: sb[1], x2: sb[0] + sb[2], y2: sb[1] + sb[3] });
                }
            }
        }
        let req_id = req.id;
        match engine.recognize_bgra(&bgra, w, h, &skips, req.stream, req.focus_y, |partial| {
            emit_json(&serde_json::json!({ "id": req_id, "partial": true, "lines": partial }));
        }) {
            Ok(lines) => emit_lines(req_id, &lines, &engine.stat),
            Err(err) => emit_json(&serde_json::json!({ "id": req_id, "error": err })),
        }
    }
}
