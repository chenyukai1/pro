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


def init_engine():
    # 实测 4 线程在 CPU 上缓存争用最小、综合速度最快
    threads = min(4, max(2, (os.cpu_count() or 4) // 2))
    return RapidOCR(
        use_angle_cls=False,
        det_limit_side_len=640,
        det_thresh=0.25,
        det_box_thresh=0.45,
        det_unclip_ratio=1.6,
        text_score=0.45,
        rec_batch_num=12,
        intra_op_num_threads=threads,
        inter_op_num_threads=1,
    )


def hash_crop(crop_img):
    # 把裁剪图缩到极小尺寸做快速 MD5，屏蔽微弱像素抖动，耗时 < 0.05ms
    small = cv2.resize(crop_img, (24, 12), interpolation=cv2.INTER_AREA)
    # 量化到 16 级灰度/色彩，抗轻微渲染闪烁
    quantized = (small >> 4).tobytes()
    return hashlib.md5(quantized).digest()


class IncrementalRapidOcr:
    def __init__(self):
        self.engine = init_engine()
        self.crop_cache: OrderedDict[bytes, tuple[str, float]] = OrderedDict()

    def recognize(self, img_bgr):
        dt_boxes, _ = self.engine.text_det(img_bgr)
        if dt_boxes is None or len(dt_boxes) == 0:
            return []

        items = []
        pending_indices = []
        pending_crops = []
        pending_keys = []
        pending_meta = []

        h_img, w_img = img_bgr.shape[:2]

        for box in dt_boxes:
            xs = [float(p[0]) for p in box]
            ys = [float(p[1]) for p in box]
            min_x, max_x = min(xs), max(xs)
            min_y, max_y = min(ys), max(ys)
            bw = max(1.0, max_x - min_x)
            bh = max(1.0, max_y - min_y)

            # 跳过明显是聊天栏超长句子/URL 的极宽细长条（极耗 rec 且无需翻译）
            if bw > 340 and (bw / bh) > 15.0:
                continue

            x0 = max(0, int(min_x))
            y0 = max(0, int(min_y))
            x1 = min(w_img, int(max_x + 0.5))
            y1 = min(h_img, int(max_y + 0.5))
            if x1 <= x0 + 1 or y1 <= y0 + 1:
                continue

            crop = img_bgr[y0:y1, x0:x1]
            if crop.size == 0:
                continue

            key = hash_crop(crop)
            cached = self.crop_cache.get(key)
            if cached is not None:
                self.crop_cache.move_to_end(key)
                text, score = cached
                if text and score >= 0.45:
                    items.append({
                        "x": min_x,
                        "y": min_y,
                        "w": bw,
                        "h": bh,
                        "text": text,
                        "score": score,
                    })
            else:
                pending_indices.append(len(pending_crops))
                pending_crops.append(crop)
                pending_keys.append(key)
                pending_meta.append((min_x, min_y, bw, bh))

        # 仅对未命中缓存的新文本框批量执行 rec 识别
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
                        min_x, min_y, bw, bh = pending_meta[i]
                        items.append({
                            "x": min_x,
                            "y": min_y,
                            "w": bw,
                            "h": bh,
                            "text": clean_text,
                            "score": fscore,
                        })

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
        ocr = IncrementalRapidOcr()
        img = cv2.imread(sys.argv[2])
        # 第 1 帧（冷启动，全量识别）
        t0 = time.perf_counter()
        items1 = ocr.recognize(img)
        dt1 = (time.perf_counter() - t0) * 1000.0
        # 第 2 帧（命中文本框缓存，模拟菜单微调/角色移动）
        t1 = time.perf_counter()
        items2 = ocr.recognize(img)
        dt2 = (time.perf_counter() - t1) * 1000.0
        print(f"Frame1 (cold): {dt1:.0f} ms ({len(items1)} boxes) | Frame2 (cached): {dt2:.0f} ms ({len(items2)} boxes)")
        return

    ocr = IncrementalRapidOcr()
    stdin = sys.stdin.buffer
    stdout = sys.stdout

    stdout.write('{"ready":true,"engine":"RapidOCR PP-OCRv4 (增量加速)"}\n')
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
