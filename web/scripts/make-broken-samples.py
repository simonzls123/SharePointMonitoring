#!/usr/bin/env python
"""生成"Word 打开时提示需要修复"的损坏样本，用于验证预览引擎/降级链的行为。

覆盖真实故障里最常见的 6 种：
  1) document.xml 被截断（zip 完好、XML 不完整）—— 最典型，Word 会提示"发现内容有问题，是否修复"
  2) document.xml 标签未闭合 / 非法字符
  3) 缺 [Content_Types].xml（OPC 包结构损坏）
  4) 缺 word/document.xml（主部件丢失）
  5) zip 中部字节被破坏（CRC/解压失败）
  6) 关系引用错误（document.xml.rels 指向不存在的部件）

输出：web/public/samples-broken/*.docx（.gitignore 忽略，仅本机验证用）
用法：python web/scripts/make-broken-samples.py
"""
from __future__ import annotations

import shutil
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
SRC = HERE.parent / "public" / "samples" / "smoke.docx"        # 先跑 make-smoke-samples.ps1 生成
OUT = HERE.parent / "public" / "samples-broken"

CT = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
      '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
      '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
      '<Default Extension="xml" ContentType="application/xml"/>'
      '<Override PartName="/word/document.xml" '
      'ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
RELS = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" '
        'Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" '
        'Target="word/document.xml"/></Relationships>')
DOC = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
       '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>'
       '<w:p><w:r><w:t>损坏样本：本行之后 XML 故意被破坏</w:t></w:r></w:p>'
       '<w:p><w:r><w:t>第二段正常文本</w:t></w:r></w:p></w:body></w:document>')


def write_zip(path: Path, parts: dict[str, str]) -> None:
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in parts.items():
            z.writestr(name, data)


def main() -> None:
    if not SRC.exists():
        raise SystemExit(f"缺基础样本 {SRC}，请先运行 web/scripts/make-smoke-samples.ps1")
    OUT.mkdir(parents=True, exist_ok=True)

    base = {"[Content_Types].xml": CT, "_rels/.rels": RELS, "word/document.xml": DOC}

    # 1) 截断 document.xml（保留前 85%：正文已经出现、后面被切断 —— 这才是"Word 提示修复"的典型形态）
    parts = dict(base)
    parts["word/document.xml"] = DOC[: int(len(DOC) * 0.85)]
    write_zip(OUT / "broken-1-truncated-xml.docx", parts)

    # 2) XML 未闭合 + 非法控制字符
    parts = dict(base)
    parts["word/document.xml"] = DOC.replace("</w:body></w:document>", "") + "\x00\x01"
    write_zip(OUT / "broken-2-malformed-xml.docx", parts)

    # 3) 缺 [Content_Types].xml
    parts = {k: v for k, v in base.items() if k != "[Content_Types].xml"}
    write_zip(OUT / "broken-3-no-content-types.docx", parts)

    # 4) 缺 word/document.xml
    parts = {k: v for k, v in base.items() if k != "word/document.xml"}
    write_zip(OUT / "broken-4-no-document.docx", parts)

    # 5) zip 中部字节破坏（改写一小段：真实损坏往往只是几个字节；也便于验证"部分恢复"）
    p5 = OUT / "broken-5-corrupt-zip.docx"
    write_zip(p5, dict(base))
    raw = bytearray(p5.read_bytes())
    mid = len(raw) // 2
    for i in range(mid, min(mid + 16, len(raw))):
        raw[i] ^= 0xFF
    p5.write_bytes(bytes(raw))

    # 6) 关系引用错误：document.xml.rels 指向不存在的部件
    parts = dict(base)
    parts["word/_rels/document.xml.rels"] = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId9" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" '
        'Target="styles-not-exist.xml"/></Relationships>')
    write_zip(OUT / "broken-6-bad-relationship.docx", parts)

    # 附带一个"正常"对照
    shutil.copyfile(SRC, OUT / "ok-control.docx")

    print("--- 生成结果 ---")
    for p in sorted(OUT.glob("*.docx")):
        print(f"{p.name:34s} {p.stat().st_size:>8,} B")
    print("make-broken-samples-done")


if __name__ == "__main__":
    main()
