import type { TemplateRuleExampleStructure } from "@/utils/workspace-store";

export type TemplateSourceFieldKind =
  | "heading"
  | "paragraph"
  | "table_cell"
  | "content_control";

export interface TemplateSourceField {
  ref: string;
  kind: TemplateSourceFieldKind;
  label: string;
  value: string;
  valueLength?: number;
  valueTruncated?: boolean;
  headingLevel?: number;
  tableIndex?: number;
  row?: number;
  column?: number;
  header?: string;
  isHeader?: boolean;
  controlTag?: string;
  controlAlias?: string;
  controlKind?: string;
}

export interface TemplateSourceCatalog {
  fields: TemplateSourceField[];
  counts: Record<TemplateSourceFieldKind, number>;
  availableFields: number;
  omittedFields: number;
  truncated: boolean;
}

const MAX_SOURCE_FIELDS = 3_000;
const MAX_PARAGRAPH_FIELD_VALUE_CHARS = 2_000;
const MAX_CELL_FIELD_VALUE_CHARS = 2_000;

export function buildTemplateSourceCatalog(
  structure: TemplateRuleExampleStructure | null | undefined,
): TemplateSourceCatalog {
  const candidates: TemplateSourceField[] = [];
  if (structure) {
    for (const paragraph of structure.paragraphs || []) {
      const compact = compactFieldValue(
        paragraph.text,
        MAX_PARAGRAPH_FIELD_VALUE_CHARS,
      );
      if (!compact.value) continue;
      const headingLevel =
        typeof paragraph.headingLevel === "number" &&
        paragraph.headingLevel > 0
          ? paragraph.headingLevel
          : undefined;
      candidates.push({
        ref: `S-P${paragraph.index + 1}`,
        kind: headingLevel ? "heading" : "paragraph",
        label: sourceParagraphLabel(compact.value, paragraph.index, headingLevel),
        value: compact.value,
        valueLength: compact.originalLength,
        valueTruncated: compact.truncated,
        headingLevel,
      });
    }

    for (const table of structure.tables || []) {
      for (const cell of table.cells || []) {
        const compact = compactFieldValue(
          cell.text,
          MAX_CELL_FIELD_VALUE_CHARS,
        );
        if (!compact.value) continue;
        const isHeader = cell.row < Math.max(1, table.headerRowCount || 1);
        const startColumn = Number.isFinite(cell.startColumn)
          ? cell.startColumn
          : cell.column;
        const header = table.headerCells?.[startColumn] || "";
        candidates.push({
          ref: `S-T${table.index + 1}-R${cell.row + 1}-C${cell.column + 1}`,
          kind: "table_cell",
          label: isHeader
            ? `表格${table.index + 1} · 表头 · 第 ${cell.column + 1} 列`
            : `表格${table.index + 1} · 第 ${cell.row + 1} 行 · ${
                header || `第 ${cell.column + 1} 列`
              }`,
          value: compact.value,
          valueLength: compact.originalLength,
          valueTruncated: compact.truncated,
          tableIndex: table.index + 1,
          row: cell.row + 1,
          column: cell.column + 1,
          header: header || undefined,
          isHeader,
        });
      }
    }

    for (const control of structure.contentControls || []) {
      const compact = compactFieldValue(
        control.text || control.aggregateText || "",
        MAX_CELL_FIELD_VALUE_CHARS,
      );
      if (!compact.value) continue;
      candidates.push({
        ref: `S-C${control.index + 1}`,
        kind: "content_control",
        label:
          control.alias ||
          control.tag ||
          `内容控件${control.index + 1} · ${control.kind}`,
        value: compact.value,
        valueLength: compact.originalLength,
        valueTruncated: compact.truncated,
        controlTag: control.tag || undefined,
        controlAlias: control.alias || undefined,
        controlKind: control.kind,
      });
    }
  }

  const fields = candidates.slice(0, MAX_SOURCE_FIELDS);
  return {
    fields,
    counts: {
      heading: fields.filter((field) => field.kind === "heading").length,
      paragraph: fields.filter((field) => field.kind === "paragraph").length,
      table_cell: fields.filter((field) => field.kind === "table_cell").length,
      content_control: fields.filter(
        (field) => field.kind === "content_control",
      ).length,
    },
    availableFields: candidates.length,
    omittedFields: Math.max(0, candidates.length - fields.length),
    truncated:
      Boolean(structure?.truncated) ||
      candidates.length > fields.length ||
      fields.some((field) => field.valueTruncated),
  };
}

export function emptyTemplateSourceCatalog(): TemplateSourceCatalog {
  return {
    fields: [],
    counts: {
      heading: 0,
      paragraph: 0,
      table_cell: 0,
      content_control: 0,
    },
    availableFields: 0,
    omittedFields: 0,
    truncated: false,
  };
}

function sourceParagraphLabel(
  value: string,
  index: number,
  headingLevel?: number,
) {
  if (headingLevel) return `标题${headingLevel} · 源段落 ${index + 1}`;
  const keyValue = value.match(/^([^:：]{1,40})[:：]\s*\S/);
  if (keyValue) {
    return `字段“${keyValue[1].trim()}” · 源段落 ${index + 1}`;
  }
  return `源段落 ${index + 1}`;
}

function compactFieldValue(value: string, maxCharacters: number) {
  const normalized = value.replace(/\s+/g, " ").trim();
  if (!normalized) {
    return { value: "", originalLength: 0, truncated: false };
  }
  const characters = Array.from(normalized);
  return {
    value:
      characters.length > maxCharacters
        ? characters.slice(0, maxCharacters).join("")
        : normalized,
    originalLength: characters.length,
    truncated: characters.length > maxCharacters,
  };
}
