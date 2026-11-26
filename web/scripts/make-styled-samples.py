#!/usr/bin/env python
"""生成"带样式"的 Office 样本，用于验证预览引擎的排版/样式保真度（不只是纯文字）。

产出（web/public/samples-styled/，.gitignore 忽略）：
  styled-word.docx   标题/多级标题/加粗斜体下划线/字体与颜色/项目符号与编号/表格(表头底纹)/图片/分页/页眉页脚
  styled-ppt.pptx    封面(配色标题)/要点页/图片页/表格页（3~4 页）
  styled-excel.xlsx  合并标题、表头底纹加粗、列宽、数字格式（百分比/货币/日期）、公式

用法：python web/scripts/make-styled-samples.py
"""
from __future__ import annotations

import random
from datetime import date
from pathlib import Path

from PIL import Image, ImageDraw
from docx import Document
from docx.enum.section import WD_SECTION
from docx.enum.table import WD_TABLE_ALIGNMENT
from docx.enum.text import WD_ALIGN_PARAGRAPH, WD_BREAK
from docx.oxml.ns import qn
from docx.shared import Pt, RGBColor, Inches, Cm
from openpyxl import Workbook
from openpyxl.styles import Alignment, Font, PatternFill, Border, Side
from openpyxl.utils import get_column_letter
from pptx import Presentation
from pptx.dml.color import RGBColor as PptRGB
from pptx.util import Inches as PptIn, Pt as PptPt

HERE = Path(__file__).resolve().parent
OUT = HERE.parent / "public" / "samples-styled"


def banner_image(path: Path, w: int = 1200, h: int = 420, seed: int = 1) -> None:
    """画一张有渐变/色块的图片（比纯噪声更像"业务插图"，也能看出渲染是否到位）。"""
    img = Image.new("RGB", (w, h), (250, 250, 252))
    d = ImageDraw.Draw(img)
    for y in range(h):
        d.line([(0, y), (w, y)], fill=(30 + y % 60, 90 + (y * 2) % 120, 200 - (y % 80)))
    rnd = random.Random(seed)
    for _ in range(28):
        x, y = rnd.randrange(w), rnd.randrange(h)
        r = rnd.randrange(20, 90)
        d.ellipse([x, y, x + r, y + r], outline=(255, 255, 255), width=3)
    d.rectangle([40, 40, 520, 150], fill=(255, 255, 255))
    d.text((60, 80), "ARCHIVE PREVIEW", fill=(20, 40, 90))
    img.save(path, format="PNG")


