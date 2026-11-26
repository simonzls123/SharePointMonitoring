import {
  createWritingPlan,
  type WriterBlock,
  type WriterFormat,
} from "./ai-writer";
import {
  getWorkspaceFile,
  hashWorkspaceBlob,
  listWorkspaceVersions,
  loadWorkspaceVersionData,
  type TemplateRuleExampleStructure,
} from "@/utils/workspace-store";
import type { TemplateSourceField } from "@/utils/editor/template-source-structure";

export interface AiRuleProposal {
  name: string;
  description: string;
  scope: "single_region" | "similar_regions" | "section" | "document";
  severity: "info" | "warning" | "error";
  confidence: number;
  selector: Record<string, unknown> | null;
  assertions: Array<Record<string, unknown>>;
}

export interface AiRuleExampleEvaluation {
  kind: "template_rule_example_evaluation";
  exampleId: string;
  verdict: "pass" | "hit" | "uncertain";
  issue: string;
  evidence: string;
  matchedText: string;
  confidence: number;
}

export type AiStreamEvent =
  | {
      type: "meta";
      provider: string;
      model: string;
      fallback: boolean;
    }
  | {
      type: "block";
      block: WriterBlock;
    }
  | {
      type: "reset_result";
      reason: string;
    }
  | {
      type: "done";
      blocks: number;
      turnId?: string;
    }
  | {
      type: "turn";
      turnId: string;
      status: string;
    }
  | {
      type: "review";
      source: string;
      status: string;
      summary: string;
      checks: string[];
    }
  | {
      type: "progress";
      source: string;
      stage: string;
      message: string;
    }
  | {
      type: "trace";
      source: string;
      message: string;
    }
  | {
      type: "rule_proposal";
      proposal: AiRuleProposal;
    }
  | {
      type: "rule_example_evaluation";
      evaluation: AiRuleExampleEvaluation;
    }
  | {
      type: "error";
      code: string;
      message: string;
    };

export type AiTransformAction =
  | "polish"
  | "expand"
  | "compress"
  | "repair_format"
  | "custom"
  | "continue";

export type AiDocumentAction =
  | "summary"
  | "selection_summary"
  | "review"
  | "qa"
  | "compare"
  | "fact_check"
  | "issues"
  | "terms"
  | "action_items"
  | "template_format"
  | "template_apply"
  | "template_fill"
  | "template_rebuild"
  | "table_edit"
  | "template_controls"
  | "transaction_edit"
  | "template_rule"
  | "template_rule_scan"
  | "template_rule_evaluate";

export interface ExtractedDocxStyles {
  bodyFont?: string | null;
  bodySizePt?: number | null;
  headingFont?: string | null;
  headingSizePt?: number | null;
  lineSpacing?: number | null;
  pageWidthCm?: number | null;
  pageHeightCm?: number | null;
  pageOrientation?: "portrait" | "landscape" | null;
  marginTopCm?: number | null;
  marginBottomCm?: number | null;
  marginLeftCm?: number | null;
  marginRightCm?: number | null;
  pageColumns?: number | null;
  headerDistanceCm?: number | null;
  footerDistanceCm?: number | null;
  sections?: ExtractedDocxSection[];
  outline?: ExtractedDocxOutlineItem[];
}

export interface ExtractedDocxSection {
  index: number;
  pageWidthCm?: number | null;
  pageHeightCm?: number | null;
  pageOrientation?: "portrait" | "landscape" | string | null;
  pageColumns?: number | null;
  columnSpaceCm?: number | null;
  columnLayouts?: Array<{
    widthCm?: number | null;
    spaceCm?: number | null;
  }>;
  marginTopCm?: number | null;
  marginBottomCm?: number | null;
  marginLeftCm?: number | null;
  marginRightCm?: number | null;
  headerDistanceCm?: number | null;
  footerDistanceCm?: number | null;
  gutterCm?: number | null;
}

export interface ExtractedDocxOutlineItem {
  level: number;
  styleId: string;
  styleName: string;
  text: string;
}

export interface ExtractedDocxAnalysisMetrics {
  zipOpenCount: number;
  documentXmlDecompressions: number;
  stylesXmlDecompressions: number;
  documentXmlBytes: number;
  stylesXmlBytes: number;
  structureSchemaVersion: number;
  structureTableCount: number;
  documentSha256?: string;
}

export interface DocumentVersionSummary {
  id: number | string;
  label: string;
  createdAt: string;
  size: number;
  sha256: string;
  current: boolean;
  source?: "local" | "server";
}

export interface AiTurnSummary {
  id: string;
  action: string;
  instruction: string;
  userText: string | null;
  assistantText: string | null;
  status: string;
  blocks: number;
  checkpointReady: boolean;
  checkpointSize: number | null;
  checkpointSha256: string | null;
  error: string | null;
  createdAt: string;
  updatedAt: string;
}

