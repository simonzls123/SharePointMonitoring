"""
生成 DocPreview 测试夹具（现代格式 + 多份内容不同的老格式源文件）。

只依赖 python-docx / openpyxl / python-pptx；老格式（.doc/.xls/.ppt）由
make-fixtures.ps1 再用私有 LibreOffice Runtime 转换出来。

用法：python make-fixtures.py <outDir>
"""
import os
import sys

from docx import Document
from docx.shared import Pt
from openpyxl import Workbook
from pptx import Presentation
from pptx.util import Inches, Pt as PPt


def make_docx(path: str, paragraphs: int, title: str) -> None:
    doc = Document()
    style = doc.styles["Normal"]
    style.font.name = "Microsoft YaHei"
    style.font.size = Pt(11)
    doc.add_heading(title, level=1)
    for i in range(paragraphs):
        doc.add_paragraph(
            f"{i + 1}. 这是第 {i + 1} 段测试内容 —— DocPreview 老格式转换与并发验证 "
            f"(fixture={os.path.basename(path)})"
        )
    doc.save(path)


def make_xlsx(path: str, rows: int, title: str) -> None:
    workbook = Workbook()
    sheet = workbook.active
    sheet.title = title
    sheet.append(["序号", "名称", "数量", "备注"])
    for i in range(rows):
        sheet.append([i + 1, f"项目 {i + 1}", (i + 1) * 3, f"fixture={os.path.basename(path)}"])
    workbook.save(path)


def make_pptx(path: str, slides: int, title: str) -> None:
    presentation = Presentation()
    for i in range(slides):
        layout = presentation.slide_layouts[1]
        slide = presentation.slides.add_slide(layout)
        slide.shapes.title.text = f"{title} — 第 {i + 1} 页"
        body = slide.placeholders[1].text_frame
        body.text = f"DocPreview 转换夹具 {os.path.basename(path)}"
        body.add_paragraph().text = f"slide index = {i + 1}"
    presentation.save(path)


def main() -> None:
    out = sys.argv[1] if len(sys.argv) > 1 else "."
    os.makedirs(out, exist_ok=True)
    for i in range(1, 7):
        make_docx(os.path.join(out, f"distinct-{i}.docx"), 10 + i * 7, f"并发转换夹具 {i}")
        make_xlsx(os.path.join(out, f"distinct-{i}.xlsx"), 40 + i * 25, f"Sheet{i}")
        make_pptx(os.path.join(out, f"distinct-{i}.pptx"), 3 + i, f"夹具 {i}")
    print(f"生成完成：{out}/distinct-1..6.{{docx,xlsx,pptx}}")


if __name__ == "__main__":
    main()
