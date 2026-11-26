"use client";

import { openDB, type DBSchema, type IDBPDatabase } from "idb";
import type {
  AiRuleExampleEvaluation,
  ExtractedDocxStyles,
} from "@/utils/editor/ai-client";
import {
  summarizeTemplateRuleRun,
  templateRuleEvaluationProofHash,
} from "@/utils/editor/template-rule-run-policy";
import {
  buildCustomerGenericRules,
  CUSTOMER_GENERIC_RULE_PACK_ID,
} from "@/utils/editor/customer-generic-rule-pack";
import type { WordContentControlType } from "@/utils/editor/word-document";

export type WorkspaceFileType = "docx" | "xlsx" | "pptx" | "pdf";

export interface WorkspaceFileRecord {
  id: string;
  name: string;
  type: WorkspaceFileType;
  handle: FileSystemFileHandle;
  templateId?: string;
  ruleSetId?: string;
  ruleProfileId?: string;
  createdAt: number;
  updatedAt: number;
}

export interface WorkspaceTemplateRecord {
  id: string;
  name: string;
  type: WorkspaceFileType;
  handle: FileSystemFileHandle;
  sourceType: "custom" | "builtin";
  sourceRef?: string;
  contentSha256?: string;
  ruleSetId?: string;
  ruleProfileId?: string;
  createdAt: number;
  updatedAt: number;
}

export type WorkspaceVersionLabel = "opened" | "saved";

export interface WorkspaceVersionRecord {
  id: string;
  fileId: string;
  label: WorkspaceVersionLabel;
  createdAt: number;
  accessedAt: number;
  size: number;
  sha256: string;
}

interface WorkspaceVersionData {
  id: string;
  data: Blob;
}

export interface WordCheckRules {
  headingLevels: string;
  titleFont: string;
  titleSizePt: number;
  bodyFont: string;
  bodySizePt: number;
  lineSpacing: number;
  paragraphMaxChars: number;
  pageWidthCm: number;
  pageHeightCm: number;
  pageOrientation: "portrait" | "landscape";
  marginTopCm: number;
  marginBottomCm: number;
  marginLeftCm: number;
  marginRightCm: number;
  headerDistanceCm: number;
  footerDistanceCm: number;
  pageColumns: number;
  requireNumbering: boolean;
  requireTableCaption: boolean;
  requireOwnerDeadline: boolean;
  requiredSections: string[];
  terminology: string;
  customInstructions: string;
  sectionRules: WordSectionRule[];
}

export interface WordSectionRule {
  pageWidthCm: number;
  pageHeightCm: number;
  pageOrientation: "portrait" | "landscape";
  pageColumns: number;
  marginTopCm: number;
  marginBottomCm: number;
  marginLeftCm: number;
  marginRightCm: number;
  headerDistanceCm: number;
  footerDistanceCm: number;
}

export type TemplateRuleSource =
  | "manual"
  | "template_scan"
  | "selection_ai"
  | "examples";

export type TemplateRuleEvaluator = "deterministic" | "semantic" | "hybrid";

export type TemplateRuleScope =
  | "single_region"
  | "similar_regions"
  | "section"
  | "document";

export type TemplateRuleCategory =
  | "format"
  | "page"
  | "structure"
  | "table"
  | "content"
  | "semantic";

export interface TemplateRuleTablePathStep {
  tableIndex: number;
  row: number;
  column: number;
  startColumn?: number;
  cellTextHash?: string;
  childTableOrdinal?: number;
}

export interface TemplateRuleSelector {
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
    verticalMergeValue?: "restart" | "continue";
    rowSpan?: number;
    tableDepth?: number;
    nestedPath?: TemplateRuleTablePathStep[];
    columnHeaderPath?: string[];
  };
  contentControl?: {
    tag?: string;
    alias?: string;
    nativeKey?: string;
    kind?: WordContentControlType;
    blockKind?: "inline" | "paragraph" | "table_row" | "table_cell";
  };
  headerFooter?: {
    kind?: "header" | "footer";
    sectionIndex?: number;
    partName?: string;
    referenceType?: string;
  };
}

export type TemplateRuleAssertion =
  | {
      kind: "font";
      fontFamily?: string;
      sizePt?: number;
      bold?: boolean;
    }
  | {
      kind: "line_spacing";
      value: number;
    }
  | {
      kind: "max_chars";
      value: number;
    }
  | {
      kind: "page_setup";
      widthCm?: number;
      heightCm?: number;
      orientation?: "portrait" | "landscape";
      columns?: number;
      marginTopCm?: number;
      marginBottomCm?: number;
      marginLeftCm?: number;
      marginRightCm?: number;
      headerDistanceCm?: number;
      footerDistanceCm?: number;
    }
  | {
      kind: "required_sections";
      sections: string[];
    }
  | {
      kind: "required_columns";
      columns: string[];
    }
  | {
      kind: "owner_deadline_required";
    }
  | {
      kind: "semantic";
      instruction: string;
    };

export interface TemplateRuleExampleFormat {
  styleNames: string[];
  fontFamily?: string;
  sizePt?: number;
  bold?: boolean;
  italic?: boolean;
  lineSpacing?: number;
  alignment?: string;
  mixedFormat?: boolean;
  formatFingerprint?: string;
  runs?: TemplateRuleExampleRunFormat[];
}

export interface TemplateRuleExampleRunFormat {
  text: string;
  fontFamily?: string;
  sizePt?: number;
  bold?: boolean;
  italic?: boolean;
}

export interface TemplateRuleExampleCell {
  row: number;
  column: number;
  startColumn: number;
  gridSpan: number;
  verticalMerge: boolean;
  verticalMergeValue?: "restart" | "continue";
  rowSpan?: number;
  text: string;
  textHash: string;
  columnHeaderPath: string[];
  nestedTableIndexes?: number[];
  format: TemplateRuleExampleFormat;
}

export interface TemplateRuleExampleParagraph {
  index: number;
  text: string;
  textHash: string;
  headingLevel?: number;
  format: TemplateRuleExampleFormat;
}

export interface TemplateRuleExampleContentControl {
  index: number;
  depth?: number;
  parentIndex?: number | null;
  childIndexes?: number[];
  descendantCount?: number;
  pathIndexes?: number[];
  path?: string[];
  partName: string;
  tag?: string;
  alias?: string;
  nativeKey?: string;
  kind: WordContentControlType;
  blockKind: "inline" | "paragraph" | "table_row" | "table_cell";
  text: string;
  textHash: string;
  ownText?: string;
  ownTextHash?: string;
  aggregateText?: string;
  format: TemplateRuleExampleFormat;
}

export interface TemplateRuleExampleHeaderFooter {
  partName: string;
  kind: "header" | "footer";
  references: Array<{
    sectionIndex: number;
    type: string;
  }>;
  text: string;
  textHash: string;
  paragraphs: TemplateRuleExampleParagraph[];
  tables: TemplateRuleExampleTable[];
  contentControls: TemplateRuleExampleContentControl[];
  truncated: boolean;
}

export interface TemplateRuleExampleSection {
  index: number;
  text: string;
  textHash: string;
  settings?: Record<string, unknown>;
  headers: Array<{
    type: string;
    relationshipId: string;
    partName?: string;
  }>;
  footers: Array<{
    type: string;
    relationshipId: string;
    partName?: string;
  }>;
}

export interface TemplateRuleExampleTable {
  index: number;
  depth?: number;
  parent?: TemplateRuleTablePathStep;
  path?: TemplateRuleTablePathStep[];
  nestedTableIndexes?: number[];
  directNestedTableCount?: number;
  descendantTableCount?: number;
  rows: number;
  gridColumns: number;
  headerCells: string[];
  headerRowCount: number;
  repeatHeader: boolean;
  nestedTableCount?: number;
  rowCellCounts: number[];
  rowGridSpans: number[][];
  mergePattern: string[];
  cells: TemplateRuleExampleCell[];
}

export interface TemplateRuleExampleStructure {
  schemaVersion: 1 | 2;
  paragraphs: TemplateRuleExampleParagraph[];
  tables: TemplateRuleExampleTable[];
  contentControls?: TemplateRuleExampleContentControl[];
  headerFooters?: TemplateRuleExampleHeaderFooter[];
  sections?: TemplateRuleExampleSection[];
  truncated: boolean;
}

export interface TemplateRuleStructureAnchor {
  scopeKind:
    | "paragraph"
    | "table"
    | "table_row"
    | "table_cell"
    | "content_control"
    | "header_footer"
    | "section";
  label: string;
  text: string;
  textHash: string;
  format: TemplateRuleExampleFormat;
  paragraphIndex?: number;
  tableIndex?: number;
  rowIndex?: number;
  columnIndex?: number;
  startColumn?: number;
  columnHeaderPath?: string[];
  selector: TemplateRuleSelector;
}

export interface TemplateRuleStructureLocation {
  status: "found" | "ambiguous" | "not_found" | "not_applicable";
  candidateCount: number;
  message: string;
  anchor?: TemplateRuleStructureAnchor;
  candidates?: TemplateRuleStructureAnchor[];
}

export interface TemplateRuleExample {
  id: string;
  ruleId: string;
  ordinal?: number;
  label: "positive" | "negative";
  sourceFileSha256: string;
  regionSelector: TemplateRuleSelector;
  sampleText?: string;
  structure?: TemplateRuleExampleStructure | null;
  structureAnchor?: TemplateRuleStructureAnchor | null;
  structureLocation?: TemplateRuleStructureLocation | null;
  locatedText?: string;
  locatedAt?: number;
  expectedIssue: string | null;
  note: string;
  createdAt: number;
}

export interface TemplateRuleVerification {
  status:
    | "unverified"
    | "anchor_passed"
    | "passed"
    | "failed"
    | "stale";
  positivePassed: number;
  positiveTotal: number;
  negativeMatched: number;
  negativeTotal: number;
  message: string;
  verifiedAt: number | null;
}

export interface TemplateRuleProvenance {
  model?: string;
  promptVersion?: string;
  templateFingerprint?: string;
  sourceRuleId?: string;
  rulePackId?: string;
  rulePackKey?: string;
}

export interface TemplateRule {
  id: string;
  ruleSetId: string;
  templateId: string;
  sortOrder: number;
  category: TemplateRuleCategory;
  name: string;
  description: string;
  source: TemplateRuleSource;
  evaluator: TemplateRuleEvaluator;
  scope: TemplateRuleScope;
  selector: TemplateRuleSelector;
  assertions: TemplateRuleAssertion[];
  severity: "info" | "warning" | "error";
  enabled: boolean;
  verification: TemplateRuleVerification;
  provenance: TemplateRuleProvenance;
  currentHash: string;
  latestPassedRunId: string | null;
  deletedAt: number | null;
  version: number;
  createdAt: number;
  updatedAt: number;
}

export interface TemplateRuleVersion {
  id: string;
  ruleId: string;
  ruleSetId: string;
  templateId: string;
  version: number;
  snapshot: TemplateRule;
  exampleIds: string[];
  proofHash: string | null;
  createdAt: number;
  changeReason: "edit" | "copy" | "restore";
}

export interface TemplateRuleExampleResult extends AiRuleExampleEvaluation {
  label: "positive" | "negative";
  sourceName: string;
  structureLocation?: TemplateRuleStructureLocation;
}

export interface TemplateRuleRun {
  id: string;
  ruleId: string;
  ruleSetId: string;
  templateId: string;
  status: "passed" | "failed" | "uncertain";
  positivePassed: number;
  positiveTotal: number;
  negativeMatched: number;
  negativeTotal: number;
  results: TemplateRuleExampleResult[];
  model: string | null;
  promptVersion: string;
  startedAt: number;
  completedAt: number;
  message: string;
  cacheHit?: boolean;
  proofHash?: string;
  proofVersion?: "v2" | "v3";
  instruction?: string;
  userConfirmedAt?: number | null;
  candidateKeys?: string[];
  templateFileSha256?: string;
}

export interface TemplateRuleSet {
  id: string;
  templateId: string;
  name: string;
  version: number;
  templateFingerprint: string | null;
  status: "draft" | "active" | "stale";
  createdAt: number;
  updatedAt: number;
}

export interface RuleProfile {
  id: string;
  name: string;
  description: string;
  isDefault: boolean;
  rules: WordCheckRules;
  updatedAt: number;
}