let localAiTokenPromise: Promise<string> | null = null;
type CurrentOfficeContent = {
  text: string;
  graphContext: string;
};
const currentOfficeContentCache = new Map<string, CurrentOfficeContent>();

export async function getAiCapabilities() {
  const response = await fetch("/api/ai/capabilities", {
    cache: "no-store",
    headers: { Accept: "application/json" },
  });
  if (!response.ok) {
    throw new Error(`读取 AI 能力失败：HTTP ${response.status}`);
  }
  const payload = (await response.json()) as {
    enabled?: boolean;
    provider?: string;
    model?: string;
  };
  if (!payload.enabled || !payload.provider || !payload.model) {
    throw new Error("AI 服务未启用或没有返回模型信息");
  }
  return {
    provider: payload.provider,
    model: payload.model,
    identity: `${payload.provider}:${payload.model}`,
  };
}

export async function* streamAiWriting(
  topic: string,
  format: WriterFormat,
  signal: AbortSignal,
): AsyncGenerator<AiStreamEvent> {
  yield* streamEditorAi(
    "ai/write/stream",
    {
      topic,
      format,
      instruction:
        "优先给出具体内容和可执行结论。正文使用微软雅黑，标题黑体或微软雅黑，避免空泛宣传语。",
    },
    signal,
  );
}

export async function* streamAiTransform(
  action: AiTransformAction,
  text: string,
  instruction: string,
  signal: AbortSignal,
): AsyncGenerator<AiStreamEvent> {
  yield* streamEditorAi(
    "ai/transform/stream",
    {
      action,
      text,
      instruction,
    },
    signal,
  );
}

export async function* streamAiDocument(
  action: AiDocumentAction,
  document: {
    documentType: string;
    title: string;
    text: string;
    truncated: boolean;
    rules?: string;
    question?: string;
    compareText?: string;
    compareDiff?: string;
    history?: string;
    forceRefresh?: boolean;
    sourceText?: string;
    sourceName?: string;
    sourceFields?: TemplateSourceField[];
    sourceSha256?: string;
  },
  signal: AbortSignal,
): AsyncGenerator<AiStreamEvent> {
  const localFileId = currentWorkspaceFileId();
  const snapshotRevision = getCurrentDocumentSnapshotRevision();
  const backendAction =
    action === "selection_summary" ? "summary" : action;
  yield* streamEditorAi(
    "ai/document/stream",
    {
      action: backendAction,
      documentType: document.documentType,
      documentId: localFileId || "",
      snapshotRevision,
      title: document.title,
      text: document.text,
      truncated: document.truncated,
      rules: document.rules || "",
      instruction: document.question || "",
      compareText: document.compareText || "",
      compareDiff: document.compareDiff || "",
      history: document.history || "",
      forceRefresh: document.forceRefresh || false,
      sourceText: document.sourceText || "",
      sourceName: document.sourceName || "",
      sourceFields: document.sourceFields || [],
      sourceSha256: document.sourceSha256 || "",
    },
    signal,
  );
}

export async function* streamAiTemplateRule(
  input: {
    title: string;
    instruction: string;
    selectedText: string;
    selector: Record<string, unknown>;
    confirmedRegions: Array<{
      label: string;
      confidence?: string;
      score?: number;
    }>;
    positiveExamples: Array<{
      sourceName: string;
      selectedText: string;
      note: string;
      structure?: Record<string, unknown> | null;
    }>;
    negativeExamples: Array<{
      sourceName: string;
      selectedText: string;
      note: string;
      structure?: Record<string, unknown> | null;
    }>;
  },
  signal: AbortSignal,
) {
  const evidence = JSON.stringify(
    {
      selectedText: input.selectedText.slice(0, 4_000),
      selector: input.selector,
      confirmedRegions: input.confirmedRegions.slice(0, 30),
      positiveExamples: input.positiveExamples.slice(0, 12),
      negativeExamples: input.negativeExamples.slice(0, 12),
    },
    null,
    2,
  );
  yield* streamEditorAi(
    "ai/document/stream",
    {
      action: "template_rule",
      documentType: "word",
      snapshotRevision: getCurrentDocumentSnapshotRevision(),
      title: input.title,
      text: evidence,
      truncated: false,
      instruction: input.instruction,
    },
    signal,
  );
}

export async function* streamAiTemplateRuleScan(
  input: {
    title: string;
    instruction: string;
    documentText: string;
  },
  signal: AbortSignal,
) {
  yield* streamEditorAi(
    "ai/document/stream",
    {
      action: "template_rule_scan",
      documentType: "word",
      snapshotRevision: 0,
      title: input.title,
      text: input.documentText,
      truncated: Array.from(input.documentText).length >= 120_000,
      instruction: input.instruction,
    },
    signal,
  );
}