def styled_word(out: Path, work: Path) -> Path:
    doc = Document()
    # 默认字体（中文用 微软雅黑，西文用 Calibri）
    style = doc.styles["Normal"]
    style.font.name = "Calibri"
    style.font.size = Pt(10.5)
    # 注意：必须用 get_or_add_rPr()，直接取 .rPr 在新样式上是 None（第一次写样式时踩过）
    style.element.get_or_add_rPr().rFonts.set(qn("w:eastAsia"), "微软雅黑")

    # 页眉页脚（测引擎对 header/footer 的支持程度）
    sec = doc.sections[0]
    sec.header.paragraphs[0].text = "归档预览样式验证 · 页眉"
    sec.footer.paragraphs[0].text = "SharePoint 归档系统 · 第 1 页起 · 页脚"

    t = doc.add_heading("归档文件预览 · 样式与排版验证", level=0)
    t.alignment = WD_ALIGN_PARAGRAPH.CENTER
    for r in t.runs:
        r.font.size = Pt(22)
        r.font.color.rgb = RGBColor(0x1F, 0x4E, 0x79)
        r.font.name = "微软雅黑"
        r._element.get_or_add_rPr().rFonts.set(qn("w:eastAsia"), "微软雅黑")

    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    r = p.add_run("副标题：只读预览 · 大文件 · 损坏修复")
    r.italic = True
    r.font.size = Pt(12)
    r.font.color.rgb = RGBColor(0x80, 0x80, 0x80)

    doc.add_heading("一、文本样式", level=1)
    p = doc.add_paragraph("这一行包含：")
    r = p.add_run("加粗"); r.bold = True
    p.add_run("、")
    r = p.add_run("斜体"); r.italic = True
    p.add_run("、")
    r = p.add_run("下划线"); r.underline = True
    p.add_run("、")
    r = p.add_run("红色大字"); r.font.color.rgb = RGBColor(0xC0, 0x00, 0x00); r.font.size = Pt(14)
    p.add_run("、")
    r = p.add_run("等宽字体"); r.font.name = "Consolas"
    p.add_run("。")

    p = doc.add_paragraph()
    r = p.add_run("宋体 / Times New Roman 混排：归档冷数据（Cold Data）分级存储。")
    r.font.name = "Times New Roman"
    r._element.get_or_add_rPr().rFonts.set(qn("w:eastAsia"), "宋体")

    doc.add_heading("二、列表", level=1)
    for i, txt in enumerate(["策略命中候选", "SOM 复核闸门", "归档删源 + 原名单只读占位", "WebDAV / 浏览器只读打开"], 1):
        doc.add_paragraph(txt, style="List Bullet")
    for i, txt in enumerate(["扫描（内容库直读）", "复核（SOM 校验权限与 SHA）", "归档（写存储 → 建占位 → 删源）"], 1):
        doc.add_paragraph(txt, style="List Number")

    doc.add_heading("三、表格（表头底纹）", level=1)
    table = doc.add_table(rows=1, cols=4)
    table.style = "Light Grid Accent 1"
    table.alignment = WD_TABLE_ALIGNMENT.CENTER
    hdr = table.rows[0].cells
    for i, h in enumerate(["文件名", "大小", "状态", "归档时间"]):
        hdr[i].text = h
        for r in hdr[i].paragraphs[0].runs:
            r.bold = True
    for name, size, st, ts in [
        ("季度报表.docx", "2.1 MB", "已归档", "2026-09-19 10:22"),
        ("大型图纸.pptx", "50.4 MB", "已归档", "2026-09-20 12:01"),
        ("历史台账.xlsx", "44.8 MB", "已归档", "2026-09-20 12:02"),
    ]:
        cells = table.add_row().cells
        for i, v in enumerate([name, size, st, ts]):
            cells[i].text = v

    doc.add_heading("四、图片", level=1)
    img = work / "word-banner.png"
    banner_image(img)
    doc.add_picture(str(img), width=Inches(6.2))
    doc.add_paragraph("图 1：带渐变与色块的测试图（用于验证图片渲染）")

    # 分页 → 第 2 页
    doc.add_page_break()
    doc.add_heading("五、第二页（验证翻页）", level=1)
    for i in range(1, 13):
        doc.add_paragraph(f"第 2 页第 {i} 段：翻页后应能看到这一页的内容，页码/页眉页脚若支持也应更新。")
    r = doc.add_paragraph().add_run("结束标记 ★")
    r.bold = True; r.font.size = Pt(16); r.font.color.rgb = RGBColor(0x00, 0x70, 0x30)

    path = out / "styled-word.docx"
    doc.save(path)
    img.unlink(missing_ok=True)
    return path


