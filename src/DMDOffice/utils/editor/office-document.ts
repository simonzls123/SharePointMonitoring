import {
  locateWordParagraph,
  readWordDocumentContext,
  type OfficeLocationResult,
  type WordDocumentContext,
  type WordDocumentParagraph,
} from "@/utils/editor/word-document";

const DOCUMENT_CHAR_BUDGET = 40_000;
const SPREADSHEET_MAX_ROWS = 1_000;
const SPREADSHEET_MAX_COLUMNS = 60;

interface TextParagraph {
  GetText?: () => string | null;
}

interface DrawingDocument {
  GetAllParagraphs?: () => TextParagraph[];
}

interface PresentationShape {
  GetDocContent?: () => DrawingDocument | null;
}

interface PresentationSlide {
  GetAllShapes?: () => PresentationShape[];
}

interface Presentation {
  GetSlidesCount?: () => number;
  GetSlideByIndex?: (index: number) => PresentationSlide | null;
  GetCurrentSlide?: () => PresentationSlide | null;
  GetCurSlideIndex?: () => number;
}

interface CellRange {
  GetAddress?: () => string;
  GetRange?: (address: string) => CellRange | null;
  GetText?: () => unknown;
  GetValue2?: () => unknown;
  Select?: () => void;
}

interface Spreadsheet {
  Activate?: () => void;
  GetName?: () => string;
  GetSelection?: () => CellRange | null;
  GetUsedRange?: () => CellRange | null;
  GetRange?: (address: string) => CellRange | null;
}

interface SelectedPropertyElement {
  get_ObjectType?: () => number;
  get_ObjectValue?: () => unknown;
}

interface OfficeEditorRuntime {
  asc_getDocumentName?: () => string;
  asc_getActiveWorksheetIndex?: () => number;
  asc_getActiveRangeStr?: () => string;
  asc_getWorksheetsCount?: () => number;
  asc_getWorksheetName?: (index: number) => string;
  asc_getCurSlideObjectsNames?: () => string[];
  asc_getSelectedDrawingObjectsCount?: () => number;
  GetSheet?: (name: string) => Spreadsheet | null;
  GetActiveSheet?: () => Spreadsheet | null;
  GetSelection?: () => CellRange | null;
  GetPresentation?: () => Presentation | null;
  goToPage?: (index: number) => void;
  getCurrentPage?: () => number;
  getSelectedElements?: () => SelectedPropertyElement[];
}

interface OfficeEditorWindow extends Window {
  Asc?: {
    editor?: OfficeEditorRuntime;
  };
}

export function readOfficeDocumentContext(
  documentType: string | null,
): WordDocumentContext | null {
  if (documentType === "word") {
    return readWordDocumentContext();
  }
  const editor = getOfficeEditor();
  if (!editor) return null;
  if (documentType === "cell") {
    return readSpreadsheetContext(editor);
  }
  if (documentType === "slide") {
    return readPresentationContext(editor);
  }
  return null;
}

export function readOfficeSelectionContext(
  documentType: string | null,
): WordDocumentContext | null {
  const editor = getOfficeEditor();
  if (!editor) return null;
  if (documentType === "cell") {
    return readSpreadsheetSelectionContext(editor);
  }
  if (documentType === "slide") {
    return readPresentationSelectionContext(editor);
  }
  return null;
}

export function locateOfficeReference(
  documentType: string | null,
  target: string,
): OfficeLocationResult {
  if (documentType === "word") {
    return locateWordParagraph(target);
  }
  const editor = getOfficeEditor();
  if (!editor) return { located: false, page: null };
  if (documentType === "cell") {
    return {
      located: locateSpreadsheetReference(editor, target),
      page: null,
    };
  }
  if (documentType === "slide") {
    const match = target.match(/^Slide(\d+)/i);
    const slideIndex = match ? Number(match[1]) - 1 : -1;
    if (slideIndex < 0) return { located: false, page: null };
    editor.goToPage?.(slideIndex);
    return { located: true, page: slideIndex + 1 };
  }
  return { located: false, page: null };
}