export async function* streamAiTemplateRuleEvaluation(
  input: {
    title: string;
    ruleName: string;
    ruleDescription: string;
    assertions: Array<Record<string, unknown>>;
    selector: Record<string, unknown>;
    examples: Array<{
      exampleId: string;
      label: "positive" | "negative";
      sourceName: string;
      text: string;
      note: string;
      structure?: Record<string, unknown> | null;
    }>;
  },
  signal: AbortSignal,
) {
  const evidence = [
    `规则名称：${input.ruleName}`,
    `规则描述：${input.ruleDescription}`,
    `规则条件：${JSON.stringify(input.assertions)}`,
    `选区结构：${JSON.stringify(input.selector)}`,
    "",
    ...input.examples.map((example) =>
      [
        `[示例ID:${example.exampleId}][类型:${example.label}]`,
        `来源：${example.sourceName}`,
        `说明：${example.note}`,
        "示例原文：",
        example.text.slice(0, 12_000),
        "结构证据：",
        JSON.stringify(example.structure || null),
        "",
      ].join("\n"),
    ),
  ].join("\n");
  yield* streamEditorAi(
    "ai/document/stream",
    {
      action: "template_rule_evaluate",
      documentType: "word",
      snapshotRevision: getCurrentDocumentSnapshotRevision(),
      title: input.title,
      text: evidence,
      truncated: input.examples.some(
        (example) => Array.from(example.text).length > 12_000,
      ),
      instruction:
        "逐个独立判定所有示例，不修改规则，不输出整组通过结论。",
    },
    signal,
  );
}

export async function* streamAiTemplateRuleAudit(
  input: {
    title: string;
    documentText: string;
    rules: Array<{
      ruleId: string;
      name: string;
      description: string;
      instruction: string;
      targetText: string;
    }>;
  },
  signal: AbortSignal,
) {
  const evidence = [
    `文档标题：${input.title}`,
    "",
    `本轮只审核 ${input.rules.length} 条规则：`,
    ...input.rules.flatMap((rule, index) => [
      `[示例ID:E${index + 1}][类型:document]`,
      `规则ID：${rule.ruleId}`,
      `规则名称：${rule.name}`,
      `规则要求：${rule.instruction || rule.description}`,
      "本规则的检查区域或关联正文：",
      rule.targetText.slice(0, 24_000),
      "",
    ]),
    ...(input.documentText.trim()
      ? ["全文上下文：", input.documentText.slice(0, 60_000)]
      : []),
  ].join("\n");
  yield* streamEditorAi(
    "ai/document/stream",
    {
      action: "template_rule_evaluate",
      documentType: "word",
      snapshotRevision: getCurrentDocumentSnapshotRevision(),
      title: input.title,
      text: evidence,
      truncated:
        Array.from(input.documentText).length > 60_000 ||
        input.rules.some((rule) => Array.from(rule.targetText).length > 24_000),
      instruction:
        "本轮只审核输入中的唯一一条规则，只调用一次 evaluate_template_rule_example，立即返回结论，不分析其他规则，不扩展审查范围，不输出多余说明。关键词或字段出现不等于合规；必须结合上下文判断。缺少必要外部证据时直接使用 uncertain，并在一句问题说明中写清缺少什么。",
    },
    signal,
  );
}

export function getCurrentDocumentSnapshotRevision() {
  if (typeof window === "undefined") return 0;
  const revision = (
    window as Window & { __dmsDocumentEditSequence?: number }
  ).__dmsDocumentEditSequence;
  return Number.isSafeInteger(revision) && Number(revision) > 0
    ? Number(revision)
    : 0;
}

export async function extractDocxText(file: File) {
  const body = await file.arrayBuffer();
  let response: Response | null = null;
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) {
      throw new Error("无法识别当前文档会话");
    }
    response = await fetch(editorSessionEndpoint(session, "ai/extract/docx"), {
      method: "POST",
      headers: {
        "Content-Type":
          "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
      },
      body,
    });
    if (
      response.status === 404 &&
      session.local &&
      attempt === 0
    ) {
      await invalidateLocalAiSessionToken(session.token);
      continue;
    }
    break;
  }
  if (!response) {
    throw new Error("DOCX 解析请求未执行");
  }
  if (!response.ok) {
    let message = `DOCX 解析失败：HTTP ${response.status}`;
    try {
      const detail = (await response.json()) as {
        message?: string;
        error?: string;
      };
      message = detail.message || detail.error || message;
    } catch {
      // Keep the HTTP fallback message.
    }
    throw new Error(message);
  }
  return (await response.json()) as {
    name: string;
    text: string;
    characters: number;
    truncated: boolean;
    graphContext?: string;
    styles?: ExtractedDocxStyles | null;
    structure?: TemplateRuleExampleStructure | null;
    structureError?: string | null;
    analysis?: ExtractedDocxAnalysisMetrics | null;
  };
}

