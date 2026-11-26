import type {
  TemplateRuleExampleContentControl,
  TemplateRuleExampleHeaderFooter,
  TemplateRuleExampleParagraph,
  TemplateRuleExampleStructure,
  TemplateRuleExampleTable,
} from "@/utils/workspace-store";

const DOCUMENT_CHAR_BUDGET = 120_000;

interface WordParagraphStyle {
  GetName?: () => string;
  ToJSON?: () => string;
}

interface WordParagraphHandle {
  AddText?: (text: string) => unknown;
  GetText?: () => string | null;
  GetStyle?: () => WordParagraphStyle | null;
  GetParentTableCell?: () => unknown;
  GetSection?: () => WordSectionHandle | null;
  GetRange?: () => { Select?: () => void } | null;
  GetParaPr?: () => {
    SetKeepNext?: (keep: boolean) => void;
    SetKeepLines?: (keep: boolean) => void;
    SetPageBreakBefore?: (enabled: boolean) => void;
    ToJSON?: () => string;
  } | null;
  RemoveAllElements?: () => void;
  GetFontNames?: () => string[];
  GetTextPr?: () => WordTextPropertiesHandle | null;
  GetSpacingLineValue?: () => number;
  GetSpacingLineRule?: () => string;
  GetSpacingBefore?: () => number;
  GetSpacingAfter?: () => number;
  GetIndFirstLine?: () => number;
  GetAllContentControls?: () => WordContentControlHandle[];
  SetFontFamily?: (fontFamily: string) => void;
  SetFontSize?: (fontSizePt: number) => void;
  SetSpacingLine?: (value: number, rule: "auto" | "atLeast" | "exact") => void;
}

interface WordTextPropertiesHandle {
  ToJSON?: () => string;
}

interface WordLogicDocument {
  Document?: WordLogicDocument;
  GetAllParagraphs?: () => WordParagraphHandle[];
  GetAllTables?: () => WordTableHandle[];
  GetAllDrawingObjects?: () => WordDrawingHandle[];
  GetAllContentControls?: () => WordContentControlHandle[];
  GetSelectedDrawings?: () => WordDrawingHandle[];
  GetDefaultTextPr?: () => WordTextPropertiesHandle | null;
  GetPageCount?: () => number;
  GetFinalSection?: () => WordSectionHandle | null;
  GetSections?: () => WordSectionHandle[];
  GetHdrFtr?: () => {
    Get_CurHdrFtr?: () => WordHeaderFooterHandle | null;
  } | null;
  isHeaderEditing?: () => boolean;
  isFooterEditing?: () => boolean;
  CreateNewHistoryPoint?: () => void;
}

interface WordDrawingHandle {
  ToJSON?: (onlyContent?: boolean) => string;
  SetWrappingStyle?: (
    style:
      | "inline"
      | "square"
      | "tight"
      | "through"
      | "topAndBottom"
      | "behind"
      | "inFront",
  ) => void;
  SetDistances?: (
    left: number,
    top: number,
    right: number,
    bottom: number,
  ) => void;
  GetParentTableCell?: () => WordTableCellHandle | null;
}

interface WordSectionHandle {
  ToJSON?: () => string;
  GetHeader?: (
    type: "default" | "even" | "title",
    create?: boolean,
  ) => WordDocumentContentHandle | null;
  GetFooter?: (
    type: "default" | "even" | "title",
    create?: boolean,
  ) => WordDocumentContentHandle | null;
}

interface WordDocumentContentHandle {
  Document?: WordDocumentContentHandle;
  GetAllParagraphs?: () => WordParagraphHandle[];
  GetAllTables?: () => WordTableHandle[];
}

interface WordHeaderFooterHandle {
  Type?: number;
  GetSectionIndex?: () => number;
  GetContent?: () => WordDocumentContentHandle | null;
}

interface WordTableCellHandle {
  XF?: {
    qH?: number;
    za?: () => {
      qH?: number;
    };
  };
  GetContent?: () => WordLogicDocument | null;
  GetParentRow?: () => WordTableRowHandle | null;
  GetParentTable?: () => WordTableHandle | null;
  GetRowIndex?: () => number;
  GetIndex?: () => number;
  RemoveColumn?: () => boolean;
  RemoveRow?: () => boolean;
  SetCellPr?: (properties: {
    XF: { qH?: number };
    Yi: () => "tableCellPr";
  }) => boolean;
}

interface WordTableRowHandle {
  GetIndex?: () => number;
  GetCellsCount?: () => number;
  GetCell?: (column: number) => WordTableCellHandle | null;
  Remove?: () => boolean;
  AddRows?: (count: number, isBefore?: boolean) => WordTableRowHandle | null;
  SetTableHeader?: (value: boolean) => void;
  M0a?: {
    L5?: boolean;
    nI?: boolean;
  };
  nk?: () => void;
  Row?: {
    Pr?: {
      Copy?: () => unknown;
      TableHeader?: boolean;
      CantSplit?: boolean;
    };
    Set_Pr?: (properties: unknown) => void;
  };
}

interface WordTableHandle {
  Table?: unknown;
  GetRowsCount?: () => number;
  GetRow?: (row: number) => WordTableRowHandle | null;
  GetCell?: (row: number, column: number) => WordTableCellHandle | null;
  GetRange?: () => { Select?: () => void } | null;
  Select?: () => void;
  ToJSON?: () => string;
  AddRow?: () => void;
  AddColumn?: () => void;
}

interface WordEditorRuntime {
  GetDocument?: () => WordLogicDocument | null;
  asc_GetContentControlProperties?: () => WordContentControlProperties | null;
  asc_getDocumentName?: () => string;
  asc_getCanUndo?: () => boolean;
  asc_GetSelectedText?: (
    includeMarkup?: boolean,
    options?: { Numbering?: boolean },
  ) => string;
  asc_GetSelectionBounds?: () => number[][];
  getCurrentPage?: () => number;
  pluginMethod_InputText?: (text: string) => void;
  pluginMethod_PasteText?: (text: string) => void;
  pluginMethod_PasteHtml?: (html: string) => void;
  put_KeepNext?: (keep: boolean) => void;
  put_KeepLines?: (keep: boolean) => void;
  Undo?: () => void;
  asc_SetTrackRevisions?: (enabled: boolean) => void;
  asc_IsTrackRevisions?: () => boolean;
  asc_RejectChangesBySelection?: (moveCursor?: boolean) => void;
  asc_SetLocalTrackRevisions?: (enabled: boolean) => void;
  asc_GetLocalTrackRevisions?: () => boolean;
  asc_SetGlobalTrackRevisions?: (enabled: boolean) => void;
  asc_GetGlobalTrackRevisions?: () => boolean;
  asc_SetContentControlCheckBoxChecked?: (
    checked: boolean,
    key: string,
  ) => void;
  asc_SelectContentControlListItem?: (
    value: string | number,
    key: string,
  ) => void;
  asc_SetContentControlDatePickerDate?: (
    value: WordContentControlDateProperties,
  ) => void;
  asc_SetContentControlText?: (text: string, key: string) => void;
  addColumnLeft?: (trackRevisions: boolean) => void;
  addColumnRight?: (trackRevisions: boolean) => void;
  addRowAbove?: (trackRevisions: boolean) => void;
  addRowBelow?: (trackRevisions: boolean) => void;
}

interface WordContentControlHandle {
  $d?: { Za?: string };
  AddText?: (text: string) => unknown;
  GetAlias?: () => string;
  GetDropdownList?: () => WordContentControlDropdownList | null;
  GetPlaceholderText?: () => string;
  GetRange?: () => { GetText?: () => string; Select?: () => void } | null;
  GetTag?: () => string;
  RemoveAllElements?: () => void;
  ToJSON?: () => string;
}

interface WordContentControlDropdownList {
  GetAllItems?: () => WordContentControlListItem[];
}

interface WordContentControlListItem {
  GetText?: () => string;
  GetValue?: () => string;
}

interface WordContentControlProperties {
  get_DateTimePr?: () => WordContentControlDateProperties | null;
  get_InternalId?: () => string | number;
}

interface WordContentControlDateProperties {
  put_FullDate?: (value: Date) => void;
}

interface WordEditorWindow extends Window {
  Asc?: {
    editor?: WordEditorRuntime;
  };
}

export interface WordDocumentParagraph {
  id: string;
  index: number;
  text: string;
  styleName: string;
  isHeading: boolean;
  inTable: boolean;
  fonts: string[];
  fontSizePt: number | null;
  bold: boolean | null;
  italic: boolean | null;
  lineSpacing: string;
  spacingBeforePt: number;
  spacingAfterPt: number;
  firstLineIndentPt: number;
}

export interface WordDocumentContext {
  title: string;
  paragraphs: WordDocumentParagraph[];
  outline: WordDocumentParagraph[];
  text: string;
  sourceCharacterCount: number;
  characterCount: number;
  truncated: boolean;
  pageSettings: WordPageSettings | null;
  scope?: {
    kind: "document" | "selection" | "current_slide";
    label: string;
  };
}

export interface WordPageSettings {
  widthCm: number | null;
  heightCm: number | null;
  orientation: string;
  marginTopCm: number | null;
  marginBottomCm: number | null;
  marginLeftCm: number | null;
  marginRightCm: number | null;
  headerDistanceCm: number | null;
  footerDistanceCm: number | null;
  columns: number | null;
}

export interface WordRuleSelectorEvidence {
  scopeKind:
    | "paragraph"
    | "table"
    | "table_row"
    | "table_cell"
    | "content_control"
    | "header_footer"
    | "section"
    | "document";
  sectionIndex?: number;
  styleNames?: string[];
  headingPath?: string[];
  textPattern?: string;
  textHash?: string;
  table?: {
    rows?: number;
    columns?: number;
    gridColumns?: number;
    headerCells?: string[];
    headerRowCount?: number;
    rowCellCounts?: number[];
    rowGridSpans?: number[][];
    mergePattern?: string[];
    repeatHeader?: boolean;
    rowRole?: "header" | "body" | "footer";
    relativeRow?: number;
    relativeColumn?: number;
    cellGridSpan?: number;
    verticalMerge?: boolean;
    columnHeaderPath?: string[];
  };
  contentControl?: {
    tag?: string;
    nativeKey?: string;
    kind?: WordContentControlType;
  };
  headerFooter?: {
    kind?: "header" | "footer";
    sectionIndex?: number;
    referenceType?: string;
    partName?: string;
  };
}

export interface WordSelectionEvidence {
  selectedText: string;
  summary: string;
  selector: WordRuleSelectorEvidence;
  pageSettings?: WordPageSettings;
}

export interface WordSimilarRegion {
  kind:
    | "paragraph"
    | "table"
    | "table_row"
    | "table_cell"
    | "content_control"
    | "header_footer"
    | "section";
  index: number;
  label: string;
  tableIndex?: number;
  row?: number;
  column?: number;
  score?: number;
  confidence?: "exact" | "strong" | "review";
  reasons?: string[];
  headerFooter?: {
    kind: "header" | "footer";
    sectionIndex: number;
    referenceType: "default" | "even" | "title";
    partName?: string;
  };
}

export interface WordSimilarRegionAnchor {
  region: WordSimilarRegion;
  x: number;
  y: number;
}

interface WordTableStructureCell {
  column: number;
  startColumn: number;
  gridSpan: number;
  verticalMerge: boolean;
  text: string;
}

interface WordTableStructureRow {
  index: number;
  cells: WordTableStructureCell[];
  mergePattern: string;
}

interface WordTableStructure {
  columns: number;
  gridColumns: number;
  rows: WordTableStructureRow[];
  headerCells: string[];
  headerRowCount: number;
  repeatHeader: boolean;
}

export interface ParagraphReplacementResult {
  ok: boolean;
  stale: boolean;
  message: string;
}

export interface OfficeLocationResult {
  located: boolean;
  page: number | null;
}

export type WordTableOperation =
  | {
      kind: "add_row";
      position: number;
    }
  | {
      kind: "remove_row";
      position: number;
    }
  | {
      kind: "add_column";
      position: number;
    }
  | {
      kind: "remove_column";
      position: number;
    }
  | {
      kind: "set_cell";
      row: number;
      column: number;
      text: string;
    };

export interface WordTableSummary {
  index: number;
  rows: number;
  columns: number;
  firstCellText: string;
}

export interface WordLayoutRepairPlan {
  pageCount: number;
  tableCount: number;
  tableRowCount: number;
  tableHeaderMissingCount: number;
  tableRowSplitMissingCount: number;
  headingCount: number;
  levelOneHeadingCount: number;
  headingPaginationMissingCount: number;
  levelOnePageBreakMissingCount: number;
  selectedDrawingCount: number;
  drawingObjectCount: number;
  squareDrawingCount: number;
  unwrappedDrawingCount: number;
  signature: string;
}

export interface WordLayoutRepairOptions {
  tables?: boolean;
  headings?: boolean;
  levelOnePageBreaks?: boolean;
  selectedDrawings?: boolean;
  unwrappedDrawings?: boolean;
}

export interface WordLayoutRepairResult {
  pageCount: number;
  tableCount: number;
  headingCount: number;
  levelOneHeadingCount: number;
  selectedDrawingCount: number;
  unwrappedDrawingCount: number;
}

export interface WordTableCellSummary {
  row: number;
  column: number;
  text: string;
  nativeRowIndex: number | null;
  nativeCellIndex: number | null;
  verticalMerge: number;
  paragraphCount: number;
  nestedTableCount: number;
  contentControlCount: number;
}

export interface WordTableSnapshot {
  tables: Array<{
    rows: number;
    columns: number;
    cells: WordTableCellSummary[];
  }>;
}

export interface WordTableEditResult {
  ok: boolean;
  message: string;
  rows: number;
  columns: number;
}

export type WordContentControlType =
  | "text"
  | "checkbox"
  | "dropdown"
  | "date";

export interface WordContentControlSummary {
  index: number;
  anchor: string;
  nativeKey: string;
  tag: string;
  alias: string;
  type: WordContentControlType;
  value: string;
  placeholder: string;
  options: string[];
}

export interface WordContentControlSnapshot {
  controls: Array<{
    tag: string;
    value: string;
  }>;
}

export interface WordContentControlEditResult {
  ok: boolean;
  message: string;
  value: string;
}

export interface ParagraphReplacementStyle {
  fontFamily: string;
  fontSizePt: number;
  lineHeight: number;
}