function readSpreadsheetContext(
  editor: OfficeEditorRuntime,
): WordDocumentContext | null {
  const sheetCount = editor.asc_getWorksheetsCount?.() || 0;
  if (!sheetCount) return null;

  const paragraphs: WordDocumentParagraph[] = [];
  const sourceLines: string[] = [];
  let sourceCharacterCount = 0;
  let usedCharacters = 0;
  let truncated = false;

  for (let sheetIndex = 0; sheetIndex < sheetCount; sheetIndex += 1) {
    const sheetName =
      safeCall(() => editor.asc_getWorksheetName?.(sheetIndex)) ||
      `Sheet${sheetIndex + 1}`;
    const sheet =
      safeCall(() => editor.GetSheet?.(sheetName)) ||
      (sheetIndex === 0
        ? safeCall(() => editor.GetActiveSheet?.())
        : null);
    const usedRange = sheet?.GetUsedRange?.();
    const address = usedRange?.GetAddress?.() || "";
    const bounds = parseSpreadsheetAddress(address);

    let values: unknown[][] = [];
    let rangeTruncated = false;
    if (bounds && sheet?.GetRange) {
      const sampleEndRow = Math.min(bounds.endRow, SPREADSHEET_MAX_ROWS);
      const sampleEndColumn = Math.min(
        bounds.endColumn,
        SPREADSHEET_MAX_COLUMNS,
      );
      const sampleAddress = `A1:${columnName(sampleEndColumn)}${sampleEndRow}`;
      const sample = sheet.GetRange(sampleAddress);
      values = normalizeCellMatrix(sample?.GetValue2?.(), sampleEndRow);
      if (
        bounds.endRow > SPREADSHEET_MAX_ROWS ||
        bounds.endColumn > SPREADSHEET_MAX_COLUMNS
      ) {
        rangeTruncated = true;
      }
    }

    let sheetHasContent = false;
    values.forEach((row, rowIndex) => {
      const cells = row
        .map((value, columnIndex) => ({
          address: `${columnName(columnIndex + 1)}${rowIndex + 1}`,
          value: formatCellValue(value),
        }))
        .filter((cell) => cell.value);
      if (!cells.length) return;
      sheetHasContent = true;
      const text = cells
        .map((cell) => `${cell.address}=${cell.value}`)
        .join(" | ");
      const id = `${sheetName}!R${rowIndex + 1}`;
      sourceCharacterCount += Array.from(text).length;
      if (
        truncated ||
        usedCharacters + Array.from(text).length > DOCUMENT_CHAR_BUDGET
      ) {
        truncated = true;
        return;
      }
      const paragraph: WordDocumentParagraph = {
        id,
        index: paragraphs.length,
        text,
        styleName: "SpreadsheetRow",
        isHeading: rowIndex === 0,
        inTable: true,
        fonts: [],
        fontSizePt: null,
        bold: null,
        italic: null,
        lineSpacing: "无法核验",
        spacingBeforePt: 0,
        spacingAfterPt: 0,
        firstLineIndentPt: 0,
      };
      paragraphs.push(paragraph);
      sourceLines.push(
        `[${id}][表格][工作表:${sheetName}] 第 ${rowIndex + 1} 行：${text}`,
      );
      usedCharacters += Array.from(text).length;
    });
    if (!sheetHasContent && !truncated) {
      const id = `${sheetName}!R0`;
      const text = `工作表 ${sheetName} 为空`;
      const paragraph: WordDocumentParagraph = {
        id,
        index: paragraphs.length,
        text,
        styleName: "SpreadsheetEmptySheet",
        isHeading: true,
        inTable: false,
        fonts: [],
        fontSizePt: null,
        bold: null,
        italic: null,
        lineSpacing: "无法核验",
        spacingBeforePt: 0,
        spacingAfterPt: 0,
        firstLineIndentPt: 0,
      };
      paragraphs.push(paragraph);
      sourceLines.push(`[${id}][工作表:${sheetName}] ${text}`);
      usedCharacters += Array.from(text).length;
    }
    truncated ||= rangeTruncated;
  }

  return {
    title: editorTitle(editor, "Excel 工作簿"),
    paragraphs,
    outline: paragraphs.filter((paragraph) => paragraph.isHeading),
    text: sourceLines.join("\n"),
    sourceCharacterCount,
    characterCount: usedCharacters,
    truncated,
    pageSettings: null,
  };
}