export async function extractOfficeText(
  file: File,
  documentType: string,
) {
  const body = await file.arrayBuffer();
  let response: Response | null = null;
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) {
      throw new Error("无法识别当前文档会话");
    }
    response = await fetch(editorSessionEndpoint(session, "ai/extract/office"), {
      method: "POST",
      headers: {
        "Content-Type":
          documentType === "cell"
            ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            : documentType === "slide"
              ? "application/vnd.openxmlformats-officedocument.presentationml.presentation"
              : "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
      },
      body,
    });
    if (response.status === 404 && session.local && attempt === 0) {
      await invalidateLocalAiSessionToken(session.token);
      continue;
    }
    break;
  }
  if (!response) {
    throw new Error("Office 对比文件解析请求未执行");
  }
  if (!response.ok) {
    let message = `Office 文件解析失败：HTTP ${response.status}`;
    try {
      const detail = (await response.json()) as {
        message?: string;
        error?: string;
      };
      message = detail.message || detail.error || message;
    } catch {
      // Keep the HTTP fallback message.
    }
    throw new Error(message);
  }
  return (await response.json()) as {
    name: string;
    fileType: "docx" | "xlsx" | "pptx";
    text: string;
    characters: number;
    truncated: boolean;
    graphContext?: string;
    styles?: ExtractedDocxStyles | null;
    structure?: TemplateRuleExampleStructure | null;
    structureError?: string | null;
    analysis?: ExtractedDocxAnalysisMetrics | null;
  };
}

export async function extractCurrentOfficeContent(
  documentType: string,
): Promise<CurrentOfficeContent> {
  const localFileId = currentWorkspaceFileId();
  if (localFileId) {
    const record = await getWorkspaceFile(localFileId);
    if (!record) return { text: "", graphContext: "" };
    try {
      const file = await record.handle.getFile();
      const cacheKey = `local:${localFileId}:${file.lastModified}:${file.size}`;
      const cached = currentOfficeContentCache.get(cacheKey);
      if (cached !== undefined) return cached;
      const extracted = await extractOfficeText(file, documentType);
      const content = {
        text: extracted.text,
        graphContext: extracted.graphContext || "",
      };
      currentOfficeContentCache.set(cacheKey, content);
      return content;
    } catch {
      return { text: "", graphContext: "" };
    }
  }
  const session = await getEditorSession();
  if (!session || session.local) return { text: "", graphContext: "" };
  const cached = currentOfficeContentCache.get(session.token);
  if (cached !== undefined) return cached;
  try {
    const content = await fetch(
      editorSessionEndpoint(session, "content"),
      { cache: "no-store" },
    );
    if (!content.ok) return { text: "", graphContext: "" };
    const response = await fetch(
      editorSessionEndpoint(session, "ai/extract/office"),
      {
        method: "POST",
        headers: {
          "Content-Type":
            documentType === "cell"
              ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
              : documentType === "slide"
                ? "application/vnd.openxmlformats-officedocument.presentationml.presentation"
                : "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        },
        body: await content.arrayBuffer(),
      },
    );
    if (!response.ok) return { text: "", graphContext: "" };
    const payload = (await response.json()) as {
      text?: string;
      graphContext?: string;
    };
    const extracted = {
      text: payload.text || "",
      graphContext: payload.graphContext || "",
    };
    currentOfficeContentCache.set(session.token, extracted);
    return extracted;
  } catch {
    return { text: "", graphContext: "" };
  }
}

export async function extractCurrentOfficeDocumentText(documentType: string) {
  return (await extractCurrentOfficeContent(documentType)).text;
}

export async function extractCurrentOfficeGraphContext(
  documentType: string,
) {
  return (await extractCurrentOfficeContent(documentType)).graphContext;
}

export async function listCurrentDocumentVersions() {
  const localFileId = currentWorkspaceFileId();
  if (localFileId) {
    const [versions, record] = await Promise.all([
      listWorkspaceVersions(localFileId),
      getWorkspaceFile(localFileId),
    ]);
    let currentSha256 = "";
    if (record) {
      try {
        currentSha256 = await hashWorkspaceBlob(await record.handle.getFile());
      } catch {
        // A browser permission prompt must not be triggered just by opening the list.
      }
    }
    return versions.map(
      (version): DocumentVersionSummary => ({
        id: version.id,
        label: version.label,
        createdAt: new Date(version.createdAt).toISOString(),
        size: version.size,
        sha256: version.sha256,
        current: currentSha256 === version.sha256,
        source: "local",
      }),
    );
  }
  const session = await getEditorSession();
  if (!session || session.local) return [];
  const response = await fetch(
    editorSessionEndpoint(session, "versions"),
    { cache: "no-store" },
  );
  if (!response.ok) return [];
  return ((await response.json()) as DocumentVersionSummary[]).map(
    (version): DocumentVersionSummary => ({ ...version, source: "server" }),
  );
}

export async function loadCurrentDocumentVersion(
  version: DocumentVersionSummary,
  documentType: string,
) {
  const stamp = version.createdAt.replace(/[:.]/g, "-");
  const extension =
    documentType === "cell"
      ? "xlsx"
      : documentType === "slide"
        ? "pptx"
        : "docx";
  const type =
    documentType === "cell"
      ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
      : documentType === "slide"
        ? "application/vnd.openxmlformats-officedocument.presentationml.presentation"
        : "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
  if (version.source === "local") {
    const data = await loadWorkspaceVersionData(String(version.id));
    if (!data) throw new Error("浏览器本地历史版本已被清理");
    return new File([data], `本地历史版本-${stamp}.${extension}`, { type });
  }
  const session = await getEditorSession();
  if (!session || session.local) {
    throw new Error("本地文件暂时无法读取服务器历史版本");
  }
  const response = await fetch(
    editorSessionEndpoint(
      session,
      `versions/${version.id}/content`,
    ),
    { cache: "no-store" },
  );
  if (!response.ok) {
    throw new Error(`历史版本读取失败：HTTP ${response.status}`);
  }
  return new File(
    [await response.blob()],
    `历史版本-${stamp}.${extension}`,
    { type },
  );
}

export async function listCurrentAiTurns() {
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) return [];
    const response = await fetch(aiTurnEndpoint(session, "ai/turns"), {
      cache: "no-store",
    });
    if (response.status === 404 && session.local && attempt === 0) {
      await invalidateLocalAiSessionToken(session.token);
      continue;
    }
    if (!response.ok) {
      throw new Error(`AI 轮次读取失败：HTTP ${response.status}`);
    }
    return (await response.json()) as AiTurnSummary[];
  }
  return [];
}