export function readWordDocumentContext(): WordDocumentContext | null {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as WordEditorWindow | null;
  const editor = frameWindow?.Asc?.editor;
  const logicDocument = editor?.GetDocument?.();
  const handles = logicDocument?.GetAllParagraphs?.() || [];
  if (!frame || !frameWindow || !editor || !logicDocument || !handles.length) {
    return null;
  }

  const paragraphs: WordDocumentParagraph[] = [];
  const sourceLines: string[] = [];
  const defaultTextFormat = readWordTextFormat(
    logicDocument.GetDefaultTextPr?.()?.ToJSON?.(),
  );
  const pageSettings = readWordPageSettings(
    logicDocument.GetFinalSection?.()?.ToJSON?.(),
  );
  let sourceCharacterCount = 0;
  let usedCharacters = 0;
  let truncated = false;

  handles.forEach((handle, index) => {
    let text = "";
    try {
      text = normalizeParagraphText(handle.GetText?.() || "");
    } catch {
      return;
    }
    if (!text) return;

    sourceCharacterCount += Array.from(text).length;
    if (truncated) return;
    if (usedCharacters + Array.from(text).length > DOCUMENT_CHAR_BUDGET) {
      truncated = true;
      return;
    }

    let styleName = "Normal";
    let styleHandle: WordParagraphStyle | null = null;
    try {
      styleHandle = handle.GetStyle?.() || null;
      styleName = styleHandle?.GetName?.() || styleName;
    } catch {
      // Keep the conservative default when the editor omits style metadata.
    }
    let inTable = false;
    try {
      inTable = Boolean(handle.GetParentTableCell?.());
    } catch {
      // Table membership is optional metadata for the model prompt.
    }
    let fonts: string[] = [];
    let fontSizePt: number | null = null;
    let bold: boolean | null = null;
    let italic: boolean | null = null;
    let lineSpacing = "无法核验";
    let spacingBeforePt = 0;
    let spacingAfterPt = 0;
    let firstLineIndentPt = 0;
    try {
      fonts = handle.GetFontNames?.() || [];
      const format = resolveWordTextFormat(
        defaultTextFormat,
        readWordTextFormat(styleHandle?.ToJSON?.()),
        readWordTextFormat(handle.GetTextPr?.()?.ToJSON?.()),
      );
      const halfPoints = numberValue(format.sz);
      fontSizePt = halfPoints ? halfPoints / 2 : null;
      bold = booleanValue(format.b);
      italic = booleanValue(format.i);
      const value = handle.GetSpacingLineValue?.() || 0;
      const rule = handle.GetSpacingLineRule?.() || "";
      lineSpacing =
        value <= 0
          ? "默认"
          : rule === "auto"
            ? `${(value / 240).toFixed(2)} 倍`
            : `${(value / 20).toFixed(1)} pt`;
      spacingBeforePt = (handle.GetSpacingBefore?.() || 0) / 20;
      spacingAfterPt = (handle.GetSpacingAfter?.() || 0) / 20;
      firstLineIndentPt = (handle.GetIndFirstLine?.() || 0) / 20;
    } catch {
      // Keep conservative fallbacks when the editor omits format metrics.
    }

    const paragraph = {
      id: `P${index}`,
      index,
      text,
      styleName,
      isHeading: looksLikeHeading(styleName, text),
      inTable,
      fonts,
      fontSizePt,
      bold,
      italic,
      lineSpacing,
      spacingBeforePt,
      spacingAfterPt,
      firstLineIndentPt,
    };
    paragraphs.push(paragraph);
    sourceLines.push(
      `[${paragraph.id}]${paragraph.isHeading ? "[标题]" : ""}${
        paragraph.inTable ? "[表格]" : ""
      }${paragraph.fonts.length ? `[字体:${paragraph.fonts.join("/")}]` : ""}[行距:${
        paragraph.lineSpacing
      }][字号:${
        paragraph.fontSizePt
          ? `${paragraph.fontSizePt.toFixed(1)}pt`
          : "无法核验"
      }][粗体:${
        paragraph.bold === null ? "无法核验" : paragraph.bold ? "是" : "否"
      }][斜体:${
        paragraph.italic === null ? "无法核验" : paragraph.italic ? "是" : "否"
      }][段前后:${paragraph.spacingBeforePt.toFixed(1)}/${paragraph.spacingAfterPt.toFixed(
        1,
      )}pt][首行缩进:${paragraph.firstLineIndentPt.toFixed(1)}pt] ${paragraph.text}`,
    );
    usedCharacters += Array.from(text).length;
  });

  if (pageSettings) {
    sourceLines.unshift(formatWordPageSettings(pageSettings));
  }

  let title = "";
  try {
    title = editor.asc_getDocumentName?.() || "";
  } catch {
    // Fall back to the editor URL when the document runtime is still initializing.
  }
  if (!title && typeof window !== "undefined") {
    title =
      new URLSearchParams(window.location.search).get("fileName") ||
      paragraphs[0]?.text ||
      "未命名文档";
  }

  return {
    title,
    paragraphs,
    outline: paragraphs.filter((paragraph) => paragraph.isHeading),
    text: sourceLines.join("\n"),
    sourceCharacterCount,
    characterCount: usedCharacters,
    truncated,
    pageSettings,
  };
}

export function readWordTemplateRuleStructure(): TemplateRuleExampleStructure | null {
  const editor = getWordEditorRuntime();
  const document = editor?.GetDocument?.();
  const context = readWordDocumentContext();
  if (!editor || !document || !context) return null;

  const paragraphs = context.paragraphs.map((paragraph) => ({
    index: paragraph.index,
    text: paragraph.text,
    textHash: templateRuleTextHash(paragraph.text),
    headingLevel: paragraph.isHeading ? 1 : undefined,
    format: {
      styleNames: [paragraph.styleName],
      fontFamily: paragraph.fonts[0],
      sizePt: paragraph.fontSizePt ?? undefined,
      bold: paragraph.bold ?? undefined,
      italic: paragraph.italic ?? undefined,
      lineSpacing: parseTemplateRuleLineSpacing(paragraph.lineSpacing),
      runs: [
        {
          text: paragraph.text,
          fontFamily: paragraph.fonts[0],
          sizePt: paragraph.fontSizePt ?? undefined,
          bold: paragraph.bold ?? undefined,
          italic: paragraph.italic ?? undefined,
        },
      ],
    },
  }));

  const tables = templateRuleTablesFromHandles(document.GetAllTables?.() || []);

  const contentControls = listWordContentControls().map(
    (control): TemplateRuleExampleContentControl => ({
      index: control.index,
      depth: 0,
      parentIndex: null,
      childIndexes: [],
      descendantCount: 0,
      pathIndexes: [control.index],
      path: [control.alias || control.tag || `控件${control.index + 1}`],
      partName: "word/document.xml",
      tag: control.tag,
      alias: control.alias,
      nativeKey: control.nativeKey,
      kind: control.type,
      blockKind: "paragraph",
      text: control.value,
      textHash: templateRuleTextHash(control.value),
      ownText: control.value,
      ownTextHash: templateRuleTextHash(control.value),
      aggregateText: control.value,
      format: {
        styleNames: [],
        runs: control.value ? [{ text: control.value }] : [],
      },
    }),
  );

  const headerFooters: TemplateRuleExampleHeaderFooter[] = [];
  const sections = (document.GetSections?.() || []).map((section, index) => {
    const settings = readWordPageSettings(section.ToJSON?.());
    const headerReferences: NonNullable<
      TemplateRuleExampleStructure["sections"]
    >[number]["headers"] = [];
    const footerReferences: NonNullable<
      TemplateRuleExampleStructure["sections"]
    >[number]["footers"] = [];
    for (const type of ["default", "even", "title"] as const) {
      const header = templateRuleHeaderFooterPart(
        section.GetHeader?.(type, false),
        "header",
        index,
        type,
      );
      if (header) {
        headerFooters.push(header);
        headerReferences.push({
          type,
          relationshipId: header.partName,
          partName: header.partName,
        });
      }
      const footer = templateRuleHeaderFooterPart(
        section.GetFooter?.(type, false),
        "footer",
        index,
        type,
      );
      if (footer) {
        headerFooters.push(footer);
        footerReferences.push({
          type,
          relationshipId: footer.partName,
          partName: footer.partName,
        });
      }
    }
    return {
      index,
      text: "",
      textHash: templateRuleTextHash(""),
      settings: {
        pageWidthCm: settings?.widthCm ?? null,
        pageHeightCm: settings?.heightCm ?? null,
        pageOrientation: settings?.orientation ?? null,
        pageColumns: settings?.columns ?? null,
        marginTopCm: settings?.marginTopCm ?? null,
        marginBottomCm: settings?.marginBottomCm ?? null,
        marginLeftCm: settings?.marginLeftCm ?? null,
        marginRightCm: settings?.marginRightCm ?? null,
        headerDistanceCm: settings?.headerDistanceCm ?? null,
        footerDistanceCm: settings?.footerDistanceCm ?? null,
      },
      headers: headerReferences,
      footers: footerReferences,
    };
  });

  return {
    schemaVersion: 2,
    paragraphs,
    tables,
    contentControls,
    headerFooters,
    sections,
    truncated: context.truncated,
  };
}

function templateRuleHeaderFooterPart(
  content: WordDocumentContentHandle | null | undefined,
  kind: "header" | "footer",
  sectionIndex: number,
  type: "default" | "even" | "title",
): TemplateRuleExampleHeaderFooter | null {
  if (!content) return null;
  const paragraphs = templateRuleParagraphsFromHandles(
    content.GetAllParagraphs?.() || [],
  );
  const tables = templateRuleTablesFromHandles(
    content.GetAllTables?.() || [],
  );
  const contentControls = templateRuleContentControlsFromParagraphs(
    content.GetAllParagraphs?.() || [],
    `runtime-${kind}-${sectionIndex}-${type}`,
  );
  const text = paragraphs
    .map((paragraph) => paragraph.text)
    .filter(Boolean)
    .join("\n");
  if (!text.trim() && !tables.length && !contentControls.length) {
    return null;
  }
  return {
    partName: `runtime:${kind}:${sectionIndex}:${type}`,
    kind,
    references: [{ sectionIndex, type }],
    text,
    textHash: templateRuleTextHash(text),
    paragraphs,
    tables,
    contentControls,
    truncated: false,
  };
}

function templateRuleParagraphsFromHandles(
  handles: WordParagraphHandle[],
): TemplateRuleExampleParagraph[] {
  return handles.map((handle, index) => {
    const text = normalizeParagraphText(handle.GetText?.() || "");
    const styleHandle = handle.GetStyle?.() || null;
    const styleName = styleHandle?.GetName?.() || "Normal";
    const fonts = handle.GetFontNames?.() || [];
    const format = resolveWordTextFormat(
      {},
      readWordTextFormat(styleHandle?.ToJSON?.()),
      readWordTextFormat(handle.GetTextPr?.()?.ToJSON?.()),
    );
    const halfPoints = numberValue(format.sz);
    const lineValue = handle.GetSpacingLineValue?.() || 0;
    const lineRule = handle.GetSpacingLineRule?.() || "";
    return {
      index,
      text,
      textHash: templateRuleTextHash(text),
      headingLevel: /heading|title|标题|副标题/i.test(styleName)
        ? 1
        : undefined,
      format: {
        styleNames: [styleName],
        fontFamily: fonts[0],
        sizePt: halfPoints ? halfPoints / 2 : undefined,
        bold: booleanValue(format.b) ?? undefined,
        italic: booleanValue(format.i) ?? undefined,
        lineSpacing:
          lineValue > 0
            ? lineRule === "auto"
              ? lineValue / 240
              : lineValue / 20
            : undefined,
        runs: [
          {
            text,
            fontFamily: fonts[0],
            sizePt: halfPoints ? halfPoints / 2 : undefined,
            bold: booleanValue(format.b) ?? undefined,
            italic: booleanValue(format.i) ?? undefined,
          },
        ],
      },
    };
  });
}

function templateRuleTablesFromHandles(
  handles: WordTableHandle[],
): TemplateRuleExampleTable[] {
  return handles.map((table, tableIndex) => {
    const rows = Math.max(0, table.GetRowsCount?.() || 0);
    const rowCounts: number[] = [];
    const cells: TemplateRuleExampleTable["cells"] = [];
    const headerCells: string[] = [];
    let gridColumns = 0;
    for (let row = 0; row < rows; row += 1) {
      const rowHandle = table.GetRow?.(row);
      const count = Math.max(0, rowHandle?.GetCellsCount?.() || 0);
      rowCounts.push(count);
      gridColumns = Math.max(gridColumns, count);
      for (let column = 0; column < count; column += 1) {
        const text = readWordTableCellText(table, row, column)?.trim() || "";
        if (row === 0 && text) headerCells.push(text);
        cells.push({
          row: row + 1,
          column: column + 1,
          startColumn: column + 1,
          gridSpan: 1,
          verticalMerge: false,
          text,
          textHash: templateRuleTextHash(text),
          columnHeaderPath: [],
          format: {
            styleNames: [],
            runs: text ? [{ text }] : [],
          },
        });
      }
    }
    return {
      index: tableIndex,
      rows,
      gridColumns,
      headerCells,
      headerRowCount: rows ? 1 : 0,
      repeatHeader: false,
      rowCellCounts: rowCounts,
      rowGridSpans: rowCounts.map((count) =>
        Array.from({ length: count }, () => 1),
      ),
      mergePattern: rowCounts.map(() =>
        Array(gridColumns).fill("n").join(""),
      ),
      cells,
      directNestedTableCount: 0,
      descendantTableCount: 0,
    };
  });
}

function templateRuleContentControlsFromParagraphs(
  paragraphs: WordParagraphHandle[],
  partName: string,
): TemplateRuleExampleContentControl[] {
  const controls = paragraphs.flatMap(
    (paragraph) => paragraph.GetAllContentControls?.() || [],
  );
  return controls.map((control, index) => {
    const value = normalizeParagraphText(
      control.GetRange?.()?.GetText?.() || "",
    );
    const tag = control.GetTag?.() || "";
    const alias = control.GetAlias?.() || "";
    const type = detectContentControlType(control, value);
    return {
      index,
      depth: 0,
      parentIndex: null,
      childIndexes: [],
      descendantCount: 0,
      pathIndexes: [index],
      path: [alias || tag || `控件${index + 1}`],
      partName,
      tag,
      alias,
      nativeKey: control.$d?.Za || "",
      kind: type,
      blockKind: "paragraph",
      text: value,
      textHash: templateRuleTextHash(value),
      ownText: value,
      ownTextHash: templateRuleTextHash(value),
      aggregateText: value,
      format: {
        styleNames: [],
        runs: value ? [{ text: value }] : [],
      },
    };
  });
}

function parseTemplateRuleLineSpacing(value: string) {
  const match = value.match(/([0-9]+(?:\.[0-9]+)?)\s*倍/);
  return match ? Number(match[1]) : undefined;
}

function templateRuleTextHash(value: string) {
  let hash = 2_166_136_261;
  for (const character of value) {
    hash ^= character.codePointAt(0) || 0;
    hash = Math.imul(hash, 16_777_619);
  }
  return `rule-${(hash >>> 0).toString(16)}`;
}