function readPresentationContext(
  editor: OfficeEditorRuntime,
): WordDocumentContext | null {
  const presentation = editor.GetPresentation?.();
  const slideCount = presentation?.GetSlidesCount?.() || 0;
  if (!slideCount) return null;

  const paragraphs: WordDocumentParagraph[] = [];
  const sourceLines: string[] = [];
  let sourceCharacterCount = 0;
  let usedCharacters = 0;
  let truncated = false;

  for (let slideIndex = 0; slideIndex < slideCount; slideIndex += 1) {
    const slide = presentation?.GetSlideByIndex?.(slideIndex);
    const shapes = slide?.GetAllShapes?.() || [];
    let slideHasContent = false;
    shapes.forEach((shape, shapeIndex) => {
      const textParagraphs =
        shape
          .GetDocContent?.()
          ?.GetAllParagraphs?.()
          ?.map((paragraph) => normalizeText(paragraph.GetText?.() || ""))
          .filter(Boolean) || [];
      if (!textParagraphs.length) return;
      slideHasContent = true;
      const text = textParagraphs.join(" / ");
      const id = `Slide${slideIndex + 1}!${shapeIndex + 1}`;
      sourceCharacterCount += Array.from(text).length;
      if (usedCharacters + Array.from(text).length > DOCUMENT_CHAR_BUDGET) {
        truncated = true;
        return;
      }
      const paragraph: WordDocumentParagraph = {
        id,
        index: paragraphs.length,
        text,
        styleName: shapeIndex === 0 ? "PresentationTitle" : "PresentationText",
        isHeading: shapeIndex === 0,
        inTable: false,
        fonts: [],
        fontSizePt: null,
        bold: null,
        italic: null,
        lineSpacing: "无法核验",
        spacingBeforePt: 0,
        spacingAfterPt: 0,
        firstLineIndentPt: 0,
      };
      paragraphs.push(paragraph);
      sourceLines.push(
        `[${id}] 幻灯片 ${slideIndex + 1} · 文本 ${shapeIndex + 1}：${text}`,
      );
      usedCharacters += Array.from(text).length;
    });
    if (!slideHasContent && !truncated) {
      const id = `Slide${slideIndex + 1}`;
      const text = `第 ${slideIndex + 1} 张幻灯片没有可提取文字`;
      const paragraph: WordDocumentParagraph = {
        id,
        index: paragraphs.length,
        text,
        styleName: "PresentationEmptySlide",
        isHeading: true,
        inTable: false,
        fonts: [],
        fontSizePt: null,
        bold: null,
        italic: null,
        lineSpacing: "无法核验",
        spacingBeforePt: 0,
        spacingAfterPt: 0,
        firstLineIndentPt: 0,
      };
      paragraphs.push(paragraph);
      sourceLines.push(`[${id}] ${text}`);
      usedCharacters += Array.from(text).length;
    }
  }

  return {
    title: editorTitle(editor, "PowerPoint 演示文稿"),
    paragraphs,
    outline: paragraphs.filter((paragraph) => paragraph.isHeading),
    text: sourceLines.join("\n"),
    sourceCharacterCount,
    characterCount: usedCharacters,
    truncated,
    pageSettings: null,
  };
}