export async function uploadAiTurnCheckpoint(
  turnId: string,
  checkpoint: Uint8Array,
) {
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) throw new Error("无法识别当前文档会话");
    const response = await fetch(
      aiTurnEndpoint(
        session,
        `ai/turns/${encodeURIComponent(turnId)}/checkpoint`,
      ),
      {
        method: "PUT",
        headers: {
          "Content-Type": "application/octet-stream",
        },
        body: new Blob([checkpoint as Uint8Array<ArrayBuffer>]),
      },
    );
    if (response.status === 404 && session.local && attempt === 0) {
      await invalidateLocalAiSessionToken(session.token);
      continue;
    }
    if (!response.ok) {
      throw new Error(`AI 轮次检查点保存失败：HTTP ${response.status}`);
    }
    return (await response.json()) as {
      turnId: string;
      status: string;
      size: number;
      sha256: string;
    };
  }
  throw new Error("AI 轮次检查点保存失败");
}

export async function saveAiTurnConversation(
  turnId: string,
  userText: string,
  assistantText: string,
) {
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) throw new Error("无法识别当前文档会话");
    const response = await fetch(
      aiTurnEndpoint(
        session,
        `ai/turns/${encodeURIComponent(turnId)}/conversation`,
      ),
      {
        method: "PUT",
        headers: {
          "Content-Type": "application/json",
        },
        body: JSON.stringify({ userText, assistantText }),
      },
    );
    if (response.status === 404 && session.local && attempt === 0) {
      await invalidateLocalAiSessionToken(session.token);
      continue;
    }
    if (!response.ok) {
      throw new Error(`AI 对话上下文保存失败：HTTP ${response.status}`);
    }
    return (await response.json()) as {
      turnId: string;
      status: string;
    };
  }
  throw new Error("AI 对话上下文保存失败");
}

export async function loadAiTurnCheckpoint(turnId: string) {
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) throw new Error("无法识别当前文档会话");
    const response = await fetch(
      aiTurnEndpoint(
        session,
        `ai/turns/${encodeURIComponent(turnId)}/checkpoint`,
      ),
      { cache: "no-store" },
    );
    if (response.status === 404 && session.local && attempt === 0) {
      await invalidateLocalAiSessionToken(session.token);
      continue;
    }
    if (!response.ok) {
      throw new Error(`AI 轮次检查点读取失败：HTTP ${response.status}`);
    }
    return new Uint8Array(await response.arrayBuffer());
  }
  throw new Error("AI 轮次检查点读取失败");
}