function readActiveWordHeaderFooterEvidence(
  selectedText: string,
): WordSelectionEvidence | null {
  const apiDocument = getWordEditorRuntime()?.GetDocument?.();
  if (!apiDocument) return null;
  const advancedDocument = apiDocument.Document || apiDocument;
  const sections = apiDocument.GetSections?.() || [];
  const evidenceForMatch = ({
    kind,
    sectionIndex,
    referenceType,
    content,
  }: {
    kind: "header" | "footer";
    sectionIndex: number;
    referenceType: "default" | "even" | "title";
    content: WordDocumentContentHandle | null;
  }): WordSelectionEvidence => {
    const paragraphs = content?.GetAllParagraphs?.() || [];
    const paragraphText = paragraphs
      .map((paragraph) =>
        normalizeParagraphText(paragraph.GetText?.() || ""),
      )
      .find(
        (text) =>
          Boolean(text) &&
          (text === selectedText ||
            text.includes(selectedText) ||
            selectedText.includes(text)),
      );
    const targetText = paragraphText || selectedText;
    const pageSettings = readWordPageSettings(
      sections[sectionIndex]?.ToJSON?.(),
    ) || undefined;
    return {
      selectedText,
      summary: `${kind === "header" ? "页眉" : "页脚"} · 第 ${
        sectionIndex + 1
      } 节 · ${referenceType} · ${targetText.slice(0, 48)}`,
      selector: {
        scopeKind: "header_footer",
        sectionIndex,
        textPattern: wordRuleTextPattern(targetText),
        textHash: wordRuleTextHash(targetText),
        headerFooter: {
          kind,
          sectionIndex,
          referenceType,
          partName: `runtime:${kind}:${sectionIndex}:${referenceType}`,
        },
      },
      pageSettings,
    };
  };
  const active = advancedDocument.GetHdrFtr?.()?.Get_CurHdrFtr?.();
  if (active) {
    const kind = advancedDocument.isHeaderEditing?.()
      ? "header"
      : advancedDocument.isFooterEditing?.()
        ? "footer"
        : active.Type === 1
          ? "header"
          : active.Type === 2
            ? "footer"
            : null;
    if (kind) {
      const activeContent = active.GetContent?.() || null;
      let sectionIndex: number = active.GetSectionIndex?.() ?? 0;
      let referenceType: "default" | "even" | "title" = "default";
      for (const [candidateSectionIndex, section] of sections.entries()) {
        for (const type of ["default", "even", "title"] as const) {
          const content =
            kind === "header"
              ? section.GetHeader?.(type, false)
              : section.GetFooter?.(type, false);
          if (content?.Document && content.Document === activeContent) {
            sectionIndex = candidateSectionIndex;
            referenceType = type;
            break;
          }
        }
      }
      if (
        !Number.isInteger(sectionIndex) ||
        sectionIndex < 0 ||
        sectionIndex >= sections.length
      ) {
        sectionIndex = 0;
      }
      return evidenceForMatch({
        kind,
        sectionIndex,
        referenceType,
        content: active.GetContent?.() || null,
      });
    }
  }

  const matches: Array<{
    kind: "header" | "footer";
    sectionIndex: number;
    referenceType: "default" | "even" | "title";
    content: WordDocumentContentHandle;
  }> = [];
  const seenContent = new Set<WordDocumentContentHandle>();
  for (const [sectionIndex, section] of sections.entries()) {
    for (const kind of ["header", "footer"] as const) {
      for (const referenceType of ["default", "even", "title"] as const) {
        const content =
          kind === "header"
            ? section.GetHeader?.(referenceType, false)
            : section.GetFooter?.(referenceType, false);
        if (!content) continue;
        const identity = content.Document || content;
        if (seenContent.has(identity)) continue;
        const text = (content.GetAllParagraphs?.() || [])
          .map((paragraph) =>
            normalizeParagraphText(paragraph.GetText?.() || ""),
          )
          .filter(Boolean);
        if (
          !text.some(
            (value) =>
              value === selectedText ||
              value.includes(selectedText) ||
              selectedText.includes(value),
          )
        ) {
          continue;
        }
        seenContent.add(identity);
        matches.push({
          kind,
          sectionIndex,
          referenceType,
          content,
        });
      }
    }
  }
  return matches.length === 1
    ? evidenceForMatch(matches[0])
    : null;
}

export function readWordSelectionEvidence(): WordSelectionEvidence | null {
  const editor = getWordEditorRuntime();
  const logicDocument = editor?.GetDocument?.();
  if (!editor || !logicDocument) return null;
  let selectedText = "";
  try {
    selectedText = normalizeParagraphText(
      editor.asc_GetSelectedText?.(false, { Numbering: false }) || "",
    );
  } catch {
    return null;
  }
  if (!selectedText) return null;

  const headerFooterEvidence =
    readActiveWordHeaderFooterEvidence(selectedText);
  if (headerFooterEvidence) return headerFooterEvidence;

  const controls = listWordContentControls();
  const controlMatch = controls.find((control) => {
    const value = normalizeParagraphText(control.value);
    return (
      value.length >= 2 &&
      (selectedText === value || selectedText.includes(value))
    );
  });
  if (controlMatch) {
    return {
      selectedText,
      summary: `内容控件${controlMatch.index + 1} · ${
        controlMatch.tag || controlMatch.alias || "未命名"
      }`,
      selector: {
        scopeKind: "content_control",
        textPattern: wordRuleTextPattern(controlMatch.value),
        textHash: wordRuleTextHash(controlMatch.value),
        contentControl: {
          tag: controlMatch.tag || undefined,
          nativeKey: controlMatch.nativeKey || undefined,
          kind: controlMatch.type,
        },
      },
    };
  }

  const tables = logicDocument.GetAllTables?.() || [];
  for (const [index, table] of tables.entries()) {
    const structure = readWordTableStructure(table);
    if (!structure) continue;
    const matchingCells = structure.rows.flatMap((row) =>
      row.cells.flatMap((cell) => {
        if (!cell.text) return [];
        const matches =
          selectedText === cell.text ||
          (Array.from(cell.text).length >= 2 &&
            selectedText.includes(cell.text));
        if (!matches) {
          return [];
        }
        return [{ ...cell, row: row.index }];
      }),
    );
    if (!matchingCells.length) continue;

    const matchedRows = new Set(matchingCells.map((cell) => cell.row));
    const scopeKind =
      matchedRows.size > 1
        ? "table"
        : matchingCells.length > 1
          ? "table_row"
          : "table_cell";
    const anchorCell = matchingCells.reduce((best, current) =>
      Array.from(current.text).length > Array.from(best.text).length
        ? current
        : best,
    );
    const rowRole = tableRowRole(
      anchorCell.row,
      structure.headerRowCount,
    );
    const columnHeaderPath = tableColumnHeaderPath(
      structure,
      anchorCell.row,
      anchorCell.column,
    );
    const relativeRow = Math.max(
      0,
      anchorCell.row - Math.min(structure.headerRowCount, anchorCell.row),
    );
    const tableFields = {
      rows: structure.rows.length,
      columns: structure.columns,
      gridColumns: structure.gridColumns,
      headerCells: structure.headerCells,
      headerRowCount: structure.headerRowCount,
      rowCellCounts: structure.rows.map((row) => row.cells.length),
      rowGridSpans: structure.rows.map((row) =>
        row.cells.map((cell) => cell.gridSpan),
      ),
      mergePattern: structure.rows.map((row) => row.mergePattern),
      repeatHeader: structure.repeatHeader,
      rowRole,
      relativeRow,
      relativeColumn:
        structure.gridColumns > 0
          ? Number((anchorCell.startColumn / structure.gridColumns).toFixed(4))
          : undefined,
      cellGridSpan: anchorCell.gridSpan,
      verticalMerge: anchorCell.verticalMerge,
      columnHeaderPath,
    } as const;
    const regionLabel =
      scopeKind === "table"
        ? "整张表"
        : scopeKind === "table_row"
          ? `第 ${anchorCell.row + 1} 行`
          : `第 ${anchorCell.row + 1} 行第 ${anchorCell.column + 1} 个单元格`;
    return {
      selectedText,
      summary: `表格${index + 1} · ${regionLabel} · ${
        structure.rows.length
      } 行 × ${structure.gridColumns} 列网格`,
      selector: {
        scopeKind,
        textPattern: wordRuleTextPattern(anchorCell.text),
        textHash: wordRuleTextHash(anchorCell.text),
        table: tableFields,
      },
    };
  }

  const paragraphs = logicDocument.GetAllParagraphs?.() || [];
  const headingPath: string[] = [];
  for (const [index, paragraph] of paragraphs.entries()) {
    const text = normalizeParagraphText(paragraph.GetText?.() || "");
    if (!text) continue;
    let styleName = "Normal";
    try {
      styleName = paragraph.GetStyle?.()?.GetName?.() || styleName;
    } catch {
      // Keep the conservative style fallback.
    }
    const isHeading = looksLikeHeading(styleName, text);
    if (isHeading) headingPath.push(text);
    if (selectedText !== text && !text.includes(selectedText)) continue;
    return {
      selectedText,
      summary: `P${index} · ${styleName} · ${text.slice(0, 60)}`,
      selector: {
        scopeKind: "paragraph",
        styleNames: [styleName],
        headingPath: [...headingPath],
        textPattern: wordRuleTextPattern(text),
        textHash: wordRuleTextHash(text),
      },
    };
  }
  return null;
}

export function readCurrentWordSectionEvidence(): WordSelectionEvidence | null {
  const editor = getWordEditorRuntime();
  const logicDocument = editor?.GetDocument?.();
  if (!editor || !logicDocument) return null;
  let selectedText = "";
  try {
    selectedText = normalizeParagraphText(
      editor.asc_GetSelectedText?.(false, { Numbering: false }) || "",
    );
  } catch {
    return null;
  }
  if (!selectedText) return null;
  const sections = logicDocument.GetSections?.() || [];
  const paragraphs = logicDocument.GetAllParagraphs?.() || [];
  if (!sections.length || !paragraphs.length) return null;
  const sectionGroups = paragraphs.map((paragraph) => {
    try {
      return JSON.stringify(
        JSON.parse(paragraph.GetSection?.()?.ToJSON?.() || "{}"),
      );
    } catch {
      return "";
    }
  });
  const sectionTokens = sections.map((section) => {
    try {
      return JSON.stringify(JSON.parse(section.ToJSON?.() || "{}"));
    } catch {
      return "";
    }
  });
  let currentSectionIndex = 0;
  const paragraphSectionIndexes: number[] = [];
  for (const token of sectionGroups) {
    while (
      currentSectionIndex < sectionTokens.length - 1 &&
      sectionTokens[currentSectionIndex] !== token &&
      sectionTokens
        .slice(currentSectionIndex + 1)
        .includes(token)
    ) {
      currentSectionIndex += 1;
    }
    paragraphSectionIndexes.push(currentSectionIndex);
  }
  const probe = selectedText.slice(0, 160);
  const paragraphIndex = paragraphs.findIndex((paragraph) => {
    const text = normalizeParagraphText(paragraph.GetText?.() || "");
    return (
      Boolean(text) &&
      (text === selectedText ||
        text.includes(selectedText) ||
        selectedText.includes(text) ||
        text.includes(probe))
    );
  });
  if (paragraphIndex < 0) return null;
  const sectionIndex =
    paragraphSectionIndexes[paragraphIndex] ??
    Math.max(0, Math.min(sections.length - 1, 0));
  const pageSettings = readWordPageSettings(sections[sectionIndex]?.ToJSON?.());
  if (!pageSettings) return null;
  const size =
    pageSettings.widthCm !== null && pageSettings.heightCm !== null
      ? `${pageSettings.widthCm}×${pageSettings.heightCm}cm`
      : "尺寸未知";
  return {
    selectedText,
    summary: `第 ${sectionIndex + 1} 节 · 页面版式 · ${size} · ${
      pageSettings.orientation === "landscape" ? "横向" : "纵向"
    } · ${pageSettings.columns ?? 1} 栏`,
    selector: {
      scopeKind: "section",
      sectionIndex,
    },
    pageSettings,
  };
}

export function readWordSelectionAnchor() {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as WordEditorWindow | null;
  const editor = frameWindow?.Asc?.editor;
  if (!frame || !frameWindow || !editor?.asc_GetSelectionBounds) return null;
  let bounds: number[][] = [];
  try {
    bounds = editor.asc_GetSelectionBounds() || [];
  } catch {
    return null;
  }
  const candidates = bounds.filter(
    (point) =>
      Array.isArray(point) &&
      Number.isFinite(point[0]) &&
      Number.isFinite(point[1]),
  );
  if (!candidates.length) return null;
  const frameRect = frame.getBoundingClientRect();
  const mainRect =
    frameWindow.document.getElementById("id_main")?.getBoundingClientRect() || {
      left: 0,
      top: 0,
    };
  const visible = candidates.filter(
    (point) =>
      point[0] > 0 &&
      point[1] > 0 &&
      point[0] < frameRect.width &&
      point[1] < frameRect.height,
  );
  const anchor = visible.at(-1) || candidates[0];
  return {
    x: frameRect.left + mainRect.left + anchor[0],
    y: frameRect.top + mainRect.top + anchor[1],
  };
}

function readWordTableStructure(
  table: WordTableHandle,
): WordTableStructure | null {
  const rowCount = Math.max(0, table.GetRowsCount?.() || 0);
  if (!rowCount) return null;
  let raw: Record<string, unknown> = {};
  try {
    const parsed = JSON.parse(table.ToJSON?.() || "{}") as unknown;
    if (parsed && typeof parsed === "object") {
      raw = parsed as Record<string, unknown>;
    }
  } catch {
    // The SDK object remains usable through GetRow/GetCell fallbacks.
  }
  const rawGrid = Array.isArray(raw.tblGrid) ? raw.tblGrid : [];
  const rawRows = Array.isArray(raw.content) ? raw.content : [];
  const rows: WordTableStructureRow[] = [];
  let maxCellCount = 0;
  for (let rowIndex = 0; rowIndex < rowCount; rowIndex += 1) {
    const cellCount = Math.max(
      0,
      table.GetRow?.(rowIndex)?.GetCellsCount?.() || 0,
    );
    maxCellCount = Math.max(maxCellCount, cellCount);
    const rawRow = asRecord(rawRows[rowIndex]);
    const rawCells = Array.isArray(rawRow?.content) ? rawRow.content : [];
    const cells: WordTableStructureCell[] = [];
    let startColumn = 0;
    for (let column = 0; column < cellCount; column += 1) {
      const rawCell = asRecord(rawCells[column]);
      const cellProperties = asRecord(rawCell?.tcPr);
      const gridSpan = Math.max(
        1,
        Number(cellProperties?.gridSpan) || 1,
      );
      cells.push({
        column,
        startColumn,
        gridSpan,
        verticalMerge: Boolean(cellProperties?.vMerge),
        text: readWordTableCellText(table, rowIndex, column),
      });
      startColumn += gridSpan;
    }
    rows.push({
      index: rowIndex,
      cells,
      mergePattern: cells
        .map((cell) => `${cell.gridSpan}${cell.verticalMerge ? "v" : ""}`)
        .join("-"),
    });
  }
  const gridColumns = Math.max(
    rawGrid.length,
    maxCellCount,
    rows.reduce((sum, row) =>
      sum +
      row.cells.reduce((rowSum, cell) => rowSum + cell.gridSpan, 0),
      0,
    ) > 0
      ? Math.max(
          ...rows.map((row) =>
            row.cells.reduce((sum, cell) => sum + cell.gridSpan, 0),
          ),
        )
      : 0,
  );
  const repeatHeaderRows = rows.filter((row) => {
    const rawRow = asRecord(rawRows[row.index]);
    const rowProperties = asRecord(rawRow?.trPr);
    return rowProperties?.tblHeader !== undefined &&
      rowProperties?.tblHeader !== false;
  });
  let headerRowCount = repeatHeaderRows.length
    ? Math.max(...repeatHeaderRows.map((row) => row.index)) + 1
    : 1;
  const firstRow = rows[0];
  const secondRow = rows[1];
  if (
    firstRow?.cells.length === 1 &&
    firstRow.cells[0].gridSpan >= Math.max(2, gridColumns) &&
    (secondRow?.cells.length || 0) > 1
  ) {
    headerRowCount = Math.min(2, rows.length);
  }
  headerRowCount = Math.min(headerRowCount, rows.length);
  const headerCells = Array.from(
    new Set(
      rows
        .slice(0, headerRowCount)
        .flatMap((row) => row.cells.map((cell) => cell.text))
        .filter(Boolean),
    ),
  ).slice(0, 24);
  return {
    columns: gridColumns,
    gridColumns,
    rows,
    headerCells,
    headerRowCount,
    repeatHeader: repeatHeaderRows.length > 0,
  };
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return value && typeof value === "object"
    ? (value as Record<string, unknown>)
    : null;
}