interface WorkspaceDB extends DBSchema {
  files: {
    key: string;
    value: WorkspaceFileRecord;
    indexes: { "by-updated": number };
  };
  templates: {
    key: string;
    value: WorkspaceTemplateRecord;
    indexes: { "by-created": number };
  };
  ruleSets: {
    key: string;
    value: TemplateRuleSet;
    indexes: { "by-template": string; "by-updated": number };
  };
  templateRules: {
    key: string;
    value: TemplateRule;
    indexes: { "by-rule-set": string; "by-template": string; "by-updated": number };
  };
  ruleExamples: {
    key: string;
    value: TemplateRuleExample;
    indexes: { "by-rule": string; "by-created": number };
  };
  ruleRuns: {
    key: string;
    value: TemplateRuleRun;
    indexes: { "by-rule": string; "by-created": number };
  };
  ruleVersions: {
    key: string;
    value: TemplateRuleVersion;
    indexes: { "by-rule": string; "by-created": number };
  };
  rules: {
    key: string;
    value: RuleProfile;
    indexes: { "by-updated": number };
  };
  versions: {
    key: string;
    value: WorkspaceVersionRecord;
    indexes: { "by-file": string; "by-created": number };
  };
  versionData: {
    key: string;
    value: WorkspaceVersionData;
  };
}

const DB_NAME = "dms-office-workspace";
const DB_VERSION = 5;
const DEFAULT_RULE_ID = "standard-corporate-word";
const ACTIVE_TEMPLATE_RULE_SET_KEY = "dms-active-template-rule-set";
const VERSION_TTL_MS = 30 * 24 * 60 * 60 * 1000;
const VERSION_MAX_PER_FILE = 20;
const VERSION_MAX_BYTES = 512 * 1024 * 1024;
const BLANK_DOCX_BASE64 =
  "UEsDBBQAAAAIAPN+Wl15bjPX8gAAAK0BAAATAAAAW0NvbnRlbnRfVHlwZXNdLnhtbHyQy07DMBBFf8XyFsUOLBBCcbrgsQQW5QMse5JYtWcsjxvSv0dpSxeosL6Pc3W7zZKimKFwIDTyVrVSADryAUcjP7evzYMUXC16GwnByAOw3PTd9pCBxZIispFTrflRa3YTJMuKMuCS4kAl2cqKyqizdTs7gr5r23vtCCtgberaIfvuGQa7j1W8LBXwtKNAZCmeTsaVZaTNOQZnayDUM/pflOZMUAXi0cNTyHyzpCj1VcKq/A04595nKCV4EB+21DebwEj9RcVrT26fAKv6v+bKThqG4OCSX9tyIQfMAccU1UVJNuDPfn28u/8GAAD//wMAUEsDBBQAAAAIAPN+Wl2b/TfqtwAAACkBAAALAAAAX3JlbHMvLnJlbHOMz8FqwzAQBNBfEXuv5eQQQrDsSwjkWtwPENLaFpV2hVZNnb/PJYc49NDrMLxhumFNUd2wSGAysGtaUEiOfaDZwNd4+TiCkmrJ28iEBu4oMPTdJ0ZbA5MsIYtaUyQxsNSaT1qLWzBZaTgjrSlOXJKt0nCZdbbu286o92170OXVgK2prt5AufodqPGe8T82T1NweGb3k5DqHxNvDVCjLTNWA79cvPbPuFlTBN13enOxfwAAAP//AwBQSwMEFAAAAAgA835aXV9nTu7sAAAAUwEAABEAAAB3b3JkL2RvY3VtZW50LnhtbEyQwWrDMBBEf0XsvZaUpsY2UXLrrVBo+wGKvZENklZISuX064sMxb3s8phhZ9jTZXWWfWNMC3kFshHA0I80Ld4o+Pp8feqApaz9pC15VPDABJfzqQwTjXeHPrPVWZ+GomDOOQycp3FGp1NDAf3q7I2i0zk1FA0vFKcQacSUFm+c5QchWu704qGevNL0qDvwOhOO+T1ubD5+WKkRUvaiBVaGWYFsu+cONmswbzqyMmQKCuTxKKolLmbOCmQnNrxSzuR22eLtnzqjnjAq6F5kxRtRrtj3h4rmnjcUNY7v1fhfZ77/4/wLAAD//wMAUEsBAhQAFAAAAAgA835aXXluM9fyAAAArQEAABMAAAAAAAAAAAAAAAAAAAAAAFtDb250ZW50X1R5cGVzXS54bWxQSwECFAAUAAAACADzflpdm/036rcAAAApAQAACwAAAAAAAAAAAAAAAAAjAQAAX3JlbHMvLnJlbHNQSwECFAAUAAAACADzflpdX2dO7uwAAABTAQAAEQAAAAAAAAAAAAAAAAADAgAAd29yZC9kb2N1bWVudC54bWxQSwUGAAAAAAMAAwC5AAAAHgMAAAAA";

let dbPromise: Promise<IDBPDatabase<WorkspaceDB>> | null = null;

export const defaultWordRules: WordCheckRules = {
  headingLevels: "1-3",
  titleFont: "微软雅黑",
  titleSizePt: 16,
  bodyFont: "微软雅黑",
  bodySizePt: 10.5,
  lineSpacing: 1.5,
  paragraphMaxChars: 200,
  pageWidthCm: 21,
  pageHeightCm: 29.7,
  pageOrientation: "portrait",
  marginTopCm: 2.54,
  marginBottomCm: 2.54,
  marginLeftCm: 3.17,
  marginRightCm: 3.17,
  headerDistanceCm: 1.5,
  footerDistanceCm: 1.75,
  pageColumns: 1,
  requireNumbering: true,
  requireTableCaption: true,
  requireOwnerDeadline: true,
  requiredSections: ["背景与目标", "实施计划", "风险与应对", "验收标准"],
  terminology: "同一对象、指标和日期必须使用统一名称。",
  customInstructions: "正式、具体、可执行，避免空泛宣传语。",
  sectionRules: [],
};

function getDB() {
  if (!dbPromise) {
    dbPromise = openDB<WorkspaceDB>(DB_NAME, DB_VERSION, {
      upgrade(db, oldVersion) {
        if (oldVersion < 1) {
          const files = db.createObjectStore("files", { keyPath: "id" });
          files.createIndex("by-updated", "updatedAt");
          const templates = db.createObjectStore("templates", { keyPath: "id" });
          templates.createIndex("by-created", "createdAt");
          const rules = db.createObjectStore("rules", { keyPath: "id" });
          rules.createIndex("by-updated", "updatedAt");
        }
        if (oldVersion < 2) {
          const versions = db.createObjectStore("versions", { keyPath: "id" });
          versions.createIndex("by-file", "fileId");
          versions.createIndex("by-created", "createdAt");
          db.createObjectStore("versionData", { keyPath: "id" });
        }
        if (oldVersion < 3) {
          const ruleSets = db.createObjectStore("ruleSets", { keyPath: "id" });
          ruleSets.createIndex("by-template", "templateId");
          ruleSets.createIndex("by-updated", "updatedAt");
          const templateRules = db.createObjectStore("templateRules", {
            keyPath: "id",
          });
          templateRules.createIndex("by-rule-set", "ruleSetId");
          templateRules.createIndex("by-template", "templateId");
          templateRules.createIndex("by-updated", "updatedAt");
          const ruleExamples = db.createObjectStore("ruleExamples", {
            keyPath: "id",
          });
          ruleExamples.createIndex("by-rule", "ruleId");
          ruleExamples.createIndex("by-created", "createdAt");
        }
        if (oldVersion < 4) {
          const ruleRuns = db.createObjectStore("ruleRuns", {
            keyPath: "id",
          });
          ruleRuns.createIndex("by-rule", "ruleId");
          ruleRuns.createIndex("by-created", "completedAt");
        }
        if (oldVersion < 5) {
          const ruleVersions = db.createObjectStore("ruleVersions", {
            keyPath: "id",
          });
          ruleVersions.createIndex("by-rule", "ruleId");
          ruleVersions.createIndex("by-created", "createdAt");
        }
      },
    });
  }
  return dbPromise;
}

export async function listWorkspaceFiles() {
  const db = await getDB();
  const rows = await db.getAllFromIndex("files", "by-updated");
  return rows.sort((left, right) => right.updatedAt - left.updatedAt);
}

export async function addWorkspaceFile(
  handle: FileSystemFileHandle,
  options: {
    templateId?: string;
    ruleSetId?: string;
    ruleProfileId?: string;
  } = {},
) {
  const db = await getDB();
  const now = Date.now();
  const type = getWorkspaceType(handle.name);
  const record: WorkspaceFileRecord = {
    id: createId(),
    name: handle.name,
    type,
    handle,
    templateId: options.templateId,
    ruleSetId: options.ruleSetId,
    ruleProfileId: options.ruleProfileId,
    createdAt: now,
    updatedAt: now,
  };
  await db.put("files", record);
  return record;
}

export async function createWorkspaceBlankDocument(
  type: WorkspaceFileType,
) {
  const db = await getDB();
  const existingFiles = await db.getAll("files");
  const fileName = nextAvailableWorkspaceFileName(
    `新建文档.${type}`,
    existingFiles.map((file) => file.name),
  );
  const root = await navigator.storage.getDirectory();
  const workspaceDirectory = await root.getDirectoryHandle(
    "dms-workspace",
    { create: true },
  );
  const filesDirectory = await workspaceDirectory.getDirectoryHandle("files", {
    create: true,
  });
  const handle = await filesDirectory.getFileHandle(fileName, {
    create: true,
  });
  const writable = await handle.createWritable();
  const content =
    type === "docx"
      ? Uint8Array.from(atob(BLANK_DOCX_BASE64), (character) =>
          character.charCodeAt(0),
        )
      : new Uint8Array();
  await writable.write(
    new Blob([content], { type: getWorkspaceContentType(type) }),
  );
  await writable.close();
  return addWorkspaceFile(handle);
}

export async function getWorkspaceFile(id: string) {
  const db = await getDB();
  return db.get("files", id);
}

export async function getWorkspaceTemplate(id: string) {
  const db = await getDB();
  return db.get("templates", id);
}

export async function captureWorkspaceVersion(
  fileId: string,
  data: Blob,
  label: WorkspaceVersionLabel,
) {
  if (data.size === 0) return null;
  const db = await getDB();
  const sha256 = await hashWorkspaceBlob(data);
  const existing = (await db.getAllFromIndex("versions", "by-file", fileId)).find(
    (version) => version.sha256 === sha256,
  );
  if (existing) {
    const accessedAt = Date.now();
    await db.put("versions", { ...existing, accessedAt });
    return { ...existing, accessedAt };
  }

  const now = Date.now();
  const record: WorkspaceVersionRecord = {
    id: createId(),
    fileId,
    label,
    createdAt: now,
    accessedAt: now,
    size: data.size,
    sha256,
  };
  const transaction = db.transaction(["versions", "versionData"], "readwrite");
  await Promise.all([
    transaction.objectStore("versions").put(record),
    transaction.objectStore("versionData").put({ id: record.id, data }),
    transaction.done,
  ]);
  await pruneWorkspaceVersions(db);
  return record;
}

export function createWorkspaceSaveHandler(record: WorkspaceFileRecord) {
  return async (data: Uint8Array) => {
    if (!(await ensureFilePermission(record.handle))) {
      throw new Error("没有获得文件写入权限");
    }
    let finalData = data;
    let docxPreservation:
      | {
          restoredRowControls: string;
          repairedProperties: string;
        }
      | null = null;
    if (record.type === "docx") {
      const base = await record.handle.getFile();
      const response = await fetch("/api/docx/preserve", {
        method: "POST",
        headers: {
          "Content-Type": "application/octet-stream",
          "X-Base-Bytes": String(base.size),
        },
        body: new Blob([base, data as Uint8Array<ArrayBuffer>]),
      });
      if (!response.ok) {
        let message = `DOCX 结构保真失败：${response.status}`;
        try {
          const detail = (await response.json()) as { message?: string };
          message = detail.message || message;
        } catch {
          // Keep the status-based message.
        }
        throw new Error(message);
      }
      finalData = new Uint8Array(await response.arrayBuffer());
      docxPreservation = {
        restoredRowControls:
          response.headers.get("x-restored-row-controls") || "",
        repairedProperties:
          response.headers.get("x-repaired-control-properties") || "0",
      };
    }
    const writable = await record.handle.createWritable();
    await writable.write(finalData as Uint8Array<ArrayBuffer>);
    await writable.close();
    await touchWorkspaceFile(record.id);
    const snapshot = new Blob([finalData as Uint8Array<ArrayBuffer>], {
      type: getWorkspaceContentType(record.type),
    });
    void captureWorkspaceVersion(record.id, snapshot, "saved").catch(
      () => undefined,
    );
    return {
      size: finalData.byteLength,
      detail: {
        localWorkspace: true,
        fileId: record.id,
        docxPreservation,
      },
    };
  };
}

