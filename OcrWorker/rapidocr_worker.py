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


MAX_CROP_CACHE = 1200


def init_engine():
    # 彻底关闭 DBNet 文本检测与方向分类（use_det=False, use_cls=False），
    # 仅保留最轻量的 97 类纯英文识别模型，单行推理仅 ~15~35ms！
    threads = min(4, max(2, (os.cpu_count() or 4) // 2))
    script_dir = os.path.dirname(os.path.abspath(__file__))
    en_rec_path = os.path.join(script_dir, "models", "en_PP-OCRv4_rec_infer.onnx")

    kwargs = dict(
        use_det=False,
        use_cls=False,
        text_score=0.50,
        rec_batch_num=16,
        intra_op_num_threads=threads,
        inter_op_num_threads=1,
    )

    using_en = False
    if os.path.isfile(en_rec_path):
        kwargs["rec_model_path"] = en_rec_path
        using_en = True

    return RapidOCR(**kwargs), using_en


def detect_ui_boxes_fast(bgr: np.ndarray) -> list[tuple[int, int, int, int]]:
    """
    <10ms 无 DBNet 全屏 UI 文本块极速切分器：
    利用 PRO 界面亮色文字 + 深色底/1px 黑描边的高对比几何特征，
    直接用 NumPy/OpenCV 形态学 + 连通域定位全部水平英文词块，彻底跳过 ~450ms 的 DBNet。
    """
    h, w = bgr.shape[:2]
    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    maxc = np.max(bgr, axis=2)

    # 1. 亮色前景文字像素（提高到 152，精准屏蔽半透明弹窗背后透出来的底层暗淡文字）
    bright = (maxc > 152).astype(np.uint8)
    # 2. 周围 5x5 邻域必须存在暗色底/黑描边（精准排除大片浅色地图、地板、纯白底座）
    dark = (gray < 92).astype(np.uint8)
    near_dark = cv2.dilate(dark, np.ones((5, 5), np.uint8))
    text_mask = bright & near_dark

    # 3. 水平闭运算（7px 核）：同一单词/短语字母连成横条，同时避免与右侧数值列（如 SPDEF: 171）粘连
    h_kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (7, 1))
    merged = cv2.morphologyEx(text_mask, cv2.MORPH_CLOSE, h_kernel)
    merged = cv2.dilate(merged, np.ones((2, 2), np.uint8))

    num, _, stats, _ = cv2.connectedComponentsWithStats(merged, connectivity=8)
    boxes: list[tuple[int, int, int, int]] = []

    for i in range(1, num):
        x, y, bw, bh, area = stats[i]
        # 几何过滤：严格匹配 PRO 单行水平文字尺寸，彻底剔除 32x32 方形精灵/道具图标
        if bh < 7 or bh > 26 or bw < 11 or bw > 340:
            continue
        aspect = bw / float(bh)
        if aspect < 1.05:
            continue
        # 高度偏大时（>18px）必须是明显长条形标题文字，绝不放过方形图标
        if bh > 18 and aspect < 2.2:
            continue
        # 跳过超宽极细长的聊天框 URL / 长条
        if bw > 300 and aspect > 15.0:
            continue

        density = area / float(bw * bh)
        if density < 0.20 or density > 0.94:
            continue

        # 局部高对比笔画跳变校验（排除地图花纹/平滑高光条，保留真实文字）
        sub_mask = text_mask[y : y + bh, x : x + bw]
        fg_ratio = float(np.count_nonzero(sub_mask)) / float(bw * bh)
        if fg_ratio < 0.09 or fg_ratio > 0.70:
            continue

        x0 = max(0, int(x) - 2)
        y0 = max(0, int(y) - 2)
        x1 = min(w, int(x + bw) + 2)
        y1 = min(h, int(y + bh) + 2)
        boxes.append((x0, y0, x1 - x0, y1 - y0))

    return boxes


def hash_crop_binary(crop_bgr: np.ndarray) -> bytes:
    """
    二值化缩略图 MD5（参考 PRONativeLocalizer）：
    对亮色文字做二值掩码后缩略哈希，屏蔽背景微弱动画/透明抖动，
    让旧按钮、左侧精灵栏、滚动战斗日志实现 0ms 缓存复用。
    """
    maxc = np.max(crop_bgr, axis=2)
    mask = (maxc > 135).astype(np.uint8)
    tw = min(96, max(16, mask.shape[1] // 2))
    small = cv2.resize(mask, (tw, 12), interpolation=cv2.INTER_AREA)
    return hashlib.md5(small.tobytes()).digest()


class UltraFastProjectionOcr:
    def __init__(self):
        self.engine, self.using_en = init_engine()
        self.crop_cache: OrderedDict[bytes, tuple[str, float]] = OrderedDict()
        self._last_thumb: np.ndarray | None = None
        self._last_items: list[dict] = []
        # 预热单行 rec 模型，消除首次推理冷启动抖动
        try:
            self.engine.text_rec([np.zeros((24, 96, 3), dtype=np.uint8)])
        except Exception:
            pass

    def recognize(self, img_bgr: np.ndarray) -> list[dict]:
        # 1. 极速缩略图帧差短路（<0.3ms，画面静止时 0 算力）
        gray_thumb = cv2.resize(
            cv2.cvtColor(img_bgr, cv2.COLOR_BGR2GRAY), (96, 54), interpolation=cv2.INTER_AREA
        )
        if self._last_thumb is not None and self._last_thumb.shape == gray_thumb.shape:
            diff = cv2.absdiff(gray_thumb, self._last_thumb)
            if float(np.mean(diff)) < 0.35 and int(np.max(diff)) < 12:
                return self._last_items
        self._last_thumb = gray_thumb

        # 2. <10ms 无 DBNet 亮度+描边切块
        boxes = detect_ui_boxes_fast(img_bgr)
        if not boxes:
            self._last_items = []
            return []

        items: list[dict] = []
        pending_crops: list[np.ndarray] = []
        pending_keys: list[bytes] = []
        pending_meta: list[tuple[int, int, int, int]] = []

        # 3. 逐框二值化像素哈希缓存：旧框 0ms 直接复用，仅新框送 rec
        for x, y, bw, bh in boxes:
            crop = img_bgr[y : y + bh, x : x + bw]
            if crop.size == 0:
                continue
            key = hash_crop_binary(crop)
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
                pending_crops.append(crop)
                pending_keys.append(key)
                pending_meta.append((x, y, bw, bh))

        # 4. 仅对未命中缓存的新框执行轻量纯英文 rec（每框 ~15~30ms）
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
        return items


def read_exact(stream, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            return None
        buf.extend(chunk)
    return bytes(buf)


def main():
    if len(sys.argv) >= 3 and sys.argv[1] == "--test":
        ocr = UltraFastProjectionOcr()
        img = cv2.imread(sys.argv[2])
        crop = img[30:550, 220:880]

        t0 = time.perf_counter()
        items1 = ocr.recognize(crop)
        dt1 = (time.perf_counter() - t0) * 1000.0

        # 模拟画面局部变化（改 1 个新文字块，触发重切块但其余旧框全部 0ms 命中缓存）
        crop2 = crop.copy()
        crop2[10:35, 10:120] = 255 - crop2[10:35, 10:120]
        t1 = time.perf_counter()
        items2 = ocr.recognize(crop2)
        dt2 = (time.perf_counter() - t1) * 1000.0

        # 模拟画面静止（缩略图短路）
        t2 = time.perf_counter()
        items3 = ocr.recognize(crop2)
        dt3 = (time.perf_counter() - t2) * 1000.0

        print(f"Using en_PP-OCRv4 (no-DBNet): {ocr.using_en}")
        print(f"Frame1 (cold all):    {dt1:.1f} ms ({len(items1)} boxes)")
        print(f"Frame2 (1 new box):   {dt2:.1f} ms ({len(items2)} boxes)")
        print(f"Frame3 (unchanged):   {dt3:.2f} ms ({len(items3)} boxes)")
        return

    ocr = UltraFastProjectionOcr()
    stdin = sys.stdin.buffer
    stdout = sys.stdout

    label = "RapidOCR EN-v4 (无DBNet极速)" if ocr.using_en else "RapidOCR v4 (无DBNet极速)"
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
            items = ocr.recognize(bgr)
            stdout.write(json.dumps({"items": items}, ensure_ascii=False) + "\n")
            stdout.flush()
        except Exception as ex:
            stdout.write(json.dumps({"items": [], "error": str(ex)}, ensure_ascii=False) + "\n")
            stdout.flush()


if __name__ == "__main__":
    main()
