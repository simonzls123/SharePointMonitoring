"""造一个用于验证"PDF 归档预览"的小样例 PDF（3 页、含中文与表格），便于人眼核对渲染结果。"""
import sys
from reportlab.lib.pagesizes import A4
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.cidfonts import UnicodeCIDFont
from reportlab.pdfgen import canvas

OUT = sys.argv[1] if len(sys.argv) > 1 else "pdf-preview-sample.pdf"
pdfmetrics.registerFont(UnicodeCIDFont("STSong-Light"))

c = canvas.Canvas(OUT, pagesize=A4)
W, H = A4


def page_title(text, sub):
    c.setFont("STSong-Light", 20)
    c.drawString(60, H - 80, text)
    c.setFont("STSong-Light", 11)
    c.drawString(60, H - 104, sub)
    c.line(60, H - 116, W - 60, H - 116)


# 第 1 页
page_title("PDF 归档预览验证", "第 1 页 / 共 3 页 · 用于验证 DocPreview 的 PDF 渲染")
c.setFont("STSong-Light", 12)
lines = [
    "一、目的",
    "  这份文件用来验证：已归档的 PDF 能不能在浏览器里直接预览。",
    "  预览链路：SP 点开 → WFE 模块 302 → DocPreview 只读查看器 → 浏览器内置 PDF 阅读器（Range 分段读取）。",
    "",
    "二、要核对的三点",
    "  1. 页数正确（应为 3 页）；",
    "  2. 中文字形正常（不是方框、不是乱码）；",
    "  3. 大文件拖动/翻页不卡（内容接口支持 Range，206 分段返回）。",
]
y = H - 160
for ln in lines:
    c.drawString(60, y, ln)
    y -= 22
c.showPage()

# 第 2 页：表格
page_title("第 2 页 · 表格与对齐", "检查线框、底纹、数字对齐")
c.setFont("STSong-Light", 11)
rows = [
    ("文件名", "大小", "状态", "归档时间"),
    ("季度报表.docx", "2.1 MB", "已归档", "2026-09-19 10:22"),
    ("大型图纸.pptx", "50.4 MB", "已归档", "2026-09-20 12:01"),
    ("历史台账.xlsx", "44.8 MB", "已归档", "2026-09-20 12:02"),
    ("本样例.pdf", "小于 1 MB", "已归档", "2026-09-21"),
]
top, rh = H - 170, 26
for i, r in enumerate(rows):
    yy = top - i * rh
    if i == 0:
        c.setFillGray(0.88)
        c.rect(60, yy - 6, W - 120, rh, fill=1, stroke=0)
        c.setFillGray(0)
    c.rect(60, yy - 6, W - 120, rh, fill=0, stroke=1)
    for j, txt in enumerate(r):
        c.drawString(68 + j * 120, yy, txt)
c.showPage()

# 第 3 页：图形与结束标记
page_title("第 3 页 · 图形与结束标记", "看到本页说明 3 页都渲染出来了")
c.setFillColorRGB(0.2, 0.4, 0.8)
c.rect(60, H - 320, 200, 120, fill=1, stroke=0)
c.setFillColorRGB(0.9, 0.3, 0.2)
c.circle(360, H - 260, 60, fill=1, stroke=0)
c.setFillGray(0)
c.setFont("STSong-Light", 14)
c.drawString(60, H - 380, "—— PDF 样例结束 ——")
c.showPage()

c.save()
print("written", OUT)