export function getWorkspaceContentType(type: WorkspaceFileType) {
  if (type === "xlsx") {
    return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
  }
  if (type === "pptx") {
    return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
  }
  if (type === "pdf") return "application/pdf";
  return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
}

export async function listWorkspaceVersions(fileId: string) {
  const db = await getDB();
  const rows = await db.getAllFromIndex("versions", "by-file", fileId);
  return rows.sort(
    (left, right) =>
      right.createdAt - left.createdAt || right.id.localeCompare(left.id),
  );
}

export async function loadWorkspaceVersionData(id: string) {
  const db = await getDB();
  const stored = await db.get("versionData", id);
  if (!stored) return null;
  const metadata = await db.get("versions", id);
  if (metadata) {
    await db.put("versions", { ...metadata, accessedAt: Date.now() });
  }
  return stored.data;
}

export async function hashWorkspaceBlob(data: Blob) {
  if (globalThis.crypto?.subtle) {
    const digest = await globalThis.crypto.subtle.digest(
      "SHA-256",
      await data.arrayBuffer(),
    );
    return Array.from(new Uint8Array(digest), (byte) =>
      byte.toString(16).padStart(2, "0"),
    ).join("");
  }
  return `fnv-${hashText(`${data.size}:${await data.text()}`)}`;
}

export async function touchWorkspaceFile(id: string) {
  const db = await getDB();
  const record = await db.get("files", id);
  if (!record) return;
  await db.put("files", { ...record, updatedAt: Date.now() });
}

export async function updateWorkspaceFileRuleBinding(
  id: string,
  ruleSetId: string | undefined,
) {
  const db = await getDB();
  const record = await db.get("files", id);
  if (!record) return;
  await db.put("files", {
    ...record,
    ruleSetId,
    updatedAt: Date.now(),
  });
}

export async function removeWorkspaceFile(id: string) {
  const db = await getDB();
  const versions = await db.getAllFromIndex("versions", "by-file", id);
  const transaction = db.transaction(
    ["files", "versions", "versionData"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("files").delete(id),
    ...versions.map((version) =>
      transaction.objectStore("versions").delete(version.id),
    ),
    ...versions.map((version) =>
      transaction.objectStore("versionData").delete(version.id),
    ),
    transaction.done,
  ]);
}

export async function listWorkspaceTemplates() {
  const db = await getDB();
  const rows = await db.getAllFromIndex("templates", "by-created");
  const sorted = rows.sort((left, right) => right.createdAt - left.createdAt);
  const seen = new Set<string>();
  const deduped: WorkspaceTemplateRecord[] = [];
  for (const record of sorted) {
    if (seen.has(record.name)) {
      await db.delete("templates", record.id);
      continue;
    }
    seen.add(record.name);
    deduped.push(record);
  }
  const migrated: WorkspaceTemplateRecord[] = [];
  for (const record of deduped) {
    const normalized: WorkspaceTemplateRecord = {
      ...record,
      sourceType: record.sourceType || "custom",
      updatedAt: record.updatedAt || record.createdAt,
    };
    migrated.push((await ensureTemplateRuleSet(normalized)).template);
  }
  return migrated;
}

export async function addWorkspaceTemplate(
  handle: FileSystemFileHandle,
  options: {
    id?: string;
    name?: string;
    sourceType?: WorkspaceTemplateRecord["sourceType"];
    sourceRef?: string;
    contentSha256?: string;
    ruleProfileId?: string;
  } = {},
) {
  const db = await getDB();
  const existingRecords = await db.getAll("templates");
  for (const existing of existingRecords) {
    const sameSourceRef = Boolean(
      options.sourceRef &&
        existing.sourceRef &&
        options.sourceRef === existing.sourceRef,
    );
    if (sameSourceRef || (await isSameFileHandle(existing.handle, handle))) {
      const updated: WorkspaceTemplateRecord = {
        ...existing,
        name: options.name || existing.name,
        handle,
        sourceType: options.sourceType || existing.sourceType || "custom",
        sourceRef: options.sourceRef || existing.sourceRef,
        contentSha256: options.contentSha256 || existing.contentSha256,
        ruleProfileId:
          options.ruleProfileId || existing.ruleProfileId,
        updatedAt: Date.now(),
      };
      await db.put("templates", updated);
      return (await ensureTemplateRuleSet(updated)).template;
    }
  }
  const now = Date.now();
  const record: WorkspaceTemplateRecord = {
    id: options.id || createId(),
    name: options.name || handle.name,
    type: getWorkspaceType(handle.name),
    handle,
    sourceType: options.sourceType || "custom",
    sourceRef: options.sourceRef,
    contentSha256: options.contentSha256,
    ruleProfileId: options.ruleProfileId,
    createdAt: now,
    updatedAt: now,
  };
  await db.put("templates", record);
  return (await ensureTemplateRuleSet(record)).template;
}

export async function removeWorkspaceTemplate(id: string) {
  const db = await getDB();
  const ruleSet = await db.getFromIndex("ruleSets", "by-template", id);
  if (!ruleSet) {
    await db.delete("templates", id);
    return;
  }
  const rules = await db.getAllFromIndex(
    "templateRules",
    "by-rule-set",
    ruleSet.id,
  );
  const ruleIds = rules.map((rule) => rule.id);
  const [examples, runs, versions] = await Promise.all([
    Promise.all(
      ruleIds.map((ruleId) =>
        db.getAllFromIndex("ruleExamples", "by-rule", ruleId),
      ),
    ).then((groups) => groups.flat()),
    Promise.all(
      ruleIds.map((ruleId) =>
        db.getAllFromIndex("ruleRuns", "by-rule", ruleId),
      ),
    ).then((groups) => groups.flat()),
    Promise.all(
      ruleIds.map((ruleId) =>
        db.getAllFromIndex("ruleVersions", "by-rule", ruleId),
      ),
    ).then((groups) => groups.flat()),
  ]);
  const transaction = db.transaction(
    [
      "templates",
      "ruleSets",
      "templateRules",
      "ruleExamples",
      "ruleRuns",
      "ruleVersions",
    ],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templates").delete(id),
    transaction.objectStore("ruleSets").delete(ruleSet.id),
    ...rules.map((rule) =>
      transaction.objectStore("templateRules").delete(rule.id),
    ),
    ...examples.map((example) =>
      transaction.objectStore("ruleExamples").delete(example.id),
    ),
    ...runs.map((run) => transaction.objectStore("ruleRuns").delete(run.id)),
    ...versions.map((version) =>
      transaction.objectStore("ruleVersions").delete(version.id),
    ),
    transaction.done,
  ]);
}

export async function updateWorkspaceTemplateRule(
  id: string,
  ruleProfileId: string,
) {
  const db = await getDB();
  const record = await db.get("templates", id);
  if (!record) return;
  await db.put("templates", {
    ...record,
    ruleProfileId,
    updatedAt: Date.now(),
  });
}

export async function listTemplateRules(ruleSetId: string) {
  const db = await getDB();
  const rows = await db.getAllFromIndex(
    "templateRules",
    "by-rule-set",
    ruleSetId,
  );
  const normalized = await Promise.all(
    rows.map((rule, index) => normalizeStoredTemplateRule(rule, index)),
  );
  return normalized
    .filter((rule) => !rule.deletedAt)
    .sort(
    (left, right) =>
      left.sortOrder - right.sortOrder ||
      Number(right.enabled) - Number(left.enabled) ||
      left.createdAt - right.createdAt,
    );
}