async function* streamEditorAi(
  endpoint: string,
  body: Record<string, unknown>,
  signal: AbortSignal,
): AsyncGenerator<AiStreamEvent> {
  for (let attempt = 0; attempt < 2; attempt += 1) {
    const session = await getEditorSession();
    if (!session) {
      throw new Error("无法从当前编辑器地址识别文档会话");
    }

    let emitted = false;
    try {
      for await (const event of streamAiEvents(
        editorSessionEndpoint(session, endpoint),
        body,
        signal,
      )) {
        emitted = true;
        yield event;
      }
      return;
    } catch (error) {
      if (
        !emitted &&
        session.local &&
        attempt === 0 &&
        error instanceof AiHttpError &&
        error.status === 404
      ) {
        await invalidateLocalAiSessionToken(session.token);
        continue;
      }
      throw error;
    }
  }
}

async function* streamAiEvents(
  endpoint: string,
  body: Record<string, unknown>,
  signal: AbortSignal,
): AsyncGenerator<AiStreamEvent> {
  const response = await fetch(
    endpoint,
    {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Accept: "application/x-ndjson",
      },
      body: JSON.stringify(body),
      signal,
    },
  );

  if (!response.ok) {
    let message = `AI 服务返回 HTTP ${response.status}`;
    try {
      const detail = (await response.json()) as {
        message?: string;
        error?: string;
      };
      message = detail.message || detail.error || message;
    } catch {
      // Keep the status-based message when the server does not return JSON.
    }
    throw new AiHttpError(response.status, message);
  }
  if (!response.body) {
    throw new Error("AI 服务没有返回流式内容");
  }

  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";

  try {
    while (true) {
      const { value, done } = await reader.read();
      buffer += decoder.decode(value, { stream: !done });

      let newline = buffer.indexOf("\n");
      while (newline >= 0) {
        const line = buffer.slice(0, newline).trim();
        buffer = buffer.slice(newline + 1);
        if (line) {
          const event = parseAiEvent(line);
          if (event) yield event;
        }
        newline = buffer.indexOf("\n");
      }

      if (done) break;
    }

    buffer += decoder.decode();
    if (buffer.trim()) {
      const event = parseAiEvent(buffer.trim());
      if (event) yield event;
    }
  } finally {
    reader.releaseLock();
  }
}

export function getAiFallbackBlocks(
  topic: string,
  format: WriterFormat,
): WriterBlock[] {
  return createWritingPlan(topic, format);
}

interface EditorSession {
  token: string;
  local: boolean;
}

class AiHttpError extends Error {
  constructor(
    readonly status: number,
    message: string,
  ) {
    super(message);
    this.name = "AiHttpError";
  }
}

function editorSessionEndpoint(session: EditorSession, path: string) {
  return `/api/sessions/${encodeURIComponent(session.token)}/${path}`;
}

function aiTurnEndpoint(session: EditorSession, path: string) {
  const endpoint = editorSessionEndpoint(session, path);
  const documentId = currentWorkspaceFileId();
  return documentId
    ? `${endpoint}?documentId=${encodeURIComponent(documentId)}`
    : endpoint;
}

function currentWorkspaceFileId() {
  if (typeof window === "undefined") return "";
  const pathname = window.location.pathname.replace(/\/+$/, "");
  if (!pathname.endsWith("/editor")) return "";
  return new URLSearchParams(window.location.search).get("fileId") || "";
}

async function getEditorSession(): Promise<EditorSession | null> {
  if (typeof window === "undefined") return null;
  const url = new URLSearchParams(window.location.search).get("url") || "";
  const match = url.match(/\/api\/sessions\/([^/]+)\/content/);
  if (match) {
    return {
      token: decodeURIComponent(match[1]),
      local: false,
    };
  }
  const pathname = window.location.pathname.replace(/\/+$/, "");
  if (pathname.endsWith("/editor") || pathname.endsWith("/workspace")) {
    localAiTokenPromise ||= createLocalAiSessionToken().catch((error) => {
      localAiTokenPromise = null;
      throw error;
    });
    return {
      token: await localAiTokenPromise,
      local: true,
    };
  }
  return null;
}

async function invalidateLocalAiSessionToken(staleToken: string) {
  const pendingToken = localAiTokenPromise;
  if (!pendingToken) return;
  try {
    const token = await pendingToken;
    if (token === staleToken && localAiTokenPromise === pendingToken) {
      localAiTokenPromise = null;
    }
  } catch {
    localAiTokenPromise = null;
  }
}

async function createLocalAiSessionToken() {
  const response = await fetch("/api/ai/local/session", {
    method: "POST",
    headers: { Accept: "application/json" },
  });
  if (!response.ok) {
    localAiTokenPromise = null;
    let message = "无法创建本地文件 AI 会话";
    try {
      const detail = (await response.json()) as { message?: string };
      message = detail.message || message;
    } catch {
      // Keep the generic message.
    }
    throw new Error(message);
  }
  const payload = (await response.json()) as { token?: string };
  if (!payload.token) {
    localAiTokenPromise = null;
    throw new Error("AI 服务没有返回本地会话 token");
  }
  return payload.token;
}

