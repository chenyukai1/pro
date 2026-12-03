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


MAX_CROP_CACHE = 800
ROI_MARGIN = 20
FIXED_ROI_W = 320
FIXED_ROI_H = 256
FULL_SYNC_EVERY_N = 15


def init_engine():
    threads = min(4, max(2, (os.cpu_count() or 4) // 2))
    script_dir = os.path.dirname(os.path.abspath(__file__))
    en_rec_path = os.path.join(script_dir, "models", "en_PP-OCRv4_rec_infer.onnx")

    kwargs = dict(
        use_angle_cls=False,
        det_limit_side_len=640,
        det_thresh=0.25,
        det_box_thresh=0.45,
        det_unclip_ratio=1.6,
        text_score=0.45,
        rec_batch_num=16,
        intra_op_num_threads=threads,
        inter_op_num_threads=1,
    )

    using_en = False
    if os.path.isfile(en_rec_path):
        kwargs["rec_model_path"] = en_rec_path
        using_en = True

    return RapidOCR(**kwargs), using_en


def hash_crop(crop_img):
    small = cv2.resize(crop_img, (24, 12), interpolation=cv2.INTER_AREA)
    quantized = (small >> 4).tobytes()
    return hashlib.md5(quantized).digest()


def boxes_overlap(ax0, ay0, ax1, ay1, bx0, by0, bx1, by1):
    return not (ax1 <= bx0 or ax0 >= bx1 or ay1 <= by0 or ay0 >= by1)


class FastEnglishIncrementalOcr:
    def __init__(self):
        self.engine, self.using_en = init_engine()
        self.crop_cache: OrderedDict[bytes, tuple[str, float]] = OrderedDict()
        self.prev_bgr = None
        self.prev_items = []
        self.roi_streak = 0
        self._fixed_roi_canvas = np.zeros((FIXED_ROI_H, FIXED_ROI_W, 3), dtype=np.uint8)
        # 预热固定尺寸 ROI 画布，避免首次局部检测触发 ONNX 动态 shape 重建
        try:
            self.engine.text_det(self._fixed_roi_canvas)
        except Exception:
            pass

    def _detect_and_recognize_region(self, region_bgr, offset_x=0, offset_y=0):
        dt_boxes, _ = self.engine.text_det(region_bgr)
        if dt_boxes is None or len(dt_boxes) == 0:
            return []

        items = []
        pending_crops = []
        pending_keys = []
        pending_meta = []

        h_img, w_img = region_bgr.shape[:2]

        for box in dt_boxes:
            xs = [float(p[0]) for p in box]
            ys = [float(p[1]) for p in box]
            min_x, max_x = min(xs), max(xs)
            min_y, max_y = min(ys), max(ys)
            bw = max(1.0, max_x - min_x)
            bh = max(1.0, max_y - min_y)

            # 跳过聊天框超长 URL/长句
            if bw > 340 and (bw / bh) > 15.0:
                continue

            x0 = max(0, int(min_x))
            y0 = max(0, int(min_y))
            x1 = min(w_img, int(max_x + 0.5))
            y1 = min(h_img, int(max_y + 0.5))
            if x1 <= x0 + 1 or y1 <= y0 + 1:
                continue

            crop = region_bgr[y0:y1, x0:x1]
            if crop.size == 0:
                continue

            key = hash_crop(crop)
            cached = self.crop_cache.get(key)
            if cached is not None:
                self.crop_cache.move_to_end(key)
                text, score = cached
                if text and score >= 0.45:
                    items.append({
                        "x": min_x + offset_x,
                        "y": min_y + offset_y,
                        "w": bw,
                        "h": bh,
                        "text": text,
                        "score": score,
                    })
            else:
                pending_crops.append(crop)
                pending_keys.append(key)
                pending_meta.append((min_x + offset_x, min_y + offset_y, bw, bh))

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

                    if clean_text and fscore >= 0.45:
                        gx, gy, bw, bh = pending_meta[i]
                        items.append({
                            "x": gx,
                            "y": gy,
                            "w": bw,
                            "h": bh,
                            "text": clean_text,
                            "score": fscore,
                        })

        return items

    def _compute_dirty_roi(self, curr_bgr, prev_bgr):
        # 缩小 2 倍做极速像素差分，耗时 < 2ms
        h, w = curr_bgr.shape[:2]
        small_w, small_h = max(1, w // 2), max(1, h // 2)
        s_curr = cv2.resize(curr_bgr, (small_w, small_h), interpolation=cv2.INTER_NEAREST)
        s_prev = cv2.resize(prev_bgr, (small_w, small_h), interpolation=cv2.INTER_NEAREST)

        diff = cv2.absdiff(s_curr, s_prev)
        diff_gray = np.max(diff, axis=2)
        ys, xs = np.where(diff_gray > 20)
        if xs.size == 0:
            return None  # 画面无实质变化

        rx0 = max(0, int(xs.min()) * 2 - ROI_MARGIN)
        ry0 = max(0, int(ys.min()) * 2 - ROI_MARGIN)
        rx1 = min(w, int(xs.max()) * 2 + 2 + ROI_MARGIN)
        ry1 = min(h, int(ys.max()) * 2 + 2 + ROI_MARGIN)
        return (rx0, ry0, rx1, ry1)

    def recognize(self, img_bgr):
        h, w = img_bgr.shape[:2]

        # 尝试局部 ROI 增量检测
        if (
            self.prev_bgr is not None
            and self.prev_bgr.shape == img_bgr.shape
            and self.roi_streak < FULL_SYNC_EVERY_N
        ):
            roi = self._compute_dirty_roi(img_bgr, self.prev_bgr)
            if roi is None:
                return self.prev_items

            rx0, ry0, rx1, ry1 = roi
            rw = rx1 - rx0
            rh = ry1 - ry0

            # 只要局部变化区域能放进固定 320x256 画布，就走固定 shape 极速通道 (~107ms det)
            if 16 <= rw <= FIXED_ROI_W and 16 <= rh <= FIXED_ROI_H:
                self._fixed_roi_canvas.fill(0)
                self._fixed_roi_canvas[:rh, :rw] = img_bgr[ry0:ry1, rx0:rx1]
                new_items = self._detect_and_recognize_region(
                    self._fixed_roi_canvas, offset_x=rx0, offset_y=ry0
                )
                # 仅保留位于有效 ROI 区域内的检测框
                new_items = [
                    it for it in new_items
                    if it["x"] < rx1 and it["y"] < ry1
                ]

                kept = [
                    it for it in self.prev_items
                    if not boxes_overlap(
                        it["x"], it["y"], it["x"] + it["w"], it["y"] + it["h"],
                        rx0, ry0, rx1, ry1
                    )
                ]
                merged = kept + new_items
                self.prev_bgr = img_bgr.copy()
                self.prev_items = merged
                self.roi_streak += 1
                return merged

        # 全屏识别
        items = self._detect_and_recognize_region(img_bgr, offset_x=0, offset_y=0)
        self.prev_bgr = img_bgr.copy()
        self.prev_items = items
        self.roi_streak = 0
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
        ocr = FastEnglishIncrementalOcr()
        img = cv2.imread(sys.argv[2])
        crop = img[30:550, 220:880]

        t0 = time.perf_counter()
        items1 = ocr.recognize(crop)
        dt1 = (time.perf_counter() - t0) * 1000.0

        # 模拟打开一个局部小弹窗（修改中间 220x180 区域触发局部 ROI Diff）
        crop2 = crop.copy()
        crop2[150:330, 180:400] = cv2.bitwise_not(crop2[150:330, 180:400])
        t1 = time.perf_counter()
        items2 = ocr.recognize(crop2)
        dt2 = (time.perf_counter() - t1) * 1000.0

        print(f"Using en_PP-OCRv4: {ocr.using_en}")
        print(f"Frame1 (full cold): {dt1:.0f} ms ({len(items1)} boxes)")
        print(f"Frame2 (ROI diff):  {dt2:.0f} ms ({len(items2)} boxes)")
        for it in items1[:15]:
            print(f"  [{it['score']:.2f}] {it['text']}")
        return

    ocr = FastEnglishIncrementalOcr()
    stdin = sys.stdin.buffer
    stdout = sys.stdout

    label = "RapidOCR EN-v4 (ROI极速)" if ocr.using_en else "RapidOCR v4 (ROI加速)"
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