export async function installCustomerGenericRulePack(ruleSetId: string) {
  const db = await getDB();
  const ruleSet = await db.get("ruleSets", ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const existing = await db.getAllFromIndex(
    "templateRules",
    "by-rule-set",
    ruleSetId,
  );
  const existingKeys = new Set(
    existing
      .filter(
        (rule) =>
          rule.provenance?.rulePackId === CUSTOMER_GENERIC_RULE_PACK_ID,
      )
      .map((rule) => rule.provenance?.rulePackKey)
      .filter((key): key is string => Boolean(key)),
  );
  const startOrder =
    existing.reduce(
      (maximum, rule) => Math.max(maximum, rule.sortOrder || 0),
      0,
    ) + 1;
  const rules = await Promise.all(
    buildCustomerGenericRules({
      templateId: ruleSet.templateId,
      ruleSetId,
      startOrder,
    })
      .filter(
        (rule) =>
          !existingKeys.has(rule.provenance.rulePackKey || ""),
      )
      .map(async (rule) => ({
        ...rule,
        currentHash: await templateRuleContentHash(rule),
      })),
  );
  if (!rules.length) {
    return {
      ruleSet,
      rules: [],
      installedCount: 0,
    };
  }
  const now = Date.now();
  const nextRuleSet: TemplateRuleSet = {
    ...ruleSet,
    version: ruleSet.version + 1,
    updatedAt: now,
  };
  const transaction = db.transaction(
    ["templateRules", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    ...rules.map((rule) =>
      transaction.objectStore("templateRules").put(rule),
    ),
    transaction.objectStore("ruleSets").put(nextRuleSet),
    transaction.done,
  ]);
  return {
    ruleSet: nextRuleSet,
    rules,
    installedCount: rules.length,
  };
}

export async function listAllTemplateRules() {
  const db = await getDB();
  const rows = await db.getAll("templateRules");
  const normalized = await Promise.all(
    rows.map((rule, index) => normalizeStoredTemplateRule(rule, index)),
  );
  return normalized
    .filter((rule) => !rule.deletedAt)
    .sort(
      (left, right) =>
        right.updatedAt - left.updatedAt ||
        left.sortOrder - right.sortOrder,
    );
}

export async function listTemplateRuleSets() {
  const db = await getDB();
  const rows = await db.getAll("ruleSets");
  return rows.sort((left, right) => right.updatedAt - left.updatedAt);
}

export async function getWorkspaceTemplateBySourceRef(sourceRef: string) {
  const db = await getDB();
  const templates = await db.getAll("templates");
  return templates.find((template) => template.sourceRef === sourceRef) || null;
}

export async function listTemplateRuleVersions(ruleId: string) {
  const db = await getDB();
  const rows = await db.getAllFromIndex(
    "ruleVersions",
    "by-rule",
    ruleId,
  );
  return rows.sort(
    (left, right) =>
      right.createdAt - left.createdAt || right.version - left.version,
  );
}

export async function listTemplateRuleRunsForTemplate(templateId: string) {
  const db = await getDB();
  const rows = await db.getAll("ruleRuns");
  return rows
    .filter((run) => run.templateId === templateId)
    .sort((left, right) => right.completedAt - left.completedAt);
}

export async function templateRuleContentHash(
  rule: Pick<
    TemplateRule,
    | "name"
    | "description"
    | "source"
    | "evaluator"
    | "scope"
    | "selector"
    | "assertions"
    | "severity"
    | "category"
    | "provenance"
  >,
) {
  return hashWorkspaceBlob(
    new Blob([
      stableJson({
        name: rule.name,
        description: rule.description,
        source: rule.source,
        evaluator: rule.evaluator,
        scope: rule.scope,
        selector: rule.selector,
        assertions: rule.assertions,
        severity: rule.severity,
        category: rule.category,
        provenance: rule.provenance,
      }),
    ]),
  );
}

export function inferTemplateRuleCategory(
  rule: Pick<TemplateRule, "selector" | "assertions">,
): TemplateRuleCategory {
  const kinds = new Set(rule.assertions.map((assertion) => assertion.kind));
  if (kinds.has("semantic") || kinds.has("owner_deadline_required")) {
    return "semantic";
  }
  if (
    kinds.has("page_setup") ||
    rule.selector.scopeKind === "section"
  ) {
    return "page";
  }
  if (
    kinds.has("required_columns") ||
    rule.selector.scopeKind === "table" ||
    rule.selector.scopeKind === "table_row" ||
    rule.selector.scopeKind === "table_cell"
  ) {
    return "table";
  }
  if (
    rule.selector.scopeKind === "content_control" ||
    rule.selector.scopeKind === "header_footer"
  ) {
    return "structure";
  }
  if (
    kinds.has("font") ||
    kinds.has("line_spacing") ||
    kinds.has("max_chars")
  ) {
    return "format";
  }
  if (kinds.has("required_sections")) return "structure";
  return "content";
}

async function normalizeStoredTemplateRule(
  stored: TemplateRule,
  fallbackOrder: number,
): Promise<TemplateRule> {
  const rule: TemplateRule = {
    ...stored,
    sortOrder: Number.isFinite(stored.sortOrder)
      ? stored.sortOrder
      : fallbackOrder + 1,
    category: stored.category || inferTemplateRuleCategory(stored),
    currentHash: stored.currentHash || "",
    latestPassedRunId: stored.latestPassedRunId || null,
    deletedAt: stored.deletedAt || null,
  };
  if (!rule.currentHash) {
    rule.currentHash = await templateRuleContentHash(rule);
  }
  return rule;
}

function templateRuleContentChanged(
  previous: TemplateRule,
  next: TemplateRule,
) {
  return (
    previous.currentHash !== next.currentHash ||
    stableJson({
      name: previous.name,
      description: previous.description,
      source: previous.source,
      evaluator: previous.evaluator,
      scope: previous.scope,
      selector: previous.selector,
      assertions: previous.assertions,
      severity: previous.severity,
      category: previous.category,
      provenance: previous.provenance,
    }) !==
      stableJson({
        name: next.name,
        description: next.description,
        source: next.source,
        evaluator: next.evaluator,
        scope: next.scope,
        selector: next.selector,
        assertions: next.assertions,
        severity: next.severity,
        category: next.category,
        provenance: next.provenance,
      })
  );
}

function stableJson(value: unknown): string {
  if (value === null || typeof value !== "object") {
    return JSON.stringify(value);
  }
  if (Array.isArray(value)) {
    return `[${value.map((item) => stableJson(item)).join(",")}]`;
  }
  const record = value as Record<string, unknown>;
  return `{${Object.keys(record)
    .filter((key) => record[key] !== undefined)
    .sort()
    .map((key) => `${JSON.stringify(key)}:${stableJson(record[key])}`)
    .join(",")}}`;
}

export async function saveTemplateRule(
  rule: Omit<TemplateRule, "createdAt" | "updatedAt"> & {
    createdAt?: number;
    updatedAt?: number;
  },
) {
  const db = await getDB();
  const now = Date.now();
  const previous = (await db.get("templateRules", rule.id))
    ? await normalizeStoredTemplateRule(
        (await db.get("templateRules", rule.id))!,
        0,
      )
    : null;
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const category = rule.category || inferTemplateRuleCategory(rule);
  const incoming: TemplateRule = {
    ...rule,
    sortOrder: Number.isFinite(rule.sortOrder)
      ? rule.sortOrder
      : previous?.sortOrder ??
        (await db.getAllFromIndex(
          "templateRules",
          "by-rule-set",
          rule.ruleSetId,
        )).length +
          1,
    category,
    currentHash: "",
    latestPassedRunId: rule.latestPassedRunId || null,
    deletedAt: rule.deletedAt || null,
    createdAt: rule.createdAt || now,
    updatedAt: now,
  };
  incoming.currentHash = await templateRuleContentHash(incoming);
  const contentChanged = Boolean(
    previous && templateRuleContentChanged(previous, incoming),
  );
  const record: TemplateRule = contentChanged
    ? {
        ...incoming,
        enabled: false,
        latestPassedRunId: null,
        verification: {
          status: "unverified",
          positivePassed: 0,
          positiveTotal: 0,
          negativeMatched: 0,
          negativeTotal: 0,
          message: "规则内容已修改，历史测试凭证已失效；请重新运行正反例",
          verifiedAt: null,
        },
        version: (previous?.version || incoming.version || 1) + 1,
      }
    : {
        ...incoming,
        verification: previous?.verification || incoming.verification,
        enabled: incoming.enabled,
        latestPassedRunId:
          previous?.latestPassedRunId || incoming.latestPassedRunId,
        version: previous?.version || incoming.version || 1,
      };
  if (record.enabled) {
    if (record.verification.status !== "passed") {
      throw new Error("只有通过全部正例和错例测试的规则才能启用");
    }
    const examples = (
      await db.getAllFromIndex("ruleExamples", "by-rule", rule.id)
    ).sort(
      (left, right) =>
        (left.ordinal ?? Number.MAX_SAFE_INTEGER) -
          (right.ordinal ?? Number.MAX_SAFE_INTEGER) ||
        left.createdAt - right.createdAt ||
        left.id.localeCompare(right.id),
    );
    const runs = (
      await db.getAllFromIndex("ruleRuns", "by-rule", rule.id)
    ).sort((left, right) => right.completedAt - left.completedAt);
    const latestRun = runs[0];
    if (!latestRun || latestRun.status !== "passed") {
      throw new Error("规则没有可验证的最新通过测试记录，不能启用");
    }
    record.latestPassedRunId = latestRun.id;
    const template = await db.get("templates", record.templateId);
    if (!template) {
      throw new Error("模板不存在，无法核对规则测试时的文件版本");
    }
    const currentTemplateSha256 = await hashWorkspaceBlob(
      await template.handle.getFile(),
    );
    if (
      !latestRun.templateFileSha256 ||
      latestRun.templateFileSha256 !== currentTemplateSha256
    ) {
      throw new Error("模板文件已经变化，请重新测试正反例后再启用");
    }
    const examplesByExampleId = new Map(
      examples.map((example, index) => [`E${index + 1}`, example]),
    );
    const results = latestRun.results.map((result) => {
      const example = examplesByExampleId.get(result.exampleId);
      if (!example) throw new Error("规则测试记录包含未知示例");
      return {
        ...result,
        label: example.label,
        sourceName: example.note,
      };
    });
    const expectedProofHash = await templateRuleEvaluationProofHash({
      rule: record,
      examples,
      results,
      candidateKeys: latestRun.candidateKeys,
      templateFileSha256: latestRun.templateFileSha256,
      proofVersion: latestRun.proofVersion || "v2",
      instruction: latestRun.instruction || record.description,
      userConfirmedAt: latestRun.userConfirmedAt ?? null,
    });
    if (
      !latestRun.proofHash ||
      latestRun.proofHash !== expectedProofHash ||
      !summarizeTemplateRuleRun({ rule: record, examples, results }).passed
    ) {
      throw new Error("最新测试凭证与当前规则或示例不一致，不能启用");
    }
  }
  const previousExamples = previous
    ? await db.getAllFromIndex("ruleExamples", "by-rule", previous.id)
    : [];
  const previousRun = previous?.latestPassedRunId
    ? await db.get("ruleRuns", previous.latestPassedRunId)
    : null;
  const versionRecord: TemplateRuleVersion | null =
    previous && contentChanged
      ? {
          id: createId(),
          ruleId: previous.id,
          ruleSetId: previous.ruleSetId,
          templateId: previous.templateId,
          version: previous.version,
          snapshot: previous,
          exampleIds: previousExamples.map((example) => example.id),
          proofHash: previousRun?.proofHash || null,
          createdAt: now,
          changeReason: "edit",
        }
      : null;
  const transaction = db.transaction(
    ["templateRules", "ruleSets", "ruleVersions"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templateRules").put(record),
    ...(versionRecord
      ? [transaction.objectStore("ruleVersions").put(versionRecord)]
      : []),
    transaction.objectStore("ruleSets").put({
      ...ruleSet,
      version: ruleSet.version + 1,
      updatedAt: now,
      status: ruleSet.status === "stale" ? "stale" : "active",
    }),
    transaction.done,
  ]);
  return record;
}

export async function saveTestedTemplateRuleWithExamples(
  rule: Omit<TemplateRule, "createdAt" | "updatedAt"> & {
    createdAt?: number;
    updatedAt?: number;
  },
  examples: Array<
    Omit<TemplateRuleExample, "id" | "createdAt"> & {
      id?: string;
      createdAt?: number;
    }
  >,
  testRun: TemplateRuleRun,
) {
  if (testRun.status !== "passed") {
    throw new Error("真实命中测试尚未通过，不能创建规则");
  }
  if (testRun.proofVersion !== "v3" || !testRun.userConfirmedAt) {
    throw new Error("缺少用户确认后的 v3 测试凭证，不能创建规则");
  }
  if (
    !examples.some((example) => example.label === "positive") ||
    !examples.some((example) => example.label === "negative")
  ) {
    throw new Error("创建规则至少需要一个正例和一个错例");
  }
  if (!testRun.candidateKeys?.length) {
    throw new Error("创建规则至少需要一个经过用户确认的命中候选");
  }
  if (
    testRun.candidateKeys.some(
      (key) => !key.startsWith(`${rule.selector.scopeKind}:`),
    )
  ) {
    throw new Error("规则测试候选与当前选择器类型不一致");
  }
  const db = await getDB();
  const now = Date.now();
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const template = await db.get("templates", rule.templateId);
  if (!template) throw new Error("模板不存在，无法核对测试时的文件版本");
  const currentTemplateSha256 = await hashWorkspaceBlob(
    await template.handle.getFile(),
  );
  if (
    !testRun.templateFileSha256 ||
    testRun.templateFileSha256 !== currentTemplateSha256
  ) {
    throw new Error("模板文件在测试后已经变化，请重新测试正反例");
  }
  const record: TemplateRule = {
    ...rule,
    sortOrder: Number.isFinite(rule.sortOrder) ? rule.sortOrder : 1,
    category: rule.category || inferTemplateRuleCategory(rule),
    currentHash: "",
    latestPassedRunId: null,
    deletedAt: null,
    createdAt: rule.createdAt || now,
    updatedAt: now,
  };
  record.currentHash = await templateRuleContentHash(record);
  const exampleRecords: TemplateRuleExample[] = examples.map((example, index) => ({
    ...example,
    ruleId: record.id,
    id: example.id || createId(),
    ordinal: example.ordinal ?? index + 1,
    createdAt: example.createdAt || now,
  }));
  const expectedExamples = new Map(
    exampleRecords.map((example, index) => [`E${index + 1}`, example]),
  );
  if (
    testRun.results.length !== exampleRecords.length ||
    new Set(testRun.results.map((result) => result.exampleId)).size !==
      testRun.results.length
  ) {
    throw new Error("规则测试证据与待创建示例集合不一致");
  }
  const results: TemplateRuleExampleResult[] = testRun.results.map((result) => {
    const example = expectedExamples.get(result.exampleId);
    if (!example) throw new Error("规则测试证据包含未知示例");
    return {
      ...result,
      label: example.label,
      sourceName: example.note,
    };
  });
  const expectedProofHash = await templateRuleEvaluationProofHash({
    rule: record,
    examples: exampleRecords,
    results,
    candidateKeys: testRun.candidateKeys,
    templateFileSha256: testRun.templateFileSha256,
    proofVersion: testRun.proofVersion,
    instruction: testRun.instruction || record.description,
    userConfirmedAt: testRun.userConfirmedAt,
  });
  if (!testRun.proofHash || testRun.proofHash !== expectedProofHash) {
    throw new Error("规则测试凭证与当前条件、示例或候选集合不一致");
  }
  const summary = summarizeTemplateRuleRun({
    rule: record,
    examples: exampleRecords,
    results,
  });
  if (!summary.passed) {
    throw new Error(summary.message);
  }
  const resultsByExampleId = new Map(
    results.map((result) => [result.exampleId, result]),
  );
  const completedExamples = exampleRecords.map((example, index) => {
    const result = resultsByExampleId.get(`E${index + 1}`);
    const locatedAnchor =
      result?.structureLocation?.status === "found"
        ? result.structureLocation.anchor
        : null;
    return {
      ...example,
      locatedText: locatedAnchor?.text || result?.matchedText || example.locatedText,
      locatedAt: now,
      regionSelector: locatedAnchor?.selector || example.regionSelector,
      structureAnchor: locatedAnchor || example.structureAnchor || null,
      structureLocation:
        result?.structureLocation ||
        example.structureLocation ||
        null,
    } satisfies TemplateRuleExample;
  });
  const runId = `rule-run-${crypto.randomUUID()}`;
  const runRecord: TemplateRuleRun = {
    ...testRun,
    id: runId,
    ruleId: record.id,
    ruleSetId: record.ruleSetId,
    templateId: record.templateId,
    status: "passed",
    positivePassed: summary.positivePassed,
    positiveTotal: summary.positiveTotal,
    negativeMatched: summary.negativeMatched,
    negativeTotal: summary.negativeTotal,
    results,
    startedAt: testRun.startedAt,
    completedAt: testRun.completedAt || now,
    message: summary.message,
    proofHash: expectedProofHash,
    proofVersion: "v3",
    instruction: testRun.instruction || record.description,
    userConfirmedAt: testRun.userConfirmedAt,
    candidateKeys: [...(testRun.candidateKeys || [])].sort(),
  };
  const verifiedRule: TemplateRule = {
    ...record,
    currentHash: await templateRuleContentHash(record),
    latestPassedRunId: runId,
    verification: {
      status: "passed",
      positivePassed: summary.positivePassed,
      positiveTotal: summary.positiveTotal,
      negativeMatched: summary.negativeMatched,
      negativeTotal: summary.negativeTotal,
      message: summary.message,
      verifiedAt: runRecord.completedAt,
    },
    updatedAt: now,
  };
  const transaction = db.transaction(
    ["templateRules", "ruleExamples", "ruleRuns", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templateRules").put(verifiedRule),
    ...completedExamples.map((example) =>
      transaction.objectStore("ruleExamples").put(example),
    ),
    transaction.objectStore("ruleRuns").put(runRecord),
    transaction.objectStore("ruleSets").put({
      ...ruleSet,
      version: ruleSet.version + 1,
      updatedAt: now,
      status: "active",
    }),
    transaction.done,
  ]);
  return {
    rule: verifiedRule,
    examples: completedExamples,
    run: runRecord,
  };
}

export async function removeTemplateRule(ruleId: string) {
  const db = await getDB();
  const rule = await db.get("templateRules", ruleId);
  if (!rule) return;
  const examples = await db.getAllFromIndex("ruleExamples", "by-rule", ruleId);
  const runs = await db.getAllFromIndex("ruleRuns", "by-rule", ruleId);
  const versions = await db.getAllFromIndex(
    "ruleVersions",
    "by-rule",
    ruleId,
  );
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  const transaction = db.transaction(
    [
      "templateRules",
      "ruleExamples",
      "ruleRuns",
      "ruleVersions",
      "ruleSets",
    ],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templateRules").delete(ruleId),
    ...examples.map((example) =>
      transaction.objectStore("ruleExamples").delete(example.id),
    ),
    ...runs.map((run) => transaction.objectStore("ruleRuns").delete(run.id)),
    ...versions.map((version) =>
      transaction.objectStore("ruleVersions").delete(version.id),
    ),
    ...(ruleSet
      ? [
          transaction.objectStore("ruleSets").put({
            ...ruleSet,
            version: ruleSet.version + 1,
            updatedAt: Date.now(),
          }),
        ]
      : []),
    transaction.done,
  ]);
}