function parseAiEvent(line: string): AiStreamEvent | null {
  let value: unknown;
  try {
    value = JSON.parse(line);
  } catch {
    return null;
  }
  if (!value || typeof value !== "object") return null;
  const event = value as Record<string, unknown>;

  if (event.type === "meta") {
    return {
      type: "meta",
      provider: String(event.provider || "unknown"),
      model: String(event.model || "unknown"),
      fallback: Boolean(event.fallback),
    };
  }
  if (event.type === "block") {
    const block = normalizeWriterBlock(event.block);
    return block ? { type: "block", block } : null;
  }
  if (event.type === "reset_result") {
    return {
      type: "reset_result",
      reason: String(event.reason || "模型结果已重置"),
    };
  }
  if (event.type === "done") {
    return {
      type: "done",
      blocks: Number(event.blocks) || 0,
      turnId:
        typeof event.turnId === "string" && event.turnId.trim()
          ? event.turnId
          : undefined,
    };
  }
  if (event.type === "turn") {
    const turnId =
      typeof event.turnId === "string" ? event.turnId.trim() : "";
    return turnId
      ? {
          type: "turn",
          turnId,
          status: String(event.status || "running"),
        }
      : null;
  }
  if (event.type === "review") {
    const checks = Array.isArray(event.checks)
      ? event.checks.filter(
          (item): item is string => typeof item === "string" && Boolean(item.trim()),
        )
      : [];
    return {
      type: "review",
      source: String(event.source || "deepseek"),
      status: String(event.status || "passed"),
      summary: String(event.summary || "DeepSeek 已完成生成后自检"),
      checks,
    };
  }
  if (event.type === "progress") {
    return {
      type: "progress",
      source: String(event.source || "deepseek"),
      stage: String(event.stage || "working"),
      message: String(event.message || "DeepSeek 正在处理"),
    };
  }
  if (event.type === "trace") {
    return {
      type: "trace",
      source: String(event.source || "deepseek"),
      message: String(event.message || ""),
    };
  }
  if (event.type === "rule_proposal") {
    const proposal = normalizeRuleProposal(event.proposal);
    return proposal ? { type: "rule_proposal", proposal } : null;
  }
  if (event.type === "rule_example_evaluation") {
    const evaluation = normalizeRuleExampleEvaluation(event.evaluation);
    return evaluation
      ? { type: "rule_example_evaluation", evaluation }
      : null;
  }
  if (event.type === "error") {
    return {
      type: "error",
      code: String(event.code || "ai_error"),
      message: String(event.message || "AI 生成失败"),
    };
  }
  return null;
}

function normalizeRuleProposal(value: unknown): AiRuleProposal | null {
  if (!value || typeof value !== "object") return null;
  const proposal = value as Record<string, unknown>;
  const scope = proposal.scope;
  const severity = proposal.severity;
  const confidence = Number(proposal.confidence);
  const selector =
    proposal.selector &&
    typeof proposal.selector === "object" &&
    !Array.isArray(proposal.selector)
      ? (proposal.selector as Record<string, unknown>)
      : null;
  const assertions = Array.isArray(proposal.assertions)
    ? proposal.assertions.filter(
        (assertion): assertion is Record<string, unknown> =>
          Boolean(
            assertion &&
              typeof assertion === "object" &&
              typeof (assertion as Record<string, unknown>).kind === "string",
          ),
      )
    : [];
  if (
    typeof proposal.name !== "string" ||
    !proposal.name.trim() ||
    typeof proposal.description !== "string" ||
    !proposal.description.trim() ||
    !["single_region", "similar_regions", "section", "document"].includes(
      String(scope),
    ) ||
    !["info", "warning", "error"].includes(String(severity)) ||
    !Number.isFinite(confidence) ||
    confidence < 0 ||
    confidence > 1 ||
    !assertions.length
  ) {
    return null;
  }
  return {
    name: proposal.name.trim().slice(0, 80),
    description: proposal.description.trim().slice(0, 500),
    scope: scope as AiRuleProposal["scope"],
    severity: severity as AiRuleProposal["severity"],
    confidence,
    selector,
    assertions,
  };
}

