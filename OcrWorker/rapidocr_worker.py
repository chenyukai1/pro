import hashlib
import json
import os
import struct
import sys
import time
from collections import OrderedDict
import cv2
import numpy as np
from rapidocr_onnxruntime import RapidOCR


MAX_CROP_CACHE = 1500
MAX_NEW_REC_PER_FRAME = 4  # 分帧预算：每帧最多识别 4 个新框（~100ms 首字响应），剩余下帧 50ms 后无缝补齐

_KERNEL_5X5 = np.ones((5, 5), np.uint8)
_KERNEL_1X7 = np.ones((1, 7), np.uint8)
_KERNEL_1X2 = np.ones((1, 2), np.uint8)


def init_engine():
    threads = min(4, max(2, (os.cpu_count() or 4) // 2))
    # 兼容开发态（.py）与 PyInstaller 打包态（.exe）寻找 models/en_PP-OCRv4_rec_infer.onnx
    base_dir = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, "frozen", False) else __file__))
    candidates = [
        os.path.join(base_dir, "models", "en_PP-OCRv4_rec_infer.onnx"),
        os.path.join(os.path.dirname(base_dir), "models", "en_PP-OCRv4_rec_infer.onnx"),
    ]
    en_rec_path = next((p for p in candidates if os.path.isfile(p)), "")

    kwargs = dict(
        use_det=False,
        use_cls=False,
        text_score=0.50,
        rec_batch_num=8,
        intra_op_num_threads=threads,
        inter_op_num_threads=1,
    )

    using_en = False
    if os.path.isfile(en_rec_path):
        kwargs["rec_model_path"] = en_rec_path
        using_en = True

    return RapidOCR(**kwargs), using_en


def detect_ui_boxes_fast(bgr: np.ndarray) -> tuple[list[tuple[int, int, int, int]], np.ndarray]:
    """
    ~5ms 纯 OpenCV C++ 向量化无 DBNet 切块器，同时返回 bright 掩码供哈希直接复用。
    """
    h, w = bgr.shape[:2]
    b, g, r = cv2.split(bgr)
    maxc = cv2.max(cv2.max(b, g), r)
    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)

    # 1. 前景亮字 (>152 屏蔽半透明底窗透字) + 邻域暗底/描边 (<92)
    bright = cv2.compare(maxc, 152, cv2.CMP_GT)
    dark = cv2.compare(gray, 92, cv2.CMP_LT)
    near_dark = cv2.dilate(dark, _KERNEL_5X5)
    text_mask = cv2.bitwise_and(bright, near_dark)

    # 2. 纯水平闭运算连字（不做垂直膨胀，防止文字粘连到雷达图线条、表格横线或上下行）
    merged = cv2.morphologyEx(text_mask, cv2.MORPH_CLOSE, _KERNEL_1X7)
    merged = cv2.dilate(merged, _KERNEL_1X2)

    num, _, stats, _ = cv2.connectedComponentsWithStats(merged, connectivity=8)
    boxes: list[tuple[int, int, int, int]] = []

    for i in range(1, num):
        x, y, bw, bh, area = stats[i]
        if bh < 7 or bh > 26 or bw < 11 or bw > 340:
            continue
        aspect = bw / float(bh)
        if aspect < 1.05:
            continue
        if bh > 18 and aspect < 2.2:
            continue
        if bw > 300 and aspect > 15.0:
            continue

        density = area / float(bw * bh)
        if density < 0.20 or density > 0.94:
            continue

        sub_mask = text_mask[y : y + bh, x : x + bw]
        fg_ratio = float(np.count_nonzero(sub_mask)) / float(bw * bh)
        if fg_ratio < 0.09 or fg_ratio > 0.70:
            continue

        x0 = max(0, int(x) - 2)
        y0 = max(0, int(y) - 2)
        x1 = min(w, int(x + bw) + 2)
        y1 = min(h, int(y + bh) + 2)
        boxes.append((x0, y0, x1 - x0, y1 - y0))

    return boxes, bright


