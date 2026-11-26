#!/usr/bin/env python
"""生成 ~50MB 级的 Office 样本（docx / xlsx / pptx）与一个大 PDF，用于"我们自己预览"的压力测试。

设计（贴近企业里真实的"大文件"形态）：
  · docx / pptx：**图片为主**（扫描件/截图类文档）——每张 1024x1024 随机噪声 PNG ≈ 3MB，多张拼到 ~50MB；
    这比"几十万段文字"更接近真实大文件，也更能压出渲染内存问题。
  · xlsx：**行数为王**——每行多列随机字符串，压到 ~50MB（zip 后）。
  · pdf：多页文本 + 随机噪点图，~50MB（验证浏览器原生 PDF 的 Range 流式）。

输出目录默认 `web/public/samples-large/`（已被 .gitignore 忽略，仅本机压测用；不进构建产物发布）。

用法：
    python web/scripts/make-large-samples.py --out web/public/samples-large --target-mb 50
"""
from __future__ import annotations

import argparse
import os
import random
import string
import time
from pathlib import Path

from PIL import Image
from docx import Document
from docx.shared import Inches
from openpyxl import Workbook
from pptx import Presentation
from pptx.util import Inches as PptInches


def human(n: int) -> str:
    return f"{n/1024/1024:.1f} MB"


def noise_png(path: Path, size: int = 1024, seed: int = 0) -> None:
    """生成一张不可压缩的随机噪声 PNG（PNG 对噪声几乎不压缩 → 体积可控）。"""
    rnd = random.Random(seed)
    img = Image.new("RGB", (size, size))
    img.putdata([(rnd.randrange(256), rnd.randrange(256), rnd.randrange(256))
                 for _ in range(size * size)])
    img.save(path, format="PNG", compress_level=1)


TEXT_POOL = ["归档冷数据预览压测", "SharePoint 2013/2019", "WebDAV 只读", "Office Open XML",
             "Rust WASM Canvas 渲染", "大文件性能", "只读不落地", "归档占位", "冷数据",
             "性能基线", "内存占用", "首屏时间", "缓存命中", "分级存储"]


def rand_words(rnd: random.Random, n: int) -> str:
    return " ".join(rnd.choice(TEXT_POOL) for _ in range(n))


def build_docx(out: Path, target_bytes: int, work: Path) -> Path:
    path = out / "large-word.docx"
    doc = Document()
    doc.add_heading("归档大文件预览压测（图片为主 ~50MB）", 0)
    rnd = random.Random(20260920)
    img_px = 1024
    per_img_guess = img_px * img_px * 3 * 1.02          # 噪声 PNG ≈ 原始字节数
    need = max(2, int(target_bytes / per_img_guess))
    for i in range(need):
        doc.add_heading(f"第 {i+1} 张图（{img_px}x{img_px} 随机噪声）", level=1)
        doc.add_paragraph(rand_words(rnd, 40))
        png = work / f"docx-img-{i}.png"
        noise_png(png, img_px, seed=i + 1)
        doc.add_picture(str(png), width=Inches(6))
        png.unlink(missing_ok=True)
    doc.save(path)
    return path


def build_pptx(out: Path, target_bytes: int, work: Path) -> Path:
    path = out / "large-ppt.pptx"
    prs = Presentation()
    rnd = random.Random(20260921)
    img_px = 1024
    per_img_guess = img_px * img_px * 3 * 1.02
    need = max(2, int(target_bytes / per_img_guess))
    blank = prs.slide_layouts[5]          # Title Only
    for i in range(need):
        slide = prs.slides.add_slide(blank)
        slide.shapes.title.text = f"归档大文件压测 · 第 {i+1} 页"
        png = work / f"ppt-img-{i}.png"
        noise_png(png, img_px, seed=1000 + i)
        slide.shapes.add_picture(str(png), PptInches(0.6), PptInches(1.4), width=PptInches(9))
        png.unlink(missing_ok=True)
        if i % 5 == 0:
            print(f"  pptx: {i+1}/{need} 页", flush=True)
    prs.save(path)
    return path


def build_xlsx(out: Path, target_bytes: int) -> Path:
    path = out / "large-excel.xlsx"
    wb = Workbook(write_only=True)
    ws = wb.create_sheet("Data")
    rnd = random.Random(20260922)
    widths = [12, 60, 60, 60, 24, 24, 24, 24, 24, 12]
    ws.append(["ID"] + [f"列{c}" for c in range(1, len(widths))])
    per_row_guess = sum(widths)
    rows = max(1000, int(target_bytes / per_row_guess))
    for i in range(rows):
        ws.append([i + 1] + ["".join(rnd.choices(string.ascii_letters + string.digits, k=w))
                            for w in widths[1:]])
        if i % 50000 == 0:
            print(f"  xlsx: {i}/{rows} 行", flush=True)
    wb.save(path)
    return path


def build_pdf(out: Path, target_bytes: int, work: Path) -> Path:
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.utils import ImageReader
    from reportlab.pdfgen import canvas as pdfcanvas
    path = out / "large-doc.pdf"
    c = pdfcanvas.Canvas(str(path), pagesize=A4)
    rnd = random.Random(20260923)
    img_px = 1024
    per_img_guess = img_px * img_px * 3 * 1.02
    need = max(2, int(target_bytes / per_img_guess))
    for i in range(need):
        png = work / f"pdf-img-{i}.png"
        noise_png(png, img_px, seed=2000 + i)
        c.setFont("Helvetica", 14)
        c.drawString(40, 800, f"Archived large PDF page {i+1} (image {img_px}x{img_px})")
        c.drawImage(ImageReader(str(png)), 40, 120, width=500, height=500)
        c.showPage()
        png.unlink(missing_ok=True)
    c.save()
    return path


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=str(Path(__file__).resolve().parents[1] / "public" / "samples-large"))
    ap.add_argument("--target-mb", type=int, default=50)
    ap.add_argument("--only", default="docx,xlsx,pptx,pdf")
    args = ap.parse_args()

    out = Path(args.out).resolve()
    out.mkdir(parents=True, exist_ok=True)
    work = out / "_work"
    work.mkdir(exist_ok=True)
    target = args.target_mb * 1024 * 1024
    want = {s.strip() for s in args.only.split(",") if s.strip()}
    made: list[Path] = []
    started = time.time()

    for name, fn in (("docx", build_docx), ("pptx", build_pptx), ("xlsx", build_xlsx), ("pdf", build_pdf)):
        if name not in want:
            continue
        t0 = time.time()
        print(f"[{name}] 生成中（目标 {args.target_mb}MB）…", flush=True)
        if name in ("docx", "pptx", "pdf"):
            p = fn(out, target, work)          # type: ignore[arg-type]
        else:
            p = fn(out, target)                # type: ignore[arg-type]
        made.append(p)
        print(f"[{name}] {p.name} = {human(p.stat().st_size)}，用时 {time.time()-t0:.1f}s", flush=True)

    try:
        work.rmdir()
    except OSError:
        pass
    print("--- 汇总 ---")
    for p in made:
        print(f"{p.name:20s} {human(p.stat().st_size)}")
    print(f"总用时 {time.time()-started:.1f}s；输出目录 {out}")
    print("make-large-samples-done")


if __name__ == "__main__":
    main()