function tableRowRole(
  row: number,
  headerRowCount: number,
): "header" | "body" | "footer" {
  if (row < headerRowCount) return "header";
  return "body";
}

function tableColumnHeaderPath(
  structure: WordTableStructure,
  row: number,
  column: number,
) {
  const anchor = structure.rows[row]?.cells[column];
  if (!anchor) return [];
  return structure.rows
    .slice(0, row)
    .flatMap((headerRow) => {
      const cell = headerRow.cells.find(
        (candidate) =>
          anchor.startColumn >= candidate.startColumn &&
          anchor.startColumn <
            candidate.startColumn + Math.max(1, candidate.gridSpan),
      );
      return cell?.text ? [cell.text] : [];
    })
    .slice(-4);
}

export function findSimilarWordRegions(
  selector: WordRuleSelectorEvidence,
): WordSimilarRegion[] {
  const logicDocument = getWordEditorRuntime()?.GetDocument?.();
  if (!logicDocument) return [];
  if (selector.scopeKind === "header_footer") {
    const target = selector.headerFooter;
    if (!target?.kind) return [];
    const sections = logicDocument.GetSections?.() || [];
    const candidates: WordSimilarRegion[] = [];
    for (const [sectionIndex, section] of sections.entries()) {
      if (
        target.sectionIndex !== undefined &&
        sectionIndex !== target.sectionIndex
      ) {
        continue;
      }
      for (const type of ["default", "even", "title"] as const) {
        if (target.referenceType && type !== target.referenceType) continue;
        const content =
          target.kind === "header"
            ? section.GetHeader?.(type, false)
            : section.GetFooter?.(type, false);
        const part = templateRuleHeaderFooterPart(
          content,
          target.kind,
          sectionIndex,
          type,
        );
        if (!part) continue;
        const shapeSimilarity = diceSimilarity(
          wordRuleTextPattern(part.text).toLowerCase(),
          selector.textPattern?.toLowerCase() || "",
        );
        const exact =
          Boolean(selector.textPattern) &&
          normalizeParagraphText(part.text)
            .toLowerCase()
            .includes(
              normalizeParagraphText(selector.textPattern || "").toLowerCase(),
            );
        const score = exact ? 1 : shapeSimilarity;
        if (score < 0.52) continue;
        candidates.push({
          kind: "header_footer",
          index: sectionIndex,
          label: `${
            target.kind === "header" ? "页眉" : "页脚"
          } · 第 ${sectionIndex + 1} 节 · ${type} · ${part.text.slice(0, 36)}`,
          score,
          confidence: exact ? "exact" : regionConfidence(score),
          reasons: [
            `第 ${sectionIndex + 1} 节`,
            `引用类型：${type}`,
            exact
              ? "目标文本一致"
              : `文本形态相似度 ${Math.round(shapeSimilarity * 100)}%`,
          ],
          headerFooter: {
            kind: target.kind,
            sectionIndex,
            referenceType: type,
            partName: `runtime:${target.kind}:${sectionIndex}:${type}`,
          },
        });
      }
    }
    return candidates
      .sort((left, right) => (right.score || 0) - (left.score || 0))
      .slice(0, 24);
  }
  if (selector.scopeKind === "content_control") {
    return listWordContentControls()
      .filter(
        (control) => {
          if (
            selector.contentControl?.kind &&
            control.type !== selector.contentControl.kind
          ) {
            return false;
          }
          return (
            !selector.contentControl?.tag ||
            control.tag === selector.contentControl.tag
          );
        },
      )
      .map((control) => ({
        kind: "content_control" as const,
        index: control.index,
        label: `控件${control.index + 1} · ${control.tag || control.alias || "未命名"}`,
        score: control.tag ? 1 : 0.72,
        confidence: control.tag ? ("exact" as const) : ("strong" as const),
        reasons: [
          `控件类型：${control.type}`,
          control.tag
            ? `标签一致：${control.tag}`
            : `按类型和文本形态匹配`,
        ],
      }));
  }
  if (
    selector.scopeKind === "table" ||
    selector.scopeKind === "table_row" ||
    selector.scopeKind === "table_cell"
  ) {
    const candidates: WordSimilarRegion[] = [];
    const tables = logicDocument.GetAllTables?.() || [];
    for (const [tableIndex, table] of tables.entries()) {
      const structure = readWordTableStructure(table);
      if (!structure) continue;
      const gridSimilarity = ratioSimilarity(
        structure.gridColumns,
        selector.table?.gridColumns || selector.table?.columns || 0,
      );
      const headerSimilarity = tokenSimilarity(
        structure.headerCells,
        selector.table?.headerCells || [],
      );
      if (
        selector.scopeKind === "table" &&
        gridSimilarity >= 0.55
      ) {
        const rowShapeSimilarity = sequenceSimilarity(
          structure.rows.map((row) =>
            row.cells.reduce((sum, cell) => sum + cell.gridSpan, 0),
          ),
          selector.table?.rowGridSpans?.map((row) =>
            row.reduce((sum, span) => sum + span, 0),
          ) || [],
        );
        const score = Number(
          (
            gridSimilarity * 0.4 +
            rowShapeSimilarity * 0.3 +
            headerSimilarity * 0.3
          ).toFixed(3),
        );
        if (score >= 0.5) {
          candidates.push({
            kind: "table",
            index: tableIndex,
            label: `表格${tableIndex + 1} · ${structure.rows.length} 行 × ${structure.gridColumns} 列网格`,
            tableIndex,
            score,
            confidence: regionConfidence(score),
            reasons: [
              `网格相似度 ${Math.round(gridSimilarity * 100)}%`,
              `行结构相似度 ${Math.round(rowShapeSimilarity * 100)}%`,
              `表头相似度 ${Math.round(headerSimilarity * 100)}%`,
            ],
          });
        }
      }
      if (selector.scopeKind === "table_row" && gridSimilarity >= 0.55) {
        for (const row of structure.rows) {
          const role = tableRowRole(
            row.index,
            structure.headerRowCount,
          );
          if (
            selector.table?.rowRole &&
            role !== selector.table.rowRole
          ) {
            continue;
          }
          const rowShapeSimilarity = sequenceSimilarity(
            row.cells.map((cell) => cell.gridSpan),
            selector.table?.rowGridSpans?.[
              selector.table?.relativeRow ?? 0
            ] || [],
          );
          const score = Number(
            (
              gridSimilarity * 0.45 +
              rowShapeSimilarity * 0.35 +
              headerSimilarity * 0.2
            ).toFixed(3),
          );
          if (score >= 0.55) {
            candidates.push({
              kind: "table_row",
              index: tableIndex,
              tableIndex,
              row: row.index,
              label: `表格${tableIndex + 1} · 第 ${row.index + 1} 行`,
              score,
              confidence: regionConfidence(score),
              reasons: [
                `行角色：${rowRoleLabel(role)}`,
                `网格相似度 ${Math.round(gridSimilarity * 100)}%`,
                `行单元格结构 ${Math.round(rowShapeSimilarity * 100)}%`,
              ],
            });
          }
        }
      }
      if (
        selector.scopeKind === "table_cell" &&
        gridSimilarity >= 0.45
      ) {
        for (const row of structure.rows) {
          const role = tableRowRole(
            row.index,
            structure.headerRowCount,
          );
          if (
            selector.table?.rowRole &&
            role !== selector.table.rowRole
          ) {
            continue;
          }
          for (const cell of row.cells) {
            const candidateHeaderPath = tableColumnHeaderPath(
              structure,
              row.index,
              cell.column,
            );
            const columnHeaderSimilarity = tokenSimilarity(
              candidateHeaderPath,
              selector.table?.columnHeaderPath || [],
            );
            const relativeColumn = ratioSimilarity(
              structure.gridColumns
                ? cell.startColumn / structure.gridColumns
                : 0,
              selector.table?.relativeColumn ?? 0,
            );
            const relativeRow = ratioSimilarity(
              Math.max(
                0,
                row.index -
                  Math.min(structure.headerRowCount, row.index),
              ),
              selector.table?.relativeRow ?? 0,
            );
            const spanSimilarity = ratioSimilarity(
              cell.gridSpan,
              selector.table?.cellGridSpan || 1,
            );
            const score = Number(
              (
                gridSimilarity * 0.2 +
                columnHeaderSimilarity * 0.3 +
                relativeColumn * 0.2 +
                relativeRow * 0.15 +
                spanSimilarity * 0.15
              ).toFixed(3),
            );
            if (score < 0.52) continue;
            candidates.push({
              kind: "table_cell",
              index: tableIndex,
              tableIndex,
              row: row.index,
              column: cell.column,
              label: `表格${tableIndex + 1} · ${row.index + 1}:${
                cell.column + 1
              }${cell.text ? ` · ${cell.text.slice(0, 32)}` : " · 空单元格"}`,
              score,
              confidence: regionConfidence(score),
              reasons: [
                `行角色：${rowRoleLabel(role)}`,
                `表头路径：${
                  candidateHeaderPath.join(" / ") || "无"
                }`,
                `相对列位置相似度 ${Math.round(relativeColumn * 100)}%`,
              ],
            });
          }
        }
      }
    }
    return candidates
      .sort((left, right) => (right.score || 0) - (left.score || 0))
      .slice(0, 120);
  }
  if (selector.scopeKind === "section") {
    const sections = logicDocument.GetSections?.() || [];
    const targetIndex = selector.sectionIndex ?? 0;
    const section = sections[targetIndex];
    if (!section) return [];
    const settings = readWordPageSettings(section.ToJSON?.());
    return [
      {
        kind: "section",
        index: targetIndex,
        label: `第 ${targetIndex + 1} 节 · 页面版式${
          settings &&
          settings.widthCm !== null &&
          settings.heightCm !== null
            ? ` · ${settings.widthCm}×${settings.heightCm}cm`
            : ""
        }`,
        score: 1,
        confidence: "exact",
        reasons: [
          `页面方向：${
            settings?.orientation === "landscape" ? "横向" : "纵向"
          }`,
          `分栏数：${settings?.columns ?? "未知"}`,
        ],
      },
    ];
  }
  if (selector.scopeKind === "paragraph") {
    const expectedStyles = new Set(
      (selector.styleNames || []).map((value) => value.toLowerCase()),
    );
    const expectedHeading = selector.headingPath || [];
    const paragraphs = logicDocument.GetAllParagraphs?.() || [];
    const headingPath: string[] = [];
    const matches: WordSimilarRegion[] = [];
    for (const [index, paragraph] of paragraphs.entries()) {
      const text = normalizeParagraphText(paragraph.GetText?.() || "");
      if (!text) continue;
      let styleName = "Normal";
      try {
        styleName = paragraph.GetStyle?.()?.GetName?.() || styleName;
      } catch {
        // Keep fallback style.
      }
      if (looksLikeHeading(styleName, text)) headingPath.push(text);
      const styleMatches =
        expectedStyles.size === 0 ||
        expectedStyles.has(styleName.toLowerCase());
      if (!styleMatches) continue;
      const headingSimilarity = tokenSimilarity(headingPath, expectedHeading);
      const textShapeSimilarity = diceSimilarity(
        wordRuleTextPattern(text).toLowerCase(),
        selector.textPattern?.toLowerCase() || "",
      );
      const lengthSimilarity = ratioSimilarity(
        Array.from(text).length,
        Array.from(selector.textPattern || text).length,
      );
      const score = Number(
        (
          0.3 +
          headingSimilarity * 0.3 +
          textShapeSimilarity * 0.3 +
          lengthSimilarity * 0.1
        ).toFixed(3),
      );
      if (score < 0.55) continue;
      matches.push({
        kind: "paragraph",
        index,
        label: `P${index} · ${styleName} · ${text.slice(0, 50)}`,
        score,
        confidence: regionConfidence(score),
        reasons: [
          `样式一致：${styleName}`,
          `标题上下文 ${Math.round(headingSimilarity * 100)}%`,
          `文本形态 ${Math.round(textShapeSimilarity * 100)}%`,
        ],
      });
    }
    return matches
      .sort((left, right) => (right.score || 0) - (left.score || 0))
      .slice(0, 80);
  }
  return [];
}

function ratioSimilarity(left: number, right: number) {
  if (left === right) return 1;
  const maximum = Math.max(Math.abs(left), Math.abs(right), 1);
  return Math.max(0, 1 - Math.abs(left - right) / maximum);
}

function sequenceSimilarity(left: number[], right: number[]) {
  if (!left.length || !right.length) {
    return left.length === right.length ? 1 : 0;
  }
  const count = Math.min(left.length, right.length);
  const prefixScore =
    left
      .slice(0, count)
      .reduce(
        (sum, value, index) =>
          sum + ratioSimilarity(value, right[index] || 0),
        0,
      ) / count;
  return prefixScore * 0.8 + ratioSimilarity(left.length, right.length) * 0.2;
}