export async function getTemplateRuleImpact(ruleId: string) {
  const db = await getDB();
  const [rule, examples, runs, versions] = await Promise.all([
    db.get("templateRules", ruleId),
    db.getAllFromIndex("ruleExamples", "by-rule", ruleId),
    db.getAllFromIndex("ruleRuns", "by-rule", ruleId),
    db.getAllFromIndex("ruleVersions", "by-rule", ruleId),
  ]);
  return {
    enabled: Boolean(rule?.enabled),
    exampleCount: examples.length,
    runCount: runs.length,
    versionCount: versions.length,
  };
}

export async function copyTemplateRuleToRuleSet(
  ruleId: string,
  targetRuleSetId: string,
  includeExamples = true,
) {
  const db = await getDB();
  const source = await db.get("templateRules", ruleId);
  if (!source) throw new Error("要复制的规则不存在");
  const targetRuleSet = await db.get("ruleSets", targetRuleSetId);
  if (!targetRuleSet) throw new Error("目标规则集不存在");
  const targetRules = await db.getAllFromIndex(
    "templateRules",
    "by-rule-set",
    targetRuleSetId,
  );
  const sourceExamples = includeExamples
    ? await db.getAllFromIndex("ruleExamples", "by-rule", ruleId)
    : [];
  const now = Date.now();
  const nextRule: TemplateRule = {
    ...source,
    id: createId(),
    ruleSetId: targetRuleSet.id,
    templateId: targetRuleSet.templateId,
    sortOrder:
      targetRules.reduce(
        (max, rule) => Math.max(max, rule.sortOrder || 0),
        0,
      ) + 1,
    category: source.category || inferTemplateRuleCategory(source),
    name: `${source.name}（副本）`,
    enabled: false,
    verification: {
      status: "unverified",
      positivePassed: 0,
      positiveTotal: 0,
      negativeMatched: 0,
      negativeTotal: 0,
      message: "规则副本尚未完成正反例测试",
      verifiedAt: null,
    },
    provenance: {
      ...source.provenance,
      sourceRuleId: source.id,
      templateFingerprint:
        targetRuleSet.templateFingerprint || source.provenance.templateFingerprint,
    },
    currentHash: "",
    latestPassedRunId: null,
    deletedAt: null,
    version: 1,
    createdAt: now,
    updatedAt: now,
  };
  nextRule.currentHash = await templateRuleContentHash(nextRule);
  const examples: TemplateRuleExample[] = sourceExamples.map(
    (example, index) => ({
      ...example,
      id: createId(),
      ruleId: nextRule.id,
      ordinal: index + 1,
      createdAt: now,
      locatedAt: undefined,
      structureLocation: null,
    }),
  );
  const transaction = db.transaction(
    ["templateRules", "ruleExamples", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templateRules").put(nextRule),
    ...examples.map((example) =>
      transaction.objectStore("ruleExamples").put(example),
    ),
    transaction.objectStore("ruleSets").put({
      ...targetRuleSet,
      version: targetRuleSet.version + 1,
      updatedAt: now,
    }),
    transaction.done,
  ]);
  return { rule: nextRule, examples };
}

export async function bulkDisableTemplateRules(ruleIds: string[]) {
  const uniqueIds = [...new Set(ruleIds)];
  if (!uniqueIds.length) return 0;
  const db = await getDB();
  const rules = (
    await Promise.all(uniqueIds.map((ruleId) => db.get("templateRules", ruleId)))
  ).filter((rule): rule is TemplateRule => Boolean(rule));
  if (!rules.length) return 0;
  const now = Date.now();
  const ruleSetIds = [...new Set(rules.map((rule) => rule.ruleSetId))];
  const ruleSets = (
    await Promise.all(ruleSetIds.map((ruleSetId) => db.get("ruleSets", ruleSetId)))
  ).filter((ruleSet): ruleSet is TemplateRuleSet => Boolean(ruleSet));
  const transaction = db.transaction(
    ["templateRules", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    ...rules.map((rule) =>
      transaction.objectStore("templateRules").put({
        ...rule,
        enabled: false,
        updatedAt: now,
      }),
    ),
    ...ruleSets.map((ruleSet) =>
      transaction.objectStore("ruleSets").put({
        ...ruleSet,
        version: ruleSet.version + 1,
        updatedAt: now,
      }),
    ),
    transaction.done,
  ]);
  return rules.length;
}

export async function listTemplateRuleExamples(ruleId: string) {
  const db = await getDB();
  const rows = await db.getAllFromIndex("ruleExamples", "by-rule", ruleId);
  return rows.sort(
    (left, right) =>
      (left.ordinal ?? Number.MAX_SAFE_INTEGER) -
        (right.ordinal ?? Number.MAX_SAFE_INTEGER) ||
      left.createdAt - right.createdAt ||
      left.id.localeCompare(right.id),
  );
}

export async function saveTemplateRuleExamplesForVerification(
  ruleId: string,
  examples: TemplateRuleExample[],
) {
  const db = await getDB();
  const rule = await db.get("templateRules", ruleId);
  if (!rule) throw new Error("规则不存在");
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const existing = await db.getAllFromIndex(
    "ruleExamples",
    "by-rule",
    ruleId,
  );
  const now = Date.now();
  const records = examples.map(
    (example, index): TemplateRuleExample => ({
      ...example,
      ruleId,
      ordinal: index + 1,
      createdAt: example.createdAt || now,
    }),
  );
  const transaction = db.transaction(
    ["ruleExamples", "templateRules", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    ...existing.map((example) =>
      transaction.objectStore("ruleExamples").delete(example.id),
    ),
    ...records.map((example) =>
      transaction.objectStore("ruleExamples").put(example),
    ),
    transaction.objectStore("templateRules").put({
      ...rule,
      enabled: false,
      latestPassedRunId: null,
      verification: {
        status: "unverified",
        positivePassed: 0,
        positiveTotal: records.filter(
          (example) => example.label === "positive",
        ).length,
        negativeMatched: 0,
        negativeTotal: records.filter(
          (example) => example.label === "negative",
        ).length,
        message: "规则包验证示例已更新，等待执行",
        verifiedAt: null,
      },
      updatedAt: now,
    } satisfies TemplateRule),
    transaction.objectStore("ruleSets").put({
      ...ruleSet,
      version: ruleSet.version + 1,
      updatedAt: now,
    }),
    transaction.done,
  ]);
  return records;
}

export async function confirmTemplateRuleExampleStructure(
  exampleId: string,
  anchor: TemplateRuleStructureAnchor,
) {
  const db = await getDB();
  const example = await db.get("ruleExamples", exampleId);
  if (!example) throw new Error("示例不存在");
  const rule = await db.get("templateRules", example.ruleId);
  if (!rule) throw new Error("规则不存在");
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const now = Date.now();
  const location: TemplateRuleStructureLocation = {
    status: "found",
    candidateCount: 1,
    message: `用户确认${anchor.label}`,
    anchor,
  };
  const transaction = db.transaction(
    ["ruleExamples", "templateRules", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("ruleExamples").put({
      ...example,
      regionSelector: anchor.selector,
      structureAnchor: anchor,
      structureLocation: location,
    } satisfies TemplateRuleExample),
    transaction.objectStore("templateRules").put({
      ...rule,
      enabled: false,
      latestPassedRunId: null,
      verification: {
        ...rule.verification,
        status: "stale",
        message: "结构锚点已人工确认，等待重新运行独立回归",
        verifiedAt: null,
      },
      updatedAt: now,
    } satisfies TemplateRule),
    transaction.objectStore("ruleSets").put({
      ...ruleSet,
      version: ruleSet.version + 1,
      updatedAt: now,
    }),
    transaction.done,
  ]);
  return {
    example: {
      ...example,
      regionSelector: anchor.selector,
      structureAnchor: anchor,
      structureLocation: location,
    } satisfies TemplateRuleExample,
    location,
  };
}

export async function reanchorTemplateRule(
  ruleId: string,
  anchor: TemplateRuleStructureAnchor,
) {
  const db = await getDB();
  const rule = await db.get("templateRules", ruleId);
  if (!rule) throw new Error("规则不存在");
  if (!["stale", "failed"].includes(rule.verification.status)) {
    throw new Error("只有失效或回归失败的规则才能重新定位");
  }
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const now = Date.now();
  const nextRule: TemplateRule = {
    ...rule,
    selector: anchor.selector,
    enabled: false,
    latestPassedRunId: null,
    verification: {
      status: "stale",
      positivePassed: 0,
      positiveTotal: 0,
      negativeMatched: 0,
      negativeTotal: 0,
      message: `已由用户确认新锚点“${anchor.label}”，等待重新运行正反例回归`,
      verifiedAt: null,
    },
    provenance: {
      ...rule.provenance,
      templateFingerprint: anchor.textHash,
    },
    updatedAt: now,
  };
  const nextRuleSet: TemplateRuleSet = {
    ...ruleSet,
    status: "stale",
    version: ruleSet.version + 1,
    updatedAt: now,
  };
  const transaction = db.transaction(
    ["templateRules", "ruleSets"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templateRules").put(nextRule),
    transaction.objectStore("ruleSets").put(nextRuleSet),
    transaction.done,
  ]);
  return { rule: nextRule, ruleSet: nextRuleSet };
}