function readSpreadsheetSelectionContext(
  editor: OfficeEditorRuntime,
): WordDocumentContext | null {
  const sheet = safeCall(() => editor.GetActiveSheet?.());
  if (!sheet) return null;
  const sheetName =
    safeCall(() => sheet.GetName?.()) ||
    safeCall(() =>
      editor.asc_getWorksheetName?.(
        editor.asc_getActiveWorksheetIndex?.() || 0,
      ),
    ) ||
    "当前工作表";
  const selection =
    safeCall(() => editor.GetSelection?.()) ||
    safeCall(() => sheet.GetSelection?.());
  const rawAddress =
    safeCall(() => selection?.GetAddress?.()) ||
    safeCall(() => editor.asc_getActiveRangeStr?.()) ||
    "";
  const selectedRanges = splitSpreadsheetRanges(rawAddress);
  if (!selectedRanges.length) return null;

  const paragraphs: WordDocumentParagraph[] = [];
  const sourceLines: string[] = [];
  let sourceCharacterCount = 0;
  let usedCharacters = 0;
  let truncated = false;

  for (const selectedRange of selectedRanges) {
    const bounds = parseSpreadsheetAddress(selectedRange);
    if (!bounds) continue;
    const startRow = Math.max(1, bounds.startRow);
    const endRow = Math.max(startRow, bounds.endRow);
    const startColumn = Math.max(1, bounds.startColumn);
    const endColumn = Math.max(startColumn, bounds.endColumn);
    const sampleEndRow = Math.min(endRow, startRow + SPREADSHEET_MAX_ROWS - 1);
    const sampleEndColumn = Math.min(
      endColumn,
      startColumn + SPREADSHEET_MAX_COLUMNS - 1,
    );
    const sampleAddress = `${columnName(startColumn)}${startRow}:${columnName(
      sampleEndColumn,
    )}${sampleEndRow}`;
    const range = sheet.GetRange?.(sampleAddress);
    if (!range) continue;
    if (sampleEndRow < endRow || sampleEndColumn < endColumn) {
      truncated = true;
    }

    const expectedRows = sampleEndRow - startRow + 1;
    const displayValues = normalizeCellMatrix(
      safeCall(() => range.GetText?.()),
      expectedRows,
    );
    const rawValues = normalizeCellMatrix(
      safeCall(() => range.GetValue2?.()),
      expectedRows,
    );
    const values = matrixHasContent(displayValues) ? displayValues : rawValues;

    values.forEach((row, rowOffset) => {
      const rowNumber = startRow + rowOffset;
      const cells = row
        .map((value, columnOffset) => ({
          address: `${columnName(startColumn + columnOffset)}${rowNumber}`,
          value: formatCellValue(value),
        }))
        .filter((cell) => cell.value);
      if (!cells.length) return;
      const text = cells
        .map((cell) => `${cell.address}=${cell.value}`)
        .join(" | ");
      sourceCharacterCount += Array.from(text).length;
      if (
        truncated ||
        usedCharacters + Array.from(text).length > DOCUMENT_CHAR_BUDGET
      ) {
        truncated = true;
        return;
      }
      const id = `${sheetName}!R${rowNumber}`;
      paragraphs.push({
        id,
        index: paragraphs.length,
        text,
        styleName: "SpreadsheetSelectionRow",
        isHeading: rowNumber === startRow,
        inTable: true,
        fonts: [],
        fontSizePt: null,
        bold: null,
        italic: null,
        lineSpacing: "无法核验",
        spacingBeforePt: 0,
        spacingAfterPt: 0,
        firstLineIndentPt: 0,
      });
      sourceLines.push(
        `[${id}][选区][工作表:${sheetName}] 第 ${rowNumber} 行：${text}`,
      );
      usedCharacters += Array.from(text).length;
    });
  }

  if (!paragraphs.length) return null;
  const rangeLabel = selectedRanges.join(", ");
  const scopeLabel = `${sheetName}!${rangeLabel}`;
  return {
    title: editorTitle(editor, "Excel 工作簿"),
    paragraphs,
    outline: paragraphs.filter((paragraph) => paragraph.isHeading),
    text: [
      `[选区范围] ${scopeLabel}`,
      "只分析当前 Excel 选区，不要引用未选中的工作表内容。",
      ...sourceLines,
    ].join("\n"),
    sourceCharacterCount,
    characterCount: usedCharacters,
    truncated,
    pageSettings: null,
    scope: {
      kind: "selection",
      label: scopeLabel,
    },
  };
}