function tokenSimilarity(left: string[], right: string[]) {
  const normalize = (values: string[]) =>
    new Set(
      values
        .flatMap((value) =>
          normalizeParagraphText(value)
            .toLowerCase()
            .split(/[\s·,，/\\|()[\]{}:：;；._-]+/)
            .filter(Boolean),
        )
        .filter((value) => value.length > 1),
    );
  const leftTokens = normalize(left);
  const rightTokens = normalize(right);
  if (!leftTokens.size && !rightTokens.size) return 1;
  if (!leftTokens.size || !rightTokens.size) return 0;
  const overlap = [...leftTokens].filter((token) =>
    rightTokens.has(token),
  ).length;
  return (2 * overlap) / (leftTokens.size + rightTokens.size);
}

function diceSimilarity(left: string, right: string) {
  const leftValue = normalizeParagraphText(left).toLowerCase();
  const rightValue = normalizeParagraphText(right).toLowerCase();
  if (!leftValue && !rightValue) return 1;
  if (!leftValue || !rightValue) return 0;
  if (leftValue === rightValue) return 1;
  const leftPairs = characterBigrams(leftValue);
  const rightPairs = characterBigrams(rightValue);
  const overlap = leftPairs.filter((pair) => rightPairs.includes(pair)).length;
  return (2 * overlap) / Math.max(1, leftPairs.length + rightPairs.length);
}

function characterBigrams(value: string) {
  const characters = Array.from(value);
  if (characters.length < 2) return characters;
  return characters.slice(0, -1).map((character, index) => {
    return `${character}${characters[index + 1]}`;
  });
}

function regionConfidence(score: number): "exact" | "strong" | "review" {
  if (score >= 0.9) return "exact";
  if (score >= 0.7) return "strong";
  return "review";
}

function rowRoleLabel(role: "header" | "body" | "footer") {
  return {
    header: "表头",
    body: "正文行",
    footer: "汇总行",
  }[role];
}

export function locateSimilarWordRegion(region: WordSimilarRegion) {
  return selectWordSimilarRegion(region);
}

export function collectSimilarWordRegionAnchors(
  regions: WordSimilarRegion[],
): WordSimilarRegionAnchor[] {
  const anchors: WordSimilarRegionAnchor[] = [];
  const limited = regions.slice(0, 40);
  for (const region of limited) {
    if (!selectWordSimilarRegion(region)) continue;
    const point = readWordSelectionAnchor();
    if (point) {
      anchors.push({ region, ...point });
    }
  }
  if (limited[0]) {
    selectWordSimilarRegion(limited[0]);
  }
  return anchors;
}

function selectWordSimilarRegion(region: WordSimilarRegion) {
  const logicDocument = getWordEditorRuntime()?.GetDocument?.();
  if (!logicDocument) return false;
  try {
    if (region.kind === "header_footer" && region.headerFooter) {
      const target = region.headerFooter;
      const section = logicDocument.GetSections?.()?.[target.sectionIndex];
      if (!section) return false;
      const content =
        target.kind === "header"
          ? section.GetHeader?.(target.referenceType, false)
          : section.GetFooter?.(target.referenceType, false);
      const paragraph =
        content
          ?.GetAllParagraphs?.()
          .find((candidate) => {
            const text = normalizeParagraphText(candidate.GetText?.() || "");
            return Boolean(text);
          }) || null;
      const range = paragraph?.GetRange?.();
      if (!range?.Select) return false;
      range.Select();
      return true;
    }
    if (region.kind === "content_control") {
      const control =
        logicDocument.GetAllContentControls?.()?.[region.index] || null;
      const range = control?.GetRange?.();
      if (!range?.Select) return false;
      range.Select();
      return true;
    }
    if (
      region.kind === "table" ||
      region.kind === "table_row" ||
      region.kind === "table_cell"
    ) {
      const table =
        logicDocument.GetAllTables?.()?.[
          region.tableIndex ?? region.index
        ] || null;
      const firstParagraph =
        table
          ?.GetCell?.(region.row ?? 0, region.column ?? 0)
          ?.GetContent?.()
          ?.GetAllParagraphs?.()
          ?.[0] || null;
      const range = firstParagraph?.GetRange?.();
      if (!range?.Select) return false;
      range.Select();
      return true;
    }
    if (region.kind === "section") {
      const sections = logicDocument.GetSections?.() || [];
      const paragraphs = logicDocument.GetAllParagraphs?.() || [];
      const sectionTokens = sections.map((section) => {
        try {
          return JSON.stringify(JSON.parse(section.ToJSON?.() || "{}"));
        } catch {
          return "";
        }
      });
      let currentSectionIndex = 0;
      for (const paragraph of paragraphs) {
        let token = "";
        try {
          token = JSON.stringify(
            JSON.parse(paragraph.GetSection?.()?.ToJSON?.() || "{}"),
          );
        } catch {
          continue;
        }
        while (
          currentSectionIndex < sectionTokens.length - 1 &&
          sectionTokens[currentSectionIndex] !== token &&
          sectionTokens
            .slice(currentSectionIndex + 1)
            .includes(token)
        ) {
          currentSectionIndex += 1;
        }
        if (currentSectionIndex !== region.index) continue;
        const range = paragraph.GetRange?.();
        if (!range?.Select) return false;
        range.Select();
        return true;
      }
      return false;
    }
    const paragraph =
      logicDocument.GetAllParagraphs?.()?.[region.index] || null;
    const range = paragraph?.GetRange?.();
    if (!range?.Select) return false;
    range.Select();
    return true;
  } catch {
    return false;
  }
}

export function getWordEditorRuntime() {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as WordEditorWindow | null;
  return frameWindow?.Asc?.editor || null;
}

function beginWordTrackRevisions(editor: WordEditorRuntime) {
  if (
    !editor.asc_SetTrackRevisions ||
    !editor.asc_IsTrackRevisions ||
    !editor.asc_SetLocalTrackRevisions ||
    !editor.asc_GetLocalTrackRevisions ||
    !editor.asc_SetGlobalTrackRevisions ||
    !editor.asc_GetGlobalTrackRevisions
  ) {
    return null;
  }
  const previous = {
    track: editor.asc_IsTrackRevisions(),
    local: editor.asc_GetLocalTrackRevisions(),
    global: editor.asc_GetGlobalTrackRevisions(),
  };
  editor.asc_SetGlobalTrackRevisions(true);
  editor.asc_SetLocalTrackRevisions(true);
  editor.asc_SetTrackRevisions(true);
  if (!editor.asc_IsTrackRevisions()) {
    editor.asc_SetTrackRevisions(previous.track);
    editor.asc_SetLocalTrackRevisions(previous.local);
    editor.asc_SetGlobalTrackRevisions(previous.global);
    return null;
  }
  return () => {
    editor.asc_SetTrackRevisions?.(previous.track);
    editor.asc_SetLocalTrackRevisions?.(previous.local);
    editor.asc_SetGlobalTrackRevisions?.(previous.global);
  };
}

export async function captureWordEditorCheckpoint() {
  const capture = (
    window as Window & {
      __dmsCaptureOfficeCheckpoint?: () => Promise<Uint8Array>;
    }
  ).__dmsCaptureOfficeCheckpoint;
  if (!capture) {
    throw new Error("当前编辑器无法生成 AI 轮次检查点");
  }
  const checkpoint = await capture();
  if (!checkpoint?.byteLength) {
    throw new Error("AI 轮次检查点内容为空");
  }
  return checkpoint;
}

export async function restoreWordEditorCheckpoint(checkpoint: Uint8Array) {
  const restore = (
    window as Window & {
      __dmsRestoreOfficeCheckpoint?: (
        checkpoint: Uint8Array,
      ) => Promise<void>;
    }
  ).__dmsRestoreOfficeCheckpoint;
  if (!restore || checkpoint.byteLength === 0) {
    throw new Error("当前文档无法恢复 AI 轮次检查点");
  }
  await restore(checkpoint);
}

export async function replaceWordParagraph(
  target: string,
  original: string,
  replacement: string,
  style?: ParagraphReplacementStyle,
): Promise<ParagraphReplacementResult> {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as WordEditorWindow | null;
  const editor = frameWindow?.Asc?.editor;
  const handles = editor?.GetDocument?.()?.GetAllParagraphs?.() || [];
  if (
    (!editor?.pluginMethod_PasteText && !editor?.pluginMethod_PasteHtml) ||
    !handles.length
  ) {
    return {
      ok: false,
      stale: false,
      message: "编辑器尚未就绪",
    };
  }

  const match = target.match(/^P(\d+)$/);
  const targetIndex = match ? Number(match[1]) : -1;
  const targetHandle =
    targetIndex >= 0 && targetIndex < handles.length
      ? handles[targetIndex]
      : null;
  const targetText = targetHandle
    ? normalizeParagraphText(targetHandle.GetText?.() || "")
    : "";
  const normalizedOriginal = normalizeParagraphText(original);

  if (!targetHandle || targetText !== normalizedOriginal) {
    return {
      ok: false,
      stale: true,
      message: "原文已经变化，建议已失效，请重新执行逐段审阅",
    };
  }
  try {
    const range = targetHandle.GetRange?.();
    if (!range?.Select) {
      return {
        ok: false,
        stale: false,
        message: "无法定位目标段落",
      };
    }
    range.Select();
    let inTable = false;
    try {
      inTable = Boolean(targetHandle.GetParentTableCell?.());
    } catch {
      // Fall back to normal paragraph replacement when table membership is unavailable.
    }
    const normalizedReplacement = inTable
      ? replacement.replace(/\s*\n+\s*/g, " ").trim()
      : replacement;
    const fontFamily = toCssFontFamily(style?.fontFamily);
    const fontSizePt = clampNumber(style?.fontSizePt ?? 11, 6, 72);
    const lineHeight = clampNumber(style?.lineHeight ?? 1.65, 0.8, 4);
    const tag = inTable ? "span" : "p";
    const margin = inTable ? "" : "margin:0 0 6pt 0;";
    const restoreTrackRevisions = beginWordTrackRevisions(editor);
    try {
      if (restoreTrackRevisions && editor.pluginMethod_InputText) {
        editor.pluginMethod_InputText(normalizedReplacement);
      } else if (editor.pluginMethod_PasteText) {
        editor.pluginMethod_PasteText(normalizedReplacement);
      } else {
        editor.pluginMethod_PasteHtml?.(
          `<${tag} style="font-family:${fontFamily};font-size:${fontSizePt.toFixed(
            1,
          )}pt;line-height:${lineHeight.toFixed(2)};${margin}">${escapeHtml(
            normalizedReplacement,
          )}</${tag}>`,
        );
      }
      await new Promise((resolve) => window.setTimeout(resolve, 160));
      if (style) {
        targetHandle.SetFontFamily?.(style.fontFamily);
        targetHandle.SetFontSize?.(fontSizePt);
        if (!inTable) {
          targetHandle.SetSpacingLine?.(
            Math.round(lineHeight * 240),
            "auto",
          );
        }
      }
      const currentText = normalizeParagraphText(
        targetHandle.GetText?.() || "",
      );
      if (
        restoreTrackRevisions &&
        currentText.includes(normalizeParagraphText(normalizedReplacement))
      ) {
        return {
          ok: true,
          stale: false,
          message: "建议已作为 Word 原生修订应用",
        };
      }
      if (
        currentText !== normalizeParagraphText(replacement) &&
        currentText !== replacement.trim()
      ) {
        return {
          ok: true,
          stale: false,
          message: "建议已应用，请检查段落格式",
        };
      }
      return {
        ok: true,
        stale: false,
        message: style
          ? "建议已应用，文字与模板格式已更新"
          : "建议已应用",
      };
    } finally {
      restoreTrackRevisions?.();
    }
  } catch (error) {
    return {
      ok: false,
      stale: false,
      message:
        error instanceof Error ? error.message : "应用段落建议失败",
    };
  }
}

export function locateWordParagraph(
  paragraphId: string,
): OfficeLocationResult {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as WordEditorWindow | null;
  const editor = frameWindow?.Asc?.editor;
  const handles = editor?.GetDocument?.()?.GetAllParagraphs?.() || [];
  const match = paragraphId.match(/^P(\d+)$/);
  const index = match ? Number(match[1]) : -1;
  const handle = index >= 0 ? handles[index] : null;
  const range = handle?.GetRange?.();
  if (!range?.Select) return { located: false, page: null };
  range.Select();
  frameWindow?.focus();
  const currentPage = editor?.getCurrentPage?.() || 0;
  return {
    located: true,
    page: currentPage >= 0 ? currentPage + 1 : null,
  };
}

export async function rejectWordParagraphRevisions(
  paragraphId: string,
  expectedOriginal: string,
) {
  const editor = getWordEditorRuntime();
  const handles = editor?.GetDocument?.()?.GetAllParagraphs?.() || [];
  const match = paragraphId.match(/^P(\d+)$/);
  const index = match ? Number(match[1]) : -1;
  const paragraph = index >= 0 ? handles[index] : null;
  const range = paragraph?.GetRange?.();
  if (!editor?.asc_RejectChangesBySelection || !range?.Select) return false;
  range.Select();
  editor.asc_RejectChangesBySelection(false);
  await waitForWordEditor(220);
  const current = normalizeParagraphText(
    editor.GetDocument?.()?.GetAllParagraphs?.()?.[index]?.GetText?.() || "",
  );
  return current === normalizeParagraphText(expectedOriginal);
}

export function getCurrentWordPage() {
  const editor = getWordEditorRuntime();
  const currentPage = editor?.getCurrentPage?.() || 0;
  return currentPage >= 0 ? currentPage + 1 : null;
}

export function listWordTables(): WordTableSummary[] {
  const tables = getWordEditorRuntime()?.GetDocument?.()?.GetAllTables?.() || [];
  return tables.map((table, index) => {
    const rows = Math.max(0, table.GetRowsCount?.() || 0);
    const columns = Math.max(0, table.GetRow?.(0)?.GetCellsCount?.() || 0);
    const firstCellText = normalizeParagraphText(
      table
        .GetCell?.(0, 0)
        ?.GetContent?.()
        ?.GetAllParagraphs?.()
        ?.map((paragraph) => paragraph.GetText?.() || "")
        .filter(Boolean)
        .join(" ") || "",
    );
    return {
      index,
      rows,
      columns,
      firstCellText,
    };
  });
}

export function formatWordTablesForPagination(
  startIndex = 0,
  endIndex = Number.MAX_SAFE_INTEGER,
) {
  const document = getWordEditorRuntime()?.GetDocument?.();
  const tables = document?.GetAllTables?.() || [];
  const stopIndex = Math.min(tables.length, endIndex);
  if (startIndex < 0 || startIndex >= stopIndex) return 0;
  return formatWordTableHandles(
    tables.slice(startIndex, stopIndex),
  );
}

export function formatWordHeadingsForPagination() {
  const editor = getWordEditorRuntime();
  const document = editor?.GetDocument?.();
  const paragraphs = document?.GetAllParagraphs?.() || [];
  if (!editor || !document || !paragraphs.length) return 0;
  return formatWordHeadingHandles(document, paragraphs);
}