export async function listTemplateRuleRuns(ruleId: string) {
  const db = await getDB();
  const rows = await db.getAllFromIndex("ruleRuns", "by-rule", ruleId);
  return rows.sort((left, right) => right.completedAt - left.completedAt);
}

export async function saveTemplateRuleRun(run: TemplateRuleRun) {
  const db = await getDB();
  const rule = await db.get("templateRules", run.ruleId);
  if (!rule) throw new Error("规则不存在");
  const ruleSet = await db.get("ruleSets", rule.ruleSetId);
  if (!ruleSet) throw new Error("规则集不存在");
  const template = await db.get("templates", rule.templateId);
  if (!template) throw new Error("模板不存在，无法核对回归文件版本");
  const currentTemplateSha256 = await hashWorkspaceBlob(
    await template.handle.getFile(),
  );
  if (
    !run.templateFileSha256 ||
    run.templateFileSha256 !== currentTemplateSha256
  ) {
    throw new Error("模板文件在回归后已经变化，请重新运行正反例");
  }
  const storedExamples = (
    await db.getAllFromIndex("ruleExamples", "by-rule", run.ruleId)
  ).sort(
    (left, right) =>
      (left.ordinal ?? Number.MAX_SAFE_INTEGER) -
        (right.ordinal ?? Number.MAX_SAFE_INTEGER) ||
      left.createdAt - right.createdAt ||
      left.id.localeCompare(right.id),
  );
  const positiveTotal = storedExamples.filter(
    (example) => example.label === "positive",
  ).length;
  const negativeTotal = storedExamples.filter(
    (example) => example.label === "negative",
  ).length;
  if (!positiveTotal || !negativeTotal) {
    throw new Error("独立回归至少需要一个正例和一个错例");
  }
  const expectedExamples = new Map(
    storedExamples.map((example, index) => [`E${index + 1}`, example]),
  );
  const uniqueExamples = new Set(run.results.map((result) => result.exampleId));
  if (
    uniqueExamples.size !== run.results.length ||
    uniqueExamples.size !== expectedExamples.size ||
    [...uniqueExamples].some((exampleId) => !expectedExamples.has(exampleId))
  ) {
    throw new Error("规则回归结果与已保存的示例集合不一致");
  }
  const results: TemplateRuleExampleResult[] = run.results.map((result) => {
    const example = expectedExamples.get(result.exampleId);
    if (!example) throw new Error("规则回归结果包含未知示例");
    return {
      ...result,
      label: example.label,
      sourceName: example.note,
    };
  });
  const expectedProofHash = await templateRuleEvaluationProofHash({
    rule,
    examples: storedExamples,
    results,
    candidateKeys: run.candidateKeys,
    templateFileSha256: run.templateFileSha256,
    proofVersion: "v3",
    instruction: run.instruction || rule.description,
    userConfirmedAt: run.userConfirmedAt ?? null,
  });
  if (!run.proofHash || run.proofHash !== expectedProofHash) {
    throw new Error("规则回归凭证与当前规则或示例集合不一致");
  }
  const summary = summarizeTemplateRuleRun({
    rule,
    examples: storedExamples,
    results,
  });
  const {
    passed,
    status,
    positivePassed,
    negativeMatched,
    message,
  } = summary;
  const now = Date.now();
  const record: TemplateRuleRun = {
    ...run,
    results,
    status,
    positivePassed,
    positiveTotal,
    negativeMatched,
    negativeTotal,
    message,
    completedAt: run.completedAt || now,
    proofHash: expectedProofHash,
    proofVersion: "v3",
    instruction: run.instruction || rule.description,
    userConfirmedAt: run.userConfirmedAt ?? null,
  };
  const currentHash = await templateRuleContentHash(rule);
  const transaction = db.transaction(
    ["ruleRuns", "templateRules", "ruleSets", "ruleExamples"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("ruleRuns").put(record),
    transaction.objectStore("templateRules").put({
      ...rule,
      currentHash,
      latestPassedRunId: passed ? record.id : null,
      enabled: passed ? rule.enabled : false,
      verification: {
        status:
          passed
            ? "passed"
            : summary.status === "uncertain"
              ? "stale"
              : "failed",
        positivePassed,
        positiveTotal,
        negativeMatched,
        negativeTotal,
        message: record.message,
        verifiedAt: passed ? record.completedAt : null,
      },
      updatedAt: now,
    } satisfies TemplateRule),
    transaction.objectStore("ruleSets").put({
      ...ruleSet,
      version: ruleSet.version + 1,
      updatedAt: now,
      status: ruleSet.status === "stale" ? "stale" : "active",
    }),
    ...results.map((result) => {
      const example = expectedExamples.get(result.exampleId);
      if (!example) throw new Error("规则回归结果包含未知示例");
      const locatedAnchor =
        result.structureLocation?.status === "found"
          ? result.structureLocation.anchor
          : null;
      return transaction.objectStore("ruleExamples").put({
        ...example,
        locatedText: locatedAnchor?.text || result.matchedText,
        locatedAt: now,
        regionSelector: locatedAnchor?.selector || example.regionSelector,
        structureAnchor: locatedAnchor || null,
        structureLocation:
          result.structureLocation || example.structureLocation || null,
      } satisfies TemplateRuleExample);
    }),
    transaction.done,
  ]);
  return record;
}

export function createLegacyTemplateRuleSetData(
  template: WorkspaceTemplateRecord,
  profile: RuleProfile | null,
) {
  const now = Date.now();
  const effectiveProfile = profile || createRuleDraft(`${template.name} 检查标准`);
  const ruleSetId = `ruleset-${hashText(`${template.id}:${effectiveProfile.id}`)}`;
  const ruleSet: TemplateRuleSet = {
    id: ruleSetId,
    templateId: template.id,
    name: `${template.name} 规则集`,
    version: 1,
    templateFingerprint: null,
    status: "draft",
    createdAt: now,
    updatedAt: now,
  };
  let ruleOrder = 0;
  const makeRule = (
    key: string,
    name: string,
    description: string,
    source: TemplateRuleSource,
    evaluator: TemplateRuleEvaluator,
    scope: TemplateRuleScope,
    selector: TemplateRuleSelector,
    assertions: TemplateRuleAssertion[],
    severity: TemplateRule["severity"],
  ): TemplateRule => {
    ruleOrder += 1;
    const rule: TemplateRule = {
      id: `rule-${hashText(`${ruleSetId}:${key}`)}`,
      ruleSetId,
      templateId: template.id,
      sortOrder: ruleOrder,
      category: "content",
      name,
      description,
      source,
      evaluator,
      scope,
      selector,
      assertions,
      severity,
      enabled: false,
      verification: {
        status: "unverified",
        positivePassed: 0,
        positiveTotal: 0,
        negativeMatched: 0,
        negativeTotal: 0,
        message: "等待示例或模板试跑",
        verifiedAt: null,
      },
      provenance: {
        sourceRuleId: effectiveProfile.id,
        templateFingerprint: ruleSet.templateFingerprint || undefined,
      },
      currentHash: "",
      latestPassedRunId: null,
      deletedAt: null,
      version: 1,
      createdAt: now,
      updatedAt: now,
    };
    rule.category = inferTemplateRuleCategory(rule);
    return rule;
  };
  const sectionRules = effectiveProfile.rules.sectionRules.length
    ? effectiveProfile.rules.sectionRules
    : [
        {
          pageWidthCm: effectiveProfile.rules.pageWidthCm,
          pageHeightCm: effectiveProfile.rules.pageHeightCm,
          pageOrientation: effectiveProfile.rules.pageOrientation,
          pageColumns: effectiveProfile.rules.pageColumns,
          marginTopCm: effectiveProfile.rules.marginTopCm,
          marginBottomCm: effectiveProfile.rules.marginBottomCm,
          marginLeftCm: effectiveProfile.rules.marginLeftCm,
          marginRightCm: effectiveProfile.rules.marginRightCm,
          headerDistanceCm: effectiveProfile.rules.headerDistanceCm,
          footerDistanceCm: effectiveProfile.rules.footerDistanceCm,
        },
      ];
  const rules: TemplateRule[] = sectionRules.map((section, index) =>
    makeRule(
      `page-${index + 1}`,
      `第 ${index + 1} 节页面版式`,
      "检查页面尺寸、方向、分栏、边距和页眉页脚距离。",
      "manual",
      "deterministic",
      "section",
      { scopeKind: "section", sectionIndex: index },
      [
        {
          kind: "page_setup",
          widthCm: section.pageWidthCm,
          heightCm: section.pageHeightCm,
          orientation: section.pageOrientation,
          columns: section.pageColumns,
          marginTopCm: section.marginTopCm,
          marginBottomCm: section.marginBottomCm,
          marginLeftCm: section.marginLeftCm,
          marginRightCm: section.marginRightCm,
          headerDistanceCm: section.headerDistanceCm,
          footerDistanceCm: section.footerDistanceCm,
        },
      ],
      "error",
    ),
  );
  rules.push(
    makeRule(
      "heading-style",
      "标题样式",
      "检查标题样式、字体和字号。",
      "manual",
      "deterministic",
      "similar_regions",
      {
        scopeKind: "paragraph",
        styleNames: ["Heading1", "Heading 1", "Title", "标题 1"],
      },
      [
        {
          kind: "font",
          fontFamily: effectiveProfile.rules.titleFont,
          sizePt: effectiveProfile.rules.titleSizePt,
        },
      ],
      "warning",
    ),
    makeRule(
      "body-style",
      "正文样式",
      "检查正文段落字体、字号、行距和单段长度。",
      "manual",
      "deterministic",
      "similar_regions",
      {
        scopeKind: "paragraph",
        styleNames: ["Normal", "Body Text", "正文"],
      },
      [
        {
          kind: "font",
          fontFamily: effectiveProfile.rules.bodyFont,
          sizePt: effectiveProfile.rules.bodySizePt,
        },
        {
          kind: "line_spacing",
          value: effectiveProfile.rules.lineSpacing,
        },
        {
          kind: "max_chars",
          value: effectiveProfile.rules.paragraphMaxChars,
        },
      ],
      "warning",
    ),
    makeRule(
      "required-sections",
      "必需章节",
      "检查模板要求的一级章节是否存在。",
      "manual",
      "hybrid",
      "document",
      { scopeKind: "document" },
      [
        {
          kind: "required_sections",
          sections: effectiveProfile.rules.requiredSections,
        },
      ],
      "error",
    ),
  );
  if (effectiveProfile.rules.requireOwnerDeadline) {
    rules.push(
      makeRule(
        "owner-deadline",
        "责任人与时限",
        "检查计划内容是否明确责任人和完成时间。",
        "manual",
        "semantic",
        "document",
        { scopeKind: "document" },
        [{ kind: "owner_deadline_required" }],
        "warning",
      ),
    );
  }
  return { ruleSet, rules };
}