function normalizeRuleExampleEvaluation(
  value: unknown,
): AiRuleExampleEvaluation | null {
  if (!value || typeof value !== "object") return null;
  const evaluation = value as Record<string, unknown>;
  const verdict = evaluation.verdict;
  const confidence = Number(evaluation.confidence);
  if (
    evaluation.kind !== "template_rule_example_evaluation" ||
    typeof evaluation.exampleId !== "string" ||
    !/^E[0-9]+$/.test(evaluation.exampleId) ||
    !["pass", "hit", "uncertain"].includes(String(verdict)) ||
    typeof evaluation.evidence !== "string" ||
    !evaluation.evidence.trim() ||
    typeof evaluation.matchedText !== "string" ||
    !evaluation.matchedText.trim() ||
    typeof evaluation.issue !== "string" ||
    !Number.isFinite(confidence) ||
    confidence < 0 ||
    confidence > 1
  ) {
    return null;
  }
  return {
    kind: "template_rule_example_evaluation",
    exampleId: evaluation.exampleId,
    verdict: verdict as AiRuleExampleEvaluation["verdict"],
    issue: evaluation.issue.trim().slice(0, 500),
    evidence: evaluation.evidence.trim().slice(0, 1_000),
    matchedText: evaluation.matchedText.trim().slice(0, 1_000),
    confidence,
  };
}

function normalizeWriterBlock(value: unknown): WriterBlock | null {
  if (!value || typeof value !== "object") return null;
  const block = value as Record<string, unknown>;
  const kind = block.kind;
  const sourceRef =
    typeof block.sourceRef === "string" && block.sourceRef.trim()
      ? block.sourceRef.trim()
      : undefined;

  if (kind === "title" || kind === "subtitle" || kind === "heading" || kind === "paragraph") {
    return typeof block.text === "string" && block.text.trim()
      ? { kind, text: block.text }
      : null;
  }
  if (kind === "bullets" || kind === "steps") {
    const items = Array.isArray(block.items)
      ? block.items.filter(
          (item): item is string => typeof item === "string" && Boolean(item.trim()),
        )
      : [];
    return items.length ? { kind, items } : null;
  }
  if (kind === "table") {
    const headers = Array.isArray(block.headers)
      ? block.headers.filter((item): item is string => typeof item === "string")
      : [];
    const rows = Array.isArray(block.rows)
      ? block.rows
          .filter(Array.isArray)
          .map((row) =>
            row.filter((item): item is string => typeof item === "string"),
          )
          .filter((row) => row.length > 0)
      : [];
    return headers.length && rows.length ? { kind, headers, rows } : null;
  }
  if (kind === "revision") {
    const severity =
      block.severity === "high" ||
      block.severity === "medium" ||
      block.severity === "low"
        ? block.severity
        : "medium";
    return typeof block.target === "string" &&
      typeof block.original === "string" &&
      typeof block.replacement === "string" &&
      typeof block.reason === "string" &&
      block.original.trim() &&
      block.replacement.trim()
      ? {
          kind,
          target: block.target,
          original: block.original,
          replacement: block.replacement,
          reason: block.reason,
          severity,
          sourceRef,
        }
      : null;
  }
  if (kind === "table_operation") {
    const operation = block.operation;
    const supported =
      operation === "add_row" ||
      operation === "remove_row" ||
      operation === "add_column" ||
      operation === "remove_column" ||
      operation === "set_cell";
    const table = Number(block.table);
    const position = Number(block.position);
    const row = Number(block.row);
    const column = Number(block.column);
    if (
      !supported ||
      !Number.isInteger(table) ||
      table < 1 ||
      table > 100 ||
      typeof block.reason !== "string" ||
      !block.reason.trim()
    ) {
      return null;
    }
    if (operation === "set_cell") {
      if (
        !Number.isInteger(row) ||
        row < 1 ||
        row > 1_000 ||
        !Number.isInteger(column) ||
        column < 1 ||
        column > 100 ||
        typeof block.text !== "string" ||
        !block.text.trim() ||
        Array.from(block.text).length > 2_000
      ) {
        return null;
      }
      return {
        kind,
        table,
        operation,
        row,
        column,
        text: block.text.trim(),
        reason: block.reason.trim(),
        sourceRef,
      };
    }
    if (
      !Number.isInteger(position) ||
      position < 1 ||
      position > 1_001
    ) {
      return null;
    }
    return {
      kind,
      table,
      operation,
      position,
      reason: block.reason.trim(),
      sourceRef,
    };
  }
  if (kind === "content_control") {
    const control = Number(block.control);
    if (
      !Number.isInteger(control) ||
      control < 1 ||
      control > 1_000 ||
      typeof block.tag !== "string" ||
      Array.from(block.tag).length > 128 ||
      typeof block.value !== "string" ||
      !block.value.trim() ||
      Array.from(block.value).length > 2_000 ||
      typeof block.reason !== "string" ||
      !block.reason.trim()
    ) {
      return null;
    }
    return {
      kind,
      control,
      tag: block.tag.trim(),
      anchor:
        typeof block.anchor === "string" && block.anchor.trim()
          ? block.anchor.trim()
          : undefined,
      value: block.value.trim(),
      reason: block.reason.trim(),
      sourceRef,
    };
  }
  return null;
}