export function formatWordLevelOneHeadingsForNewPages() {
  const document = getWordEditorRuntime()?.GetDocument?.();
  const paragraphs = document?.GetAllParagraphs?.() || [];
  if (!document || !paragraphs.length) return 0;
  return formatWordLevelOneHeadingHandles(document, paragraphs);
}

export function formatSelectedDrawingsForSquareWrap() {
  const document = getWordEditorRuntime()?.GetDocument?.();
  const drawings = document?.GetSelectedDrawings?.() || [];
  if (!document || !drawings.length) return 0;
  return formatWordDrawingWrapHandles(document, drawings);
}

export function inspectWordLayoutRepairPlan(): WordLayoutRepairPlan {
  const document = getWordEditorRuntime()?.GetDocument?.();
  const tables = document?.GetAllTables?.() || [];
  const paragraphs = document?.GetAllParagraphs?.() || [];
  const selectedDrawings = document?.GetSelectedDrawings?.() || [];
  const drawingObjects = document?.GetAllDrawingObjects?.() || [];
  const drawingSummary = summarizeWordDrawingObjects(drawingObjects);
  const tablePagination = summarizeWordTablePagination(tables);
  let headingCount = 0;
  let levelOneHeadingCount = 0;
  let headingPaginationMissingCount = 0;
  let levelOnePageBreakMissingCount = 0;
  for (const paragraph of paragraphs.slice(0, 2_000)) {
    if (paragraph.GetParentTableCell?.()) continue;
    const text = normalizeParagraphText(paragraph.GetText?.() || "");
    if (!text) continue;
    const styleName = wordParagraphStyleName(paragraph);
    if (!looksLikeHeading(styleName, text)) continue;
    headingCount += 1;
    const pagination = wordParagraphPaginationState(paragraph);
    if (!pagination.keepNext || !pagination.keepLines) {
      headingPaginationMissingCount += 1;
    }
    if (wordLevelOneHeadingStyle(styleName)) {
      levelOneHeadingCount += 1;
      if (!pagination.pageBreakBefore) {
        levelOnePageBreakMissingCount += 1;
      }
    }
  }
  const counts = {
    pageCount: Math.max(0, document?.GetPageCount?.() || 0),
    tableCount: tables.length,
    tableRowCount: tablePagination.rowCount,
    tableHeaderMissingCount: tablePagination.headerMissingCount,
    tableRowSplitMissingCount: tablePagination.cantSplitMissingCount,
    headingCount,
    levelOneHeadingCount,
    headingPaginationMissingCount,
    levelOnePageBreakMissingCount,
    selectedDrawingCount: selectedDrawings.filter(
      (drawing) => !drawing.GetParentTableCell?.(),
    ).length,
    drawingObjectCount: drawingObjects.length,
    squareDrawingCount: drawingSummary.counts.square,
    unwrappedDrawingCount: drawingSummary.unwrapped.length,
  };
  return {
    ...counts,
    signature: JSON.stringify({
      ...counts,
      documentRevision: currentDocumentEditSequence(),
    }),
  };
}

export function applyWordLayoutRepairPlan(
  plan: WordLayoutRepairPlan,
  options: WordLayoutRepairOptions,
): WordLayoutRepairResult {
  const current = inspectWordLayoutRepairPlan();
  if (current.signature !== plan.signature) {
    throw new Error("文档在排版体检后已经变化，请重新体检再应用");
  }
  const document = getWordEditorRuntime()?.GetDocument?.();
  const tables = document?.GetAllTables?.() || [];
  const paragraphs = document?.GetAllParagraphs?.() || [];
  const drawings = document?.GetSelectedDrawings?.() || [];
  const drawingObjects = document?.GetAllDrawingObjects?.() || [];
  const drawingSummary = summarizeWordDrawingObjects(drawingObjects);
  if (!document) {
    return {
      pageCount: 0,
      tableCount: 0,
      headingCount: 0,
      levelOneHeadingCount: 0,
      selectedDrawingCount: 0,
      unwrappedDrawingCount: 0,
    };
  }
  document.CreateNewHistoryPoint?.();
  const result = {
    tableCount: options.tables
      ? formatWordTableHandles(tables, false)
      : 0,
    headingCount: options.headings
      ? formatWordHeadingHandles(document, paragraphs, false)
      : 0,
    levelOneHeadingCount: options.levelOnePageBreaks
      ? formatWordLevelOneHeadingHandles(document, paragraphs, false)
      : 0,
    selectedDrawingCount: options.selectedDrawings
      ? formatWordDrawingWrapHandles(document, drawings, false)
      : 0,
    unwrappedDrawingCount: options.unwrappedDrawings
      ? formatWordDrawingWrapHandles(
          document,
          drawingSummary.unwrapped,
          false,
        )
      : 0,
  };
  return {
    ...result,
    pageCount: Math.max(0, document.GetPageCount?.() || 0),
  };
}

function formatWordHeadingHandles(
  document: WordLogicDocument,
  paragraphs: WordParagraphHandle[],
  createHistoryPoint = true,
) {
  const editor = getWordEditorRuntime();
  if (!editor) return 0;
  if (createHistoryPoint) document.CreateNewHistoryPoint?.();
  let formatted = 0;
  for (const paragraph of paragraphs.slice(0, 2_000)) {
    if (paragraph.GetParentTableCell?.()) continue;
    const text = normalizeParagraphText(paragraph.GetText?.() || "");
    if (!text) continue;
    const styleName = wordParagraphStyleName(paragraph);
    if (!looksLikeHeading(styleName, text)) continue;
    const paraPr = paragraph.GetParaPr?.();
    if (paraPr?.SetKeepNext && paraPr?.SetKeepLines) {
      paraPr.SetKeepNext(true);
      paraPr.SetKeepLines(true);
      formatted += 1;
      continue;
    }
    const range = paragraph.GetRange?.();
    if (!range?.Select) continue;
    range.Select();
    editor.put_KeepNext?.(true);
    editor.put_KeepLines?.(true);
    formatted += 1;
  }
  return formatted;
}

function formatWordLevelOneHeadingHandles(
  document: WordLogicDocument,
  paragraphs: WordParagraphHandle[],
  createHistoryPoint = true,
) {
  if (createHistoryPoint) document.CreateNewHistoryPoint?.();
  let formatted = 0;
  for (const paragraph of paragraphs.slice(0, 2_000)) {
    if (paragraph.GetParentTableCell?.()) continue;
    const text = normalizeParagraphText(paragraph.GetText?.() || "");
    if (!text) continue;
    const styleName = wordParagraphStyleName(paragraph);
    if (!wordLevelOneHeadingStyle(styleName)) continue;
    const paraPr = paragraph.GetParaPr?.();
    if (!paraPr?.SetPageBreakBefore) continue;
    paraPr.SetPageBreakBefore(true);
    formatted += 1;
  }
  return formatted;
}

function formatWordDrawingWrapHandles(
  document: WordLogicDocument,
  drawings: WordDrawingHandle[],
  createHistoryPoint = true,
) {
  if (createHistoryPoint) document.CreateNewHistoryPoint?.();
  let formatted = 0;
  for (const drawing of drawings) {
    if (drawing.GetParentTableCell?.()) continue;
    if (!drawing.SetWrappingStyle) continue;
    drawing.SetWrappingStyle("square");
    drawing.SetDistances?.(114_300, 0, 114_300, 0);
    formatted += 1;
  }
  return formatted;
}

export function captureWordTableAnchors(): unknown[] {
  const document = getWordEditorRuntime()?.GetDocument?.();
  return (document?.GetAllTables?.() || []).map((table) => table.Table);
}

export function formatNewWordTablesForPagination(
  existingAnchors: readonly unknown[],
) {
  const document = getWordEditorRuntime()?.GetDocument?.();
  const existing = new Set(existingAnchors);
  const tables = (document?.GetAllTables?.() || []).filter(
    (table) => !existing.has(table.Table),
  );
  return formatWordTableHandles(tables);
}

function formatWordTableHandles(
  tables: WordTableHandle[],
  createHistoryPoint = true,
) {
  let formatted = 0;
  if (createHistoryPoint) {
    getWordEditorRuntime()?.GetDocument?.()?.CreateNewHistoryPoint?.();
  }
  for (const table of tables) {
    const rows = Math.max(0, table.GetRowsCount?.() || 0);
    for (let rowIndex = 0; rowIndex < rows; rowIndex += 1) {
      const row = table.GetRow?.(rowIndex);
      if (!row) continue;
      const rowProperties = row.Row?.Pr?.Copy?.() as
        | { TableHeader?: boolean; CantSplit?: boolean }
        | undefined;
      if (rowProperties && row.Row?.Set_Pr) {
        rowProperties.CantSplit = true;
        if (rowIndex === 0 && rows > 1) rowProperties.TableHeader = true;
        row.Row.Set_Pr(rowProperties);
      } else {
        if (row.M0a) row.M0a.L5 = true;
        row.nk?.();
        if (rowIndex === 0 && rows > 1) row.SetTableHeader?.(true);
      }
    }
    formatted += 1;
  }
  return formatted;
}

export function readWordTableContext(maxCharacters = 16_000) {
  const tables =
    getWordEditorRuntime()?.GetDocument?.()?.GetAllTables?.() || [];
  const lines: string[] = [];
  let usedCharacters = 0;
  for (const [tableIndex, table] of tables.entries()) {
    const rows = Math.max(0, table.GetRowsCount?.() || 0);
    const columns = Math.max(
      0,
      ...Array.from(
        { length: rows },
        (_, rowIndex) =>
          table.GetRow?.(rowIndex)?.GetCellsCount?.() || 0,
      ),
    );
    const header = `[表格${tableIndex + 1}] ${rows} 行 × ${columns} 列，位置编号从 1 开始。`;
    lines.push(header);
    usedCharacters += header.length;
    for (let row = 0; row < rows && row < 80; row += 1) {
      const cells: string[] = [];
      for (let column = 0; column < columns && column < 20; column += 1) {
        cells.push(readWordTableCellText(table, row, column) || "");
      }
      const line = `第${row + 1}行：${cells.join(" | ")}`;
      if (usedCharacters + line.length > maxCharacters) {
        lines.push("【其余表格内容已截断】");
        return lines.join("\n");
      }
      lines.push(line);
      usedCharacters += line.length;
    }
  }
  return lines.join("\n");
}

export function listWordContentControls(): WordContentControlSummary[] {
  const controls =
    getWordEditorRuntime()?.GetDocument?.()?.GetAllContentControls?.() ||
    [];
  return controls.map((control, index) => {
    const value = normalizeParagraphText(
      control.GetRange?.()?.GetText?.() || "",
    );
    const tag = control.GetTag?.() || "";
    const alias = control.GetAlias?.() || "";
    const type = detectContentControlType(control, value);
    const placeholder = normalizeParagraphText(
      control.GetPlaceholderText?.() || "",
    );
    const nativeKey = control.$d?.Za || "";
    return {
      index,
      anchor:
        nativeKey ||
        stableContentControlAnchor(
          [tag, alias, type, placeholder, String(index)].join("\u0000"),
        ),
      nativeKey,
      tag,
      alias,
      type,
      value,
      placeholder,
      options: readContentControlOptions(control),
    };
  });
}

function stableContentControlAnchor(value: string) {
  let hash = 2_166_136_261;
  for (let index = 0; index < value.length; index += 1) {
    hash ^= value.charCodeAt(index);
    hash = Math.imul(hash, 16_777_619);
  }
  return `control-${(hash >>> 0).toString(16)}`;
}

function readContentControlOptions(control: WordContentControlHandle) {
  const items = readContentControlListItems(control);
  return Array.from(
    new Set(
      items.flatMap((item) =>
        [item.displayText, item.value].filter(
          (value): value is string => Boolean(value),
        ),
      ),
    ),
  );
}

function readContentControlListItems(
  control: WordContentControlHandle,
) {
  try {
    const nativeItems =
      control.GetDropdownList?.()?.GetAllItems?.() || [];
    if (nativeItems.length) {
      return nativeItems.map((item) => ({
        displayText: (item.GetText?.() || "").trim(),
        value: (item.GetValue?.() || "").trim(),
      }));
    }
    const data = JSON.parse(control.ToJSON?.() || "{}") as {
      sdtPr?: {
        dropDownList?: {
          listItem?: Array<{ displayText?: string; value?: string }>;
        };
      };
    };
    const items = data.sdtPr?.dropDownList?.listItem || [];
    return items.map((item) => ({
      displayText: item.displayText?.trim() || "",
      value: item.value?.trim() || "",
    }));
  } catch {
    return [];
  }
}

function readContentControlDateProperty(control: WordContentControlHandle) {
  try {
    const data = JSON.parse(control.ToJSON?.() || "{}") as {
      sdtPr?: { date?: { fullDate?: string } };
    };
    return (data.sdtPr?.date?.fullDate || "").slice(0, 10);
  } catch {
    return "";
  }
}

export function readWordContentControlContext(maxCharacters = 8_000) {
  const controls = listWordContentControls();
  const lines: string[] = [];
  let usedCharacters = 0;
  for (const control of controls) {
    const line = `[控件${control.index + 1}][锚点:${
      control.anchor || "无"
    }][标签:${control.tag}][名称:${
      control.alias || "未命名"
    }][类型:${contentControlTypeLabel(control.type)}][当前值:${
      control.value || "空"
    }][占位:${control.placeholder || "无"}][选项:${
      control.options.join("|") || "无"
    }]`;
    if (usedCharacters + line.length > maxCharacters) {
      lines.push("【其余内容控件已截断】");
      break;
    }
    lines.push(line);
    usedCharacters += line.length;
  }
  return lines.join("\n");
}

export function captureWordContentControlState(): WordContentControlSnapshot {
  return {
    controls: listWordContentControls().map((control) => ({
      tag: control.tag,
      value: control.value,
    })),
  };
}

export async function restoreWordContentControlState(
  snapshot: WordContentControlSnapshot,
  maxUndo = 24,
) {
  const editor = getWordEditorRuntime();
  if (!editor?.Undo) return false;
  const expected = JSON.stringify(snapshot);
  for (let attempt = 0; attempt < maxUndo; attempt += 1) {
    if (JSON.stringify(captureWordContentControlState()) === expected) {
      return true;
    }
    if (!editor.asc_getCanUndo?.()) break;
    editor.Undo();
    await waitForWordEditor(220);
  }
  return JSON.stringify(captureWordContentControlState()) === expected;
}