export async function ensureTemplateRuleSet(
  template: WorkspaceTemplateRecord,
): Promise<{
  template: WorkspaceTemplateRecord;
  ruleSet: TemplateRuleSet;
  rules: TemplateRule[];
}> {
  const db = await getDB();
  const existing = await db.getFromIndex("ruleSets", "by-template", template.id);
  if (existing) {
    const now = Date.now();
    const rawRules = await db.getAllFromIndex(
      "templateRules",
      "by-rule-set",
      existing.id,
    );
    const currentRules = (
      await Promise.all(
        rawRules.map((rule, index) => normalizeStoredTemplateRule(rule, index)),
      )
    )
      .filter((rule) => !rule.deletedAt)
      .sort(
        (left, right) =>
          left.sortOrder - right.sortOrder ||
          Number(right.enabled) - Number(left.enabled) ||
          left.createdAt - right.createdAt,
      );
    const rawById = new Map(rawRules.map((rule) => [rule.id, rule]));
    const normalizedRules = currentRules.map((rule) =>
      rule.enabled && rule.verification.status !== "passed"
        ? {
            ...rule,
            enabled: false,
            verification: {
              ...rule.verification,
              message:
                "旧规则尚未完成正反例测试，已自动停用；请先完成验证",
            },
            updatedAt: now,
          }
        : rule,
    );
    const changedRules = normalizedRules.filter(
      (rule, index) => {
        const raw = rawById.get(rule.id);
        return (
          rule !== currentRules[index] ||
          !raw ||
          raw.sortOrder === undefined ||
          raw.category === undefined ||
          !raw.currentHash ||
          raw.latestPassedRunId === undefined ||
          raw.deletedAt === undefined
        );
      },
    );
    const updatedTemplate =
      template.ruleSetId === existing.id
        ? template
        : { ...template, ruleSetId: existing.id };
    if (changedRules.length) {
      const transaction = db.transaction(
        ["templates", "ruleSets", "templateRules"],
        "readwrite",
      );
      await Promise.all([
        transaction.objectStore("templates").put(updatedTemplate),
        transaction.objectStore("ruleSets").put({
          ...existing,
          version: existing.version + 1,
          updatedAt: now,
        }),
        ...changedRules.map((rule) =>
          transaction.objectStore("templateRules").put(rule),
        ),
        transaction.done,
      ]);
    } else if (updatedTemplate !== template) {
      await db.put("templates", updatedTemplate);
    }
    return {
      template: updatedTemplate,
      ruleSet: changedRules.length
        ? { ...existing, version: existing.version + 1, updatedAt: now }
        : existing,
      rules: normalizedRules,
    };
  }
  const storedProfile = template.ruleProfileId
    ? await db.get("rules", template.ruleProfileId)
    : await getDefaultRuleProfile();
  const profile = storedProfile
    ? {
        ...storedProfile,
        rules: { ...defaultWordRules, ...storedProfile.rules },
      }
    : null;
  const { ruleSet, rules } = createLegacyTemplateRuleSetData(template, profile);
  const hashedRules = await Promise.all(
    rules.map(async (rule) => ({
      ...rule,
      currentHash: await templateRuleContentHash(rule),
    })),
  );
  const updatedTemplate = { ...template, ruleSetId: ruleSet.id };
  const transaction = db.transaction(
    ["templates", "ruleSets", "templateRules"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("templates").put(updatedTemplate),
    transaction.objectStore("ruleSets").put(ruleSet),
    ...hashedRules.map((rule) =>
      transaction.objectStore("templateRules").put(rule),
    ),
    transaction.done,
  ]);
  return { template: updatedTemplate, ruleSet, rules: hashedRules };
}

export async function revalidateTemplateRuleSetForText(
  template: WorkspaceTemplateRecord,
  currentFingerprint: string,
  text: string,
) {
  const current = await ensureTemplateRuleSet(template);
  if (!current.ruleSet.templateFingerprint) {
    const nextRuleSet = {
      ...current.ruleSet,
      templateFingerprint: currentFingerprint,
      updatedAt: Date.now(),
    };
    const db = await getDB();
    await db.put("ruleSets", nextRuleSet);
    return { ...current, ruleSet: nextRuleSet, fingerprintChanged: false };
  }
  if (current.ruleSet.templateFingerprint === currentFingerprint) {
    return { ...current, fingerprintChanged: false };
  }
  const normalized = text.replace(/\s+/g, " ").toLowerCase();
  const now = Date.now();
  const rules = current.rules.map((rule) => {
    const matched = selectorHasTextEvidence(rule.selector, normalized);
    return {
      ...rule,
      enabled: false,
      latestPassedRunId: null,
      verification: {
        ...rule.verification,
        status: "stale" as const,
        message: matched
          ? "模板已更新，文本锚点仍存在；请重新运行正反例回归"
          : "模板已更新，规则锚点证据缺失；请重新选择检查区域",
        verifiedAt: null,
      },
      updatedAt: now,
    } satisfies TemplateRule;
  });
  const ruleSet = {
    ...current.ruleSet,
    templateFingerprint: currentFingerprint,
    status: "stale" as const,
    version: current.ruleSet.version + 1,
    updatedAt: now,
  };
  const db = await getDB();
  const transaction = db.transaction(
    ["ruleSets", "templateRules"],
    "readwrite",
  );
  await Promise.all([
    transaction.objectStore("ruleSets").put(ruleSet),
    ...rules.map((rule) =>
      transaction.objectStore("templateRules").put(rule),
    ),
    transaction.done,
  ]);
  return {
    ...current,
    ruleSet,
    rules,
    fingerprintChanged: true,
  };
}

function selectorHasTextEvidence(
  selector: TemplateRuleSelector,
  normalizedText: string,
) {
  if (selector.scopeKind === "document") return true;
  if (selector.textPattern) {
    return normalizedText.includes(
      selector.textPattern.replace(/\s+/g, " ").toLowerCase(),
    );
  }
  if (selector.table?.headerCells?.length) {
    return selector.table.headerCells.every((header) =>
      normalizedText.includes(header.toLowerCase()),
    );
  }
  if (selector.contentControl?.tag) {
    return normalizedText.includes(selector.contentControl.tag.toLowerCase());
  }
  return selector.scopeKind === "section";
}

export async function listRuleProfiles() {
  const db = await getDB();
  await ensureDefaultRuleProfile(db);
  const rows = await dedupeRuleProfiles(db);
  return rows
    .map((profile) => ({
      ...profile,
      rules: { ...defaultWordRules, ...profile.rules },
    }))
    .sort(
      (left, right) =>
        Number(right.isDefault) - Number(left.isDefault) ||
        right.updatedAt - left.updatedAt,
    );
}

export async function getDefaultRuleProfile() {
  const profiles = await listRuleProfiles();
  return profiles.find((profile) => profile.isDefault) || profiles[0];
}

export async function getActiveRuleProfile() {
  const profiles = await listRuleProfiles();
  const activeId =
    typeof window === "undefined"
      ? ""
      : window.localStorage.getItem("dms-active-rule-profile") || "";
  return (
    profiles.find((profile) => profile.id === activeId) ||
    profiles.find((profile) => profile.isDefault) ||
    profiles[0]
  );
}

export function setActiveRuleProfileId(id: string | undefined) {
  if (typeof window === "undefined") return;
  if (id) {
    window.localStorage.setItem("dms-active-rule-profile", id);
  } else {
    window.localStorage.removeItem("dms-active-rule-profile");
  }
}

export function setActiveTemplateRuleSetId(id: string | undefined) {
  if (typeof window === "undefined") return;
  if (id) {
    window.sessionStorage.setItem(ACTIVE_TEMPLATE_RULE_SET_KEY, id);
  } else {
    window.sessionStorage.removeItem(ACTIVE_TEMPLATE_RULE_SET_KEY);
  }
}

export async function getActiveTemplateRules() {
  if (typeof window === "undefined") return null;
  const ruleSetId =
    window.sessionStorage.getItem(ACTIVE_TEMPLATE_RULE_SET_KEY) || "";
  if (!ruleSetId) return null;
  const db = await getDB();
  const ruleSet = await db.get("ruleSets", ruleSetId);
  if (!ruleSet || ruleSet.status === "stale") return null;
  const template = await db.get("templates", ruleSet.templateId);
  if (!template) return null;
  const currentTemplateSha256 = await hashWorkspaceBlob(
    await template.handle.getFile(),
  );
  if (
    ruleSet.templateFingerprint &&
    ruleSet.templateFingerprint !== currentTemplateSha256
  ) {
    await revalidateTemplateRuleSetForText(template, currentTemplateSha256, "");
    return null;
  }
  const rules: TemplateRule[] = [];
  for (const rule of await listTemplateRules(ruleSetId)) {
    if (!rule.enabled || rule.verification.status !== "passed") continue;
    const run = rule.latestPassedRunId
      ? await db.get("ruleRuns", rule.latestPassedRunId)
      : (await db.getAllFromIndex("ruleRuns", "by-rule", rule.id)).sort(
          (left, right) => right.completedAt - left.completedAt,
        )[0];
    if (
      !run ||
      run.status !== "passed" ||
      !run.proofHash ||
      run.templateFileSha256 !== currentTemplateSha256
    ) {
      continue;
    }
    rules.push(rule);
  }
  return rules.length ? { ruleSet, rules } : null;
}

export async function getActiveTemplateRulesForPrompt() {
  const active = await getActiveTemplateRules();
  if (!active) return "";
  const { ruleSet, rules } = active;
  return [
    `已启用且通过正反例测试的模板规则集：${ruleSet.name}（v${ruleSet.version}）`,
    ...rules.map((rule, index) => {
      const selector = templateRuleSelectorLabel(rule.selector);
      const assertions = rule.assertions
        .map(templateRuleAssertionLabel)
        .join("；");
      return `${index + 1}. ${rule.name}\n范围：${selector}\n要求：${
        rule.description || "无补充说明"
      }\n可执行条件：${assertions}`;
    }),
  ].join("\n");
}

function templateRuleSelectorLabel(selector: TemplateRuleSelector) {
  switch (selector.scopeKind) {
    case "paragraph":
      return `段落${selector.styleNames?.length ? `，样式 ${selector.styleNames.join("/")}` : ""}${
        selector.textPattern ? `，文本模式 ${selector.textPattern}` : ""
      }`;
    case "table":
      return `表格${selector.table?.headerCells?.length ? `，表头 ${selector.table.headerCells.join(" / ")}` : ""}`;
    case "table_row":
      return `表格行${selector.table?.columnHeaderPath?.length ? `，列路径 ${selector.table.columnHeaderPath.join(" / ")}` : ""}`;
    case "table_cell":
      return `表格单元格${selector.table?.columnHeaderPath?.length ? `，列路径 ${selector.table.columnHeaderPath.join(" / ")}` : ""}`;
    case "content_control":
      return `内容控件${selector.contentControl?.tag ? `，tag=${selector.contentControl.tag}` : selector.contentControl?.alias ? `，名称=${selector.contentControl.alias}` : ""}`;
    case "header_footer":
      return `${selector.headerFooter?.kind === "footer" ? "页脚" : "页眉"}，第 ${(selector.headerFooter?.sectionIndex || 0) + 1} 节`;
    case "section":
      return `第 ${(selector.sectionIndex || 0) + 1} 节`;
    case "document":
      return "整篇文档";
  }
}

function templateRuleAssertionLabel(assertion: TemplateRuleAssertion) {
  switch (assertion.kind) {
    case "font":
      return [
        assertion.fontFamily ? `字体 ${assertion.fontFamily}` : "",
        assertion.sizePt ? `字号 ${assertion.sizePt}pt` : "",
        assertion.bold === undefined
          ? ""
          : `粗体 ${assertion.bold ? "是" : "否"}`,
      ]
        .filter(Boolean)
        .join("，");
    case "line_spacing":
      return `行距 ${assertion.value}`;
    case "max_chars":
      return `单段最多 ${assertion.value} 字`;
    case "page_setup":
      return `页面版式 ${JSON.stringify(assertion)}`;
    case "required_sections":
      return `必需章节 ${assertion.sections.join("、")}`;
    case "required_columns":
      return `必需列 ${assertion.columns.join("、")}`;
    case "owner_deadline_required":
      return "必须明确责任人和完成时间";
    case "semantic":
      return `语义要求：${assertion.instruction}`;
  }
}

export async function saveRuleProfile(
  profile: Omit<RuleProfile, "id" | "updatedAt"> & { id?: string },
) {
  const db = await getDB();
  let id = profile.id || "";
  if (!id) {
    const existing = (await db.getAll("rules")).find(
      (item) => item.name === profile.name,
    );
    id = existing?.id || createId();
  }
  if (profile.isDefault) {
    const existing = await db.getAll("rules");
    await Promise.all(
      existing
        .filter((item) => item.isDefault && item.id !== id)
        .map((item) => db.put("rules", { ...item, isDefault: false })),
    );
  }
  const record: RuleProfile = {
    ...profile,
    id,
    updatedAt: Date.now(),
  };
  await db.put("rules", record);
  return record;
}

export async function removeRuleProfile(id: string) {
  const db = await getDB();
  const profile = await db.get("rules", id);
  if (profile?.isDefault) return;
  await db.delete("rules", id);
}

export async function ensureFilePermission(
  handle: FileSystemFileHandle,
  mode: "read" | "readwrite" = "readwrite",
) {
  const permissionHandle = handle as FileSystemFileHandle & {
    queryPermission?: (descriptor: {
      mode: "read" | "readwrite";
    }) => Promise<PermissionState>;
    requestPermission?: (descriptor: {
      mode: "read" | "readwrite";
    }) => Promise<PermissionState>;
  };
  if (!permissionHandle.queryPermission || !permissionHandle.requestPermission) {
    return true;
  }
  const permission = await permissionHandle.queryPermission({ mode });
  if (permission === "granted") return true;
  return (await permissionHandle.requestPermission({ mode })) === "granted";
}

