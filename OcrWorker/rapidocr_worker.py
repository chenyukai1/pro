import json
import os
import struct
import sys
import time
import cv2
import numpy as np
from rapidocr_onnxruntime import RapidOCR


def init_engine():
    # 关闭方向分类器（游戏 UI 文字全为水平正向），并限制线程与边长以兼顾速度和小字召回率
    threads = min(8, max(4, (os.cpu_count() or 4)))
    return RapidOCR(
        use_angle_cls=False,
        det_limit_side_len=736,
        det_thresh=0.25,
        det_box_thresh=0.45,
        det_unclip_ratio=1.6,
        text_score=0.45,
        intra_op_num_threads=threads,
        inter_op_num_threads=1,
    )


def run_ocr(engine, img_bgr):
    result, _ = engine(img_bgr, use_det=True, use_cls=False, use_rec=True)
    items = []
    if result:
        for box, text, score in result:
            if not text or not text.strip():
                continue
            xs = [float(p[0]) for p in box]
            ys = [float(p[1]) for p in box]
            min_x, max_x = min(xs), max(xs)
            min_y, max_y = min(ys), max(ys)
            items.append({
                "x": min_x,
                "y": min_y,
                "w": max(1.0, max_x - min_x),
                "h": max(1.0, max_y - min_y),
                "text": text.strip(),
                "score": float(score),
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
    # 自测模式：python rapidocr_worker.py --test <image_path>
    if len(sys.argv) >= 3 and sys.argv[1] == "--test":
        engine = init_engine()
        img = cv2.imread(sys.argv[2])
        t0 = time.perf_counter()
        items = run_ocr(engine, img)
        dt = (time.perf_counter() - t0) * 1000.0
        print(f"Elapsed: {dt:.1f} ms, Boxes: {len(items)}")
        for it in items:
            print(f"  [{it['score']:.2f}] ({it['x']:.0f},{it['y']:.0f} {it['w']:.0f}x{it['h']:.0f}) {it['text']}")
        return

    # 常驻二进制协议模式（stdin 接收 [int32 width][int32 height][width*height*4 BGRA]，stdout 返回单行 JSON）
    engine = init_engine()
    stdin = sys.stdin.buffer
    stdout = sys.stdout

    # 通知宿主进程模型加载完成
    stdout.write('{"ready":true,"engine":"RapidOCR PP-OCRv4"}\n')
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
            items = run_ocr(engine, bgr)
            stdout.write(json.dumps({"items": items}, ensure_ascii=False) + "\n")
            stdout.flush()
        except Exception as ex:
            stdout.write(json.dumps({"items": [], "error": str(ex)}, ensure_ascii=False) + "\n")
            stdout.flush()


if __name__ == "__main__":
    main()