def styled_ppt(out: Path, work: Path) -> Path:
    prs = Presentation()
    # 封面
    s1 = prs.slides.add_slide(prs.slide_layouts[0])
    s1.shapes.title.text = "归档预览 · 样式验证"
    s1.shapes.title.text_frame.paragraphs[0].runs[0].font.size = PptPt(40)
    s1.shapes.title.text_frame.paragraphs[0].runs[0].font.color.rgb = PptRGB(0x1F, 0x4E, 0x79)
    s1.placeholders[1].text = "只读预览 / 大文件 / 损坏修复 · 2026-09-20"
    s1.placeholders[1].text_frame.paragraphs[0].runs[0].font.color.rgb = PptRGB(0x80, 0x80, 0x80)

    # 要点页
    s2 = prs.slides.add_slide(prs.slide_layouts[1])
    s2.shapes.title.text = "要点"
    tf = s2.placeholders[1].text_frame
    tf.text = "Rust/WASM 解析 + Canvas 渲染"
    for txt in ["docx / xlsx / pptx 三种 OOXML", "PDF 走浏览器原生（Range 流式）", "不支持格式直接下载", "损坏文件先体检再抢救"]:
        p = tf.add_paragraph(); p.text = txt; p.level = 0

    # 图片页
    img = work / "ppt-banner.png"
    banner_image(img, w=1400, h=520, seed=7)
    s3 = prs.slides.add_slide(prs.slide_layouts[5])
    s3.shapes.title.text = "图片页"
    s3.shapes.add_picture(str(img), PptIn(0.8), PptIn(1.5), width=PptIn(9))

    # 表格页
    s4 = prs.slides.add_slide(prs.slide_layouts[5])
    s4.shapes.title.text = "表格页"
    rows, cols = 5, 4
    tbl = s4.shapes.add_table(rows, cols, PptIn(0.8), PptIn(1.6), PptIn(9), PptIn(2.6)).table
    data = [["文件名", "大小", "状态", "时间"]] + [
        ["季度报表.docx", "2.1 MB", "已归档", "09-19"],
        ["大型图纸.pptx", "50.4 MB", "已归档", "09-20"],
        ["历史台账.xlsx", "44.8 MB", "已归档", "09-20"],
        ["说明.pdf", "60.0 MB", "已归档", "09-20"],
    ]
    for i, row in enumerate(data):
        for j, v in enumerate(row):
            cell = tbl.cell(i, j)
            cell.text = v
            para = cell.text_frame.paragraphs[0]
            if para.runs:
                para.runs[0].font.size = PptPt(12)
                if i == 0:
                    para.runs[0].font.bold = True
                    para.runs[0].font.color.rgb = PptRGB(0xFF, 0xFF, 0xFF)
            if i == 0:
                cell.fill.solid(); cell.fill.fore_color.rgb = PptRGB(0x1F, 0x4E, 0x79)

    path = out / "styled-ppt.pptx"
    prs.save(path)
    img.unlink(missing_ok=True)
    return path


def styled_excel(out: Path) -> Path:
    wb = Workbook()
    ws = wb.active
    ws.title = "汇总"
    ws.merge_cells("A1:F1")
    ws["A1"] = "归档文件预览 · 样式验证表"
    ws["A1"].font = Font(size=16, bold=True, color="FFFFFF")
    ws["A1"].fill = PatternFill("solid", fgColor="1F4E79")
    ws["A1"].alignment = Alignment(horizontal="center", vertical="center")

    headers = ["文件名", "大小(MB)", "占比", "归档日期", "是否只读", "备注"]
    thin = Side(style="thin", color="B0B0B0")
    for j, h in enumerate(headers, 1):
        c = ws.cell(row=2, column=j, value=h)
        c.font = Font(bold=True)
        c.fill = PatternFill("solid", fgColor="DDEBF7")
        c.border = Border(bottom=thin)

    rows = [
        ("季度报表.docx", 2.1, 0.02, date(2026, 9, 19), "是", "Word 样式齐全"),
        ("大型图纸.pptx", 50.4, 0.35, date(2026, 9, 20), "是", "16 页含图"),
        ("历史台账.xlsx", 44.8, 0.31, date(2026, 9, 20), "是", "20 万单元格"),
        ("说明.pdf", 60.0, 0.32, date(2026, 9, 20), "是", "浏览器原生预览"),
    ]
    for i, (n, mb, pct, d, ro, note) in enumerate(rows, start=3):
        ws.cell(row=i, column=1, value=n)
        ws.cell(row=i, column=2, value=mb).number_format = "0.0"
        ws.cell(row=i, column=3, value=pct).number_format = "0.0%"
        ws.cell(row=i, column=4, value=d).number_format = "yyyy-mm-dd"
        ws.cell(row=i, column=5, value=ro)
        ws.cell(row=i, column=6, value=note)
    ws.cell(row=7, column=1, value="合计").font = Font(bold=True)
    ws.cell(row=7, column=2, value="=SUM(B3:B6)").number_format = "0.0"
    ws.cell(row=7, column=3, value="=SUM(C3:C6)").number_format = "0.0%"

    for j, w in enumerate([22, 12, 10, 14, 10, 22], start=1):
        ws.column_dimensions[get_column_letter(j)].width = w

    path = out / "styled-excel.xlsx"
    wb.save(path)
    return path


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    work = OUT / "_work"
    work.mkdir(exist_ok=True)
    made = [styled_word(OUT, work), styled_ppt(OUT, work), styled_excel(OUT)]
    try:
        work.rmdir()
    except OSError:
        pass
    print("--- 生成结果 ---")
    for p in made:
        print(f"{p.name:22s} {p.stat().st_size:>9,} B")
    print("make-styled-samples-done")


if __name__ == "__main__":
    main()