export async function editWordContentControl(
  index: number,
  value: string,
): Promise<WordContentControlEditResult> {
  const editor = getWordEditorRuntime();
  const document = editor?.GetDocument?.();
  const control = document?.GetAllContentControls?.()?.[index];
  if (!editor || !document || !control) {
    return {
      ok: false,
      message: "目标内容控件不存在",
      value: "",
    };
  }
  const current = listWordContentControls()[index];
  if (!current) {
    return {
      ok: false,
      message: "无法读取目标内容控件",
      value: "",
    };
  }
  const normalized = normalizeContentControlValue(current.type, value);
  if (!normalized) {
    return {
      ok: false,
      message:
        current.type === "checkbox"
          ? "复选框值必须是是/否、true/false、勾选/未勾选或 ☑/☐"
          : "内容控件值不能为空",
      value: current.value,
    };
  }
  if (
    current.type === "date" &&
    !/^\d{4}-\d{2}-\d{2}$/.test(normalized)
  ) {
    return {
      ok: false,
      message: "日期控件必须使用 YYYY-MM-DD 格式",
      value: current.value,
    };
  }
  document.CreateNewHistoryPoint?.();
  const freshControl =
    document.GetAllContentControls?.()?.[index] || control;
  try {
    let nativeWritten = false;
    if (current.nativeKey) {
      try {
        if (
          current.type === "checkbox" &&
          editor.asc_SetContentControlCheckBoxChecked
        ) {
          editor.asc_SetContentControlCheckBoxChecked(
            normalized === "☑",
            current.nativeKey,
          );
          nativeWritten = true;
        } else if (
          current.type === "date" &&
          editor.asc_SetContentControlDatePickerDate
        ) {
          if (!freshControl.GetRange?.()?.Select) {
            throw new Error("无法定位日期内容控件");
          }
          freshControl.GetRange()?.Select?.();
          const dateProperties =
            editor.asc_GetContentControlProperties?.()?.get_DateTimePr?.();
          if (!dateProperties?.put_FullDate) {
            throw new Error("当前编辑器不支持日期控件属性写入");
          }
          dateProperties.put_FullDate(
            new Date(`${normalized}T12:00:00`),
          );
          editor.asc_SetContentControlDatePickerDate(dateProperties);
          nativeWritten = true;
        } else if (
          current.type === "dropdown" &&
          editor.asc_SelectContentControlListItem
        ) {
          const listItems = readContentControlListItems(freshControl);
          const itemIndex = listItems.findIndex(
            (item) =>
              item.displayText === normalized || item.value === normalized,
          );
          if (itemIndex < 0) {
            throw new Error(
              `下拉框值“${normalized}”不在当前选项集合中`,
            );
          }
          editor.asc_SelectContentControlListItem(
            listItems[itemIndex].value || listItems[itemIndex].displayText,
            current.nativeKey,
          );
          nativeWritten = true;
        } else if (editor.asc_SetContentControlText) {
          editor.asc_SetContentControlText(normalized, current.nativeKey);
          nativeWritten = true;
        }
      } catch (error) {
        if (current.type !== "text") throw error;
      }
    }
    if (
      !nativeWritten &&
      (!freshControl.RemoveAllElements || !freshControl.AddText)
    ) {
      throw new Error("当前编辑器不支持内容控件写入");
    }
    if (!nativeWritten) {
      freshControl.RemoveAllElements?.();
      freshControl.AddText?.(normalized);
    }
  } catch (error) {
    await restoreLastHistoryPoint(editor);
    return {
      ok: false,
      message:
        error instanceof Error ? error.message : "写入内容控件失败",
      value: current.value,
    };
  }
  await waitForWordEditor(280);
  const written = listWordContentControls()[index]?.value || "";
  const freshCurrent =
    document.GetAllContentControls?.()?.[index] || freshControl;
  const selectedDropdownItem =
    current.type === "dropdown"
      ? readContentControlListItems(freshCurrent).find(
          (item) =>
            item.displayText === normalized || item.value === normalized,
        )
      : null;
  const valueMatches =
    current.type === "checkbox"
      ? normalized === "☑"
        ? /^[☑☒]$/.test(written)
        : written === "☐"
      : current.type === "date"
        ? written === normalized ||
          readContentControlDateProperty(freshCurrent) === normalized
        : current.type === "dropdown"
          ? written === normalized ||
            written === selectedDropdownItem?.displayText ||
            written === selectedDropdownItem?.value
          : written === normalized;
  if (!valueMatches) {
    return {
      ok: false,
      message: `内容控件写入校验失败，当前值为“${written}”`,
      value: written,
    };
  }
  return {
    ok: true,
    message: `${current.alias || current.tag || `控件 ${index + 1}`}已更新`,
    value: written,
  };
}

export function captureWordTableState(): WordTableSnapshot {
  const tables =
    getWordEditorRuntime()?.GetDocument?.()?.GetAllTables?.() || [];
  return {
    tables: tables.map((table) => {
      const rows = Math.max(0, table.GetRowsCount?.() || 0);
      const columns = Math.max(
        0,
        table.GetRow?.(0)?.GetCellsCount?.() || 0,
      );
      const cells: WordTableCellSummary[] = [];
      for (let row = 0; row < rows; row += 1) {
        const handle = table.GetRow?.(row);
        const cellCount = handle?.GetCellsCount?.() || 0;
        for (let column = 0; column < cellCount; column += 1) {
          const cell = handle?.GetCell?.(column) || null;
          const content = cell?.GetContent?.();
          const text = (
            content
              ?.GetAllParagraphs?.()
              ?.map((paragraph) => paragraph.GetText?.() || "")
              .filter(Boolean)
              .join(" ") || ""
          ).trim();
          cells.push({
            row,
            column,
            text,
            ...readWordTableCellStructure(cell),
          });
        }
      }
      return { rows, columns, cells };
    }),
  };
}

function readWordTableCellStructure(
  cell: WordTableCellHandle | null,
) {
  const content = cell?.GetContent?.();
  return {
    nativeRowIndex: cell?.GetRowIndex?.() ?? null,
    nativeCellIndex: cell?.GetIndex?.() ?? null,
    verticalMerge: Number(cell?.XF?.qH || 0),
    paragraphCount: content?.GetAllParagraphs?.()?.length || 0,
    nestedTableCount: content?.GetAllTables?.()?.length || 0,
    contentControlCount:
      content?.GetAllContentControls?.()?.length || 0,
  };
}

export async function restoreWordTableState(
  snapshot: WordTableSnapshot,
  maxUndo = 24,
) {
  const editor = getWordEditorRuntime();
  if (!editor?.Undo) return false;
  const expected = JSON.stringify(snapshot);
  for (let attempt = 0; attempt < maxUndo; attempt += 1) {
    if (JSON.stringify(captureWordTableState()) === expected) return true;
    if (!editor.asc_getCanUndo?.()) break;
    editor.Undo();
    await waitForWordEditor(220);
  }
  return JSON.stringify(captureWordTableState()) === expected;
}

export async function undoLastWordEdit() {
  const editor = getWordEditorRuntime();
  if (!editor?.Undo || !editor.asc_getCanUndo?.()) return false;
  editor.Undo();
  await waitForWordEditor(260);
  return true;
}

export async function editWordTable(
  index: number,
  operation: WordTableOperation,
): Promise<WordTableEditResult> {
  const editor = getWordEditorRuntime();
  const document = editor?.GetDocument?.();
  const table = document?.GetAllTables?.()?.[index];
  if (!editor || !document || !table) {
    return {
      ok: false,
      message: "目标表格不存在",
      rows: 0,
      columns: 0,
    };
  }
  const beforeRows = table.GetRowsCount?.() || 0;
  const beforeColumns = table.GetRow?.(0)?.GetCellsCount?.() || 0;
  document.CreateNewHistoryPoint?.();

  try {
    if (operation.kind === "add_row") {
      if (operation.position < 1 || operation.position > beforeRows + 1) {
        return tableEditError(
          `插入行位置必须在 1–${beforeRows + 1} 之间`,
          beforeRows,
          beforeColumns,
        );
      }
      if (operation.position <= beforeRows) {
        const inserted = selectInsertionAnchor(
          table,
          operation.position - 1,
          beforeColumns,
          true,
        );
        if (!inserted) {
          return tableEditError(
            "目标行及相邻行没有可用于定位的光标，请先在附近单元格输入文字",
            beforeRows,
            beforeColumns,
          );
        }
        const restoreTrackRevisions = beginWordTrackRevisions(editor);
        try {
          const insertedRow = operation.position - 1;
          if (inserted === "after") {
            editor.addRowBelow?.(true);
          } else {
            editor.addRowAbove?.(true);
          }
          // OnlyOffice commits the row into its table model asynchronously.
          // Normalizing immediately writes merge flags into stale cell handles,
          // which can turn every new cell into a vertical-merge restart.
          await waitForWordEditor(220);
          normalizeInsertedTableRowMerges(table, insertedRow);
        } finally {
          restoreTrackRevisions?.();
        }
      } else {
        if (
          !selectWordTableRowFromEnd(
            table,
            beforeRows - 1,
            beforeColumns,
          )
        ) {
          return tableEditError(
            "末行附近没有可用于定位的光标",
            beforeRows,
            beforeColumns,
          );
        }
        const restoreTrackRevisions = beginWordTrackRevisions(editor);
        try {
          editor.addRowBelow?.(true);
          await waitForWordEditor(220);
          normalizeInsertedTableRowMerges(table, beforeRows);
        } finally {
          restoreTrackRevisions?.();
        }
      }
    } else if (operation.kind === "remove_row") {
      if (beforeRows <= 1) {
        return tableEditError("表格至少保留一行", beforeRows, beforeColumns);
      }
      if (operation.position < 1 || operation.position > beforeRows) {
        return tableEditError(
          `删除行位置必须在 1–${beforeRows} 之间`,
          beforeRows,
          beforeColumns,
        );
      }
      const restoreTrackRevisions = beginWordTrackRevisions(editor);
      try {
        table
          .GetCell?.(operation.position - 1, 0)
          ?.RemoveRow?.();
      } finally {
        restoreTrackRevisions?.();
      }
    } else if (operation.kind === "add_column") {
      if (
        operation.position < 1 ||
        operation.position > beforeColumns + 1
      ) {
        return tableEditError(
          `插入列位置必须在 1–${beforeColumns + 1} 之间`,
          beforeRows,
          beforeColumns,
        );
      }
      if (operation.position <= beforeColumns) {
        const inserted = selectColumnInsertionAnchor(
          table,
          operation.position - 1,
          beforeRows,
        );
        if (!inserted) {
          return tableEditError(
            "目标列及相邻列没有可用于定位的光标，请先在附近单元格输入文字",
            beforeRows,
            beforeColumns,
          );
        }
        const restoreTrackRevisions = beginWordTrackRevisions(editor);
        try {
          if (inserted === "after") {
            editor.addColumnRight?.(true);
          } else {
            editor.addColumnLeft?.(true);
          }
        } finally {
          restoreTrackRevisions?.();
        }
      } else {
        if (
          !selectWordTableColumnFromEnd(
            table,
            beforeRows,
            beforeColumns - 1,
          )
        ) {
          return tableEditError(
            "末列附近没有可用于定位的光标",
            beforeRows,
            beforeColumns,
          );
        }
        const restoreTrackRevisions = beginWordTrackRevisions(editor);
        try {
          editor.addColumnRight?.(true);
        } finally {
          restoreTrackRevisions?.();
        }
      }
    } else if (operation.kind === "remove_column") {
      if (beforeColumns <= 1) {
        return tableEditError(
          "表格至少保留一列",
          beforeRows,
          beforeColumns,
        );
      }
      if (
        operation.position < 1 ||
        operation.position > beforeColumns
      ) {
        return tableEditError(
          `删除列位置必须在 1–${beforeColumns} 之间`,
          beforeRows,
          beforeColumns,
        );
      }
      const restoreTrackRevisions = beginWordTrackRevisions(editor);
      try {
        table
          .GetCell?.(0, operation.position - 1)
          ?.RemoveColumn?.();
      } finally {
        restoreTrackRevisions?.();
      }
    } else {
      return await editWordTableCell(
        table,
        operation.row,
        operation.column,
        operation.text,
      );
    }
  } catch (error) {
    await restoreLastHistoryPoint(editor);
    return tableEditError(
      error instanceof Error ? error.message : "表格操作失败",
      beforeRows,
      beforeColumns,
    );
  }

  await waitForWordEditor(220);
  const current = document.GetAllTables?.()?.[index] || table;
  const rows = current.GetRowsCount?.() || 0;
  const columns = current.GetRow?.(0)?.GetCellsCount?.() || 0;
  const changed = rows !== beforeRows || columns !== beforeColumns;
  if (!changed) {
    await restoreLastHistoryPoint(editor);
  } else {
    formatWordTablesForPagination(index, index + 1);
  }
  return {
    ok: changed,
    message: changed ? "表格结构已更新" : "表格结构没有发生变化",
    rows,
    columns,
  };
}

async function editWordTableCell(
  table: WordTableHandle,
  row: number,
  column: number,
  text: string,
): Promise<WordTableEditResult> {
  const rows = table.GetRowsCount?.() || 0;
  const columns = table.GetRow?.(0)?.GetCellsCount?.() || 0;
  if (row < 1 || row > rows || column < 1 || column > columns) {
    return tableEditError(
      `单元格位置必须在第 1–${rows} 行、第 1–${columns} 列之间`,
      rows,
      columns,
    );
  }
  const normalized = text.replace(/\s*\n+\s*/g, " ").trim();
  if (!normalized || Array.from(normalized).length > 2_000) {
    return tableEditError(
      "单元格内容必须为 1–2000 个字符",
      rows,
      columns,
    );
  }
  const paragraphs =
    table
      .GetCell?.(row - 1, column - 1)
      ?.GetContent?.()
      ?.GetAllParagraphs?.() || [];
  if (paragraphs.length !== 1) {
    return tableEditError(
      "当前单元格包含多个段落，暂不支持整体覆盖",
      rows,
      columns,
    );
  }
  const paragraph = paragraphs[0];
  const editor = getWordEditorRuntime();
  const range = paragraph.GetRange?.();
  if (
    (!paragraph.RemoveAllElements || !paragraph.AddText) &&
    !editor?.pluginMethod_InputText
  ) {
    return tableEditError("当前编辑器不支持单元格结构化写入", rows, columns);
  }
  const original = readWordTableCellText(table, row - 1, column - 1);
  const restoreTrackRevisions =
    editor && paragraph.GetRange && editor.pluginMethod_InputText
      ? beginWordTrackRevisions(editor)
      : null;
  try {
    if (restoreTrackRevisions && range?.Select) {
      range.Select();
      editor?.pluginMethod_InputText?.(normalized);
    } else {
      paragraph.RemoveAllElements?.();
      paragraph.AddText?.(normalized);
    }
  } catch (error) {
    return tableEditError(
      error instanceof Error ? error.message : "写入单元格失败",
      rows,
      columns,
    );
  } finally {
    restoreTrackRevisions?.();
  }
  await waitForWordEditor(260);
  let written = readWordTableCellText(table, row - 1, column - 1);
  let nativeRevisionWritten =
    Boolean(restoreTrackRevisions) &&
    written.includes(normalized) &&
    (!original || written.includes(original));
  if (
    written !== normalized &&
    !nativeRevisionWritten &&
    paragraph.RemoveAllElements &&
    paragraph.AddText
  ) {
    paragraph.RemoveAllElements();
    paragraph.AddText(normalized);
    await waitForWordEditor(260);
    written = readWordTableCellText(table, row - 1, column - 1);
    nativeRevisionWritten = false;
  }
  if (written !== normalized && !nativeRevisionWritten) {
    return tableEditError(
      `单元格写入校验失败，当前内容为“${written.slice(0, 40)}”`,
      rows,
      columns,
    );
  }
  return {
    ok: true,
    message: restoreTrackRevisions
      ? `第 ${row} 行第 ${column} 列已作为 Word 修订更新`
      : `第 ${row} 行第 ${column} 列已更新为“${normalized.slice(0, 30)}”`,
    rows,
    columns,
  };
}