function readPresentationSelectionContext(
  editor: OfficeEditorRuntime,
): WordDocumentContext | null {
  const presentation = safeCall(() => editor.GetPresentation?.());
  const slideCount = presentation?.GetSlidesCount?.() || 0;
  if (!presentation || !slideCount) return null;
  const currentSlideIndex = clampIndex(
    safeCall(() => presentation.GetCurSlideIndex?.()) ??
      safeCall(() => editor.getCurrentPage?.()) ??
      0,
    slideCount,
  );
  const slide =
    safeCall(() => presentation.GetCurrentSlide?.()) ||
    safeCall(() => presentation.GetSlideByIndex?.(currentSlideIndex));
  const shapes = safeCall(() => slide?.GetAllShapes?.()) || [];
  if (!slide || !shapes.length) return null;
  const shapeNames =
    safeCall(() => editor.asc_getCurSlideObjectsNames?.()) || [];
  const selectedNames = selectedPresentationShapeNames(editor);
  const selectedNameSet = new Set(selectedNames);
  const hasSelectedShape =
    selectedNameSet.size > 0 &&
    (safeCall(() => editor.asc_getSelectedDrawingObjectsCount?.()) || 0) > 0;
  const resolvedShapeIndexes = new Set<number>();
  if (hasSelectedShape) {
    shapeNames.forEach((name, index) => {
      if (selectedNameSet.has(name)) resolvedShapeIndexes.add(index);
    });
  }

  const paragraphs: WordDocumentParagraph[] = [];
  const sourceLines: string[] = [];
  let sourceCharacterCount = 0;
  let usedCharacters = 0;
  let truncated = false;

  const appendShape = (shapeIndex: number, shape: PresentationShape) => {
    const shapeName = shapeNames[shapeIndex] || `对象 ${shapeIndex + 1}`;
    const textParagraphs =
      safeCall(() =>
        shape
          .GetDocContent?.()
          ?.GetAllParagraphs?.()
          ?.map((paragraph) => normalizeText(paragraph.GetText?.() || ""))
          .filter(Boolean),
      ) || [];
    const text = textParagraphs.join(" / ");
    sourceCharacterCount += Array.from(text).length;
    if (usedCharacters + Array.from(text).length > DOCUMENT_CHAR_BUDGET) {
      truncated = true;
      return;
    }
    const id = `Slide${currentSlideIndex + 1}!${shapeIndex + 1}`;
    const scopeTag = hasSelectedShape ? "[选中对象]" : "[当前页]";
    const paragraphText =
      text || `${scopeTag} ${shapeName} 没有可直接提取的文字`;
    paragraphs.push({
      id,
      index: paragraphs.length,
      text: paragraphText,
      styleName: hasSelectedShape
        ? "PresentationSelectedShape"
        : shapeIndex === 0
          ? "PresentationTitle"
          : "PresentationText",
      isHeading: shapeIndex === 0,
      inTable: false,
      fonts: [],
      fontSizePt: null,
      bold: null,
      italic: null,
      lineSpacing: "无法核验",
      spacingBeforePt: 0,
      spacingAfterPt: 0,
      firstLineIndentPt: 0,
    });
    sourceLines.push(
      `[${id}] ${scopeTag} ${shapeName}：${paragraphText}`,
    );
    if (text) usedCharacters += Array.from(text).length;
  };

  if (hasSelectedShape && resolvedShapeIndexes.size) {
    for (const shapeIndex of resolvedShapeIndexes) {
      const shape = shapes[shapeIndex];
      if (shape) appendShape(shapeIndex, shape);
    }
  } else if (hasSelectedShape) {
    for (const shapeName of selectedNames) {
      const id = `Slide${currentSlideIndex + 1}`;
      const text = `[选中对象] ${shapeName} 没有可直接提取的文字`;
      paragraphs.push({
        id,
        index: paragraphs.length,
        text,
        styleName: "PresentationSelectedShape",
        isHeading: paragraphs.length === 0,
        inTable: false,
        fonts: [],
        fontSizePt: null,
        bold: null,
        italic: null,
        lineSpacing: "无法核验",
        spacingBeforePt: 0,
        spacingAfterPt: 0,
        firstLineIndentPt: 0,
      });
      sourceLines.push(`[${id}] ${text}`);
    }
  } else {
    shapes.forEach((shape, shapeIndex) => appendShape(shapeIndex, shape));
  }

  if (!paragraphs.length) return null;
  const scopeLabel = hasSelectedShape
    ? `第 ${currentSlideIndex + 1} 页 · 选中对象：${selectedNames.join("、")}`
    : `第 ${currentSlideIndex + 1} 页（未选中对象，按当前页分析）`;
  return {
    title: editorTitle(editor, "PowerPoint 演示文稿"),
    paragraphs,
    outline: paragraphs.filter((paragraph) => paragraph.isHeading),
    text: [
      `[选区范围] ${scopeLabel}`,
      "只分析当前页选中的对象；如果没有选中对象，则只分析当前页。不要引用其他幻灯片。",
      ...sourceLines,
    ].join("\n"),
    sourceCharacterCount,
    characterCount: usedCharacters,
    truncated,
    pageSettings: null,
    scope: {
      kind: hasSelectedShape ? "selection" : "current_slide",
      label: scopeLabel,
    },
  };
}

