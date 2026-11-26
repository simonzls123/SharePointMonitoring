from pathlib import Path

from pptx import Presentation
from pptx.dml.color import RGBColor
from pptx.enum.shapes import MSO_SHAPE
from pptx.enum.text import PP_ALIGN, MSO_ANCHOR
from pptx.util import Inches, Pt


NAVY = RGBColor(15, 35, 66)
BLUE = RGBColor(33, 105, 210)
TEAL = RGBColor(20, 166, 151)
CORAL = RGBColor(241, 112, 91)
LIGHT = RGBColor(244, 248, 253)
WHITE = RGBColor(255, 255, 255)
MUTED = RGBColor(92, 111, 139)


def add_text(
    slide,
    text,
    left,
    top,
    width,
    height,
    size,
    color,
    bold=False,
    align=PP_ALIGN.LEFT,
):
    shape = slide.shapes.add_textbox(left, top, width, height)
    frame = shape.text_frame
    frame.clear()
    frame.vertical_anchor = MSO_ANCHOR.MIDDLE
    paragraph = frame.paragraphs[0]
    paragraph.alignment = align
    run = paragraph.add_run()
    run.text = text
    run.font.name = "Microsoft YaHei"
    run.font.size = Pt(size)
    run.font.bold = bold
    run.font.color.rgb = color
    return shape


def add_box(
    slide,
    left,
    top,
    width,
    height,
    fill,
    line=None,
    radius=True,
):
    kind = MSO_SHAPE.ROUNDED_RECTANGLE if radius else MSO_SHAPE.RECTANGLE
    shape = slide.shapes.add_shape(kind, left, top, width, height)
    shape.fill.solid()
    shape.fill.fore_color.rgb = fill
    shape.line.color.rgb = line or fill
    return shape


def build():
    prs = Presentation()
    prs.slide_width = Inches(13.333)
    prs.slide_height = Inches(7.5)
    blank = prs.slide_layouts[6]

    slide = prs.slides.add_slide(blank)
    add_box(slide, 0, 0, prs.slide_width, prs.slide_height, NAVY, radius=False)
    add_box(slide, Inches(9.8), Inches(-1.2), Inches(5.2), Inches(5.2), BLUE)
    add_box(slide, Inches(11.1), Inches(3.2), Inches(3.2), Inches(3.2), TEAL)
    add_text(
        slide,
        "DMS OFFICE",
        Inches(0.85),
        Inches(1.1),
        Inches(8.6),
        Inches(0.8),
        30,
        RGBColor(148, 190, 255),
        True,
    )
    add_text(
        slide,
        "Word · Excel · PowerPoint",
        Inches(0.8),
        Inches(2.0),
        Inches(9.5),
        Inches(1.3),
        46,
        WHITE,
        True,
    )
    add_text(
        slide,
        "Rust 本地文件网关 · 浏览器内编辑 · 同源安全写回",
        Inches(0.9),
        Inches(3.55),
        Inches(9.0),
        Inches(0.7),
        19,
        RGBColor(196, 215, 241),
    )
    add_box(
        slide,
        Inches(0.85),
        Inches(4.75),
        Inches(3.1),
        Inches(0.85),
        CORAL,
    )
    add_text(
        slide,
        "点击开始编辑",
        Inches(0.85),
        Inches(4.75),
        Inches(3.1),
        Inches(0.85),
        18,
        WHITE,
        True,
        PP_ALIGN.CENTER,
    )

    slide = prs.slides.add_slide(blank)
    add_box(slide, 0, 0, prs.slide_width, prs.slide_height, LIGHT, radius=False)
    add_text(
        slide,
        "三种文档，一个编辑体验",
        Inches(0.75),
        Inches(0.55),
        Inches(11.8),
        Inches(0.9),
        31,
        NAVY,
        True,
    )
    add_text(
        slide,
        "保留 Office 级功能区，同时由 Rust 负责会话、文件流和写回。",
        Inches(0.8),
        Inches(1.35),
        Inches(11.5),
        Inches(0.6),
        16,
        MUTED,
    )
    cards = [
        ("WORD", "文档排版", BLUE),
        ("EXCEL", "数据表格", TEAL),
        ("POWERPOINT", "演示文稿", CORAL),
    ]
    for index, (title, subtitle, color) in enumerate(cards):
        left = Inches(0.8 + index * 4.05)
        add_box(slide, left, Inches(2.2), Inches(3.55), Inches(3.8), WHITE)
        add_box(slide, left, Inches(2.2), Inches(3.55), Inches(0.22), color)
        add_text(
            slide,
            title,
            left + Inches(0.28),
            Inches(2.65),
            Inches(3.0),
            Inches(0.7),
            23,
            color,
            True,
        )
        add_text(
            slide,
            subtitle,
            left + Inches(0.28),
            Inches(3.35),
            Inches(3.0),
            Inches(0.55),
            17,
            NAVY,
            True,
        )
        add_text(
            slide,
            "可直接修改内容，并从“文件 > 保存”回写。",
            left + Inches(0.28),
            Inches(4.15),
            Inches(2.9),
            Inches(0.9),
            13,
            MUTED,
        )

    slide = prs.slides.add_slide(blank)
    add_box(slide, 0, 0, prs.slide_width, prs.slide_height, WHITE, radius=False)
    add_text(
        slide,
        "保存链路",
        Inches(0.8),
        Inches(0.75),
        Inches(5.0),
        Inches(0.9),
        31,
        NAVY,
        True,
    )
    steps = [
        ("01", "浏览器编辑", "OnlyOffice / X2T"),
        ("02", "Rust 网关", "流式接收 + SHA-256"),
        ("03", "业务写回", "PUT + 乐观并发"),
    ]
    for index, (number, title, subtitle) in enumerate(steps):
        left = Inches(0.9 + index * 4.15)
        add_box(slide, left, Inches(2.45), Inches(3.45), Inches(2.5), LIGHT)
        add_text(
            slide,
            number,
            left + Inches(0.25),
            Inches(2.72),
            Inches(0.8),
            Inches(0.6),
            24,
            BLUE if index == 0 else TEAL if index == 1 else CORAL,
            True,
        )
        add_text(
            slide,
            title,
            left + Inches(0.25),
            Inches(3.35),
            Inches(2.95),
            Inches(0.6),
            20,
            NAVY,
            True,
        )
        add_text(
            slide,
            subtitle,
            left + Inches(0.25),
            Inches(4.05),
            Inches(2.95),
            Inches(0.5),
            13,
            MUTED,
        )
        if index < len(steps) - 1:
            arrow = slide.shapes.add_shape(
                MSO_SHAPE.CHEVRON,
                left + Inches(3.55),
                Inches(3.3),
                Inches(0.45),
                Inches(0.55),
            )
            arrow.fill.solid()
            arrow.fill.fore_color.rgb = RGBColor(190, 204, 224)
            arrow.line.fill.background()
    add_text(
        slide,
        "刷新后从业务系统重新取件，修改仍然存在。",
        Inches(0.9),
        Inches(5.55),
        Inches(11.4),
        Inches(0.7),
        17,
        MUTED,
        False,
        PP_ALIGN.CENTER,
    )

    output = Path(__file__).resolve().parents[1] / "public" / "files" / "dms-rust-demo.pptx"
    output.parent.mkdir(parents=True, exist_ok=True)
    prs.save(output)
    print(output)


if __name__ == "__main__":
    build()