export function getWorkspaceType(name: string): WorkspaceFileType {
  const extension = name.split(".").pop()?.toLowerCase();
  if (extension === "xlsx") return "xlsx";
  if (extension === "pptx") return "pptx";
  if (extension === "pdf") return "pdf";
  return "docx";
}

export function formatRuleProfileForPrompt(profile: RuleProfile) {
  const rules = profile.rules;
  const sectionRules = rules.sectionRules.length
    ? rules.sectionRules.map(
        (section, index) =>
          `第 ${index + 1} 节：${section.pageWidthCm} × ${section.pageHeightCm} cm，${
            section.pageOrientation === "landscape" ? "横向" : "纵向"
          }，${section.pageColumns} 栏，页边距上 ${section.marginTopCm} / 下 ${section.marginBottomCm} / 左 ${section.marginLeftCm} / 右 ${section.marginRightCm} cm，页眉 ${section.headerDistanceCm} cm，页脚 ${section.footerDistanceCm} cm`,
      )
    : ["未单独配置节级规则"];
  return [
    `检查标准：${profile.name}`,
    `标题层级：${rules.headingLevels}`,
    `标题字体：${rules.titleFont} ${rules.titleSizePt}pt`,
    `正文字体：${rules.bodyFont} ${rules.bodySizePt}pt`,
    `行距：${rules.lineSpacing} 倍`,
    `单段最大字数：${rules.paragraphMaxChars}`,
    `页面尺寸：${rules.pageWidthCm} × ${rules.pageHeightCm} cm，${
      rules.pageOrientation === "landscape" ? "横向" : "纵向"
    }`,
    `页边距：上 ${rules.marginTopCm}cm / 下 ${rules.marginBottomCm}cm / 左 ${rules.marginLeftCm}cm / 右 ${rules.marginRightCm}cm`,
    `页眉距离：${rules.headerDistanceCm}cm；页脚距离：${rules.footerDistanceCm}cm`,
    `分栏：${rules.pageColumns}`,
    `要求自动编号：${rules.requireNumbering ? "是" : "否"}`,
    `要求表格题注：${rules.requireTableCaption ? "是" : "否"}`,
    `要求责任人和完成时间：${rules.requireOwnerDeadline ? "是" : "否"}`,
    `必需章节：${rules.requiredSections.join("、") || "无"}`,
    `术语规则：${rules.terminology || "无"}`,
    `额外要求：${rules.customInstructions || "无"}`,
    "节级版式规则：",
    ...sectionRules,
  ].join("\n");
}

export function createRuleDraft(name = "我的 Word 检查标准"): RuleProfile {
  return {
    id: "",
    name,
    description: "自定义 Word 模板检查规则",
    isDefault: false,
    rules: {
      ...defaultWordRules,
      requiredSections: [...defaultWordRules.requiredSections],
      sectionRules: defaultWordRules.sectionRules.map((section) => ({
        ...section,
      })),
    },
    updatedAt: Date.now(),
  };
}

export function createRuleFromDocxStyles(
  templateName: string,
  styles: ExtractedDocxStyles | null | undefined,
): RuleProfile {
  const draft = createRuleDraft(
    `${templateName.replace(/\.(docx|xlsx|pptx)$/i, "")} 检查标准`,
  );
  draft.id = `docx-style-${hashText(templateName)}`;
  draft.description = "根据上传 DOCX 的 Normal 与 Heading 1 样式自动生成。";
  if (styles?.bodyFont) draft.rules.bodyFont = styles.bodyFont;
  if (styles?.headingFont) draft.rules.titleFont = styles.headingFont;
  if (styles?.bodySizePt) draft.rules.bodySizePt = styles.bodySizePt;
  if (styles?.headingSizePt) draft.rules.titleSizePt = styles.headingSizePt;
  if (styles?.lineSpacing) draft.rules.lineSpacing = styles.lineSpacing;
  if (styles?.pageWidthCm) draft.rules.pageWidthCm = styles.pageWidthCm;
  if (styles?.pageHeightCm) draft.rules.pageHeightCm = styles.pageHeightCm;
  if (
    styles?.pageOrientation === "portrait" ||
    styles?.pageOrientation === "landscape"
  ) {
    draft.rules.pageOrientation = styles.pageOrientation;
  }
  if (styles?.marginTopCm != null) draft.rules.marginTopCm = styles.marginTopCm;
  if (styles?.marginBottomCm != null) {
    draft.rules.marginBottomCm = styles.marginBottomCm;
  }
  if (styles?.marginLeftCm != null) {
    draft.rules.marginLeftCm = styles.marginLeftCm;
  }
  if (styles?.marginRightCm != null) {
    draft.rules.marginRightCm = styles.marginRightCm;
  }
  if (styles?.pageColumns != null) {
    draft.rules.pageColumns = styles.pageColumns;
  }
  if (styles?.headerDistanceCm != null) {
    draft.rules.headerDistanceCm = styles.headerDistanceCm;
  }
  if (styles?.footerDistanceCm != null) {
    draft.rules.footerDistanceCm = styles.footerDistanceCm;
  }
  draft.rules.sectionRules = (styles?.sections || []).slice(0, 20).map((section) => ({
    pageWidthCm: section.pageWidthCm ?? draft.rules.pageWidthCm,
    pageHeightCm: section.pageHeightCm ?? draft.rules.pageHeightCm,
    pageOrientation:
      section.pageOrientation === "landscape" ? "landscape" : "portrait",
    pageColumns: section.pageColumns ?? 1,
    marginTopCm: section.marginTopCm ?? draft.rules.marginTopCm,
    marginBottomCm: section.marginBottomCm ?? draft.rules.marginBottomCm,
    marginLeftCm: section.marginLeftCm ?? draft.rules.marginLeftCm,
    marginRightCm: section.marginRightCm ?? draft.rules.marginRightCm,
    headerDistanceCm:
      section.headerDistanceCm ?? draft.rules.headerDistanceCm,
    footerDistanceCm:
      section.footerDistanceCm ?? draft.rules.footerDistanceCm,
  }));
  const outlineSections = (styles?.outline || [])
    .filter((item) => item.level <= 1 && item.text.trim())
    .map((item) => item.text.trim())
    .filter((value, index, values) => values.indexOf(value) === index)
    .slice(0, 12);
  if (outlineSections.length) {
    draft.rules.requiredSections = outlineSections;
  }
  const sectionCount = styles?.sections?.length || 0;
  const headingCount = styles?.outline?.length || 0;
  if (sectionCount || headingCount) {
    draft.description =
      `根据上传 DOCX 自动识别 ${sectionCount} 个版式节、${headingCount} 个标题层级；` +
      "未读取到的属性标记为无法核验。";
  }
  draft.rules.customInstructions =
    "根据上传模板自动读取样式和页面设置生成，未读取到的属性标记为无法核验。";
  return draft;
}

async function ensureDefaultRuleProfile(db: IDBPDatabase<WorkspaceDB>) {
  if (await db.get("rules", DEFAULT_RULE_ID)) return;
  const now = Date.now();
  await db.put("rules", {
    id: DEFAULT_RULE_ID,
    name: "标准企业 Word",
    description: "适合实施方案、汇报材料和正式内部文档的基础检查标准。",
    isDefault: true,
    rules: { ...defaultWordRules },
    updatedAt: now,
  });
}

async function dedupeRuleProfiles(db: IDBPDatabase<WorkspaceDB>) {
  const rows = await db.getAllFromIndex("rules", "by-updated");
  const keepByName = new Map<string, RuleProfile>();
  const duplicates: RuleProfile[] = [];
  for (const profile of rows.sort(
    (left, right) =>
      Number(right.isDefault) - Number(left.isDefault) ||
      right.updatedAt - left.updatedAt,
  )) {
    const existing = keepByName.get(profile.name);
    if (existing) {
      duplicates.push(profile);
    } else {
      keepByName.set(profile.name, profile);
    }
  }
  if (!duplicates.length) return rows;
  const templates = await db.getAll("templates");
  for (const duplicate of duplicates) {
    const target = keepByName.get(duplicate.name);
    if (!target) continue;
    await Promise.all(
      templates
        .filter((template) => template.ruleProfileId === duplicate.id)
        .map((template) =>
          db.put("templates", {
            ...template,
            ruleProfileId: target.id,
          }),
        ),
    );
    await db.delete("rules", duplicate.id);
  }
  return [...keepByName.values()].sort(
    (left, right) =>
      Number(right.isDefault) - Number(left.isDefault) ||
      right.updatedAt - left.updatedAt,
  );
}

async function pruneWorkspaceVersions(db: IDBPDatabase<WorkspaceDB>) {
  const allVersions = await db.getAll("versions");
  if (!allVersions.length) return;

  const now = Date.now();
  const byFile = new Map<string, WorkspaceVersionRecord[]>();
  for (const version of allVersions) {
    const rows = byFile.get(version.fileId) || [];
    rows.push(version);
    byFile.set(version.fileId, rows);
  }

  const deletions = new Set<string>();
  for (const rows of byFile.values()) {
    rows.sort((left, right) => right.createdAt - left.createdAt);
    rows.forEach((version, rank) => {
      const expired = now - version.createdAt > VERSION_TTL_MS;
      if (
        rank > 0 &&
        (rank >= VERSION_MAX_PER_FILE || expired)
      ) {
        deletions.add(version.id);
      }
    });
  }

  const remaining = allVersions.filter(
    (version) => !deletions.has(version.id),
  );
  const newestByFile = new Set<string>();
  for (const rows of byFile.values()) {
    const newest = rows
      .filter((version) => !deletions.has(version.id))
      .sort((left, right) => right.createdAt - left.createdAt)[0];
    if (newest) newestByFile.add(newest.id);
  }

  let totalBytes = remaining.reduce((sum, version) => sum + version.size, 0);
  if (totalBytes > VERSION_MAX_BYTES) {
    const lru = [...remaining].sort(
      (left, right) =>
        left.accessedAt - right.accessedAt ||
        left.createdAt - right.createdAt,
    );
    for (const version of lru) {
      if (totalBytes <= VERSION_MAX_BYTES) break;
      if (newestByFile.has(version.id)) continue;
      deletions.add(version.id);
      totalBytes -= version.size;
    }
  }

  if (deletions.size) {
    await deleteWorkspaceVersions(db, [...deletions]);
  }
}

async function deleteWorkspaceVersions(
  db: IDBPDatabase<WorkspaceDB>,
  ids: string[],
) {
  if (!ids.length) return;
  const transaction = db.transaction(["versions", "versionData"], "readwrite");
  await Promise.all([
    ...ids.map((id) => transaction.objectStore("versions").delete(id)),
    ...ids.map((id) => transaction.objectStore("versionData").delete(id)),
    transaction.done,
  ]);
}

async function isSameFileHandle(
  left: FileSystemFileHandle,
  right: FileSystemFileHandle,
) {
  const comparable = left as FileSystemFileHandle & {
    isSameEntry?: (other: FileSystemFileHandle) => Promise<boolean>;
  };
  if (comparable.isSameEntry) {
    try {
      if (await comparable.isSameEntry(right)) return true;
    } catch {
      // Fall through to the stable name comparison.
    }
  }
  return left.name === right.name;
}

function hashText(value: string) {
  let hash = 2166136261;
  for (let index = 0; index < value.length; index += 1) {
    hash ^= value.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return (hash >>> 0).toString(36);
}

function createId() {
  if (typeof crypto !== "undefined" && "randomUUID" in crypto) {
    return crypto.randomUUID();
  }
  return `id-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}

function nextAvailableWorkspaceFileName(
  fileName: string,
  usedNames: Iterable<string>,
) {
  const used = new Set(
    Array.from(usedNames, (name) => name.toLocaleLowerCase()),
  );
  if (!used.has(fileName.toLocaleLowerCase())) return fileName;
  const dot = fileName.lastIndexOf(".");
  const base = dot > 0 ? fileName.slice(0, dot) : fileName;
  const extension = dot > 0 ? fileName.slice(dot) : "";
  let index = 2;
  while (used.has(`${base} (${index})${extension}`.toLocaleLowerCase())) {
    index += 1;
  }
  return `${base} (${index})${extension}`;
}