def hash_mask_fast(bright_crop: np.ndarray) -> bytes:
    """直接复用已算好的亮字二值掩码做轻量缩略 MD5（单框 <0.02ms）。"""
    tw = min(64, max(12, bright_crop.shape[1] // 2))
    small = cv2.resize(bright_crop, (tw, 10), interpolation=cv2.INTER_NEAREST)
    return hashlib.md5(small.tobytes()).digest()


class UltraFastProjectionOcr:
    def __init__(self):
        self.engine, self.using_en = init_engine()
        self.crop_cache: OrderedDict[bytes, tuple[str, float]] = OrderedDict()
        self._last_thumb: np.ndarray | None = None
        self._last_items: list[dict] = []
        self._had_pending = False
        try:
            self.engine.text_rec([np.zeros((24, 96, 3), dtype=np.uint8)])
        except Exception:
            pass

    def recognize(self, img_bgr: np.ndarray) -> tuple[list[dict], bool]:
        # 1. 极速缩略图帧差短路（仅当上一帧没有剩余待识别框时才短路）
        gray_thumb = cv2.resize(
            cv2.cvtColor(img_bgr, cv2.COLOR_BGR2GRAY), (96, 54), interpolation=cv2.INTER_AREA
        )
        if (
            not self._had_pending
            and self._last_thumb is not None
            and self._last_thumb.shape == gray_thumb.shape
        ):
            diff = cv2.absdiff(gray_thumb, self._last_thumb)
            if float(np.mean(diff)) < 0.35 and int(np.max(diff)) < 12:
                return self._last_items, False
        self._last_thumb = gray_thumb

        # 2. ~5ms 纯 OpenCV 无 DBNet 切块
        boxes, bright = detect_ui_boxes_fast(img_bgr)
        if not boxes:
            self._last_items = []
            self._had_pending = False
            return [], False

        items: list[dict] = []
        pending_crops: list[np.ndarray] = []
        pending_keys: list[bytes] = []
        pending_meta: list[tuple[int, int, int, int]] = []
        has_more = False

        # 3. 逐框二值掩码哈希：旧框 0ms 瞬出；新框受分帧预算控制，保证首字 <100ms
        for x, y, bw, bh in boxes:
            bright_crop = bright[y : y + bh, x : x + bw]
            if bright_crop.size == 0:
                continue
            key = hash_mask_fast(bright_crop)
            cached = self.crop_cache.get(key)
            if cached is not None:
                self.crop_cache.move_to_end(key)
                text, score = cached
                if text and score >= 0.55:
                    items.append({
                        "x": float(x),
                        "y": float(y),
                        "w": float(bw),
                        "h": float(bh),
                        "text": text,
                        "score": score,
                    })
            else:
                if len(pending_crops) < MAX_NEW_REC_PER_FRAME:
                    crop = img_bgr[y : y + bh, x : x + bw]
                    if crop.size > 0:
                        pending_crops.append(crop)
                        pending_keys.append(key)
                        pending_meta.append((x, y, bw, bh))
                else:
                    has_more = True

        # 4. 仅识别本帧预算内的新框（最多 4 个，~20~120ms）
        if pending_crops:
            rec_res, _ = self.engine.text_rec(pending_crops)
            if rec_res:
                for i, (text, score) in enumerate(rec_res):
                    clean_text = (text or "").strip()
                    fscore = float(score)
                    key = pending_keys[i]
                    self.crop_cache[key] = (clean_text, fscore)
                    if len(self.crop_cache) > MAX_CROP_CACHE:
                        self.crop_cache.popitem(last=False)

                    if clean_text and fscore >= 0.55:
                        x, y, bw, bh = pending_meta[i]
                        items.append({
                            "x": float(x),
                            "y": float(y),
                            "w": float(bw),
                            "h": float(bh),
                            "text": clean_text,
                            "score": fscore,
                        })

        self._last_items = items
        self._had_pending = has_more
        return items, has_more


def read_exact(stream, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            return None
        buf.extend(chunk)
    return bytes(buf)


def main():
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8")
        except Exception:
            pass
    ocr = UltraFastProjectionOcr()
    stdin = sys.stdin.buffer
    stdout = sys.stdout

    label = "EN-v4 无DBNet渐进极速" if ocr.using_en else "v4 无DBNet渐进极速"
    stdout.write(json.dumps({"ready": True, "engine": label}, ensure_ascii=False) + "\n")
    stdout.flush()

    while True:
        header = read_exact(stdin, 8)
        if header is None:
            break
        w, h = struct.unpack("<ii", header)
        if w <= 0 or h <= 0:
            break

        byte_count = w * h * 4
        raw = read_exact(stdin, byte_count)
        if raw is None:
            break

        try:
            bgra = np.frombuffer(raw, dtype=np.uint8).reshape((h, w, 4))
            bgr = bgra[:, :, :3]
            items, has_more = ocr.recognize(bgr)
            stdout.write(json.dumps({"items": items, "has_more": has_more}, ensure_ascii=False) + "\n")
            stdout.flush()
        except Exception as ex:
            stdout.write(json.dumps({"items": [], "has_more": False, "error": str(ex)}, ensure_ascii=False) + "\n")
            stdout.flush()


if __name__ == "__main__":
    main()