function normalizeInsertedTableRowMerges(
  table: WordTableHandle,
  rowIndex: number,
) {
  const row = table.GetRow?.(rowIndex);
  const cells = row?.GetCellsCount?.() || 0;
  for (let column = 0; column < cells; column += 1) {
    const cell = table.GetCell?.(rowIndex, column);
    if (!cell?.XF?.za || !cell.SetCellPr) continue;
    const previousMerge = table.GetCell?.(rowIndex - 1, column)?.XF?.qH;
    const properties = cell.XF.za();
    properties.qH =
      previousMerge === 1 || previousMerge === 2 ? 2 : 0;
    cell.SetCellPr({
      XF: properties,
      Yi: () => "tableCellPr",
    });
  }
}

function selectWordTableCell(
  table: WordTableHandle,
  row: number,
  column: number,
) {
  const paragraphs =
    table
      .GetCell?.(row, column)
      ?.GetContent?.()
      ?.GetAllParagraphs?.() || [];
  const range = paragraphs[0]?.GetRange?.();
  if (!range?.Select) throw new Error("无法定位目标单元格");
  range.Select();
}

function selectInsertionAnchor(
  table: WordTableHandle,
  targetRow: number,
  columns: number,
  insertBefore: boolean,
) {
  if (
    insertBefore &&
    targetRow > 0 &&
    selectWordTableRowFromEnd(table, targetRow - 1, columns)
  ) {
    return "after" as const;
  }
  if (selectWordTableRow(table, targetRow, columns)) {
    return "before" as const;
  }
  return null;
}

function selectColumnInsertionAnchor(
  table: WordTableHandle,
  targetColumn: number,
  rows: number,
) {
  if (
    targetColumn > 0 &&
    selectWordTableColumnFromEnd(table, rows, targetColumn - 1)
  ) {
    return "after" as const;
  }
  if (selectWordTableColumn(table, rows, targetColumn)) {
    return "before" as const;
  }
  return null;
}

function selectWordTableRow(
  table: WordTableHandle,
  row: number,
  columns: number,
) {
  for (let column = 0; column < columns; column += 1) {
    if (readWordTableCellText(table, row, column)) {
      selectWordTableCell(table, row, column);
      return true;
    }
  }
  return false;
}

function selectWordTableRowFromEnd(
  table: WordTableHandle,
  row: number,
  columns: number,
) {
  for (let column = columns - 1; column >= 0; column -= 1) {
    if (readWordTableCellText(table, row, column)) {
      selectWordTableCell(table, row, column);
      return true;
    }
  }
  return false;
}

function selectWordTableColumn(
  table: WordTableHandle,
  rows: number,
  column: number,
) {
  for (let row = 0; row < rows; row += 1) {
    if (readWordTableCellText(table, row, column)) {
      selectWordTableCell(table, row, column);
      return true;
    }
  }
  return false;
}

function selectWordTableColumnFromEnd(
  table: WordTableHandle,
  rows: number,
  column: number,
) {
  for (let row = rows - 1; row >= 0; row -= 1) {
    if (readWordTableCellText(table, row, column)) {
      selectWordTableCell(table, row, column);
      return true;
    }
  }
  return false;
}

function readWordTableCellText(
  table: WordTableHandle,
  row: number,
  column: number,
) {
  return normalizeParagraphText(
    table
      .GetCell?.(row, column)
      ?.GetContent?.()
      ?.GetAllParagraphs?.()
      ?.map((paragraph) => paragraph.GetText?.() || "")
      .join(" ") || "",
  );
}

function tableEditError(
  message: string,
  rows: number,
  columns: number,
): WordTableEditResult {
  return { ok: false, message, rows, columns };
}

async function restoreLastHistoryPoint(editor: WordEditorRuntime) {
  if (editor.asc_getCanUndo?.()) {
    editor.Undo?.();
    await waitForWordEditor(220);
  }
}

function waitForWordEditor(timeoutMs: number) {
  return new Promise((resolve) => window.setTimeout(resolve, timeoutMs));
}

function detectContentControlType(
  control: WordContentControlHandle,
  value: string,
): WordContentControlType {
  try {
    const data = JSON.parse(control.ToJSON?.() || "{}") as {
      sdtPr?: { date?: unknown; dropDownList?: unknown };
    };
    if (data.sdtPr?.date) return "date";
    if (data.sdtPr?.dropDownList) return "dropdown";
  } catch {
    // Fall back to the current textual value when metadata is unavailable.
  }
  return /^[☐☑☒□■✓✔]$/.test(value) ? "checkbox" : "text";
}

function contentControlTypeLabel(type: WordContentControlType) {
  return {
    text: "文本",
    checkbox: "复选框",
    dropdown: "下拉框",
    date: "日期",
  }[type];
}

function normalizeContentControlValue(
  type: WordContentControlType,
  value: string,
) {
  const normalized = value.trim();
  if (!normalized) return "";
  if (type !== "checkbox") return normalized.slice(0, 2_000);
  if (/^(true|yes|y|1|是|勾选|选中|启用|☑|☒|✓|✔)$/i.test(normalized)) {
    return "☑";
  }
  if (/^(false|no|n|0|否|未勾选|未选中|禁用|☐|□)$/i.test(normalized)) {
    return "☐";
  }
  return "";
}

function readWordTextFormat(value: string | undefined) {
  if (!value) return {} as Record<string, unknown>;
  try {
    const parsed = JSON.parse(value) as unknown;
    return parsed && typeof parsed === "object"
      ? (parsed as Record<string, unknown>)
      : {};
  } catch {
    return {};
  }
}

function resolveWordTextFormat(
  documentDefault: Record<string, unknown>,
  style: Record<string, unknown>,
  paragraph: Record<string, unknown>,
) {
  const format = {
    ...documentDefault,
    ...style,
    ...paragraph,
  };
  const documentFonts =
    documentDefault.rFonts && typeof documentDefault.rFonts === "object"
      ? (documentDefault.rFonts as Record<string, unknown>)
      : {};
  const styleFonts =
    style.rFonts && typeof style.rFonts === "object"
      ? (style.rFonts as Record<string, unknown>)
      : {};
  const paragraphFonts =
    paragraph.rFonts && typeof paragraph.rFonts === "object"
      ? (paragraph.rFonts as Record<string, unknown>)
      : {};
  format.rFonts = {
    ...documentFonts,
    ...styleFonts,
    ...paragraphFonts,
  };
  return format;
}

function readWordPageSettings(value: string | undefined) {
  if (!value) return null;
  try {
    const parsed = JSON.parse(value) as {
      pgSz?: { w?: unknown; h?: unknown; orinet?: unknown };
      pgMar?: {
        top?: unknown;
        bottom?: unknown;
        left?: unknown;
        right?: unknown;
        header?: unknown;
        footer?: unknown;
      };
      cols?: { num?: unknown };
    };
    return {
      widthCm: twipsToCentimeters(parsed.pgSz?.w),
      heightCm: twipsToCentimeters(parsed.pgSz?.h),
      orientation:
        typeof parsed.pgSz?.orinet === "string"
          ? parsed.pgSz.orinet
          : "portrait",
      marginTopCm: twipsToCentimeters(parsed.pgMar?.top),
      marginBottomCm: twipsToCentimeters(parsed.pgMar?.bottom),
      marginLeftCm: twipsToCentimeters(parsed.pgMar?.left),
      marginRightCm: twipsToCentimeters(parsed.pgMar?.right),
      headerDistanceCm: twipsToCentimeters(parsed.pgMar?.header),
      footerDistanceCm: twipsToCentimeters(parsed.pgMar?.footer),
      columns: numberValue(parsed.cols?.num),
    } satisfies WordPageSettings;
  } catch {
    return null;
  }
}

function formatWordPageSettings(settings: WordPageSettings) {
  const cm = (value: number | null) =>
    value === null ? "无法核验" : `${value.toFixed(2)}cm`;
  return `[页面设置][尺寸:${cm(settings.widthCm)}×${cm(
    settings.heightCm,
  )}][方向:${settings.orientation}][页边距:上${cm(
    settings.marginTopCm,
  )}/下${cm(settings.marginBottomCm)}/左${cm(
    settings.marginLeftCm,
  )}/右${cm(settings.marginRightCm)}][页眉距离:${cm(
    settings.headerDistanceCm,
  )}][页脚距离:${cm(settings.footerDistanceCm)}][分栏:${
    settings.columns ?? "无法核验"
  }]`;
}

function twipsToCentimeters(value: unknown) {
  const twips = numberValue(value);
  return twips === null ? null : Number((twips / 566.929).toFixed(2));
}

function numberValue(value: unknown) {
  const number = Number(value);
  return Number.isFinite(number) ? number : null;
}

function booleanValue(value: unknown) {
  return typeof value === "boolean" ? value : null;
}

function wordRuleTextPattern(value: string) {
  return normalizeParagraphText(value)
    .replace(
      /\b\d{4}[-/.年]\d{1,2}[-/.月]\d{1,2}日?\b/g,
      "<日期>",
    )
    .replace(/\b\d+(?:\.\d+)?\b/g, "<数字>")
    .replace(/\s+/g, " ")
    .slice(0, 240);
}

function wordRuleTextHash(value: string) {
  let hash = 0x811c9dc5;
  for (const character of normalizeParagraphText(value)) {
    hash ^= character.codePointAt(0) || 0;
    hash = Math.imul(hash, 0x01000193);
  }
  return (hash >>> 0).toString(16).padStart(8, "0");
}

function normalizeParagraphText(value: string) {
  return value
    .replace(/\u00a0/g, " ")
    .replace(/\r\n/g, "\n")
    .split("\n")
    .map((line) => line.trim())
    .filter(Boolean)
    .join(" ")
    .trim();
}

function wordParagraphStyleName(paragraph: WordParagraphHandle) {
  return (
    paragraph.GetStyle?.()?.GetName?.() ||
    paragraph.GetStyle?.()?.ToJSON?.() ||
    ""
  );
}

function wordLevelOneHeadingStyle(styleName: string) {
  return /^(?:heading\s*1|标题\s*1)$/i.test(styleName.trim());
}

function summarizeWordTablePagination(tables: WordTableHandle[]) {
  let rowCount = 0;
  let headerMissingCount = 0;
  let cantSplitMissingCount = 0;
  for (const table of tables) {
    const rows = Math.max(0, table.GetRowsCount?.() || 0);
    rowCount += rows;
    if (rows > 1 && !wordTableRowFlag(table.GetRow?.(0), "header")) {
      headerMissingCount += 1;
    }
    for (let rowIndex = 0; rowIndex < rows; rowIndex += 1) {
      if (!wordTableRowFlag(table.GetRow?.(rowIndex), "cantSplit")) {
        cantSplitMissingCount += 1;
      }
    }
  }
  return {
    rowCount,
    headerMissingCount,
    cantSplitMissingCount,
  };
}

function wordTableRowFlag(
  row: WordTableRowHandle | null | undefined,
  flag: "header" | "cantSplit",
) {
  const properties = row?.Row?.Pr;
  if (flag === "header" && typeof properties?.TableHeader === "boolean") {
    return properties.TableHeader;
  }
  if (flag === "cantSplit" && typeof properties?.CantSplit === "boolean") {
    return properties.CantSplit;
  }
  const logicValue = flag === "header" ? row?.M0a?.nI : row?.M0a?.L5;
  return typeof logicValue === "boolean" ? logicValue : null;
}

function wordParagraphPaginationState(paragraph: WordParagraphHandle) {
  try {
    const parsed = JSON.parse(
      paragraph.GetParaPr?.()?.ToJSON?.() || "null",
    ) as {
      keepNext?: unknown;
      keepLines?: unknown;
      pageBreakBefore?: unknown;
    } | null;
    return {
      keepNext: parsed?.keepNext === true,
      keepLines: parsed?.keepLines === true,
      pageBreakBefore: parsed?.pageBreakBefore === true,
    };
  } catch {
    return {
      keepNext: false,
      keepLines: false,
      pageBreakBefore: false,
    };
  }
}

function wordDrawingSummary(drawing: WordDrawingHandle) {
  try {
    const parsed = JSON.parse(drawing.ToJSON?.(false) || "null") as {
      wrapType?: unknown;
      behindDoc?: unknown;
    } | null;
    return {
      wrapType:
        typeof parsed?.wrapType === "string" ? parsed.wrapType : "unknown",
      behindDoc: parsed?.behindDoc === true,
    };
  } catch {
    return { wrapType: "unknown", behindDoc: false };
  }
}

function summarizeWordDrawingObjects(drawings: WordDrawingHandle[]) {
  const counts: Record<string, number> = {};
  const unwrapped: WordDrawingHandle[] = [];
  for (const drawing of drawings) {
    const summary = wordDrawingSummary(drawing);
    const { wrapType } = summary;
    counts[wrapType] = (counts[wrapType] || 0) + 1;
    if (
      wrapType === "none" &&
      !summary.behindDoc &&
      !drawing.GetParentTableCell?.()
    ) {
      unwrapped.push(drawing);
    }
  }
  return {
    counts,
    unwrapped,
  };
}

function currentDocumentEditSequence() {
  if (typeof window === "undefined") return 0;
  const sequence = (
    window as Window & { __dmsDocumentEditSequence?: number }
  ).__dmsDocumentEditSequence;
  return Number.isSafeInteger(sequence) && Number(sequence) > 0
    ? Number(sequence)
    : 0;
}

function looksLikeHeading(styleName: string, text: string) {
  if (/heading|title|标题|副标题/i.test(styleName)) return true;
  return text.length <= 48 && /^([一二三四五六七八九十]+、|\d+(\.\d+)*[、.\s])/.test(
    text,
  );
}

function escapeHtml(value: string) {
  return value
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function toCssFontFamily(value: string | undefined) {
  const sanitized = (value || "")
    .replace(/["'\\;{}<>]/g, "")
    .trim()
    .slice(0, 80);
  return sanitized ? `'${sanitized}'` : "'Microsoft YaHei','微软雅黑',sans-serif";
}

function clampNumber(value: number, min: number, max: number) {
  if (!Number.isFinite(value)) return min;
  return Math.min(Math.max(value, min), max);
}