function locateSpreadsheetReference(
  editor: OfficeEditorRuntime,
  target: string,
) {
  const separator = target.indexOf("!");
  if (separator <= 0) return false;
  const sheetName = target.slice(0, separator);
  const reference = target.slice(separator + 1);
  const sheet =
    safeCall(() => editor.GetSheet?.(sheetName)) ||
    safeCall(() => editor.GetActiveSheet?.());
  if (!sheet) return false;
  const rowMatches = Array.from(target.matchAll(/R(\d+)/gi)).map((match) =>
    Number(match[1]),
  );
  const rowRange =
    reference.match(/^R\d+/i) && rowMatches.length
      ? { start: rowMatches[0], end: rowMatches[rowMatches.length - 1] }
      : null;
  const address = rowRange
    ? `A${rowRange.start}:Z${rowRange.end}`
    : reference;
  sheet.Activate?.();
  const range = sheet.GetRange?.(address);
  range?.Select?.();
  const selected = range?.GetAddress?.() || "";
  const normalizedSelected = selected
    .split("!")
    .pop()
    ?.replace(/\$/g, "")
    .toUpperCase();
  return normalizedSelected === address.toUpperCase();
}

function getOfficeEditor() {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  return (frame?.contentWindow as OfficeEditorWindow | null)?.Asc?.editor;
}

function editorTitle(editor: OfficeEditorRuntime, fallback: string) {
  const title = safeCall(() => editor.asc_getDocumentName?.());
  if (title) return title;
  if (typeof window === "undefined") return fallback;
  return new URLSearchParams(window.location.search).get("fileName") || fallback;
}

function safeCall<T>(callback: () => T) {
  try {
    return callback();
  } catch {
    return null;
  }
}

function normalizeCellMatrix(value: unknown, expectedRows: number) {
  if (value === null || value === undefined) return [];
  if (!Array.isArray(value)) return [[value]];
  if (!value.length) return [];
  if (Array.isArray(value[0])) {
    return value.filter(Array.isArray) as unknown[][];
  }
  const columns = Math.max(1, Math.ceil(value.length / expectedRows));
  const rows: unknown[][] = [];
  for (let row = 0; row < expectedRows; row += 1) {
    rows.push(value.slice(row * columns, (row + 1) * columns));
  }
  return rows;
}

function matrixHasContent(values: unknown[][]) {
  return values.some((row) =>
    row.some((value) => Boolean(formatCellValue(value))),
  );
}

function splitSpreadsheetRanges(address: string) {
  return address
    .replaceAll("$", "")
    .split(/[,;]/)
    .map((part) => {
      const separator = part.lastIndexOf("!");
      return (separator >= 0 ? part.slice(separator + 1) : part).trim();
    })
    .filter((part) => /^[A-Z]+\d+(?::[A-Z]+\d+)?$/i.test(part));
}

function selectedPresentationShapeNames(editor: OfficeEditorRuntime) {
  const elements = safeCall(() => editor.getSelectedElements?.()) || [];
  const names = elements.flatMap((element) => {
    if (element.get_ObjectType?.() !== 6) return [];
    const value = safeCall(() => element.get_ObjectValue?.());
    if (!value || typeof value !== "object") return [];
    const name = (value as { name?: unknown }).name;
    return typeof name === "string" && name.trim() ? [name.trim()] : [];
  });
  return [...new Set(names)];
}

function clampIndex(value: number, count: number) {
  if (!Number.isFinite(value)) return 0;
  return Math.max(0, Math.min(count - 1, Math.trunc(value)));
}

function formatCellValue(value: unknown) {
  if (value === null || value === undefined) return "";
  if (typeof value === "string") return value.trim();
  if (typeof value === "number" || typeof value === "boolean") {
    return String(value);
  }
  try {
    return JSON.stringify(value);
  } catch {
    return String(value);
  }
}

function normalizeText(value: string) {
  return value.replace(/\u00a0/g, " ").replace(/\s+/g, " ").trim();
}

function parseSpreadsheetAddress(address: string) {
  const match = address
    .replaceAll("$", "")
    .match(/([A-Z]+)(\d+)(?::([A-Z]+)(\d+))?/i);
  if (!match) return null;
  return {
    startRow: Number(match[2]),
    startColumn: columnNumber(match[1]),
    endRow: Number(match[4] || match[2]),
    endColumn: columnNumber(match[3] || match[1]),
  };
}

function columnNumber(value: string) {
  let result = 0;
  for (const character of value.toUpperCase()) {
    result = result * 26 + character.charCodeAt(0) - 64;
  }
  return result;
}

function columnName(value: number) {
  let result = "";
  let remaining = Math.max(1, value);
  while (remaining > 0) {
    remaining -= 1;
    result = String.fromCharCode(65 + (remaining % 26)) + result;
    remaining = Math.floor(remaining / 26);
  }
  return result;
}
