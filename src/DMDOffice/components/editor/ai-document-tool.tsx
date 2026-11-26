"use client";

import {
  AlignLeft,
  Check,
  Copy,
  Download,
  FileDiff,
  FileText,
  ListChecks,
  MapPin,
  MessageCircleQuestion,
  Plus,
  RefreshCw,
  Search,
  ShieldAlert,
  Sparkles,
  Table2,
  Tags,
  Upload,
  X,
} from "lucide-react";
import { useCallback, useEffect, useRef, useState } from "react";
import AiTraceDrawer from "@/components/editor/ai-trace-drawer";
import WriterBlockPreview, {
  writerBlocksToText,
} from "@/components/editor/writer-block-preview";
import {
  extractCurrentOfficeContent,
  extractDocxText,
  extractOfficeText,
  getCurrentDocumentSnapshotRevision,
  listCurrentAiTurns,
  listCurrentDocumentVersions,
  loadAiTurnCheckpoint,
  loadCurrentDocumentVersion,
  saveAiTurnConversation,
  streamAiDocument,
  uploadAiTurnCheckpoint,
  type AiDocumentAction,
  type AiTurnSummary,
  type DocumentVersionSummary,
} from "@/utils/editor/ai-client";
import {
  applyWordLayoutRepairPlan,
  captureWordContentControlState,
  captureWordEditorCheckpoint,
  captureWordTableAnchors,
  captureWordTableState,
  editWordTable,
  editWordContentControl,
  formatNewWordTablesForPagination,
  formatSelectedDrawingsForSquareWrap,
  formatWordHeadingsForPagination,
  formatWordLevelOneHeadingsForNewPages,
  formatWordTablesForPagination,
  getCurrentWordPage,
  getWordEditorRuntime,
  inspectWordLayoutRepairPlan,
  listWordContentControls,
  listWordTables,
  readWordContentControlContext,
  readWordDocumentContext,
  readWordTableContext,
  rejectWordParagraphRevisions,
  replaceWordParagraph,
  restoreWordContentControlState,
  restoreWordEditorCheckpoint,
  restoreWordTableState,
  undoLastWordEdit,
  type WordContentControlSnapshot,
  type WordContentControlSummary,
  type WordLayoutRepairPlan,
  type WordTableOperation,
  type WordTableSnapshot,
  type WordTableSummary,
} from "@/utils/editor/word-document";
import {
  locateOfficeReference,
  readOfficeDocumentContext,
  readOfficeSelectionContext,
} from "@/utils/editor/office-document";
import {
  evaluateActiveWordTemplateRules,
  templateRuleRuntimeBlocks,
} from "@/utils/editor/template-rule-runtime";
import {
  renderWriterBlocks,
  type WriterBlock,
} from "@/utils/editor/ai-writer";
import {
  getActiveTemplateRules,
  getActiveTemplateRulesForPrompt,
} from "@/utils/workspace-store";
import {
  buildDeterministicTextDiff,
  formatDeterministicDiff,
  type DeterministicTextDiff,
} from "@/utils/editor/text-diff";
import {
  buildTemplateSourceCatalog,
  emptyTemplateSourceCatalog,
  type TemplateSourceCatalog,
  type TemplateSourceField,
} from "@/utils/editor/template-source-structure";

type DocumentPhase = "idle" | "generating" | "preview" | "done" | "error";
type RevisionDecision =
  | "applying"
  | "submitted"
  | "rejected"
  | "reverting"
  | "reverted"
  | "stale"
  | "error";
type RevisionBlock = Extract<WriterBlock, { kind: "revision" }>;
type TableOperationBlock = Extract<
  WriterBlock,
  { kind: "table_operation" }
>;
type ContentControlBlock = Extract<
  WriterBlock,
  { kind: "content_control" }
>;

interface AiDocumentToolProps {
  open: boolean;
  onClose: () => void;
  documentType: string | null;
  canEdit: boolean;
  anchorX: number;
  anchorY: number;
}

const documentActions: Array<{
  action: AiDocumentAction;
  label: string;
  description: string;
  icon: typeof FileText;
}> = [
  {
    action: "summary",
    label: "全文总结",
    description: "提炼结论、风险与关键数据",
    icon: AlignLeft,
  },
  {
    action: "selection_summary",
    label: "选区总结",
    description: "只分析 Excel 当前选区或 PPT 选中对象/当前页",
    icon: MapPin,
  },
  {
    action: "review",
    label: "逐段审阅",
    description: "逐段比对原文与建议，接受或拒绝",
    icon: FileDiff,
  },
  {
    action: "qa",
    label: "全文问答",
    description: "基于文档内容提问，回答引用段落编号",
    icon: MessageCircleQuestion,
  },
  {
    action: "compare",
    label: "版本对比",
    description: "上传同格式的第二份文件，对比变化和风险",
    icon: Upload,
  },
  {
    action: "fact_check",
    label: "事实核查",
    description: "检查结论是否有文档依据或前后矛盾",
    icon: ShieldAlert,
  },
  {
    action: "issues",
    label: "查找问题",
    description: "检查矛盾、缺失和空泛内容",
    icon: Search,
  },
  {
    action: "terms",
    label: "统一术语",
    description: "统一名称、指标和日期口径",
    icon: Tags,
  },
  {
    action: "action_items",
    label: "提取行动项",
    description: "整理责任人、时限和验收要求",
    icon: ListChecks,
  },
  {
    action: "template_format",
    label: "模板检查",
    description: "检查标题、层级和表格格式",
    icon: Table2,
  },
  {
    action: "template_apply",
    label: "按模板修复",
    description: "按当前检查标准生成可逐条应用的修订",
    icon: Sparkles,
  },
  {
    action: "template_fill",
    label: "填写占位",
    description: "根据主题和字段要求填写模板占位内容",
    icon: Plus,
  },
  {
    action: "template_rebuild",
    label: "内容套模板",
    description: "上传源文档，只填充当前模板已有段落、表格和控件，保留复杂版式",
    icon: Upload,
  },
  {
    action: "table_edit",
    label: "AI 表格",
    description: "用自然语言描述行列、位置和单元格修改",
    icon: Table2,
  },
  {
    action: "template_controls",
    label: "填写控件",
    description: "填写文本、复选框、下拉框和日期内容控件",
    icon: ListChecks,
  },
  {
    action: "transaction_edit",
    label: "跨结构事务",
    description: "一次生成段落、表格和控件修改，失败时整体回退",
    icon: FileDiff,
  },
];

const nonWordActions = new Set<AiDocumentAction>([
  "summary",
  "selection_summary",
  "compare",
  "qa",
  "fact_check",
  "issues",
  "terms",
  "action_items",
]);

const editOnlyActions = new Set<AiDocumentAction>([
  "template_apply",
  "template_fill",
  "template_rebuild",
  "table_edit",
  "template_controls",
  "transaction_edit",
]);

function describeTableOperation(block: TableOperationBlock) {
  if (block.operation === "set_cell") {
    return `表格 ${block.table} · 第 ${block.row} 行第 ${block.column} 列写入“${block.text}”`;
  }
  const action = {
    add_row: "插入行",
    remove_row: "删除行",
    add_column: "插入列",
    remove_column: "删除列",
  }[block.operation];
  return `表格 ${block.table} · ${action} ${block.position}`;
}

function describeTransactionOperation(
  block: RevisionBlock | TableOperationBlock | ContentControlBlock,
) {
  if (block.kind === "revision") {
    return `${block.target} · 段落修订`;
  }
  if (block.kind === "table_operation") {
    return describeTableOperation(block);
  }
  return `控件 ${block.control} · ${block.tag} → ${block.value}`;
}

function toWordTableOperation(
  block: TableOperationBlock,
): WordTableOperation {
  return block.operation === "set_cell"
    ? {
        kind: "set_cell",
        row: block.row || 0,
        column: block.column || 0,
        text: block.text || "",
      }
    : {
        kind: block.operation,
        position: block.position || 0,
      };
}

function templateRebuildTargetKey(
  block: RevisionBlock | TableOperationBlock | ContentControlBlock,
) {
  if (block.kind === "revision") return `paragraph:${block.target}`;
  if (block.kind === "table_operation") {
    return block.operation === "set_cell"
      ? `table:${block.table}:${block.row}:${block.column}`
      : `table-structure:${block.table}:${block.operation}:${block.position}`;
  }
  return `control:${block.control}`;
}

function reconcileTemplateRebuildBatches(
  blocks: WriterBlock[],
  fields: TemplateSourceField[],
) {
  const sourceFields = new Map(fields.map((field, index) => [field.ref, { field, index }]));
  const selected = new Map<
    string,
    {
      block: RevisionBlock | TableOperationBlock | ContentControlBlock;
      sourcePriority: number;
      sourceIndex: number;
    }
  >();
  let operationCount = 0;
  for (const block of blocks) {
    if (
      block.kind !== "revision" &&
      block.kind !== "table_operation" &&
      block.kind !== "content_control"
    ) {
      continue;
    }
    operationCount += 1;
    const key = templateRebuildTargetKey(block);
    const source = block.sourceRef ? sourceFields.get(block.sourceRef) : null;
    const sourceIndex = source?.index ?? Number.MAX_SAFE_INTEGER;
    const sourcePriority = source
      ? templateRebuildSourcePriority(block, source.field.kind)
      : Number.MAX_SAFE_INTEGER;
    const current = selected.get(key);
    if (
      !current ||
      sourcePriority < current.sourcePriority ||
      (sourcePriority === current.sourcePriority &&
        sourceIndex < current.sourceIndex)
    ) {
      selected.set(key, { block, sourcePriority, sourceIndex });
    }
  }
  const selectedBlocks = new Set(
    [...selected.values()].map((item) => item.block),
  );
  return {
    blocks: blocks.filter(
      (block) =>
        block.kind !== "revision" &&
        block.kind !== "table_operation" &&
        block.kind !== "content_control"
          ? true
          : selectedBlocks.has(block),
    ),
    mergedTargetCount: Math.max(0, operationCount - selected.size),
  };
}

function templateRebuildSourcePriority(
  block: RevisionBlock | TableOperationBlock | ContentControlBlock,
  kind: TemplateSourceField["kind"],
) {
  if (block.kind === "content_control") {
    return { content_control: 0, table_cell: 1, heading: 2, paragraph: 3 }[
      kind
    ];
  }
  if (block.kind === "table_operation") {
    return { table_cell: 0, content_control: 1, heading: 2, paragraph: 3 }[
      kind
    ];
  }
  return { heading: 0, paragraph: 0, content_control: 2, table_cell: 3 }[
    kind
  ];
}

function contentControlTypeName(
  type: WordContentControlSummary["type"],
) {
  return {
    text: "文本",
    checkbox: "复选框",
    dropdown: "下拉框",
    date: "日期",
  }[type];
}

export default function AiDocumentTool({
  open,
  onClose,
  documentType,
  canEdit,
  anchorX,
  anchorY,
}: AiDocumentToolProps) {
  const [phase, setPhase] = useState<DocumentPhase>("idle");
  const [activeAction, setActiveAction] =
    useState<AiDocumentAction | null>(null);
  const [status, setStatus] = useState("选择一种文档级 AI 操作");
  const [blocks, setBlocks] = useState<WriterBlock[]>([]);
  const [reviewed, setReviewed] = useState(false);
  const [trace, setTrace] = useState<string[]>([]);
  const [traceOpen, setTraceOpen] = useState(false);
  const [startedAt, setStartedAt] = useState<number | null>(null);
  const [now, setNow] = useState(Date.now());
  const [documentStats, setDocumentStats] = useState<{
    paragraphs: number;
    characters: number;
    truncated: boolean;
    scope?: string;
  } | null>(null);
  const [supplementSummary, setSupplementSummary] = useState("");
  const [revisionDecisions, setRevisionDecisions] = useState<
    Record<string, RevisionDecision>
  >({});
  const [appliedRevisions, setAppliedRevisions] = useState<
    Array<{ key: string; block: RevisionBlock }>
  >([]);
  const [qaOpen, setQaOpen] = useState(false);
  const [qaQuestion, setQaQuestion] = useState("");
  const [compareOpen, setCompareOpen] = useState(false);
  const [compareBusy, setCompareBusy] = useState(false);
  const [compareFileName, setCompareFileName] = useState("");
  const [recentVersions, setRecentVersions] = useState<
    DocumentVersionSummary[]
  >([]);
  const [versionsBusy, setVersionsBusy] = useState(false);
  const [versionsError, setVersionsError] = useState("");
  const [recentTurns, setRecentTurns] = useState<AiTurnSummary[]>([]);
  const [turnsBusy, setTurnsBusy] = useState(false);
  const [turnsError, setTurnsError] = useState("");
  const [currentTurnId, setCurrentTurnId] = useState("");
  const [rollingBackTurnId, setRollingBackTurnId] = useState("");
  const [compareStats, setCompareStats] =
    useState<DeterministicTextDiff | null>(null);
  const [conversationHistory, setConversationHistory] = useState<string[]>([]);
  const [reviewFollowupOpen, setReviewFollowupOpen] = useState(false);
  const [reviewInstruction, setReviewInstruction] = useState("");
  const [templateFillOpen, setTemplateFillOpen] = useState(false);
  const [templateFillInstruction, setTemplateFillInstruction] = useState("");
  const [templateRebuildOpen, setTemplateRebuildOpen] = useState(false);
  const [templateRebuildBusy, setTemplateRebuildBusy] = useState(false);
  const [templateRebuildSourceName, setTemplateRebuildSourceName] =
    useState("");
  const [templateRebuildSourceText, setTemplateRebuildSourceText] =
    useState("");
  const [templateRebuildSourceSha256, setTemplateRebuildSourceSha256] =
    useState("");
  const [templateRebuildSourceCatalog, setTemplateRebuildSourceCatalog] =
    useState<TemplateSourceCatalog>(emptyTemplateSourceCatalog);
  const [templateRebuildInstruction, setTemplateRebuildInstruction] =
    useState("");
  const [templateRebuildMergedTargets, setTemplateRebuildMergedTargets] =
    useState(0);
  const [tableEditOpen, setTableEditOpen] = useState(false);
  const [tableEditInstruction, setTableEditInstruction] = useState("");
  const [transactionEditOpen, setTransactionEditOpen] = useState(false);
  const [transactionEditInstruction, setTransactionEditInstruction] =
    useState("");
  const [contentControlEditOpen, setContentControlEditOpen] =
    useState(false);
  const [contentControlInstruction, setContentControlInstruction] =
    useState("");
  const [contentControlToolsOpen, setContentControlToolsOpen] =
    useState(false);
  const [contentControls, setContentControls] = useState<
    WordContentControlSummary[]
  >([]);
  const [selectedContentControl, setSelectedContentControl] = useState(0);
  const [contentControlValue, setContentControlValue] = useState("");
  const [contentControlBusy, setContentControlBusy] = useState(false);
  const [contentControlStatus, setContentControlStatus] = useState("");
  const [tableToolsOpen, setTableToolsOpen] = useState(false);
  const [wordTables, setWordTables] = useState<WordTableSummary[]>([]);
  const [selectedTableIndex, setSelectedTableIndex] = useState(0);
  const [tableTargetRow, setTableTargetRow] = useState(1);
  const [tableTargetColumn, setTableTargetColumn] = useState(1);
  const [tableCellRow, setTableCellRow] = useState(1);
  const [tableCellColumn, setTableCellColumn] = useState(1);
  const [tableCellText, setTableCellText] = useState("");
  const [tableToolsBusy, setTableToolsBusy] = useState(false);
  const [tableToolsStatus, setTableToolsStatus] = useState("");
  const [layoutToolsOpen, setLayoutToolsOpen] = useState(false);
  const [layoutToolsBusy, setLayoutToolsBusy] = useState(false);
  const [layoutToolsStatus, setLayoutToolsStatus] = useState("");
  const [layoutRepairPlan, setLayoutRepairPlan] =
    useState<WordLayoutRepairPlan | null>(null);
  const [layoutIncludeLevelOne, setLayoutIncludeLevelOne] = useState(false);
  const [layoutIncludeSelectedDrawings, setLayoutIncludeSelectedDrawings] =
    useState(false);
  const [layoutIncludeUnwrappedDrawings, setLayoutIncludeUnwrappedDrawings] =
    useState(false);
  const [tableUndoTarget, setTableUndoTarget] =
    useState<WordTableSnapshot | null>(null);
  const [tablePlanApplying, setTablePlanApplying] = useState(false);
  const [tablePlanBefore, setTablePlanBefore] =
    useState<WordTableSnapshot | null>(null);
  const [tablePlanAppliedCount, setTablePlanAppliedCount] = useState(0);
  const [contentPlanApplying, setContentPlanApplying] = useState(false);
  const [contentPlanBefore, setContentPlanBefore] =
    useState<WordContentControlSnapshot | null>(null);
  const [contentPlanAppliedCount, setContentPlanAppliedCount] = useState(0);
  const [transactionPlanApplying, setTransactionPlanApplying] =
    useState(false);
  const [transactionPlanAppliedCount, setTransactionPlanAppliedCount] =
    useState(0);
  const controllerRef = useRef<AbortController | null>(null);
  const transactionCheckpointRef = useRef<Uint8Array | null>(null);
  const activeTurnIdRef = useRef("");
  const checkpointTurnRef = useRef("");
  const checkpointBytesRef = useRef<{
    turnId: string;
    bytes: Uint8Array;
  } | null>(null);
  const lastRunRef = useRef<{
    action: AiDocumentAction;
    question: string;
    compareText: string;
    instruction: string;
  } | null>(null);
  const resultCacheRef = useRef(
    new Map<
      string,
      {
        blocks: WriterBlock[];
        reviewed: boolean;
      }
    >(),
  );

  const reset = useCallback(() => {
    controllerRef.current?.abort();
    controllerRef.current = null;
    setPhase("idle");
    setActiveAction(null);
    setStatus("选择一种文档级 AI 操作");
    setBlocks([]);
    setReviewed(false);
    setTrace([]);
    setTraceOpen(false);
    setStartedAt(null);
    setSupplementSummary("");
    setRevisionDecisions({});
    setAppliedRevisions([]);
    setQaOpen(false);
    setQaQuestion("");
    setCompareOpen(false);
    setCompareBusy(false);
    setCompareFileName("");
    setRecentVersions([]);
    setVersionsBusy(false);
    setVersionsError("");
    setRecentTurns([]);
    setTurnsBusy(false);
    setTurnsError("");
    setCurrentTurnId("");
    setRollingBackTurnId("");
    activeTurnIdRef.current = "";
    checkpointTurnRef.current = "";
    checkpointBytesRef.current = null;
    setCompareStats(null);
    setReviewFollowupOpen(false);
    setReviewInstruction("");
    setTemplateFillOpen(false);
    setTemplateFillInstruction("");
    setTemplateRebuildOpen(false);
    setTemplateRebuildBusy(false);
    setTemplateRebuildSourceName("");
    setTemplateRebuildSourceText("");
    setTemplateRebuildSourceSha256("");
    setTemplateRebuildInstruction("");
    setTemplateRebuildMergedTargets(0);
    setTableEditOpen(false);
    setTableEditInstruction("");
    setTransactionEditOpen(false);
    setTransactionEditInstruction("");
    setContentControlEditOpen(false);
    setContentControlInstruction("");
    setContentControlToolsOpen(false);
    setContentControls([]);
    setSelectedContentControl(0);
    setContentControlValue("");
    setContentControlBusy(false);
    setContentControlStatus("");
    setTableToolsOpen(false);
    setWordTables([]);
    setSelectedTableIndex(0);
    setTableTargetRow(1);
    setTableTargetColumn(1);
    setTableCellRow(1);
    setTableCellColumn(1);
    setTableCellText("");
    setTableToolsBusy(false);
    setTableToolsStatus("");
    setLayoutToolsOpen(false);
    setLayoutToolsBusy(false);
    setLayoutToolsStatus("");
    setLayoutRepairPlan(null);
    setLayoutIncludeLevelOne(false);
    setLayoutIncludeSelectedDrawings(false);
    setLayoutIncludeUnwrappedDrawings(false);
    setTablePlanApplying(false);
    setTablePlanBefore(null);
    setTablePlanAppliedCount(0);
    setContentPlanApplying(false);
    setContentPlanBefore(null);
    setContentPlanAppliedCount(0);
    setTransactionPlanApplying(false);
    setTransactionPlanAppliedCount(0);
    transactionCheckpointRef.current = null;
    setTemplateRebuildMergedTargets(0);
  }, []);

  useEffect(() => {
    if (!open) {
      reset();
      return;
    }
    const context = readOfficeDocumentContext(documentType);
    setDocumentStats(
      context
        ? {
            paragraphs: context.paragraphs.length,
            characters: context.sourceCharacterCount,
            truncated: context.truncated,
            scope: context.scope?.label,
          }
        : null,
    );
    if (context) {
      const storageKey = conversationHistoryStorageKey(context.title);
      const localHistory = readConversationHistory(storageKey);
      setConversationHistory(localHistory);
      void listCurrentAiTurns()
        .then((turns) => {
          const persisted = turns
            .filter(
              (turn) =>
                isConversationHistoryAction(turn.action) &&
                turn.status === "completed" &&
                Boolean(turn.assistantText?.trim()),
            )
            .slice(0, 6)
            .reverse()
            .map(
              (turn) =>
                `用户：${turn.userText?.trim() || turn.instruction}\nAI：${turn.assistantText?.trim() || ""}`,
            );
          if (!persisted.length) return;
          setConversationHistory(persisted);
          writeConversationHistory(storageKey, persisted);
        })
        .catch((error) => {
          console.warn("Failed to restore persisted AI conversation", error);
        });
    }
  }, [documentType, open, reset]);

  useEffect(() => {
    if (phase !== "generating") return;
    const timer = window.setInterval(() => setNow(Date.now()), 500);
    return () => window.clearInterval(timer);
  }, [phase]);

  useEffect(() => {
    return () => controllerRef.current?.abort();
  }, []);

  useEffect(() => {
    if (!open) return;
    const handleEscape = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.preventDefault();
      event.stopImmediatePropagation();
      onClose();
    };
    window.addEventListener("keydown", handleEscape, true);
    return () => {
      window.removeEventListener("keydown", handleEscape, true);
    };
  }, [onClose, open]);

  const refreshRecentTurns = useCallback(async () => {
    setTurnsBusy(true);
    setTurnsError("");
    try {
      setRecentTurns(await listCurrentAiTurns());
    } catch (error) {
      setTurnsError(
        error instanceof Error ? error.message : "读取 AI 轮次失败",
      );
    } finally {
      setTurnsBusy(false);
    }
  }, []);

  useEffect(() => {
    if (open) void refreshRecentTurns();
  }, [open, refreshRecentTurns]);

  const rollbackAiTurn = useCallback(
    async (turn: AiTurnSummary) => {
      if (!turn.checkpointReady || rollingBackTurnId) return;
      setRollingBackTurnId(turn.id);
      setStatus("正在恢复 AI 轮次检查点");
      try {
        const checkpoint = await loadAiTurnCheckpoint(turn.id);
        await restoreWordEditorCheckpoint(checkpoint);
        setBlocks([]);
        setAppliedRevisions([]);
        setRevisionDecisions({});
        setTablePlanBefore(null);
        setTablePlanAppliedCount(0);
        setContentPlanBefore(null);
        setContentPlanAppliedCount(0);
        setTransactionPlanAppliedCount(0);
        transactionCheckpointRef.current = null;
        setPhase("done");
        setStatus("已回退到该 AI 轮次应用前");
        await refreshRecentTurns();
      } catch (error) {
        setPhase("error");
        setStatus(
          error instanceof Error ? error.message : "AI 轮次回退失败",
        );
      } finally {
        setRollingBackTurnId("");
      }
    },
    [refreshRecentTurns, rollingBackTurnId],
  );

  useEffect(() => {
    const control = contentControls.find(
      (item) => item.index === selectedContentControl,
    );
    setContentControlValue(control?.value || "");
  }, [contentControls, selectedContentControl]);

  const runAction = useCallback(
    async (
      action: AiDocumentAction,
      questionOverride = "",
      compareTextOverride = "",
      reviewInstructionOverride = "",
      forceRefresh = false,
    ) => {
    setLayoutToolsOpen(false);
    const selectionMode = action === "selection_summary";
    const context = selectionMode
      ? readOfficeSelectionContext(documentType)
      : readOfficeDocumentContext(documentType);
    if (!context) {
      setActiveAction(action);
      setPhase("error");
      if (selectionMode) setDocumentStats(null);
      setStatus(
        selectionMode
          ? documentType === "cell"
            ? "请先在 Excel 中选择一个包含内容的单元格范围"
            : "请先切换到包含内容的 PPT 页面，或选中一个带文字的对象"
          : "暂时无法读取文档结构，请等文档加载完成后重试",
      );
      return;
    }
    activeTurnIdRef.current = "";
    checkpointTurnRef.current = "";
    setCurrentTurnId("");

    const question =
      action === "qa" ? questionOverride.trim() : "";
    if (action === "qa" && !question) {
      setQaOpen(true);
      return;
    }
    const compareText =
      action === "compare" ? compareTextOverride.trim() : "";
    if (action === "compare" && !compareText) {
      setCompareOpen(true);
      return;
    }
    if (
      action === "template_fill" &&
      !reviewInstructionOverride.trim()
    ) {
      setTemplateFillOpen(true);
      return;
    }
    if (
      action === "template_rebuild" &&
      !reviewInstructionOverride.trim()
    ) {
      setTemplateRebuildOpen(true);
      return;
    }
    if (action === "table_edit" && !reviewInstructionOverride.trim()) {
      setTableEditOpen(true);
      return;
    }
    if (
      action === "transaction_edit" &&
      !reviewInstructionOverride.trim()
    ) {
      setTransactionEditOpen(true);
      return;
    }
    if (
      action === "template_controls" &&
      !reviewInstructionOverride.trim()
    ) {
      setContentControlEditOpen(true);
      return;
    }
    lastRunRef.current = {
      action,
      question: questionOverride,
      compareText: compareTextOverride,
      instruction: reviewInstructionOverride,
    };
    const shouldReadGraphContext =
      action !== "selection_summary" &&
      action !== "review" &&
      action !== "template_apply" &&
      action !== "template_fill" &&
      action !== "template_rebuild" &&
      action !== "table_edit" &&
      action !== "template_controls" &&
      action !== "transaction_edit";
    const currentOfficeContent = shouldReadGraphContext
      ? await extractCurrentOfficeContent(documentType || "word")
      : { text: "", graphContext: "" };
    const currentOfficeText = currentOfficeContent.text;
    const deterministicDiff =
      action === "compare"
        ? buildDeterministicTextDiff(
            currentOfficeText ||
              context.paragraphs.map((paragraph) => paragraph.text).join("\n"),
            compareText,
          )
        : null;
    const compareDiff = deterministicDiff
      ? formatDeterministicDiff(deterministicDiff)
      : "";
    setCompareStats(deterministicDiff);
    const instruction =
      action === "review" ||
      action === "template_apply" ||
      action === "template_fill" ||
      action === "template_rebuild" ||
      action === "table_edit" ||
      action === "template_controls" ||
      action === "transaction_edit"
        ? reviewInstructionOverride.trim()
        : question;
    const history =
      action === "qa" ||
      action === "review" ||
      action === "template_apply" ||
      action === "template_fill" ||
      action === "table_edit" ||
      action === "template_controls" ||
      action === "transaction_edit"
        ? conversationHistory.join("\n\n")
        : "";
    const usesTemplateRules =
      action === "template_format" ||
      action === "template_apply" ||
      action === "template_fill" ||
      action === "template_rebuild";
    const activeTemplateRules = usesTemplateRules
      ? await getActiveTemplateRulesForPrompt()
      : "";
    const activeRuleSet =
      action === "template_format" || action === "template_apply"
        ? await getActiveTemplateRules()
        : null;
    const runtimeRuleResults =
      action === "template_format" && activeRuleSet?.rules.length
        ? evaluateActiveWordTemplateRules(activeRuleSet.rules)
        : [];
    const promptRules = activeTemplateRules;
    const graphContext = shouldReadGraphContext
      ? annotateFootnoteReferenceLocations(
          currentOfficeContent.graphContext,
          context.paragraphs,
        )
      : "";
    setSupplementSummary(summarizeSupplementContext(graphContext));
    const baseAnalysisText =
      action === "table_edit"
        ? `${context.text}\n\n以下是可编辑表格的完整结构和 1-based 位置：\n${readWordTableContext()}`
        : action === "template_controls"
          ? `${context.text}\n\n以下是 Word 内容控件和 1-based 控件序号：\n${readWordContentControlContext()}`
          : action === "transaction_edit" ||
              action === "template_rebuild"
            ? `${context.text}\n\n以下是可编辑表格的完整结构和 1-based 位置：\n${readWordTableContext()}\n\n以下是 Word 内容控件和 1-based 控件序号：\n${readWordContentControlContext()}`
          : context.text;
    const analysisText = graphContext
      ? `以下是 Rust 从图表、SmartArt、脚注和嵌入对象中提取的结构化信息：\n${graphContext}\n\n以下是文档正文和原始位置编号：\n${baseAnalysisText}`
      : baseAnalysisText;
    const sourceCacheKey =
      action === "template_rebuild"
        ? hashText(
            `${templateRebuildSourceName}|${templateRebuildSourceText}|${JSON.stringify(
              templateRebuildSourceCatalog.fields,
            )}|${templateRebuildSourceSha256}`,
          )
        : "";
    const cacheKey = `${action}|${question}|${instruction}|${compareText ? hashText(compareText) : ""}|${hashText(compareDiff)}|${hashText(history)}|${hashText(promptRules)}|${context.title}|${context.sourceCharacterCount}|${getCurrentDocumentSnapshotRevision()}|${sourceCacheKey}|${hashText(
      analysisText,
    )}`;
    const cached = resultCacheRef.current.get(cacheKey);
    if (cached && !forceRefresh) {
      setActiveAction(action);
      setBlocks(cached.blocks);
      setReviewed(cached.reviewed);
      setPhase("preview");
      setStatus("已使用当前文档快照的分析结果");
      setRevisionDecisions({});
      setAppliedRevisions([]);
      setTablePlanBefore(null);
      setTablePlanAppliedCount(0);
      setContentPlanBefore(null);
      setContentPlanAppliedCount(0);
      setTransactionPlanAppliedCount(0);
      transactionCheckpointRef.current = null;
      setDocumentStats({
        paragraphs: context.paragraphs.length,
        characters: context.sourceCharacterCount,
        truncated: context.truncated,
        scope: context.scope?.label,
      });
      return;
    }

    const controller = new AbortController();
    controllerRef.current?.abort();
    controllerRef.current = controller;
    setActiveAction(action);
    setPhase("generating");
    setStatus("正在读取文档结构");
    setBlocks([]);
    setReviewed(false);
    setTrace([]);
    setTraceOpen(false);
    setStartedAt(Date.now());
    setNow(Date.now());
    setDocumentStats({
      paragraphs: context.paragraphs.length,
      characters: context.sourceCharacterCount,
      truncated: context.truncated,
      scope: context.scope?.label,
    });
    setRevisionDecisions({});
    setAppliedRevisions([]);
    setTablePlanBefore(null);
    setTablePlanAppliedCount(0);
    setContentPlanBefore(null);
    setContentPlanAppliedCount(0);
    setTransactionPlanAppliedCount(0);
    transactionCheckpointRef.current = null;
    setTemplateRebuildMergedTargets(0);

    let reviewSummary = "";
    let noActionResult = "";
    let resultCacheHit = false;
    let evidenceCacheHit = false;
    let fastRetrievalUsed = false;
    let mergedTemplateTargetCount = 0;
    const runtimeBlocks = templateRuleRuntimeBlocks(runtimeRuleResults);
    const nextBlocks: WriterBlock[] = [...runtimeBlocks];
    if (runtimeBlocks.length) setBlocks([...nextBlocks]);
    try {
      for await (const event of streamAiDocument(
        action,
        {
          documentType: documentType || "word",
          title: context.title,
          text: analysisText,
          truncated: context.truncated,
          rules: promptRules || undefined,
          question: instruction,
          compareText,
          compareDiff,
          history,
          forceRefresh,
          sourceText:
            action === "template_rebuild"
              ? templateRebuildSourceText.slice(0, 12_000)
              : undefined,
          sourceName:
            action === "template_rebuild"
              ? templateRebuildSourceName
              : undefined,
          sourceFields:
            action === "template_rebuild"
              ? templateRebuildSourceCatalog.fields
              : undefined,
          sourceSha256:
            action === "template_rebuild"
              ? templateRebuildSourceSha256
              : undefined,
        },
        controller.signal,
      )) {
        if (event.type === "progress") {
          if (event.stage === "map_reduce_result_cache_hit") {
            resultCacheHit = true;
          }
          if (event.stage === "map_reduce_cache_hit") {
            evidenceCacheHit = true;
          }
          if (event.stage === "qa_fast_retrieval") {
            fastRetrievalUsed = true;
          }
          setStatus(event.message);
          if (event.stage === "no_action") {
            noActionResult = event.message;
          }
        } else if (event.type === "turn") {
          activeTurnIdRef.current = event.turnId;
          setCurrentTurnId(event.turnId);
        } else if (event.type === "block") {
          nextBlocks.push(event.block);
          const shouldShowImmediately =
            ((action === "review" ||
              action === "template_apply" ||
              action === "template_fill" ||
              action === "template_rebuild") &&
              event.block.kind === "revision") ||
            (action === "table_edit" &&
              event.block.kind === "table_operation") ||
            (action === "template_controls" &&
              event.block.kind === "content_control") ||
            ((action === "transaction_edit" ||
              action === "template_rebuild") &&
              (event.block.kind === "revision" ||
                event.block.kind === "table_operation" ||
                event.block.kind === "content_control"));
          if (shouldShowImmediately) {
            setBlocks([...nextBlocks]);
          }
        } else if (event.type === "review") {
          reviewSummary = event.summary;
        } else if (event.type === "trace") {
          setTrace((current) => [...current, event.message]);
        } else if (event.type === "reset_result") {
          nextBlocks.splice(0, nextBlocks.length, ...runtimeBlocks);
          setBlocks([...nextBlocks]);
          setReviewed(false);
          setRevisionDecisions({});
          setTablePlanBefore(null);
          setTablePlanAppliedCount(0);
          setContentPlanBefore(null);
          setContentPlanAppliedCount(0);
          setTransactionPlanAppliedCount(0);
          transactionCheckpointRef.current = null;
          setStatus(event.reason);
        } else if (event.type === "error") {
          throw new Error(event.message);
        } else if (event.type === "done" && event.turnId) {
          activeTurnIdRef.current = event.turnId;
          setCurrentTurnId(event.turnId);
        }
      }
      if (
        action === "template_rebuild" &&
        templateRebuildSourceCatalog.fields.length > 0
      ) {
        const reconciled = reconcileTemplateRebuildBatches(
          nextBlocks,
          templateRebuildSourceCatalog.fields,
        );
        nextBlocks.splice(0, nextBlocks.length, ...reconciled.blocks);
        mergedTemplateTargetCount = reconciled.mergedTargetCount;
        setTemplateRebuildMergedTargets(mergedTemplateTargetCount);
      }
      if (!nextBlocks.length && noActionResult) {
        if (activeTurnIdRef.current) {
          const userText = question || instruction || action;
          const entry = `用户：${userText}\nAI：${noActionResult}`;
          setConversationHistory((current) => {
            const updated = [...current, entry].slice(-6);
            writeConversationHistory(
              conversationHistoryStorageKey(context.title),
              updated,
            );
            return updated;
          });
          try {
            await saveAiTurnConversation(
              activeTurnIdRef.current,
              userText,
              noActionResult,
            );
          } catch (error) {
            console.warn("Failed to persist no-action conversation", error);
          }
        }
        setBlocks([]);
        setReviewed(false);
        setRevisionDecisions({});
        setAppliedRevisions([]);
        setPhase("done");
        setStatus(noActionResult);
        void refreshRecentTurns();
        return;
      }
      if (!nextBlocks.length) {
        throw new Error("AI 没有返回可显示的文档分析");
      }
      if (
        action === "template_fill" &&
        !nextBlocks.some((block) => block.kind === "revision")
      ) {
        throw new Error("未找到可填写的模板占位字段");
      }
      if (
        action === "table_edit" &&
        !nextBlocks.some((block) => block.kind === "table_operation")
      ) {
        throw new Error("AI 没有返回可执行的表格操作，请把目标行、列和位置写得更具体");
      }
      if (
        action === "template_controls" &&
        !nextBlocks.some((block) => block.kind === "content_control")
      ) {
        throw new Error("AI 没有返回可填写的内容控件，请明确要填写的字段");
      }
      if (action === "transaction_edit" || action === "template_rebuild") {
        const transactionKinds = new Set(
          nextBlocks.flatMap((block) =>
            block.kind === "revision" ||
            block.kind === "table_operation" ||
            block.kind === "content_control"
              ? [block.kind]
              : [],
          ),
        );
        if (action === "template_rebuild" && transactionKinds.size < 1) {
          throw new Error(
            "模板套用没有返回可执行的段落、表格或控件填充操作",
          );
        }
        if (
          action === "template_rebuild" &&
          listWordContentControls().length > 0 &&
          !transactionKinds.has("content_control")
        ) {
          throw new Error(
            "当前模板含内容控件，但计划没有填写控件；为避免破坏控件结构，已拒绝整段覆盖方案",
          );
        }
        if (
          action === "template_rebuild" &&
          nextBlocks.some(
            (block) =>
              block.kind === "table_operation" &&
              block.operation !== "set_cell",
          )
        ) {
          throw new Error(
            "模板套用只能填写现有表格单元格；增删行列会破坏模板结构，已拒绝整个计划",
          );
        }
        if (
          action === "template_rebuild" &&
          templateRebuildSourceCatalog.fields.length > 0
        ) {
          const sourceRefs = new Set(
            templateRebuildSourceCatalog.fields.map((field) => field.ref),
          );
          const transactionBlocks = nextBlocks.filter(
            (block) =>
              block.kind === "revision" ||
              block.kind === "table_operation" ||
              block.kind === "content_control",
          );
          if (transactionBlocks.some((block) => !block.sourceRef)) {
            throw new Error(
              "模板套用操作缺少源字段来源，无法生成可信的未映射清单，已拒绝应用",
            );
          }
          if (
            transactionBlocks.some(
              (block) => block.sourceRef && !sourceRefs.has(block.sourceRef),
            )
          ) {
            throw new Error(
              "模板套用操作引用了源文件结构中不存在的字段，已拒绝应用",
            );
          }
        }
        if (action === "transaction_edit" && transactionKinds.size < 2) {
          throw new Error(
            "跨结构事务至少需要同时包含两种段落、表格或控件操作，请把要求写得更具体",
          );
        }
      }
      setBlocks(nextBlocks);
      setReviewed(Boolean(reviewSummary));
      if (mergedTemplateTargetCount > 0) {
        setStatus(
          `已完成跨批次源字段映射；${mergedTemplateTargetCount} 个重复目标按源文件顺序自动去重`,
        );
      }
      if (
        action === "qa" ||
        action === "review" ||
        action === "template_apply" ||
        action === "template_fill" ||
        action === "table_edit" ||
        action === "template_controls"
      ) {
        const userText =
          action === "qa"
            ? question
            : instruction ||
              (action === "template_apply"
                ? "按当前模板标准修复全文"
                : action === "template_fill"
                  ? "填写模板占位字段"
                  : action === "table_edit" || action === "template_controls"
                    ? instruction
                    : "逐段审阅全文");
        const assistantText = writerBlocksToText(nextBlocks);
        setConversationHistory((current) => {
          const updated = [
            ...current,
            `用户：${userText}\nAI：${assistantText}`,
          ].slice(-6);
          writeConversationHistory(
            conversationHistoryStorageKey(context.title),
            updated,
          );
          return updated;
        });
        if (activeTurnIdRef.current) {
          try {
            await saveAiTurnConversation(
              activeTurnIdRef.current,
              userText,
              assistantText,
            );
          } catch (error) {
            console.warn("Failed to persist AI conversation", error);
          }
        }
      } else if (activeTurnIdRef.current) {
        const userText =
          question ||
          instruction ||
          documentActions.find((item) => item.action === action)?.label ||
          action;
        try {
          await saveAiTurnConversation(
            activeTurnIdRef.current,
            userText,
            writerBlocksToText(nextBlocks),
          );
        } catch (error) {
          console.warn("Failed to persist AI conversation", error);
        }
      }
      setRevisionDecisions({});
      setAppliedRevisions([]);
      if (resultCacheRef.current.size >= 5) {
        const oldestKey = resultCacheRef.current.keys().next().value;
        if (oldestKey) resultCacheRef.current.delete(oldestKey);
      }
      resultCacheRef.current.set(cacheKey, {
        blocks: nextBlocks,
        reviewed: Boolean(reviewSummary),
      });
      setPhase("preview");
      void refreshRecentTurns();
      const cacheLabel = resultCacheHit
        ? "（完整结果缓存 · 30 分钟）"
        : evidenceCacheHit
          ? "（Map 证据缓存）"
          : fastRetrievalUsed
            ? "（全文分层检索）"
          : "";
      setStatus(
        reviewSummary
          ? `DeepSeek 已完成文档分析：${reviewSummary}${cacheLabel}`
          : `DeepSeek 已完成文档分析${cacheLabel}`,
      );
    } catch (error) {
      if (controller.signal.aborted) return;
      if (runtimeRuleResults.length) {
        setBlocks([
          ...templateRuleRuntimeBlocks(runtimeRuleResults),
          ...nextBlocks,
        ]);
        setReviewed(false);
      }
      setPhase("error");
      setStatus(
        `${
          error instanceof Error ? error.message : "文档分析失败"
        }${runtimeRuleResults.length ? "；已保留本地确定性规则结果" : ""}`,
      );
    }
    },
    [
      conversationHistory,
      documentType,
      refreshRecentTurns,
      templateRebuildSourceCatalog,
      templateRebuildSourceName,
      templateRebuildSourceSha256,
      templateRebuildSourceText,
    ],
  );

  const ensureTurnCheckpoint = useCallback(async () => {
    const turnId = activeTurnIdRef.current;
    if (!turnId) {
      throw new Error("AI 轮次尚未建立，不能安全应用修改");
    }
    if (checkpointTurnRef.current === turnId) return turnId;
    const cached = checkpointBytesRef.current;
    if (cached?.turnId === turnId) {
      checkpointTurnRef.current = turnId;
      return turnId;
    }
    setStatus("正在创建本轮应用前的检查点");
    const checkpoint = await captureWordEditorCheckpoint();
    await uploadAiTurnCheckpoint(turnId, checkpoint);
    checkpointBytesRef.current = { turnId, bytes: checkpoint };
    checkpointTurnRef.current = turnId;
    return turnId;
  }, []);

  const acceptRevision = useCallback(
    async (
      key: string,
      revision: Extract<WriterBlock, { kind: "revision" }>,
    ) => {
      try {
        await ensureTurnCheckpoint();
      } catch (error) {
        setRevisionDecisions((current) => ({ ...current, [key]: "error" }));
        setPhase("error");
        setStatus(
          error instanceof Error ? error.message : "AI 轮次检查点创建失败",
        );
        return;
      }
      setRevisionDecisions((current) => ({
        ...current,
        [key]: "applying",
      }));
      const style =
        activeAction === "template_apply" ||
        activeAction === "template_fill" ||
        activeAction === "template_rebuild"
          ? await getTemplateReplacementStyle(revision.target)
          : undefined;
      const result = await replaceWordParagraph(
        revision.target,
        revision.original,
        revision.replacement,
        style,
      );
      setRevisionDecisions((current) => ({
        ...current,
        [key]: result.ok
          ? "submitted"
          : result.stale
            ? "stale"
            : "error",
      }));
      setStatus(result.message);
      if (result.ok) {
        setAppliedRevisions((current) =>
          current.some((item) => item.key === key)
            ? current
            : [...current, { key, block: revision }],
        );
      }
    },
    [activeAction, ensureTurnCheckpoint],
  );

  const revertRevision = useCallback(
    async (key: string, revision: RevisionBlock) => {
      setRevisionDecisions((current) => ({
        ...current,
        [key]: "reverting",
      }));
      if (
        await rejectWordParagraphRevisions(
          revision.target,
          revision.original,
        )
      ) {
        setRevisionDecisions((current) => ({
          ...current,
          [key]: "reverted",
        }));
        setStatus(`${revision.target} 已拒绝 Word 修订并恢复原文`);
        setAppliedRevisions((current) =>
          current.filter((item) => item.key !== key),
        );
        return;
      }
      const style =
        activeAction === "template_apply" ||
        activeAction === "template_fill" ||
        activeAction === "template_rebuild"
          ? await getTemplateReplacementStyle(revision.target)
          : undefined;
      const result = await replaceWordParagraph(
        revision.target,
        revision.replacement,
        revision.original,
        style,
      );
      setRevisionDecisions((current) => ({
        ...current,
        [key]: result.ok ? "reverted" : "error",
      }));
      setStatus(result.ok ? `${revision.target} 已撤销` : result.message);
      if (result.ok) {
        setAppliedRevisions((current) =>
          current.filter((item) => item.key !== key),
        );
      }
    },
    [activeAction],
  );

  const revertAllRevisions = useCallback(async () => {
    for (const item of [...appliedRevisions].reverse()) {
      await revertRevision(item.key, item.block);
    }
  }, [appliedRevisions, revertRevision]);

  const rejectRevision = useCallback((key: string) => {
    setRevisionDecisions((current) => ({
      ...current,
      [key]: "rejected",
    }));
    setStatus("已拒绝该段建议");
  }, []);

  const refreshRecentVersions = useCallback(async () => {
    setVersionsBusy(true);
    setVersionsError("");
    try {
      setRecentVersions(await listCurrentDocumentVersions());
    } catch (error) {
      setVersionsError(
        error instanceof Error ? error.message : "读取历史版本失败",
      );
    } finally {
      setVersionsBusy(false);
    }
  }, []);

  useEffect(() => {
    if (compareOpen) void refreshRecentVersions();
  }, [compareOpen, refreshRecentVersions]);

  const invalidateTemplateRebuildPlan = useCallback(() => {
    controllerRef.current?.abort();
    controllerRef.current = null;
    activeTurnIdRef.current = "";
    checkpointTurnRef.current = "";
    checkpointBytesRef.current = null;
    transactionCheckpointRef.current = null;
    setBlocks([]);
    setReviewed(false);
    setPhase("idle");
    setTrace([]);
    setTraceOpen(false);
    setCurrentTurnId("");
    setAppliedRevisions([]);
    setTransactionPlanApplying(false);
    setTransactionPlanAppliedCount(0);
    setTemplateRebuildMergedTargets(0);
  }, []);

  const selectTemplateRebuildSource = useCallback(async (file: File) => {
    invalidateTemplateRebuildPlan();
    setTemplateRebuildBusy(true);
    setTemplateRebuildSourceName(file.name);
    setStatus("正在读取源内容与结构化标题、表格和字段");
    try {
      let text = "";
      let catalog = emptyTemplateSourceCatalog();
      if (file.name.toLowerCase().endsWith(".docx")) {
        const extracted = await extractDocxText(file);
        text = extracted.text;
        catalog = buildTemplateSourceCatalog(extracted.structure);
        setTemplateRebuildSourceSha256(
          extracted.analysis?.documentSha256 || "",
        );
      } else {
        text = await file.text();
        setTemplateRebuildSourceSha256("");
      }
      const normalized = text.trim();
      if (!normalized) throw new Error("源文件没有可用文字");
      setTemplateRebuildSourceText(normalized);
      setTemplateRebuildSourceCatalog(catalog);
      const structureSummary = catalog.fields.length
        ? `；结构化识别 ${catalog.counts.heading} 个标题、${catalog.counts.paragraph} 个段落、${catalog.counts.table_cell} 个表格单元格和 ${catalog.counts.content_control} 个内容控件${
            catalog.truncated
              ? "，解析器已达到安全上限"
              : "，将按确定性批次完整参与映射"
          }`
        : "；未获得可用的 DOCX 结构，将只使用纯文本";
      setStatus(
        normalized.length > 12_000
          ? `源内容较长，正文只传递前 12,000 字${structureSummary}${
              catalog.truncated ? "；源结构已截断，未映射清单不完整" : ""
            }`
          : `已读取源内容：${normalized.length.toLocaleString()} 字${structureSummary}`,
      );
    } catch (error) {
      setTemplateRebuildSourceText("");
      setTemplateRebuildSourceSha256("");
      setTemplateRebuildSourceCatalog(emptyTemplateSourceCatalog());
      setPhase("error");
      setStatus(
        error instanceof Error ? error.message : "读取源内容失败",
      );
    } finally {
      setTemplateRebuildBusy(false);
    }
  }, [invalidateTemplateRebuildPlan]);

  const selectCompareFile = useCallback(
    async (file: File) => {
      const expectedExtension =
        documentType === "cell"
          ? ".xlsx"
          : documentType === "slide"
            ? ".pptx"
            : ".docx";
      if (!file.name.toLowerCase().endsWith(expectedExtension)) {
        setPhase("error");
        setStatus(`当前文档只支持与 ${expectedExtension} 文件对比`);
        return;
      }
      setCompareBusy(true);
      setCompareFileName(file.name);
      setStatus("正在读取对比版本");
      try {
        const extracted =
          documentType === "word"
            ? await extractDocxText(file)
            : await extractOfficeText(file, documentType || "word");
        setCompareOpen(false);
        await runAction("compare", "", extracted.text);
      } catch (error) {
        setPhase("error");
        setStatus(
          error instanceof Error ? error.message : "读取对比版本失败",
        );
      } finally {
        setCompareBusy(false);
      }
    },
    [documentType, runAction],
  );

  const selectRecentVersion = useCallback(
    async (version: DocumentVersionSummary) => {
      if (version.current || compareBusy) return;
      setCompareBusy(true);
      setVersionsError("");
      try {
        const file = await loadCurrentDocumentVersion(
          version,
          documentType || "word",
        );
        await selectCompareFile(file);
      } catch (error) {
        setVersionsError(
          error instanceof Error ? error.message : "读取历史版本失败",
        );
        setCompareBusy(false);
      }
    },
    [compareBusy, documentType, selectCompareFile],
  );

  const refreshWordTables = useCallback(() => {
    const tables = listWordTables();
    setWordTables(tables);
    setSelectedTableIndex((current) =>
      tables.some((table) => table.index === current)
        ? current
        : tables[0]?.index || 0,
    );
    const activeTable =
      tables.find((table) => table.index === selectedTableIndex) ||
      tables[0];
    if (activeTable) {
      setTableTargetRow((current) =>
        Math.max(1, Math.min(current, activeTable.rows)),
      );
      setTableTargetColumn((current) =>
        Math.max(1, Math.min(current, activeTable.columns)),
      );
      setTableCellRow((current) =>
        Math.max(1, Math.min(current, activeTable.rows)),
      );
      setTableCellColumn((current) =>
        Math.max(1, Math.min(current, activeTable.columns)),
      );
    }
    setTableToolsStatus(
      tables.length
        ? `检测到 ${tables.length} 个原生表格`
        : "当前文档没有表格",
    );
  }, [selectedTableIndex]);

  const formatSelectedTableForPagination = useCallback(() => {
    setTableToolsBusy(true);
    try {
      const formatted = formatWordTablesForPagination(
        selectedTableIndex,
        selectedTableIndex + 1,
      );
      refreshWordTables();
      setTableToolsStatus(
        formatted
          ? "已设置首行为跨页重复表头，并阻止表格行在分页处拆分"
          : "当前选择没有可整理分页的表格",
      );
    } catch (error) {
      setTableToolsStatus(
        `表格分页修复失败：${
          error instanceof Error ? error.message : String(error)
        }`,
      );
    } finally {
      setTableToolsBusy(false);
    }
  }, [refreshWordTables, selectedTableIndex]);

  const formatAllTablesForPagination = useCallback(() => {
    setTableToolsBusy(true);
    try {
      const formatted = formatWordTablesForPagination();
      refreshWordTables();
      setTableToolsStatus(
        formatted
          ? `已整理全部 ${formatted} 个表格：首行重复表头，行不跨页拆分`
          : "当前文档没有可整理分页的表格",
      );
    } catch (error) {
      setTableToolsStatus(
        `全部表格分页修复失败：${
          error instanceof Error ? error.message : String(error)
        }`,
      );
    } finally {
      setTableToolsBusy(false);
    }
  }, [refreshWordTables]);

  const formatDocumentHeadingsForPagination = useCallback(() => {
    setTableToolsBusy(true);
    try {
      const formatted = formatWordHeadingsForPagination();
      setTableToolsStatus(
        formatted
          ? `已整理 ${formatted} 个标题：与后文保持同页，标题文字不在分页处拆行`
          : "当前文档没有可整理的标题段落",
      );
    } catch (error) {
      setTableToolsStatus(
        `标题分页修复失败：${
          error instanceof Error ? error.message : String(error)
        }`,
      );
    } finally {
      setTableToolsBusy(false);
    }
  }, []);

  const formatLevelOneHeadingsForNewPages = useCallback(() => {
    setTableToolsBusy(true);
    try {
      const formatted = formatWordLevelOneHeadingsForNewPages();
      setTableToolsStatus(
        formatted
          ? `已设置 ${formatted} 个一级标题从新页开始`
          : "当前文档没有可设置的一级标题",
      );
    } catch (error) {
      setTableToolsStatus(
        `一级标题分页失败：${
          error instanceof Error ? error.message : String(error)
        }`,
      );
    } finally {
      setTableToolsBusy(false);
    }
  }, []);

  const formatSelectedDrawingsForTextWrap = useCallback(() => {
    setTableToolsBusy(true);
    try {
      const formatted = formatSelectedDrawingsForSquareWrap();
      setTableToolsStatus(
        formatted
          ? `已为 ${formatted} 个选中对象设置四周型图文环绕，左右各保留约 0.32cm`
          : "请先在正文中选中图片、形状或图表",
      );
    } catch (error) {
      setTableToolsStatus(
        `图文环绕修复失败：${
          error instanceof Error ? error.message : String(error)
        }`,
      );
    } finally {
      setTableToolsBusy(false);
    }
  }, []);

  const inspectDocumentLayout = useCallback(() => {
    setLayoutToolsBusy(true);
    try {
      const plan = inspectWordLayoutRepairPlan();
      setLayoutRepairPlan(plan);
      setLayoutIncludeLevelOne(false);
      setLayoutIncludeSelectedDrawings(false);
      setLayoutIncludeUnwrappedDrawings(false);
      const safeIssueCount =
        plan.tableHeaderMissingCount +
        plan.tableRowSplitMissingCount +
        plan.headingPaginationMissingCount;
      setLayoutToolsStatus(
        safeIssueCount > 0
          ? `排版体检完成：发现 ${safeIssueCount} 个默认可修复的分页缺项；另有 ${plan.levelOnePageBreakMissingCount} 个一级标题新页选项和 ${plan.unwrappedDrawingCount} 个图文环绕选项`
          : "排版体检完成：安全分页规则已满足，没有默认修复项",
      );
    } catch (error) {
      setLayoutRepairPlan(null);
      setLayoutToolsStatus(
        `排版体检失败：${
          error instanceof Error ? error.message : String(error)
        }`,
      );
    } finally {
      setLayoutToolsBusy(false);
    }
  }, []);

  const applyDocumentLayout = useCallback(async () => {
    if (!layoutRepairPlan) return;
    const before = inspectWordLayoutRepairPlan();
    if (before.signature !== layoutRepairPlan.signature) {
      setLayoutRepairPlan(null);
      setLayoutToolsStatus("文档在排版体检后已经变化，请重新体检再应用");
      return;
    }
    setLayoutToolsBusy(true);
    setLayoutToolsStatus("正在保存应用前检查点…");
    let checkpoint: Uint8Array | null = null;
    try {
      checkpoint = await captureWordEditorCheckpoint();
      const applyTables =
        layoutRepairPlan.tableHeaderMissingCount > 0 ||
        layoutRepairPlan.tableRowSplitMissingCount > 0;
      const applyHeadings =
        layoutRepairPlan.headingPaginationMissingCount > 0;
      const result = applyWordLayoutRepairPlan(layoutRepairPlan, {
          tables: applyTables,
          headings: applyHeadings,
          levelOnePageBreaks:
            layoutIncludeLevelOne &&
            layoutRepairPlan.levelOnePageBreakMissingCount > 0,
          selectedDrawings:
            layoutIncludeSelectedDrawings &&
            layoutRepairPlan.selectedDrawingCount > 0,
          unwrappedDrawings:
            layoutIncludeUnwrappedDrawings &&
            layoutRepairPlan.unwrappedDrawingCount > 0,
        });
      await new Promise<void>((resolve) => window.setTimeout(resolve, 120));
      const after = inspectWordLayoutRepairPlan();
      if (
        after.tableCount !== layoutRepairPlan.tableCount ||
        after.tableRowCount !== layoutRepairPlan.tableRowCount ||
        after.headingCount !== layoutRepairPlan.headingCount ||
        (applyTables &&
          (after.tableHeaderMissingCount > 0 ||
            after.tableRowSplitMissingCount > 0)) ||
        (applyHeadings && after.headingPaginationMissingCount > 0) ||
        (layoutIncludeLevelOne &&
          after.levelOnePageBreakMissingCount > 0) ||
        (layoutIncludeUnwrappedDrawings &&
          after.unwrappedDrawingCount > 0)
      ) {
        throw new Error("排版后结构复核不一致，已自动恢复应用前检查点");
      }
      refreshWordTables();
      setLayoutRepairPlan(null);
      setLayoutToolsStatus(
        `全文安全排版已应用：清除 ${layoutRepairPlan.tableHeaderMissingCount} 个表头缺项、${layoutRepairPlan.tableRowSplitMissingCount} 个行拆分风险、${layoutRepairPlan.headingPaginationMissingCount} 个标题分页风险${
          result.levelOneHeadingCount
            ? `、${result.levelOneHeadingCount} 个一级标题新页`
            : ""
        }${
          result.selectedDrawingCount
            ? `、${result.selectedDrawingCount} 个选中图文对象四周环绕`
            : ""
        }${
          result.unwrappedDrawingCount
            ? `、${result.unwrappedDrawingCount} 个无环绕图文对象改为四周环绕`
            : ""
        }。页面 ${layoutRepairPlan.pageCount} → ${after.pageCount}。已完成一个撤销组，Ctrl+Z 可整体回退`,
      );
    } catch (error) {
      let restored = false;
      if (checkpoint) {
        try {
          await restoreWordEditorCheckpoint(checkpoint);
          restored = true;
        } catch {
          restored = false;
        }
      }
      setLayoutToolsStatus(
        `全文排版失败：${
          error instanceof Error ? error.message : String(error)
        }${restored ? "；已恢复应用前检查点" : ""}`,
      );
    } finally {
      setLayoutToolsBusy(false);
    }
  }, [
    layoutIncludeLevelOne,
    layoutIncludeSelectedDrawings,
    layoutIncludeUnwrappedDrawings,
    layoutRepairPlan,
    refreshWordTables,
  ]);

  const applyTableOperation = useCallback(
    async (operation: WordTableOperation, undo = false) => {
      if (undo) {
        setTableToolsBusy(true);
        const restored = tableUndoTarget
          ? await restoreWordTableState(tableUndoTarget)
          : await undoLastWordEdit();
        if (restored) setTableUndoTarget(null);
        refreshWordTables();
        setTableToolsStatus(
          restored
            ? "已撤销上一次表格操作并恢复结构指纹"
            : "当前表格结构无法精确恢复到操作前状态",
        );
        setTableToolsBusy(false);
        return;
      }
      const table = wordTables.find(
        (item) => item.index === selectedTableIndex,
      );
      if (!table) {
        setTableToolsStatus("请先选择一个表格");
        return;
      }
      setTableToolsBusy(true);
      const before = captureWordTableState();
      const result = await editWordTable(table.index, operation);
      if (result.ok) setTableUndoTarget(before);
      refreshWordTables();
      setTableToolsStatus(
        `${result.message} · ${result.rows} 行 × ${result.columns} 列`,
      );
      setTableToolsBusy(false);
    },
    [refreshWordTables, selectedTableIndex, tableUndoTarget, wordTables],
  );

  const applyTableCell = useCallback(async () => {
    const table = wordTables.find(
      (item) => item.index === selectedTableIndex,
    );
    if (!table || !tableCellText.trim()) {
      setTableToolsStatus("请填写单元格内容和目标位置");
      return;
    }
    setTableToolsBusy(true);
    const before = captureWordTableState();
    const result = await editWordTable(table.index, {
      kind: "set_cell",
      row: tableCellRow,
      column: tableCellColumn,
      text: tableCellText,
    });
    if (result.ok) setTableUndoTarget(before);
    refreshWordTables();
    setTableToolsStatus(
      `${result.message} · ${result.rows} 行 × ${result.columns} 列`,
    );
    if (result.ok) setTableCellText("");
    setTableToolsBusy(false);
  }, [
    refreshWordTables,
    selectedTableIndex,
    tableCellColumn,
    tableCellRow,
    tableCellText,
    wordTables,
  ]);

  const refreshContentControls = useCallback(() => {
    const controls = listWordContentControls();
    setContentControls(controls);
    setSelectedContentControl((current) =>
      controls.some((control) => control.index === current)
        ? current
        : controls[0]?.index || 0,
    );
    setContentControlStatus(
      controls.length
        ? `检测到 ${controls.length} 个内容控件`
        : "当前文档没有内容控件",
    );
  }, []);

  const applyContentControl = useCallback(async () => {
    if (!contentControlValue.trim()) {
      setContentControlStatus("请选择控件并填写值");
      return;
    }
    setContentControlBusy(true);
    const result = await editWordContentControl(
      selectedContentControl,
      contentControlValue,
    );
    refreshContentControls();
    setContentControlStatus(result.message);
    setContentControlBusy(false);
  }, [
    contentControlValue,
    refreshContentControls,
    selectedContentControl,
  ]);

  const applyContentPlan = useCallback(async () => {
    const operations = blocks.filter(
      (block): block is ContentControlBlock =>
        block.kind === "content_control",
    );
    if (!operations.length || contentPlanApplying) return;
    try {
      await ensureTurnCheckpoint();
    } catch (error) {
      setStatus(
        error instanceof Error ? error.message : "AI 轮次检查点创建失败",
      );
      return;
    }
    const before = captureWordContentControlState();
    setContentPlanBefore(before);
    setContentPlanApplying(true);
    let applied = 0;
    try {
      for (const block of operations) {
        const controlIndex = block.control - 1;
        const current = listWordContentControls()[controlIndex];
        if (
          !current ||
          current.tag !== block.tag ||
          (block.anchor && current.anchor !== block.anchor)
        ) {
          throw new Error(
            `控件 ${block.control} 的标签已变化，计划已失效`,
          );
        }
        const result = await editWordContentControl(
          controlIndex,
          block.value,
        );
        if (!result.ok) {
          throw new Error(
            `控件 ${block.control} 第 ${applied + 1} 项失败：${result.message}`,
          );
        }
        applied += 1;
        setContentPlanAppliedCount(applied);
        setStatus(`正在填写内容控件 ${applied}/${operations.length}`);
      }
      refreshContentControls();
      setStatus(`AI 内容控件计划已应用 ${applied} 项`);
    } catch (error) {
      const restored =
        applied > 0
          ? await restoreWordContentControlState(before)
          : true;
      refreshContentControls();
      setStatus(
        `${error instanceof Error ? error.message : "应用内容控件计划失败"}${
          applied > 0
            ? restored
              ? "；之前的操作已回退"
              : "；请立即使用 Ctrl+Z 检查"
            : ""
        }`,
      );
    } finally {
      setContentPlanApplying(false);
    }
  }, [
    blocks,
    contentPlanApplying,
    ensureTurnCheckpoint,
    refreshContentControls,
  ]);

  const undoContentPlan = useCallback(async () => {
    if (!contentPlanBefore || contentPlanApplying) return;
    setContentPlanApplying(true);
    const restored =
      await restoreWordContentControlState(contentPlanBefore);
    refreshContentControls();
    setContentPlanAppliedCount(0);
    setStatus(
      restored
        ? "本次 AI 内容控件修改已全部撤销"
        : "未能完整撤销，请继续使用 Ctrl+Z 检查文档",
    );
    setContentPlanApplying(false);
  }, [
    contentPlanApplying,
    contentPlanBefore,
    refreshContentControls,
  ]);

  const applyTablePlan = useCallback(async () => {
    const operations = blocks.filter(
      (block): block is TableOperationBlock =>
        block.kind === "table_operation",
    );
    if (!operations.length || tablePlanApplying) return;
    try {
      await ensureTurnCheckpoint();
    } catch (error) {
      setStatus(
        error instanceof Error ? error.message : "AI 轮次检查点创建失败",
      );
      return;
    }
    const before = captureWordTableState();
    setTablePlanBefore(before);
    setTablePlanApplying(true);
    let applied = 0;
    try {
      for (const block of operations) {
        const operation = toWordTableOperation(block);
        const result = await editWordTable(block.table - 1, operation);
        if (!result.ok) {
          throw new Error(
            `表格 ${block.table} 第 ${applied + 1} 项操作失败：${result.message}`,
          );
        }
        applied += 1;
        setTablePlanAppliedCount(applied);
        setStatus(`正在应用表格计划 ${applied}/${operations.length}`);
      }
      refreshWordTables();
      setStatus(`AI 表格计划已应用 ${applied} 项，可使用 Ctrl+Z 撤销最近一步`);
    } catch (error) {
      const restored =
        applied > 0 ? await restoreWordTableState(before) : true;
      refreshWordTables();
      setStatus(
        `${error instanceof Error ? error.message : "应用表格计划失败"}${
          applied > 0
            ? restored
              ? "；之前的操作已回退"
              : "；请立即使用 Ctrl+Z 检查"
            : ""
        }`,
      );
    } finally {
      setTablePlanApplying(false);
    }
  }, [
    blocks,
    ensureTurnCheckpoint,
    refreshWordTables,
    tablePlanApplying,
  ]);

  const undoTablePlan = useCallback(async () => {
    if (!tablePlanBefore || tablePlanApplying) return;
    setTablePlanApplying(true);
    const restored = await restoreWordTableState(tablePlanBefore);
    refreshWordTables();
    setTablePlanAppliedCount(0);
    setStatus(
      restored
        ? "本次 AI 表格修改已全部撤销"
        : "未能完整撤销，请继续使用 Ctrl+Z 检查文档",
    );
    setTablePlanApplying(false);
  }, [refreshWordTables, tablePlanApplying, tablePlanBefore]);

  const applyTransactionPlan = useCallback(async () => {
    if (phase === "generating") {
      setStatus("AI 操作计划仍在生成，全部批次完成前不能应用");
      return;
    }
    const operations = blocks.filter(
      (
        block,
      ): block is
        | RevisionBlock
        | TableOperationBlock
        | ContentControlBlock =>
        block.kind === "revision" ||
        block.kind === "table_operation" ||
        block.kind === "content_control",
    );
    const kinds = new Set(operations.map((block) => block.kind));
    const templateStructureSafe = operations.every(
      (block) =>
        block.kind !== "table_operation" ||
        block.operation === "set_cell",
    );
    const validOperationSet =
      activeAction === "template_rebuild"
        ? operations.length >= 1 && templateStructureSafe
        : operations.length >= 2 && kinds.size >= 2;
    if (!validOperationSet || transactionPlanApplying) {
      setStatus(
        activeAction === "template_rebuild"
          ? templateStructureSafe
            ? "模板套用至少需要一个可执行填充操作"
            : "模板套用只能填写现有表格单元格，不能增删行列"
          : "跨结构事务至少需要两种实际操作",
      );
      return;
    }
    try {
      await ensureTurnCheckpoint();
    } catch (error) {
      setStatus(
        error instanceof Error ? error.message : "AI 轮次检查点创建失败",
      );
      return;
    }

    let checkpoint =
      checkpointBytesRef.current?.turnId === activeTurnIdRef.current
        ? checkpointBytesRef.current.bytes
        : null;
    if (!checkpoint) {
      try {
        checkpoint = await captureWordEditorCheckpoint();
        checkpointBytesRef.current = {
          turnId: activeTurnIdRef.current,
          bytes: checkpoint,
        };
      } catch (error) {
        setStatus(
          error instanceof Error ? error.message : "无法创建事务前检查点",
        );
        return;
      }
    }
    transactionCheckpointRef.current = checkpoint;
    setTransactionPlanApplying(true);
    setTransactionPlanAppliedCount(0);
    let applied = 0;
    const updateProgress = (label: string) => {
      applied += 1;
      setTransactionPlanAppliedCount(applied);
      setStatus(`正在应用原子事务 ${applied}/${operations.length}：${label}`);
    };

    try {
      for (const block of operations) {
        if (block.kind !== "revision") continue;
        const style =
          activeAction === "template_rebuild"
            ? await getTemplateReplacementStyle(block.target)
            : undefined;
        const result = await replaceWordParagraph(
          block.target,
          block.original,
          block.replacement,
          style,
        );
        if (!result.ok) {
          throw new Error(`${block.target} 修订失败：${result.message}`);
        }
        updateProgress(describeTransactionOperation(block));
      }

      for (const block of operations) {
        if (block.kind !== "content_control") continue;
        const controls = listWordContentControls();
        let controlIndex = block.control - 1;
        let current = controls[controlIndex];
        if (
          !current ||
          current.tag !== block.tag ||
          (block.anchor && current.anchor !== block.anchor)
        ) {
          const stableMatches = controls
            .map((control, index) => ({ control, index }))
            .filter(
              ({ control }) =>
                control.tag === block.tag &&
                (!block.anchor || control.anchor === block.anchor),
            );
          if (stableMatches.length !== 1) {
            throw new Error(
              `控件 ${block.control} 的标签或锚点已变化，无法唯一重新定位`,
            );
          }
          controlIndex = stableMatches[0].index;
          current = stableMatches[0].control;
        }
        const result = await editWordContentControl(controlIndex, block.value);
        if (!result.ok) {
          throw new Error(
            `控件 ${block.control} 写入失败：${result.message}`,
          );
        }
        updateProgress(describeTransactionOperation(block));
      }

      for (const block of operations) {
        if (block.kind !== "table_operation") continue;
        const result = await editWordTable(
          block.table - 1,
          toWordTableOperation(block),
        );
        if (!result.ok) {
          throw new Error(
            `表格 ${block.table} 操作失败：${result.message}`,
          );
        }
        updateProgress(describeTransactionOperation(block));
      }

      refreshWordTables();
      refreshContentControls();
      setStatus(
        `跨结构原子事务已应用 ${applied} 项；任一步失败时会整体恢复`,
      );
    } catch (error) {
      const message =
        error instanceof Error ? error.message : "跨结构事务应用失败";
      try {
        window.sessionStorage.setItem(
          "dms:last-transaction-error",
          JSON.stringify({
            message,
            applied,
            total: operations.length,
            at: new Date().toISOString(),
          }),
        );
      } catch {
        // The status message and checkpoint restoration remain authoritative.
      }
      console.warn("[AI transaction] rolling back", {
        message,
        applied,
        total: operations.length,
      });
      setStatus(`${message}；正在恢复事务前检查点`);
      try {
        await restoreWordEditorCheckpoint(checkpoint);
      } catch (restoreError) {
        setTransactionPlanApplying(false);
        setStatus(
          `${message}；自动回退失败：${
            restoreError instanceof Error
              ? restoreError.message
              : "未知错误"
          }`,
        );
      }
      return;
    }
    setTransactionPlanApplying(false);
  }, [
    activeAction,
    blocks,
    ensureTurnCheckpoint,
    phase,
    refreshContentControls,
    refreshWordTables,
    transactionPlanApplying,
  ]);

  const undoTransactionPlan = useCallback(async () => {
    const checkpoint = transactionCheckpointRef.current;
    if (!checkpoint || transactionPlanApplying) return;
    setTransactionPlanApplying(true);
    setStatus("正在恢复跨结构事务前的完整文档检查点");
    try {
      await restoreWordEditorCheckpoint(checkpoint);
    } catch (error) {
      setTransactionPlanApplying(false);
      setStatus(
        error instanceof Error ? error.message : "撤销跨结构事务失败",
      );
    }
  }, [transactionPlanApplying]);

  const copyResult = useCallback(async () => {
    if (!blocks.length) return;
    try {
      await navigator.clipboard.writeText(writerBlocksToText(blocks));
      setStatus("分析结果已复制");
    } catch {
      setStatus("浏览器未允许复制，请手动选择结果内容");
    }
  }, [blocks]);

  const exportCompareReport = useCallback(() => {
    const documentName = currentDocumentName();
    const comparedName = compareFileName || "对比版本";
    const stats = compareStats
      ? `确定性差异：新增 ${compareStats.added.length}，删除 ${compareStats.removed.length}`
      : "确定性差异统计不可用";
    const content = renderWriterBlocks(blocks);
    const html = `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>版本对比报告</title>
<style>
body{font-family:"Microsoft YaHei","微软雅黑",sans-serif;color:#172033;margin:36px auto;max-width:960px;line-height:1.65}
h1{font-size:26px;margin:0 0 8px}nav{color:#64748b;font-size:13px;margin-bottom:24px;border-bottom:1px solid #d9e1ec;padding-bottom:16px}
.stats{background:#f1f5f9;border-radius:8px;padding:10px 14px;margin-bottom:20px}
table{border-collapse:collapse;width:100%;margin:12px 0;font-size:12px}th,td{border:1px solid #cbd5e1;padding:7px 8px;text-align:left;vertical-align:top}
th{background:#1f4e78;color:white}@media print{body{margin:16px;max-width:none}.stats{break-inside:avoid}}
</style>
</head>
<body>
<h1>版本对比报告</h1>
<nav>当前文档：${escapeHtml(documentName)}<br>对比文件：${escapeHtml(comparedName)}<br>生成时间：${escapeHtml(new Date().toLocaleString("zh-CN"))}</nav>
<div class="stats">${escapeHtml(stats)}</div>
${content}
<p style="color:#64748b;font-size:12px;margin-top:24px">报告由 Rust 确定性结构差异和 DeepSeek 风险解释生成。请结合原始文件复核关键业务数字。</p>
</body>
</html>`;
    const url = URL.createObjectURL(
      new Blob([html], { type: "text/html;charset=utf-8" }),
    );
    const anchor = document.createElement("a");
    anchor.href = url;
    anchor.download = `版本对比报告-${safeFilePart(documentName)}.html`;
    anchor.click();
    window.setTimeout(() => URL.revokeObjectURL(url), 1_000);
    setStatus("对比报告已导出，可直接打开并打印为 PDF");
  }, [blocks, compareFileName, compareStats]);

  const insertResult = useCallback(() => {
    if (!blocks.length) return;
    const runtime = getWordEditorRuntime();
    if (!runtime?.pluginMethod_PasteHtml) {
      setPhase("error");
      setStatus("编辑器尚未就绪，无法插入分析结果");
      return;
    }
    try {
      const existingTableAnchors =
        documentType === "word" ? captureWordTableAnchors() : [];
      runtime.pluginMethod_PasteHtml(renderWriterBlocks(blocks));
      if (documentType === "word") {
        window.setTimeout(
          () => formatNewWordTablesForPagination(existingTableAnchors),
          40,
        );
      }
      setPhase("done");
      setStatus("AI 分析结果已插入当前光标位置");
      window.setTimeout(onClose, 1600);
    } catch (error) {
      setPhase("error");
      setStatus(error instanceof Error ? error.message : "插入分析结果失败");
    }
  }, [blocks, documentType, onClose]);

  if (
    !open ||
    (documentType !== "word" &&
      documentType !== "cell" &&
      documentType !== "slide")
  ) {
    return null;
  }
  const availableActions = documentActions.filter(
    (item) =>
      (documentType === "word" || nonWordActions.has(item.action)) &&
      (documentType !== "word" || item.action !== "selection_summary") &&
      (canEdit || !editOnlyActions.has(item.action)),
  );
  const selectedTable = wordTables.find(
    (table) => table.index === selectedTableIndex,
  );
  const selectedControl = contentControls.find(
    (control) => control.index === selectedContentControl,
  );

  const revisions = blocks.flatMap((block, index) =>
    block.kind === "revision"
      ? [{ block, index, key: `${block.target}-${index}` }]
      : [],
  );
  const tableOperationBlocks = blocks.filter(
    (block): block is TableOperationBlock =>
      block.kind === "table_operation",
  );
  const contentControlBlocks = blocks.filter(
    (block): block is ContentControlBlock =>
      block.kind === "content_control",
  );
  const transactionOperations = blocks.filter(
    (
      block,
    ): block is
      | RevisionBlock
      | TableOperationBlock
      | ContentControlBlock =>
      block.kind === "revision" ||
      block.kind === "table_operation" ||
      block.kind === "content_control",
  );
  const transactionKinds = new Set(
    transactionOperations.map((block) => block.kind),
  );
  const templateRebuildMode = activeAction === "template_rebuild";
  const mappedSourceRefs = new Set(
    transactionOperations.flatMap((block) =>
      block.sourceRef ? [block.sourceRef] : [],
    ),
  );
  const mappedSourceFields = templateRebuildSourceCatalog.fields.filter(
    (field) => mappedSourceRefs.has(field.ref),
  );
  const unmappedSourceFields = templateRebuildSourceCatalog.fields.filter(
    (field) => !mappedSourceRefs.has(field.ref),
  );
  const mappingComplete =
    !templateRebuildMode ||
    templateRebuildSourceCatalog.fields.length === 0 ||
    transactionOperations.every((block) => Boolean(block.sourceRef));
  const transactionOperationSetValid = templateRebuildMode
    ? transactionOperations.length >= 1 && mappingComplete
    : transactionOperations.length >= 2 && transactionKinds.size >= 2;
  const nonRevisionBlocks = blocks.filter(
    (block) =>
      block.kind !== "revision" &&
      block.kind !== "table_operation" &&
      block.kind !== "content_control",
  );
  const revisionCount = revisions.length;
  const handledRevisionCount = revisions.filter(({ key }) =>
    ["submitted", "rejected", "reverted", "stale", "error"].includes(
      revisionDecisions[key] || "",
    ),
  ).length;
  const citationMap = new Map<string, string>();
  for (const match of writerBlocksToText(blocks).matchAll(
    /(P\d+(?:\s*[–-]\s*P?\d+)?|Slide\d+(?:\s*[–-]\s*\d+)?|[^\s，。；;]+\!R\d+(?:\s*[–-]\s*R?\d+)?|[^\s，。；;]+\![A-Z]+\d+(?::[A-Z]+\d+)?)/gi,
  )) {
    const label = match[0]
      .replace(/\s+/g, "")
      .replace(/^[\[（(]+|[\]）)]+$/g, "");
    const start = /![A-Z]+\d+:[A-Z]+\d+$/i.test(label)
      ? label
      : label.split(/[–:-]/)[0];
    citationMap.set(label, start);
  }
  const citations = [...citationMap.entries()].slice(0, 12);
  const reviewMode =
    (activeAction === "review" ||
      activeAction === "template_apply" ||
      activeAction === "template_fill") &&
    revisionCount > 0;
  const reviewAction: AiDocumentAction =
    activeAction === "template_apply" || activeAction === "template_fill"
      ? activeAction
      : "review";
  const partialRevisionCount = blocks.filter(
    (block) => block.kind === "revision",
  ).length;
  const width = reviewMode ? 700 : phase === "preview" ? 600 : 500;
  const estimatedHeight = reviewMode
    ? 540
    : phase === "preview"
      ? 360
      : 112;
  const left = clamp(
    anchorX + 10,
    12,
    Math.max(12, window.innerWidth - width - 12),
  );
  const top = clamp(
    anchorY + 16,
    12,
    Math.max(12, window.innerHeight - estimatedHeight - 12),
  );
  const elapsed = startedAt
    ? Math.max(0, Math.floor((now - startedAt) / 1000))
    : 0;
  const selectedAction = documentActions.find(
    (item) => item.action === activeAction,
  );
  const documentUnit =
    documentType === "cell"
      ? "行"
      : documentType === "slide"
        ? "块文本"
        : "段";
  const selectionMode = activeAction === "selection_summary";
  const documentSummaryText = documentStats
    ? `${documentStats.scope ? `${documentStats.scope} · ` : ""}${documentStats.paragraphs} ${documentUnit} · ${documentStats.characters.toLocaleString()} 字${
        documentStats.truncated
          ? ` · 已按 ${documentType === "word" ? "12 万" : "4 万"}字预算截取`
          : ""
      }${supplementSummary ? ` · ${supplementSummary}` : ""}`
    : "等待读取文档";
  const compareFormat =
    documentType === "cell"
      ? {
          extension: ".xlsx",
          mime: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
          label: "XLSX",
        }
      : documentType === "slide"
        ? {
            extension: ".pptx",
            mime: "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            label: "PPTX",
          }
        : {
            extension: ".docx",
            mime: "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            label: "DOCX",
          };

  return (
    <div className="pointer-events-none fixed inset-0 z-[10000] font-sans">
      {phase === "generating" && (
        <div className="ai-hud-enter pointer-events-auto fixed left-1/2 top-4 flex -translate-x-1/2 items-center gap-2 rounded-full border border-slate-200 bg-white/90 px-3 py-2 text-slate-700 shadow-[0_12px_35px_rgba(15,23,42,0.16)] backdrop-blur-xl">
          <Sparkles className="size-3.5 animate-pulse text-sky-600" />
          <span className="max-w-[360px] truncate text-[11px]">
            {status}
          </span>
          <span className="font-mono text-[9px] text-slate-500">
            {elapsed}s · {trace.length} 行
          </span>
          <button
            type="button"
            onClick={() => setTraceOpen(true)}
            className="rounded-full border border-slate-200 px-2 py-1 text-[9px] text-slate-500 hover:bg-slate-100 hover:text-slate-900"
          >
            详情
          </button>
          <button
            type="button"
            onClick={reset}
            className="grid size-6 place-items-center rounded-full text-slate-400 hover:bg-rose-50 hover:text-rose-600"
            aria-label={selectionMode ? "停止选区 AI" : "停止全文 AI"}
          >
            <X className="size-3" />
          </button>
        </div>
      )}

      {phase === "generating" && partialRevisionCount > 0 && (
        <section
          className="pointer-events-auto fixed bottom-4 right-4 w-[min(380px,calc(100vw-2rem))] rounded-2xl border border-sky-200/80 bg-white/88 p-3 shadow-[0_18px_50px_rgba(15,23,42,0.18)] backdrop-blur-xl"
          data-testid="ai-partial-results"
          aria-label="已返回的部分建议"
        >
          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-2 text-[10px] font-semibold text-slate-700">
              <Sparkles className="size-3.5 text-sky-600" />
              已返回 {partialRevisionCount} 条建议
            </div>
            <span className="text-[8px] text-slate-400">
              其他片段仍在分析
            </span>
          </div>
          <div className="mt-2 max-h-[34vh] overflow-auto rounded-xl border border-slate-200 bg-white p-2">
            <WriterBlockPreview
              blocks={blocks.filter((block) => block.kind === "revision")}
            />
          </div>
        </section>
      )}

      {phase === "generating" &&
        blocks.some(
          (block) =>
            block.kind === "heading" &&
            block.text.startsWith("模板规则检查 ·"),
        ) && (
        <section
          className="pointer-events-auto fixed bottom-4 left-4 w-[min(420px,calc(100vw-2rem))] rounded-2xl border border-teal-200/80 bg-white/92 p-3 shadow-[0_18px_50px_rgba(15,23,42,0.18)] backdrop-blur-xl"
          data-testid="ai-deterministic-results"
          aria-label="本地确定性规则结果"
        >
          <div className="flex items-center justify-between gap-2">
            <span className="flex items-center gap-1 text-[10px] font-semibold text-teal-800">
              <ShieldAlert className="size-3.5" />
              本地确定性规则已完成
            </span>
            <span className="text-[8px] text-slate-400">
              DeepSeek 仍在分析
            </span>
          </div>
          <div className="mt-2 max-h-[34vh] overflow-auto rounded-xl border border-teal-100 bg-white p-2">
            <WriterBlockPreview
              blocks={blocks}
            />
          </div>
        </section>
      )}

      {phase !== "generating" && (
        <section
          className={`ai-command-panel pointer-events-auto absolute rounded-2xl border border-slate-200/90 bg-white/92 p-3 text-slate-800 shadow-[0_20px_60px_rgba(15,23,42,0.18)] backdrop-blur-xl ${
            reviewMode
              ? "w-[min(700px,calc(100vw-2rem))]"
              : phase === "preview"
                ? "w-[min(600px,calc(100vw-2rem))]"
                : "w-[min(500px,calc(100vw-2rem))]"
          }`}
          style={{ left, top }}
          aria-label={selectionMode ? "选区 AI" : "全文 AI"}
          data-testid="ai-document-tool"
        >
          <div className="flex items-center justify-between gap-3">
            <div className="flex min-w-0 items-center gap-2">
              <span className="grid size-7 shrink-0 place-items-center rounded-full bg-sky-50 text-sky-600">
                <FileText className="size-3.5" />
              </span>
              <div className="min-w-0">
                <div className="text-[11px] font-semibold text-slate-800">
                  {selectionMode ? "选区 AI" : "全文 AI"}
                </div>
                <div className="truncate text-[9px] text-slate-500">
                  {documentSummaryText}
                </div>
              </div>
            </div>
            <button
              type="button"
              onClick={onClose}
              className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-800"
              aria-label={selectionMode ? "关闭选区 AI" : "关闭全文 AI"}
            >
              <X className="size-3" />
            </button>
          </div>

          {phase === "idle" && (
            <>
              <div className="mt-2 flex flex-wrap gap-1">
                {availableActions.map((item) => {
                  const Icon = item.icon;
                  return (
                    <button
                      key={item.action}
                      type="button"
                      onClick={() => {
                        setTransactionEditOpen(false);
                        setTemplateRebuildOpen(false);
                        if (item.action === "qa") {
                          setQaOpen(true);
                          setCompareOpen(false);
                          setTemplateFillOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setTableEditOpen(false);
                          setContentControlEditOpen(false);
                          setContentControlToolsOpen(false);
                          return;
                        }
                        if (item.action === "compare") {
                          setCompareOpen(true);
                          setQaOpen(false);
                          setTemplateFillOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setTableEditOpen(false);
                          setContentControlEditOpen(false);
                          setContentControlToolsOpen(false);
                          return;
                        }
                        if (item.action === "template_fill") {
                          setTemplateFillOpen(true);
                          setQaOpen(false);
                          setCompareOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setTableEditOpen(false);
                          setContentControlEditOpen(false);
                          setContentControlToolsOpen(false);
                          return;
                        }
                        if (item.action === "template_rebuild") {
                          setTemplateRebuildOpen(true);
                          setQaOpen(false);
                          setCompareOpen(false);
                          setTemplateFillOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setTableEditOpen(false);
                          setContentControlEditOpen(false);
                          setContentControlToolsOpen(false);
                          setTransactionEditOpen(false);
                          return;
                        }
                        if (item.action === "table_edit") {
                          setTableEditOpen(true);
                          setQaOpen(false);
                          setCompareOpen(false);
                          setTemplateFillOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setContentControlEditOpen(false);
                          setContentControlToolsOpen(false);
                          return;
                        }
                        if (item.action === "template_controls") {
                          setContentControlEditOpen(true);
                          setQaOpen(false);
                          setCompareOpen(false);
                          setTemplateFillOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setTableEditOpen(false);
                          setContentControlToolsOpen(false);
                          return;
                        }
                        if (item.action === "transaction_edit") {
                          setTransactionEditOpen(true);
                          setQaOpen(false);
                          setCompareOpen(false);
                          setTemplateFillOpen(false);
                          setTableToolsOpen(false);
                          setLayoutToolsOpen(false);
                          setTableEditOpen(false);
                          setContentControlEditOpen(false);
                          setContentControlToolsOpen(false);
                          return;
                        }
                        setTemplateFillOpen(false);
                        setTableToolsOpen(false);
                        setLayoutToolsOpen(false);
                        setTableEditOpen(false);
                        setContentControlEditOpen(false);
                        setContentControlToolsOpen(false);
                        void runAction(item.action);
                      }}
                      title={item.description}
                      className="flex h-7 items-center gap-1 rounded-full border border-slate-200 px-2.5 text-[10px] text-slate-600 transition hover:border-sky-200 hover:bg-sky-50 hover:text-slate-950"
                      data-testid={`ai-document-${item.action}`}
                    >
                      <Icon className="size-3 text-sky-600" />
                      {item.action === "review" && !canEdit
                        ? "审阅建议"
                        : item.label}
                    </button>
                  );
                })}
                {documentType === "word" && canEdit && (
                  <button
                    type="button"
                    onClick={() => {
                      const next = !layoutToolsOpen;
                      setLayoutToolsOpen(next);
                      setTableToolsOpen(false);
                      setQaOpen(false);
                      setCompareOpen(false);
                      setContentControlEditOpen(false);
                      setContentControlToolsOpen(false);
                      setTemplateFillOpen(false);
                      setTemplateRebuildOpen(false);
                      setTableEditOpen(false);
                      if (next) inspectDocumentLayout();
                    }}
                    title="体检并对 Word 全文应用可解释的分页与图文规则"
                    className="flex h-7 items-center gap-1 rounded-full border border-sky-200 bg-sky-50/70 px-2.5 text-[10px] text-sky-700 transition hover:bg-sky-100"
                    data-testid="ai-layout-tools-open"
                  >
                    <Sparkles className="size-3" />
                    排版体检
                  </button>
                )}
                {documentType === "word" && canEdit && (
                  <button
                    type="button"
                    onClick={() => {
                      const next = !tableToolsOpen;
                      setTableToolsOpen(next);
                      setLayoutToolsOpen(false);
                      setQaOpen(false);
                      setCompareOpen(false);
                      setContentControlEditOpen(false);
                      setTemplateFillOpen(false);
                      setTemplateRebuildOpen(false);
                      setTableEditOpen(false);
                      setContentControlToolsOpen(false);
                      if (next) refreshWordTables();
                    }}
                    title="使用 OnlyOffice 原生 API 调整表格行列"
                    className="flex h-7 items-center gap-1 rounded-full border border-emerald-200 bg-emerald-50/60 px-2.5 text-[10px] text-emerald-700 transition hover:bg-emerald-100"
                    data-testid="ai-table-tools-open"
                  >
                    <Table2 className="size-3" />
                    表格工具
                  </button>
                )}
                {documentType === "word" && canEdit && (
                  <button
                    type="button"
                    onClick={() => {
                      const next = !contentControlToolsOpen;
                      setContentControlToolsOpen(next);
                      setQaOpen(false);
                      setCompareOpen(false);
                      setContentControlEditOpen(false);
                      setTemplateFillOpen(false);
                      setTemplateRebuildOpen(false);
                      setTableToolsOpen(false);
                      setLayoutToolsOpen(false);
                      setTableEditOpen(false);
                      if (next) refreshContentControls();
                    }}
                    title="直接读取和填写 Word 内容控件"
                    className="flex h-7 items-center gap-1 rounded-full border border-indigo-200 bg-indigo-50/60 px-2.5 text-[10px] text-indigo-700 transition hover:bg-indigo-100"
                    data-testid="ai-content-controls-open"
                  >
                    <ListChecks className="size-3" />
                    控件工具
                  </button>
                )}
              </div>
              {qaOpen && (
                <div className="mt-2 flex items-center gap-1.5 rounded-full border border-sky-200 bg-sky-50/60 p-1 pl-2.5">
                  <MessageCircleQuestion className="size-3.5 shrink-0 text-sky-600" />
                  <input
                    autoFocus
                    value={qaQuestion}
                    onChange={(event) => setQaQuestion(event.target.value)}
                    onKeyDown={(event) => {
                      if (
                        event.key === "Enter" &&
                        !event.shiftKey &&
                        qaQuestion.trim()
                      ) {
                        event.preventDefault();
                        void runAction("qa", qaQuestion);
                      }
                    }}
                    maxLength={2000}
                    className="h-8 min-w-0 flex-1 bg-transparent text-[10px] text-slate-800 outline-none placeholder:text-slate-400"
                    placeholder="基于全文提问，例如：主要风险有哪些？"
                    data-testid="ai-document-qa-input"
                  />
                  <button
                    type="button"
                    disabled={!qaQuestion.trim()}
                    onClick={() => void runAction("qa", qaQuestion)}
                    className="h-8 shrink-0 rounded-full bg-sky-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                    data-testid="ai-document-qa-submit"
                  >
                    提问
                  </button>
                  <button
                    type="button"
                    onClick={() => {
                      setQaOpen(false);
                      setQaQuestion("");
                    }}
                    className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-white hover:text-slate-700"
                    aria-label="关闭全文问答"
                  >
                    <X className="size-3" />
                  </button>
                </div>
              )}
              {compareOpen && (
                <div className="mt-2 space-y-2 rounded-2xl border border-sky-200 bg-sky-50/60 p-2">
                  <div className="flex items-center gap-2">
                  <span className="grid size-8 shrink-0 place-items-center rounded-full bg-white text-sky-600">
                    {compareBusy ? (
                      <Sparkles className="size-3.5 animate-pulse" />
                    ) : (
                      <Upload className="size-3.5" />
                    )}
                  </span>
                  <div className="min-w-0 flex-1">
                    <p className="text-[10px] font-medium text-slate-700">
                      上传对比版本
                    </p>
                    <p className="truncate text-[9px] text-slate-500">
                      {compareFileName ||
                        `支持 ${compareFormat.label}，对比后列出新增、删除、修改和风险`}
                    </p>
                  </div>
                  <label className="shrink-0 cursor-pointer rounded-full bg-sky-600 px-3 py-1.5 text-[9px] font-semibold text-white hover:bg-sky-700">
                    {compareBusy ? "读取中" : `选择 ${compareFormat.label}`}
                    <input
                      type="file"
                      accept={`${compareFormat.extension},${compareFormat.mime}`}
                      className="hidden"
                      disabled={compareBusy}
                      onChange={(event) => {
                        const file = event.target.files?.[0];
                        if (file) void selectCompareFile(file);
                        event.currentTarget.value = "";
                      }}
                      data-testid="ai-document-compare-file"
                    />
                  </label>
                  <button
                    type="button"
                    onClick={() => {
                      setCompareOpen(false);
                      setCompareFileName("");
                    }}
                    className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-white hover:text-slate-700"
                    aria-label="关闭版本对比"
                  >
                    <X className="size-3" />
                  </button>
                  </div>
                  <div className="rounded-xl border border-sky-100 bg-white/80 p-2">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-[9px] font-medium text-slate-600">
                        自动发现的文档版本
                      </span>
                      <button
                        type="button"
                        onClick={() => void refreshRecentVersions()}
                        className="rounded-full border border-sky-100 px-2 py-0.5 text-[8px] text-sky-700 hover:bg-sky-50"
                        data-testid="ai-versions-refresh"
                      >
                        {versionsBusy ? "读取中" : "刷新"}
                      </button>
                    </div>
                    {recentVersions.length > 0 ? (
                      <div className="mt-1.5 max-h-28 space-y-1 overflow-auto">
                        {recentVersions.slice(0, 20).map((version) => (
                          <button
                            key={version.id}
                            type="button"
                            disabled={version.current || compareBusy}
                            onClick={() => void selectRecentVersion(version)}
                            className="flex w-full items-center justify-between gap-2 rounded-lg border border-slate-100 bg-white px-2 py-1.5 text-left hover:border-sky-200 disabled:cursor-default disabled:bg-slate-50"
                            data-testid={`ai-version-${version.id}`}
                          >
                            <span className="min-w-0">
                              <span className="block text-[8px] font-medium text-slate-700">
                                {version.label === "opened"
                                  ? "打开时快照"
                                  : "保存快照"}
                                {version.current ? " · 当前" : ""}
                              </span>
                              <span className="block text-[8px] text-slate-400">
                                {formatVersionTime(version.createdAt)} ·{" "}
                                {formatFileSize(version.size)}
                              </span>
                            </span>
                            <span className="shrink-0 font-mono text-[7px] text-slate-400">
                              {version.sha256.slice(0, 8)}
                            </span>
                          </button>
                        ))}
                      </div>
                    ) : (
                      <p className="mt-1 text-[8px] text-slate-400">
                        {versionsBusy
                          ? "正在读取保存历史"
                          : versionsError || "暂无本地或服务端快照。"}
                      </p>
                    )}
                  </div>
                  <div className="rounded-xl border border-violet-100 bg-white/80 p-2">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-[9px] font-medium text-slate-600">
                        AI 轮次检查点
                      </span>
                      <button
                        type="button"
                        onClick={() => void refreshRecentTurns()}
                        className="rounded-full border border-violet-100 px-2 py-0.5 text-[8px] text-violet-700 hover:bg-violet-50"
                        data-testid="ai-turns-refresh"
                      >
                        {turnsBusy ? "读取中" : "刷新"}
                      </button>
                    </div>
                    {recentTurns.length > 0 ? (
                      <div className="mt-1.5 max-h-32 space-y-1 overflow-auto">
                        {recentTurns
                          .filter((turn) => turn.checkpointReady)
                          .slice(0, 8)
                          .map((turn) => (
                            <div
                              key={turn.id}
                              className="flex items-center justify-between gap-2 rounded-lg border border-violet-100 bg-white px-2 py-1.5"
                              data-testid={`ai-turn-${turn.id}`}
                            >
                              <span className="min-w-0">
                                <span className="block truncate text-[8px] font-medium text-slate-700">
                                  {documentActions.find(
                                    (item) => item.action === turn.action,
                                  )?.label || turn.action}
                                  {turn.id === currentTurnId
                                    ? " · 当前轮次"
                                    : ""}
                                </span>
                                <span className="block truncate text-[8px] text-slate-400">
                                  {formatVersionTime(turn.createdAt)} ·{" "}
                                  {turn.checkpointSize
                                    ? formatFileSize(turn.checkpointSize)
                                    : "检查点"}{" "}
                                  · {turn.instruction}
                                </span>
                              </span>
                              <button
                                type="button"
                                disabled={Boolean(rollingBackTurnId)}
                                onClick={() => void rollbackAiTurn(turn)}
                                className="shrink-0 rounded-full border border-violet-200 px-2 py-0.5 text-[8px] font-medium text-violet-700 hover:bg-violet-50 disabled:opacity-50"
                              >
                                {rollingBackTurnId === turn.id
                                  ? "恢复中"
                                  : "回退"}
                              </button>
                            </div>
                          ))}
                      </div>
                    ) : (
                      <p className="mt-1 text-[8px] text-slate-400">
                        {turnsBusy
                          ? "正在读取 AI 轮次"
                          : turnsError ||
                            "应用修改前会自动保存本轮检查点。"}
                      </p>
                    )}
                  </div>
                </div>
              )}
              {templateFillOpen && (
                <div className="mt-2 flex items-center gap-1.5 rounded-full border border-amber-200 bg-amber-50/70 p-1 pl-2.5">
                  <Sparkles className="size-3.5 shrink-0 text-amber-600" />
                  <input
                    autoFocus
                    value={templateFillInstruction}
                    onChange={(event) =>
                      setTemplateFillInstruction(event.target.value)
                    }
                    onKeyDown={(event) => {
                      if (
                        event.key === "Enter" &&
                        !event.shiftKey &&
                        templateFillInstruction.trim()
                      ) {
                        event.preventDefault();
                        const instruction =
                          templateFillInstruction.trim();
                        setTemplateFillOpen(false);
                        setTemplateFillInstruction("");
                        void runAction(
                          "template_fill",
                          "",
                          "",
                          instruction,
                        );
                      }
                    }}
                    maxLength={2000}
                    className="h-8 min-w-0 flex-1 bg-transparent text-[10px] text-slate-800 outline-none placeholder:text-slate-400"
                    placeholder="输入主题或字段要求，例如：客户为华东制造集团，日期 2026-11-01"
                    data-testid="ai-template-fill-input"
                  />
                  <button
                    type="button"
                    disabled={!templateFillInstruction.trim()}
                    onClick={() => {
                      const instruction = templateFillInstruction.trim();
                      setTemplateFillOpen(false);
                      setTemplateFillInstruction("");
                      void runAction(
                        "template_fill",
                        "",
                        "",
                        instruction,
                      );
                    }}
                    className="h-8 shrink-0 rounded-full bg-amber-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                    data-testid="ai-template-fill-submit"
                  >
                    填写
                  </button>
                  <button
                    type="button"
                    onClick={() => {
                      setTemplateFillOpen(false);
                      setTemplateFillInstruction("");
                    }}
                    className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-white hover:text-slate-700"
                    aria-label="关闭模板填写"
                  >
                    <X className="size-3" />
                  </button>
                </div>
              )}
              {templateRebuildOpen &&
                documentType === "word" &&
                canEdit && (
                  <div
                    className="mt-2 space-y-2 rounded-2xl border border-teal-200 bg-teal-50/70 p-2.5"
                    data-testid="ai-template-rebuild-panel"
                  >
                    <div className="flex items-center gap-2">
                      <span className="grid size-8 shrink-0 place-items-center rounded-full bg-white text-teal-600">
                        {templateRebuildBusy ? (
                          <Sparkles className="size-3.5 animate-pulse" />
                        ) : (
                          <Upload className="size-3.5" />
                        )}
                      </span>
                      <div className="min-w-0 flex-1">
                        <p className="text-[10px] font-semibold text-teal-900">
                          内容套模板
                        </p>
                        <p className="truncate text-[8px] text-teal-700">
                          {templateRebuildSourceName
                            ? `${templateRebuildSourceName} · ${templateRebuildSourceText.length.toLocaleString()} 字${
                                templateRebuildSourceCatalog.fields.length
                                  ? ` · ${templateRebuildSourceCatalog.counts.heading} 标题 · ${templateRebuildSourceCatalog.counts.table_cell} 单元格 · ${templateRebuildSourceCatalog.counts.content_control} 控件`
                                  : ""
                              }`
                            : "上传源 DOCX/TXT/MD；当前模板的复杂版式保持不变"}
                        </p>
                      </div>
                      <label className="shrink-0 cursor-pointer rounded-full bg-teal-600 px-3 py-1.5 text-[9px] font-semibold text-white hover:bg-teal-700">
                        {templateRebuildBusy ? "读取中" : "选择源内容"}
                        <input
                          type="file"
                          accept=".docx,.txt,.md,text/plain,text/markdown,application/vnd.openxmlformats-officedocument.wordprocessingml.document"
                          className="hidden"
                          disabled={templateRebuildBusy || transactionPlanApplying}
                          onChange={(event) => {
                            const file = event.target.files?.[0];
                            if (file) void selectTemplateRebuildSource(file);
                            event.currentTarget.value = "";
                          }}
                          data-testid="ai-template-rebuild-source"
                        />
                      </label>
                      <button
                        type="button"
                        onClick={() => setTemplateRebuildOpen(false)}
                        className="grid size-7 shrink-0 place-items-center rounded-full text-teal-500 hover:bg-white hover:text-teal-800"
                        aria-label="关闭内容套模板"
                      >
                        <X className="size-3" />
                      </button>
                    </div>
                    <textarea
                      value={templateRebuildInstruction}
                      onChange={(event) => {
                        if (blocks.length) invalidateTemplateRebuildPlan();
                        setTemplateRebuildInstruction(event.target.value);
                      }}
                      rows={2}
                      maxLength={2_000}
                      className="w-full resize-none rounded-xl border border-teal-100 bg-white/90 px-2.5 py-2 text-[9px] leading-4 outline-none placeholder:text-slate-400 focus:border-teal-400"
                      placeholder="可选：说明标题、客户、日期、章节取舍或字段对应关系"
                    />
                    <div className="flex items-center gap-2">
                      <p className="min-w-0 flex-1 text-[8px] leading-4 text-teal-700">
                        只允许填充模板已有的段落、表格单元格和内容控件；不会自动新增节或页眉页脚。DOCX 会同时使用标题、表格、键值段落和内容控件结构；正文最多传递前 12,000 字，结构化字段在模型目录中单值最多展示 160 字。
                      </p>
                      <button
                        type="button"
                        disabled={
                          templateRebuildBusy ||
                          !templateRebuildSourceText.trim() ||
                          (templateRebuildSourceCatalog.fields.length > 0 &&
                            !templateRebuildSourceSha256)
                        }
                        onClick={() => {
                          const availableControls =
                            listWordContentControls();
                          const instruction = [
                            "当前文档是必须保留的模板骨架。不得更换节、页面版式、页眉页脚、图片、主题和表格结构。",
                            "只允许通过现有段落修订、现有表格单元格写入和现有内容控件填写，把下面的源内容映射到对应占位区域。",
                            availableControls.length
                              ? `模板含 ${availableControls.length} 个内容控件：${availableControls
                                  .map(
                                    (control) =>
                                      `控件${control.index + 1}[${control.tag}] ${control.alias || "未命名"} 占位=${control.placeholder || control.value || "空"}`,
                                  )
                                  .join("；")}。可由控件承载的字段必须输出 content_control 操作；若控件标签为空，tag 输出空字符串，并以控件编号、稳定锚点和名称识别；禁止用 revision 覆盖含内容控件的段落。`
                              : "",
                            templateRebuildSourceCatalog.fields.length
                              ? `源 DOCX 已提取 ${templateRebuildSourceCatalog.counts.heading} 个标题、${templateRebuildSourceCatalog.counts.paragraph} 个段落、${templateRebuildSourceCatalog.counts.table_cell} 个表格单元格和 ${templateRebuildSourceCatalog.counts.content_control} 个内容控件。每个可执行操作必须通过 sourceRef 标明实际使用的源字段；不得引用不存在的源字段。`
                              : "",
                            "不要编造不存在的位置；无法映射的内容不要执行。",
                            templateRebuildInstruction.trim()
                              ? `用户补充要求：${templateRebuildInstruction.trim()}`
                              : "",
                          ]
                            .filter(Boolean)
                            .join("\n");
                          setTemplateRebuildOpen(false);
                          setStatus("正在生成模板填充事务");
                          void runAction(
                            "template_rebuild",
                            "",
                            "",
                            instruction,
                          );
                        }}
                        className="h-8 shrink-0 rounded-full bg-teal-600 px-3 text-[9px] font-semibold text-white hover:bg-teal-700 disabled:bg-slate-200 disabled:text-slate-400"
                        data-testid="ai-template-rebuild-submit"
                      >
                        生成填充事务
                      </button>
                    </div>
                  </div>
                )}
              {tableEditOpen && documentType === "word" && canEdit && (
                <div className="mt-2 flex items-center gap-1.5 rounded-full border border-violet-200 bg-violet-50/70 p-1 pl-2.5">
                  <Sparkles className="size-3.5 shrink-0 text-violet-600" />
                  <input
                    autoFocus
                    value={tableEditInstruction}
                    onChange={(event) =>
                      setTableEditInstruction(event.target.value)
                    }
                    onKeyDown={(event) => {
                      if (
                        event.key === "Enter" &&
                        !event.shiftKey &&
                        tableEditInstruction.trim()
                      ) {
                        event.preventDefault();
                        const instruction = tableEditInstruction.trim();
                        setTableEditOpen(false);
                        setTableEditInstruction("");
                        void runAction(
                          "table_edit",
                          "",
                          "",
                          instruction,
                        );
                      }
                    }}
                    maxLength={2000}
                    className="h-8 min-w-0 flex-1 bg-transparent text-[10px] text-slate-800 outline-none placeholder:text-slate-400"
                    placeholder="例如：在第 2 行前加一行，并把新行第 1 列写成“预算”"
                    data-testid="ai-table-edit-input"
                  />
                  <button
                    type="button"
                    disabled={!tableEditInstruction.trim()}
                    onClick={() => {
                      const instruction = tableEditInstruction.trim();
                      setTableEditOpen(false);
                      setTableEditInstruction("");
                      void runAction(
                        "table_edit",
                        "",
                        "",
                        instruction,
                      );
                    }}
                    className="h-8 shrink-0 rounded-full bg-violet-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                    data-testid="ai-table-edit-submit"
                  >
                    生成计划
                  </button>
                  <button
                    type="button"
                    onClick={() => {
                      setTableEditOpen(false);
                      setTableEditInstruction("");
                    }}
                    className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-white hover:text-slate-700"
                    aria-label="关闭 AI 表格编辑"
                  >
                    <X className="size-3" />
                  </button>
                </div>
              )}
              {transactionEditOpen &&
                documentType === "word" &&
                canEdit && (
                  <div className="mt-2 flex items-center gap-1.5 rounded-full border border-rose-200 bg-rose-50/70 p-1 pl-2.5">
                    <FileDiff className="size-3.5 shrink-0 text-rose-600" />
                    <input
                      autoFocus
                      value={transactionEditInstruction}
                      onChange={(event) =>
                        setTransactionEditInstruction(event.target.value)
                      }
                      onKeyDown={(event) => {
                        if (
                          event.key === "Enter" &&
                          !event.shiftKey &&
                          transactionEditInstruction.trim()
                        ) {
                          event.preventDefault();
                          const instruction =
                            transactionEditInstruction.trim();
                          setTransactionEditOpen(false);
                          setTransactionEditInstruction("");
                          void runAction(
                            "transaction_edit",
                            "",
                            "",
                            instruction,
                          );
                        }
                      }}
                      maxLength={2000}
                      className="h-8 min-w-0 flex-1 bg-transparent text-[10px] text-slate-800 outline-none placeholder:text-slate-400"
                      placeholder="例如：把 P2 改为明确验收结论，同时把表1第2行第3列写成“通过”"
                      data-testid="ai-transaction-edit-input"
                    />
                    <button
                      type="button"
                      disabled={!transactionEditInstruction.trim()}
                      onClick={() => {
                        const instruction =
                          transactionEditInstruction.trim();
                        setTransactionEditOpen(false);
                        setTransactionEditInstruction("");
                        void runAction(
                          "transaction_edit",
                          "",
                          "",
                          instruction,
                        );
                      }}
                      className="h-8 shrink-0 rounded-full bg-rose-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                      data-testid="ai-transaction-edit-submit"
                    >
                      生成事务
                    </button>
                    <button
                      type="button"
                      onClick={() => {
                        setTransactionEditOpen(false);
                        setTransactionEditInstruction("");
                      }}
                      className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-white hover:text-slate-700"
                      aria-label="关闭跨结构事务"
                    >
                      <X className="size-3" />
                    </button>
                  </div>
                )}
              {contentControlEditOpen &&
                documentType === "word" &&
                canEdit && (
                  <div className="mt-2 flex items-center gap-1.5 rounded-full border border-indigo-200 bg-indigo-50/70 p-1 pl-2.5">
                    <ListChecks className="size-3.5 shrink-0 text-indigo-600" />
                    <input
                      autoFocus
                      value={contentControlInstruction}
                      onChange={(event) =>
                        setContentControlInstruction(event.target.value)
                      }
                      onKeyDown={(event) => {
                        if (
                          event.key === "Enter" &&
                          !event.shiftKey &&
                          contentControlInstruction.trim()
                        ) {
                          event.preventDefault();
                          const instruction =
                            contentControlInstruction.trim();
                          setContentControlEditOpen(false);
                          setContentControlInstruction("");
                          void runAction(
                            "template_controls",
                            "",
                            "",
                            instruction,
                          );
                        }
                      }}
                      maxLength={2000}
                      className="h-8 min-w-0 flex-1 bg-transparent text-[10px] text-slate-800 outline-none placeholder:text-slate-400"
                      placeholder="例如：客户为华东制造集团，启用项目，级别 P0，日期 2026-11-01"
                      data-testid="ai-content-controls-input"
                    />
                    <button
                      type="button"
                      disabled={!contentControlInstruction.trim()}
                      onClick={() => {
                        const instruction =
                          contentControlInstruction.trim();
                        setContentControlEditOpen(false);
                        setContentControlInstruction("");
                        void runAction(
                          "template_controls",
                          "",
                          "",
                          instruction,
                        );
                      }}
                      className="h-8 shrink-0 rounded-full bg-indigo-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                      data-testid="ai-content-controls-submit"
                    >
                      生成计划
                    </button>
                    <button
                      type="button"
                      onClick={() => {
                        setContentControlEditOpen(false);
                        setContentControlInstruction("");
                      }}
                      className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-white hover:text-slate-700"
                      aria-label="关闭内容控件填写"
                    >
                      <X className="size-3" />
                    </button>
                  </div>
                )}
              {tableToolsOpen && documentType === "word" && canEdit && (
                <div className="mt-2 rounded-2xl border border-emerald-200 bg-emerald-50/60 p-2">
                  <div className="flex items-center gap-2">
                    <select
                      value={selectedTableIndex}
                      onChange={(event) => {
                        const nextIndex = Number(event.target.value);
                        const nextTable = wordTables.find(
                          (table) => table.index === nextIndex,
                        );
                        setSelectedTableIndex(nextIndex);
                        if (nextTable) {
                          setTableTargetRow(1);
                          setTableTargetColumn(1);
                          setTableCellRow(1);
                          setTableCellColumn(1);
                        }
                      }}
                      className="h-8 min-w-0 flex-1 rounded-full border border-emerald-200 bg-white px-2 text-[9px] text-slate-700 outline-none"
                      data-testid="ai-table-select"
                    >
                      {wordTables.map((table) => (
                        <option key={table.index} value={table.index}>
                          表格 {table.index + 1} · {table.rows} 行 ×{" "}
                          {table.columns} 列
                          {table.firstCellText
                            ? ` · ${table.firstCellText.slice(0, 18)}`
                            : ""}
                        </option>
                      ))}
                    </select>
                    <button
                      type="button"
                      onClick={refreshWordTables}
                      className="h-8 rounded-full border border-emerald-200 bg-white px-2 text-[9px] text-emerald-700"
                    >
                      刷新
                    </button>
                    <button
                      type="button"
                      disabled={tableToolsBusy || !wordTables.length}
                      onClick={formatSelectedTableForPagination}
                      className="h-8 shrink-0 rounded-full border border-emerald-200 bg-white px-2 text-[9px] font-medium text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      title="首行设为跨页重复表头，并阻止表格行跨页拆分"
                      data-testid="ai-table-pagination-repair"
                    >
                      修复跨页
                    </button>
                    <button
                      type="button"
                      disabled={tableToolsBusy || !wordTables.length}
                      onClick={formatAllTablesForPagination}
                      className="h-8 shrink-0 rounded-full border border-emerald-200 bg-white px-2 text-[9px] font-medium text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      title="整理文档内全部表格的重复表头和跨页拆分"
                      data-testid="ai-table-pagination-repair-all"
                    >
                      全部表格
                    </button>
                  </div>
                  <div className="mt-2 grid grid-cols-[auto_1fr_1fr_1fr] gap-1">
                    <label className="flex h-7 items-center gap-1 rounded-full border border-emerald-200 bg-white px-2 text-[8px] text-emerald-700">
                      行
                      <input
                        type="number"
                        min={1}
                        max={selectedTable ? selectedTable.rows + 1 : 1}
                        value={tableTargetRow}
                        onChange={(event) =>
                          setTableTargetRow(
                            Number(event.target.value) || 1,
                          )
                        }
                        className="w-8 bg-transparent text-center outline-none"
                        data-testid="ai-table-target-row"
                      />
                    </label>
                    <button
                      type="button"
                      disabled={tableToolsBusy || !wordTables.length}
                      onClick={() =>
                        void applyTableOperation({
                          kind: "add_row",
                          position: tableTargetRow,
                        })
                      }
                      className="h-7 rounded-full border border-emerald-200 bg-white text-[8px] text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-table-add_row"
                    >
                      该行前插入
                    </button>
                    <button
                      type="button"
                      disabled={tableToolsBusy || !wordTables.length}
                      onClick={() =>
                        void applyTableOperation({
                          kind: "remove_row",
                          position: tableTargetRow,
                        })
                      }
                      className="h-7 rounded-full border border-emerald-200 bg-white text-[8px] text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-table-remove_row"
                    >
                      删除该行
                    </button>
                    <button
                      type="button"
                      disabled={tableToolsBusy}
                      onClick={() => void applyTableOperation(
                        { kind: "add_row", position: 0 },
                        true,
                      )}
                      className="h-7 rounded-full border border-emerald-200 bg-white text-[8px] text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-table-undo"
                    >
                      撤销上次
                    </button>
                  </div>
                  <div className="mt-1 grid grid-cols-[auto_1fr_1fr] gap-1">
                    <label className="flex h-7 items-center gap-1 rounded-full border border-emerald-200 bg-white px-2 text-[8px] text-emerald-700">
                      列
                      <input
                        type="number"
                        min={1}
                        max={selectedTable ? selectedTable.columns + 1 : 1}
                        value={tableTargetColumn}
                        onChange={(event) =>
                          setTableTargetColumn(
                            Number(event.target.value) || 1,
                          )
                        }
                        className="w-8 bg-transparent text-center outline-none"
                        data-testid="ai-table-target-column"
                      />
                    </label>
                    <button
                      type="button"
                      disabled={tableToolsBusy || !wordTables.length}
                      onClick={() =>
                        void applyTableOperation({
                          kind: "add_column",
                          position: tableTargetColumn,
                        })
                      }
                      className="h-7 rounded-full border border-emerald-200 bg-white text-[8px] text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-table-add_column"
                    >
                      该列前插入
                    </button>
                    <button
                      type="button"
                      disabled={tableToolsBusy || !wordTables.length}
                      onClick={() =>
                        void applyTableOperation({
                          kind: "remove_column",
                          position: tableTargetColumn,
                        })
                      }
                      className="h-7 rounded-full border border-emerald-200 bg-white text-[8px] text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-table-remove_column"
                    >
                      删除该列
                    </button>
                  </div>
                  <div className="mt-1 flex items-center gap-1.5 rounded-xl border border-emerald-100 bg-white/75 px-2 py-1.5">
                    <button
                      type="button"
                      disabled={tableToolsBusy}
                      onClick={formatDocumentHeadingsForPagination}
                      className="h-7 shrink-0 rounded-full bg-emerald-600 px-2.5 text-[8px] font-medium text-white hover:bg-emerald-700 disabled:bg-slate-200 disabled:text-slate-400"
                      data-testid="ai-heading-pagination-repair"
                    >
                      修复标题分页
                    </button>
                    <span className="text-[8px] leading-3 text-emerald-700">
                      全文标题与后文同页，标题文字不拆行
                    </span>
                    <button
                      type="button"
                      disabled={tableToolsBusy}
                      onClick={formatLevelOneHeadingsForNewPages}
                      className="ml-auto h-7 shrink-0 rounded-full border border-emerald-200 bg-white px-2 text-[8px] font-medium text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-level-one-heading-page-break"
                    >
                      一级标题新页
                    </button>
                    <button
                      type="button"
                      disabled={tableToolsBusy}
                      onClick={formatSelectedDrawingsForTextWrap}
                      className="h-7 shrink-0 rounded-full border border-emerald-200 bg-white px-2 text-[8px] font-medium text-emerald-700 hover:bg-emerald-100 disabled:opacity-45"
                      data-testid="ai-drawing-square-wrap"
                    >
                      图文环绕
                    </button>
                  </div>
                  <div className="mt-1 grid grid-cols-[42px_42px_1fr_auto] gap-1">
                    <input
                      type="number"
                      min={1}
                      max={selectedTable?.rows || 1}
                      value={tableCellRow}
                      onChange={(event) =>
                        setTableCellRow(Number(event.target.value) || 1)
                      }
                      className="h-7 rounded-full border border-emerald-200 bg-white px-2 text-[8px] text-emerald-700 outline-none"
                      aria-label="单元格行号"
                      data-testid="ai-table-cell-row"
                    />
                    <input
                      type="number"
                      min={1}
                      max={selectedTable?.columns || 1}
                      value={tableCellColumn}
                      onChange={(event) =>
                        setTableCellColumn(Number(event.target.value) || 1)
                      }
                      className="h-7 rounded-full border border-emerald-200 bg-white px-2 text-[8px] text-emerald-700 outline-none"
                      aria-label="单元格列号"
                      data-testid="ai-table-cell-column"
                    />
                    <input
                      value={tableCellText}
                      onChange={(event) =>
                        setTableCellText(event.target.value)
                      }
                      maxLength={1000}
                      className="h-7 min-w-0 rounded-full border border-emerald-200 bg-white px-2 text-[8px] text-slate-700 outline-none placeholder:text-slate-400"
                      placeholder="写入目标单元格"
                      data-testid="ai-table-cell-text"
                    />
                    <button
                      type="button"
                      disabled={
                        tableToolsBusy || !tableCellText.trim()
                      }
                      onClick={() => void applyTableCell()}
                      className="h-7 rounded-full bg-emerald-600 px-2 text-[8px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                      data-testid="ai-table-set-cell"
                    >
                      写入
                    </button>
                  </div>
                  <p className="mt-1.5 text-[8px] text-emerald-700">
                    {tableToolsStatus ||
                      "位置从 1 开始；插入行号可填当前末行 + 1 表示追加"}
                  </p>
                </div>
              )}
              {layoutToolsOpen && documentType === "word" && canEdit && (
                <div
                  className="mt-2 rounded-2xl border border-sky-200 bg-sky-50/65 p-2.5"
                  data-testid="ai-layout-panel"
                >
                  <div className="flex items-start gap-2">
                    <span className="grid size-7 shrink-0 place-items-center rounded-full bg-white text-sky-700">
                      <Sparkles className="size-3.5" />
                    </span>
                    <div className="min-w-0 flex-1">
                      <p className="text-[10px] font-semibold text-sky-900">
                        全文排版体检
                      </p>
                      <p className="mt-0.5 text-[8px] leading-3 text-sky-700">
                        扫描正文前 2,000 段、全部表格和全篇图文对象
                      </p>
                    </div>
                    <button
                      type="button"
                      onClick={() => setLayoutToolsOpen(false)}
                      className="grid size-7 place-items-center rounded-full text-sky-500 hover:bg-white hover:text-sky-800"
                      aria-label="关闭排版体检"
                    >
                      <X className="size-3" />
                    </button>
                  </div>
                  {!layoutRepairPlan && (
                    <button
                      type="button"
                      disabled={layoutToolsBusy}
                      onClick={inspectDocumentLayout}
                      className="mt-2 h-8 w-full rounded-full bg-sky-600 text-[9px] font-semibold text-white hover:bg-sky-700 disabled:bg-slate-200 disabled:text-slate-400"
                      data-testid="ai-layout-audit"
                    >
                      {layoutToolsBusy ? "正在体检…" : "开始排版体检"}
                    </button>
                  )}
                  {layoutRepairPlan && (
                    <div
                      className="mt-2 rounded-xl border border-sky-100 bg-white/80 px-2.5 py-2"
                      data-testid="ai-layout-plan"
                    >
                      <p className="text-[9px] leading-4 text-slate-700">
                        {layoutRepairPlan.pageCount} 页 ·{" "}
                        {layoutRepairPlan.tableCount} 张表 /{" "}
                        {layoutRepairPlan.tableRowCount} 行 ·{" "}
                        {layoutRepairPlan.headingCount} 个标题 ·{" "}
                        {layoutRepairPlan.levelOneHeadingCount} 个一级标题 ·
                        当前选中 {layoutRepairPlan.selectedDrawingCount} 个图文对象
                      </p>
                      <p className="mt-1 text-[8px] leading-3 text-amber-700">
                        待修复：{layoutRepairPlan.tableHeaderMissingCount} 张表缺表头重复 ·{" "}
                        {layoutRepairPlan.tableRowSplitMissingCount} 行允许拆分 ·{" "}
                        {layoutRepairPlan.headingPaginationMissingCount} 个标题缺同页保护 ·{" "}
                        {layoutRepairPlan.levelOnePageBreakMissingCount} 个一级标题缺新页
                      </p>
                      <p className="mt-1 text-[8px] leading-3 text-slate-500">
                        全篇图文 {layoutRepairPlan.drawingObjectCount} 个 · 已有四周环绕{" "}
                        {layoutRepairPlan.squareDrawingCount} 个 · 无环绕候选{" "}
                        {layoutRepairPlan.unwrappedDrawingCount} 个；穿透式装饰保持不动
                      </p>
                      <div className="mt-2 flex flex-wrap items-center gap-2">
                        <label className="inline-flex items-center gap-1 text-[8px] text-sky-800">
                          <input
                            type="checkbox"
                            checked={layoutIncludeLevelOne}
                            disabled={
                              layoutToolsBusy ||
                              layoutRepairPlan.levelOnePageBreakMissingCount === 0
                            }
                            onChange={(event) =>
                              setLayoutIncludeLevelOne(event.target.checked)
                            }
                            data-testid="ai-layout-level-one-toggle"
                          />
                          一级标题从新页开始（{layoutRepairPlan.levelOnePageBreakMissingCount}）
                        </label>
                        <label className="inline-flex items-center gap-1 text-[8px] text-sky-800">
                          <input
                            type="checkbox"
                            checked={layoutIncludeUnwrappedDrawings}
                            disabled={
                              layoutToolsBusy ||
                              layoutRepairPlan.unwrappedDrawingCount === 0
                            }
                            onChange={(event) =>
                              setLayoutIncludeUnwrappedDrawings(
                                event.target.checked,
                              )
                            }
                            data-testid="ai-layout-unwrapped-drawings-toggle"
                          />
                          修复全篇无环绕图文
                        </label>
                        <label className="inline-flex items-center gap-1 text-[8px] text-sky-800">
                          <input
                            type="checkbox"
                            checked={layoutIncludeSelectedDrawings}
                            disabled={
                              layoutToolsBusy ||
                              layoutRepairPlan.selectedDrawingCount === 0
                            }
                            onChange={(event) =>
                              setLayoutIncludeSelectedDrawings(
                                event.target.checked,
                              )
                            }
                            data-testid="ai-layout-selected-drawings-toggle"
                          />
                          选中图文使用四周环绕
                        </label>
                        <button
                          type="button"
                          disabled={
                            layoutToolsBusy ||
                            (layoutRepairPlan.tableHeaderMissingCount === 0 &&
                              layoutRepairPlan.tableRowSplitMissingCount === 0 &&
                              layoutRepairPlan.headingPaginationMissingCount ===
                                0 &&
                              (!layoutIncludeLevelOne ||
                                layoutRepairPlan.levelOnePageBreakMissingCount ===
                                  0) &&
                              (!layoutIncludeUnwrappedDrawings ||
                                layoutRepairPlan.unwrappedDrawingCount === 0) &&
                              (!layoutIncludeSelectedDrawings ||
                                layoutRepairPlan.selectedDrawingCount === 0))
                          }
                          onClick={() => void applyDocumentLayout()}
                          className="ml-auto h-8 rounded-full bg-slate-900 px-3 text-[8px] font-semibold text-white hover:bg-slate-800 disabled:bg-slate-200 disabled:text-slate-400"
                          data-testid="ai-layout-apply"
                        >
                          {layoutToolsBusy ? "正在应用…" : "应用安全排版"}
                        </button>
                      </div>
                      <p className="mt-2 text-[8px] leading-3 text-sky-600">
                        默认只处理跨页表格和标题；浮动对象碰撞、全篇图文位置和多节页面重排暂不支持。
                      </p>
                    </div>
                  )}
                  {layoutToolsStatus && (
                    <p
                      className="mt-2 rounded-lg bg-white/75 px-2 py-1.5 text-[8px] leading-4 text-sky-800"
                      data-testid="ai-layout-status"
                    >
                      {layoutToolsStatus}
                    </p>
                  )}
                </div>
              )}
              {contentControlToolsOpen &&
                documentType === "word" &&
                canEdit && (
                  <div className="mt-2 rounded-2xl border border-indigo-200 bg-indigo-50/60 p-2">
                    <div className="flex items-center gap-2">
                      <select
                        value={selectedContentControl}
                        onChange={(event) =>
                          setSelectedContentControl(
                            Number(event.target.value),
                          )
                        }
                        className="h-8 min-w-0 flex-1 rounded-full border border-indigo-200 bg-white px-2 text-[9px] text-slate-700 outline-none"
                        data-testid="ai-content-control-select"
                      >
                        {contentControls.map((control) => (
                          <option
                            key={`${control.index}-${control.tag}`}
                            value={control.index}
                          >
                            控件 {control.index + 1} ·{" "}
                            {control.alias || control.tag || "未命名"} ·{" "}
                            {contentControlTypeName(control.type)}
                          </option>
                        ))}
                      </select>
                      <button
                        type="button"
                        onClick={refreshContentControls}
                        className="h-8 rounded-full border border-indigo-200 bg-white px-2 text-[9px] text-indigo-700"
                      >
                        刷新
                      </button>
                    </div>
                    <div className="mt-2 flex items-center gap-1.5">
                      <input
                        value={contentControlValue}
                        onChange={(event) =>
                          setContentControlValue(event.target.value)
                        }
                        maxLength={1000}
                        className="h-8 min-w-0 flex-1 rounded-full border border-indigo-200 bg-white px-2.5 text-[9px] text-slate-700 outline-none placeholder:text-slate-400"
                        placeholder={
                          selectedControl?.type === "checkbox"
                            ? "是 / 否"
                            : selectedControl?.type === "date"
                              ? "YYYY-MM-DD"
                              : "填写后的值"
                        }
                        data-testid="ai-content-control-value"
                      />
                      <button
                        type="button"
                        disabled={
                          contentControlBusy ||
                          !contentControlValue.trim()
                        }
                        onClick={() => void applyContentControl()}
                        className="h-8 shrink-0 rounded-full bg-indigo-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                        data-testid="ai-content-control-apply"
                      >
                        写入
                      </button>
                    </div>
                    <p className="mt-1.5 text-[8px] text-indigo-700">
                      {contentControlStatus ||
                        `当前值：${selectedControl?.value || "空"}`}
                    </p>
                  </div>
                )}
              <p className="mt-2 text-[9px] leading-4 text-slate-400">
                AI 先生成建议；接受后会提交为 Word 原生修订，可在“审阅”中最终接受或拒绝。
              </p>
            </>
          )}

          {phase === "preview" && (
            <>
              <div className="mt-2 flex items-center justify-between gap-2">
                <div className="flex items-center gap-2">
                  <span className="text-[10px] font-medium text-slate-600">
                    {selectedAction?.label || "文档分析"}
                  </span>
                  {(status.startsWith("已定位到") ||
                    status.startsWith("无法定位到")) && (
                    <span className="rounded-full bg-sky-50 px-2 py-0.5 text-[8px] text-sky-700">
                      {status}
                    </span>
                  )}
                  {compareStats && activeAction === "compare" && (
                    <span className="rounded-full bg-slate-100 px-2 py-0.5 font-mono text-[8px] text-slate-500">
                      确定性 +{compareStats.added.length} / -
                      {compareStats.removed.length}
                    </span>
                  )}
                  {(activeAction === "qa" ||
                    activeAction === "review" ||
                    activeAction === "template_apply" ||
                    activeAction === "template_fill") &&
                    conversationHistory.length > 0 && (
                      <span className="rounded-full bg-violet-50 px-2 py-0.5 text-[8px] text-violet-600">
                        连续上下文 {conversationHistory.length}/6
                      </span>
                    )}
                </div>
                <div className="flex items-center gap-2">
                  {reviewed && (
                    <span className="flex items-center gap-1 text-[9px] text-emerald-600">
                      <Check className="size-2.5" />
                      已自检
                    </span>
                  )}
                  {lastRunRef.current && (
                    <button
                      type="button"
                      onClick={() => {
                        const lastRun = lastRunRef.current;
                        if (!lastRun) return;
                        void runAction(
                          lastRun.action,
                          lastRun.question,
                          lastRun.compareText,
                          lastRun.instruction,
                          true,
                        );
                      }}
                      className="flex items-center gap-1 rounded-full border border-slate-200 bg-white px-2 py-1 text-[8px] font-medium text-slate-500 hover:border-indigo-200 hover:text-indigo-600"
                      data-testid="ai-refresh-result"
                    >
                      <RefreshCw className="size-2.5" />
                      重新生成
                    </button>
                  )}
                </div>
              </div>
              {citations.length > 0 && (
                <div className="mt-2 flex items-center gap-1 overflow-x-auto pb-1">
                  <MapPin className="size-3 shrink-0 text-sky-500" />
                  {citations.map(([label, target]) => (
                    <button
                      key={label}
                      type="button"
                      onClick={() => {
                        const location = locateOfficeReference(
                          documentType,
                          target,
                        );
                        setStatus(
                          location.located
                            ? `已定位到 ${label}${
                                location.page
                                  ? ` · 第 ${location.page} 页`
                                  : ""
                              }`
                            : `无法定位到 ${label}`,
                        );
                        if (location.located && documentType === "word") {
                          window.setTimeout(() => {
                            const page = getCurrentWordPage();
                            if (page) {
                              setStatus(`已定位到 ${label} · 第 ${page} 页`);
                            }
                          }, 300);
                        }
                      }}
                      className="shrink-0 rounded-full border border-sky-100 bg-sky-50 px-2 py-0.5 font-mono text-[8px] text-sky-700 hover:border-sky-300 hover:bg-sky-100"
                      title={`定位到 ${label}`}
                    >
                      {label}
                    </button>
                  ))}
                </div>
              )}
              <div
                className={`mt-2 overflow-auto rounded-xl border border-slate-200 bg-white p-3 ${
                  reviewMode ? "max-h-[430px]" : "max-h-[260px]"
                }`}
              >
                {activeAction === "template_controls" &&
                contentControlBlocks.length > 0 ? (
                  <div className="space-y-2">
                    {nonRevisionBlocks.length > 0 && (
                      <WriterBlockPreview blocks={nonRevisionBlocks} />
                    )}
                    <div className="rounded-xl border border-indigo-200 bg-indigo-50/50 p-2.5">
                      <div className="flex items-center justify-between gap-2">
                        <span className="flex items-center gap-1 text-[10px] font-semibold text-indigo-800">
                          <ListChecks className="size-3.5" />
                          可执行控件填写
                        </span>
                        <span className="rounded-full bg-white px-2 py-0.5 text-[8px] text-indigo-600">
                          {contentPlanAppliedCount}/
                          {contentControlBlocks.length} 已应用
                        </span>
                      </div>
                      <div className="mt-2 space-y-1">
                        {contentControlBlocks.map((block, index) => (
                          <div
                            key={`${block.control}-${block.tag}-${index}`}
                            className="rounded-lg border border-indigo-100 bg-white px-2 py-1.5"
                          >
                            <div className="text-[9px] font-medium text-slate-700">
                              {index + 1}. 控件 {block.control} ·{" "}
                              <span className="font-mono text-indigo-600">
                                {block.tag}
                              </span>{" "}
                              → {block.value}
                            </div>
                            <div className="mt-0.5 text-[8px] text-slate-500">
                              {block.reason}
                            </div>
                          </div>
                        ))}
                      </div>
                      <div className="mt-2 flex gap-1.5">
                        <button
                          type="button"
                          disabled={
                            contentPlanApplying ||
                            contentPlanAppliedCount >=
                              contentControlBlocks.length
                          }
                          onClick={() => void applyContentPlan()}
                          className="flex h-8 flex-1 items-center justify-center gap-1 rounded-full bg-indigo-600 text-[10px] font-semibold text-white hover:bg-indigo-700 disabled:bg-slate-200 disabled:text-slate-400"
                          data-testid="ai-content-plan-apply"
                        >
                          <ListChecks className="size-3" />
                          {contentPlanApplying
                            ? "正在填写"
                            : contentPlanAppliedCount >=
                                contentControlBlocks.length
                              ? "已全部填写"
                              : "填写全部"}
                        </button>
                        {contentPlanBefore &&
                          contentPlanAppliedCount > 0 && (
                            <button
                              type="button"
                              disabled={contentPlanApplying}
                              onClick={() => void undoContentPlan()}
                              className="h-8 rounded-full border border-indigo-200 bg-white px-3 text-[9px] text-indigo-700 hover:bg-indigo-50 disabled:opacity-50"
                              data-testid="ai-content-plan-undo"
                            >
                              撤销本次填写
                            </button>
                          )}
                      </div>
                    </div>
                  </div>
                ) : (activeAction === "transaction_edit" ||
                  templateRebuildMode) &&
                transactionOperations.length > 0 ? (
                  <div className="space-y-2">
                    <div className="rounded-xl border border-rose-200 bg-rose-50/50 p-2.5">
                      <div className="flex items-center justify-between gap-2">
                        <span className="flex items-center gap-1 text-[10px] font-semibold text-rose-800">
                          <FileDiff className="size-3.5" />
                          {templateRebuildMode
                            ? "内容套模板原子填充"
                            : "跨结构原子事务"}
                        </span>
                        <span className="rounded-full bg-white px-2 py-0.5 text-[8px] text-rose-600">
                          {transactionPlanAppliedCount}/
                          {transactionOperations.length} 已应用 ·{" "}
                          {transactionKinds.size} 类结构
                        </span>
                      </div>
                      <p className="mt-1 text-[8px] leading-4 text-rose-700">
                        {templateRebuildMode
                          ? "保留模板现有节、页眉页脚、图片和样式；只填充已有段落、控件和表格，任一步失败会恢复原模板。"
                          : "段落先校验原文，再填写控件，最后调整表格；任一步失败会恢复事务前完整文档。"}
                      </p>
                      {templateRebuildMode && (
                        <button
                          type="button"
                          onClick={() => {
                            setPhase("idle");
                            setTemplateRebuildOpen(true);
                          }}
                          disabled={transactionPlanApplying}
                          className="mt-1 rounded-full border border-teal-200 bg-white px-2 py-0.5 text-[8px] text-teal-700 hover:bg-teal-50 disabled:opacity-50"
                          data-testid="ai-template-rebuild-change-source"
                        >
                          更换源文件
                        </button>
                      )}
                      {templateRebuildMode &&
                        templateRebuildSourceCatalog.fields.length > 0 && (
                          <div
                            className="mt-2 rounded-lg border border-teal-200 bg-white/90 p-2"
                            data-testid="ai-template-source-mapping"
                          >
                            <div className="flex items-center justify-between gap-2">
                              <span className="text-[9px] font-semibold text-teal-900">
                                源字段映射
                              </span>
                              <span className="rounded-full bg-teal-50 px-2 py-0.5 text-[8px] text-teal-700">
                                已映射 {mappedSourceFields.length} · 未映射{" "}
                                {unmappedSourceFields.length}
                              </span>
                            </div>
                            <p className="mt-1 text-[8px] leading-4 text-teal-700">
                              只写入下列已映射字段；未映射内容不会由 AI
                              猜测位置。应用前请核对源字段、目标与生成值。
                            </p>
                            {templateRebuildMergedTargets > 0 && (
                              <p className="mt-1 rounded-md bg-sky-50 px-2 py-1 text-[8px] leading-4 text-sky-700">
                                跨批次出现了重复模板目标，已按源文件顺序保留最早字段并自动合并{" "}
                                {templateRebuildMergedTargets} 条冲突操作。
                              </p>
                            )}
                            {templateRebuildSourceCatalog.truncated && (
                              <p className="mt-1 rounded-md bg-amber-50 px-2 py-1 text-[8px] leading-4 text-amber-700">
                                源结构超过本版预览上限，未映射清单可能不完整；
                                当前只展示已解析的{" "}
                                {templateRebuildSourceCatalog.fields.length}{" "}
                                个字段。
                              </p>
                            )}
                            <div className="mt-2 grid gap-2 sm:grid-cols-2">
                              <div className="min-w-0">
                                <p className="mb-1 text-[8px] font-semibold text-teal-800">
                                  已映射
                                </p>
                                <div className="max-h-[120px] space-y-1 overflow-auto pr-1">
                                  {mappedSourceFields.length ? (
                                    mappedSourceFields.map((field) => (
                                      <div
                                        key={`mapped-${field.ref}`}
                                        className="rounded-md border border-teal-100 bg-teal-50/60 px-1.5 py-1"
                                      >
                                        <div className="flex items-center justify-between gap-1 text-[8px] font-medium text-teal-900">
                                          <span className="min-w-0 truncate">
                                            {field.label}
                                          </span>
                                          <span className="shrink-0 font-mono text-[7px] text-teal-600">
                                            {field.ref}
                                          </span>
                                        </div>
                                        <div className="mt-0.5 line-clamp-2 text-[7px] leading-3 text-teal-700">
                                          {field.value}
                                        </div>
                                        {field.valueTruncated && (
                                          <div className="mt-0.5 text-[7px] text-amber-600">
                                            原值 {field.valueLength} 字，此处仅显示前{" "}
                                            {field.value.length} 字
                                          </div>
                                        )}
                                      </div>
                                    ))
                                  ) : (
                                    <p className="rounded-md border border-dashed border-teal-200 px-2 py-2 text-[8px] text-teal-600">
                                      尚未生成带源字段来源的操作
                                    </p>
                                  )}
                                </div>
                              </div>
                              <div className="min-w-0">
                                <p className="mb-1 text-[8px] font-semibold text-amber-800">
                                  未映射
                                </p>
                                <div className="max-h-[120px] space-y-1 overflow-auto pr-1">
                                  {unmappedSourceFields.length ? (
                                    unmappedSourceFields
                                      .slice(0, 300)
                                      .map((field) => (
                                      <div
                                        key={`unmapped-${field.ref}`}
                                        className="rounded-md border border-amber-100 bg-amber-50/60 px-1.5 py-1"
                                      >
                                        <div className="flex items-center justify-between gap-1 text-[8px] font-medium text-amber-900">
                                          <span className="min-w-0 truncate">
                                            {field.label}
                                          </span>
                                          <span className="shrink-0 font-mono text-[7px] text-amber-600">
                                            {field.ref}
                                          </span>
                                        </div>
                                        <div className="mt-0.5 line-clamp-2 text-[7px] leading-3 text-amber-700">
                                          {field.value}
                                        </div>
                                        {field.valueTruncated && (
                                          <div className="mt-0.5 text-[7px] text-amber-600">
                                            原值 {field.valueLength} 字，此处仅显示前{" "}
                                            {field.value.length} 字
                                          </div>
                                        )}
                                      </div>
                                      ))
                                  ) : (
                                    <p className="rounded-md border border-dashed border-emerald-200 bg-emerald-50 px-2 py-2 text-[8px] text-emerald-700">
                                      全部源字段均已映射
                                    </p>
                                  )}
                                  {unmappedSourceFields.length > 300 && (
                                    <p className="rounded-md bg-amber-50 px-2 py-1 text-[7px] text-amber-700">
                                      为保证页面流畅，未映射清单只展示前 300 项；计数和应用校验仍覆盖全部{" "}
                                      {unmappedSourceFields.length} 项。
                                    </p>
                                  )}
                                </div>
                              </div>
                            </div>
                          </div>
                        )}
                      <div className="mt-2 max-h-[220px] space-y-1 overflow-auto">
                        {transactionOperations.map((block, index) => (
                          <div
                            key={`${block.kind}-${index}`}
                            className="rounded-lg border border-rose-100 bg-white px-2 py-1.5"
                          >
                            <div className="flex items-center justify-between gap-2">
                              <span className="text-[9px] font-medium text-slate-700">
                                {index + 1}.{" "}
                                {describeTransactionOperation(block)}
                              </span>
                              <span className="shrink-0 rounded-full bg-slate-100 px-1.5 py-0.5 text-[7px] text-slate-500">
                                {block.kind === "revision"
                                  ? "段落"
                                  : block.kind === "table_operation"
                                    ? "表格"
                                    : "控件"}
                              </span>
                            </div>
                            <div className="mt-0.5 line-clamp-2 text-[8px] text-slate-500">
                              {block.kind === "revision"
                                ? block.replacement
                                : block.reason}
                            </div>
                            {block.sourceRef && (
                              <div className="mt-1 font-mono text-[7px] text-teal-600">
                                源字段 {block.sourceRef}
                              </div>
                            )}
                          </div>
                        ))}
                      </div>
                      <div className="mt-2 flex gap-1.5">
                        <button
                          type="button"
                          disabled={
                            transactionPlanApplying ||
                            (phase !== "preview" && phase !== "done") ||
                            !transactionOperationSetValid ||
                            transactionPlanAppliedCount >=
                              transactionOperations.length
                          }
                          onClick={() => void applyTransactionPlan()}
                          className="flex h-8 flex-1 items-center justify-center gap-1 rounded-full bg-rose-600 text-[10px] font-semibold text-white hover:bg-rose-700 disabled:bg-slate-200 disabled:text-slate-400"
                          data-testid="ai-transaction-plan-apply"
                        >
                          <Sparkles className="size-3" />
                          {transactionPlanApplying
                            ? "正在原子应用"
                            : transactionPlanAppliedCount >=
                                transactionOperations.length
                              ? "事务已全部应用"
                              : templateRebuildMode
                                ? "套入当前模板"
                                : "应用整个事务"}
                        </button>
                        {transactionPlanAppliedCount > 0 && (
                          <button
                            type="button"
                            disabled={transactionPlanApplying}
                            onClick={() => void undoTransactionPlan()}
                            className="h-8 rounded-full border border-rose-200 bg-white px-3 text-[9px] text-rose-700 hover:bg-rose-50 disabled:opacity-50"
                            data-testid="ai-transaction-plan-undo"
                          >
                            整体撤销
                          </button>
                        )}
                      </div>
                    </div>
                  </div>
                ) : activeAction === "table_edit" &&
                tableOperationBlocks.length > 0 ? (
                  <div className="space-y-2">
                    {nonRevisionBlocks.length > 0 && (
                      <WriterBlockPreview blocks={nonRevisionBlocks} />
                    )}
                    <div className="rounded-xl border border-violet-200 bg-violet-50/50 p-2.5">
                      <div className="flex items-center justify-between gap-2">
                        <span className="flex items-center gap-1 text-[10px] font-semibold text-violet-800">
                          <Table2 className="size-3.5" />
                          可执行表格操作
                        </span>
                        <span className="rounded-full bg-white px-2 py-0.5 text-[8px] text-violet-600">
                          {tablePlanAppliedCount}/
                          {tableOperationBlocks.length} 已应用
                        </span>
                      </div>
                      <div className="mt-2 space-y-1">
                        {tableOperationBlocks.map((block, index) => (
                          <div
                            key={`${block.table}-${block.operation}-${index}`}
                            className="rounded-lg border border-violet-100 bg-white px-2 py-1.5"
                          >
                            <div className="text-[9px] font-medium text-slate-700">
                              {index + 1}. {describeTableOperation(block)}
                            </div>
                            <div className="mt-0.5 text-[8px] text-slate-500">
                              {block.reason}
                            </div>
                          </div>
                        ))}
                      </div>
                      <div className="mt-2 flex gap-1.5">
                        <button
                          type="button"
                          disabled={
                            tablePlanApplying ||
                            tablePlanAppliedCount >=
                              tableOperationBlocks.length
                          }
                          onClick={() => void applyTablePlan()}
                          className="flex h-8 flex-1 items-center justify-center gap-1 rounded-full bg-violet-600 text-[10px] font-semibold text-white hover:bg-violet-700 disabled:bg-slate-200 disabled:text-slate-400"
                          data-testid="ai-table-plan-apply"
                        >
                          <Sparkles className="size-3" />
                          {tablePlanApplying
                            ? "正在应用"
                            : tablePlanAppliedCount >=
                                tableOperationBlocks.length
                              ? "已全部应用"
                              : "应用全部"}
                        </button>
                        {tablePlanBefore && tablePlanAppliedCount > 0 && (
                          <button
                            type="button"
                            disabled={tablePlanApplying}
                            onClick={() => void undoTablePlan()}
                            className="h-8 rounded-full border border-violet-200 bg-white px-3 text-[9px] text-violet-700 hover:bg-violet-50 disabled:opacity-50"
                            data-testid="ai-table-plan-undo"
                          >
                            撤销本次修改
                          </button>
                        )}
                      </div>
                    </div>
                  </div>
                ) : reviewMode ? (
                  <div className="space-y-2">
                    {nonRevisionBlocks.length > 0 && (
                      <WriterBlockPreview blocks={nonRevisionBlocks} />
                    )}
                    {revisions.map(({ block, key }) => {
                      const decision = revisionDecisions[key];
                      const isHandled =
                        decision === "submitted" || decision === "rejected";
                      return (
                        <article
                          key={key}
                          className={`rounded-xl border p-3 ${
                            decision === "submitted"
                              ? "border-emerald-200 bg-emerald-50/40"
                              : decision === "rejected"
                                ? "border-slate-200 bg-slate-50 opacity-70"
                                : decision === "stale" || decision === "error"
                                  ? "border-rose-200 bg-rose-50/40"
                                  : "border-slate-200"
                          }`}
                        >
                          <div className="flex items-center justify-between gap-2">
                            <div className="flex items-center gap-2">
                              <span className="font-mono text-[9px] text-slate-500">
                                {block.target}
                              </span>
                              <span className="rounded-full bg-amber-50 px-2 py-0.5 text-[9px] text-amber-700">
                                {block.severity === "high"
                                  ? "高优先级"
                                  : block.severity === "medium"
                                    ? "中优先级"
                                    : "低优先级"}
                              </span>
                            </div>
                            {decision === "submitted" && (
                              <span className="flex items-center gap-1 text-[9px] text-emerald-700">
                                <Check className="size-3" />
                                已提交 Word 修订
                              </span>
                            )}
                            {decision === "rejected" && (
                              <span className="text-[9px] text-slate-500">
                                已拒绝
                              </span>
                            )}
                            {decision === "reverting" && (
                              <span className="text-[9px] text-slate-500">
                                正在拒绝修订
                              </span>
                            )}
                            {decision === "reverted" && (
                              <span className="text-[9px] text-slate-500">
                                已拒绝修订
                              </span>
                            )}
                            {decision === "stale" && (
                              <span className="text-[9px] text-rose-600">
                                原文已变化
                              </span>
                            )}
                          </div>
                          <div className="mt-2 grid gap-2 md:grid-cols-2">
                            <div className="rounded-lg border border-rose-100 bg-rose-50/70 p-2">
                              <div className="mb-1 text-[8px] font-medium uppercase tracking-wide text-rose-500">
                                原文
                              </div>
                              <p className="text-[9px] leading-4 text-rose-800 line-through">
                                {block.original}
                              </p>
                            </div>
                            <div className="rounded-lg border border-emerald-100 bg-emerald-50/70 p-2">
                              <div className="mb-1 text-[8px] font-medium uppercase tracking-wide text-emerald-600">
                                建议
                              </div>
                              <p className="text-[9px] leading-4 text-emerald-900">
                                {block.replacement}
                              </p>
                            </div>
                          </div>
                          <p className="mt-2 text-[9px] leading-4 text-slate-500">
                            {block.reason}
                          </p>
                          {canEdit && !isHandled && (
                            <div className="mt-2 flex items-center justify-end gap-1.5">
                              <button
                                type="button"
                                onClick={() => rejectRevision(key)}
                                className="h-7 rounded-full border border-slate-200 px-3 text-[9px] text-slate-600 hover:bg-slate-50"
                              >
                                拒绝
                              </button>
                              <button
                                type="button"
                                onClick={() =>
                                  void acceptRevision(key, block)
                                }
                                disabled={decision === "applying"}
                                className="flex h-7 items-center gap-1 rounded-full bg-emerald-600 px-3 text-[9px] font-semibold text-white hover:bg-emerald-700 disabled:opacity-60"
                                data-testid={`ai-revision-accept-${block.target}`}
                              >
                                <Check className="size-3" />
                                {decision === "applying" ? "提交中" : "提交修订"}
                              </button>
                            </div>
                          )}
                          {canEdit && decision === "submitted" && (
                            <div className="mt-2 flex justify-end">
                              <button
                                type="button"
                                onClick={() => void revertRevision(key, block)}
                                className="h-7 rounded-full border border-slate-200 px-3 text-[9px] text-slate-600 hover:bg-slate-50"
                              >
                                拒绝 Word 修订
                              </button>
                            </div>
                          )}
                        </article>
                      );
                    })}
                  </div>
                ) : (
                  <WriterBlockPreview blocks={blocks} />
                )}
              </div>
              {reviewMode && reviewFollowupOpen && (
                <div className="mt-2 flex items-center gap-1.5 rounded-full border border-sky-200 bg-sky-50/60 p-1 pl-2">
                  <FileDiff className="size-3.5 shrink-0 text-sky-600" />
                  <input
                    autoFocus
                    value={reviewInstruction}
                    onChange={(event) => setReviewInstruction(event.target.value)}
                    onKeyDown={(event) => {
                      if (
                        event.key === "Enter" &&
                        !event.shiftKey &&
                        reviewInstruction.trim()
                      ) {
                        event.preventDefault();
                        setReviewFollowupOpen(false);
                        void runAction(
                          reviewAction,
                          "",
                          "",
                          reviewInstruction,
                        );
                        setReviewInstruction("");
                      }
                    }}
                    className="h-7 min-w-0 flex-1 bg-transparent text-[9px] outline-none placeholder:text-slate-400"
                    placeholder="继续调整，例如：语气更正式，重点保留风险"
                    data-testid="ai-review-followup"
                  />
                  <button
                    type="button"
                    disabled={!reviewInstruction.trim()}
                    onClick={() => {
                      setReviewFollowupOpen(false);
                      void runAction(
                        reviewAction,
                        "",
                        "",
                        reviewInstruction,
                      );
                      setReviewInstruction("");
                    }}
                    className="h-7 rounded-full bg-sky-600 px-3 text-[9px] font-semibold text-white disabled:bg-slate-200 disabled:text-slate-400"
                  >
                    重新审阅
                  </button>
                </div>
              )}
              <div className="mt-2 flex items-center gap-1.5">
                {reviewMode && (
                  <span className="mr-auto text-[9px] text-slate-500">
                    已处理 {handledRevisionCount}/{revisionCount}
                  </span>
                )}
                {activeAction === "compare" && (
                  <button
                    type="button"
                    onClick={exportCompareReport}
                    className="flex h-8 items-center justify-center gap-1 rounded-full border border-sky-200 bg-sky-50 px-3 text-[10px] text-sky-700 hover:bg-sky-100"
                    data-testid="ai-compare-export"
                  >
                    <Download className="size-3" />
                    导出对比报告
                  </button>
                )}
                <button
                  type="button"
                  onClick={copyResult}
                  className="flex h-8 items-center justify-center gap-1 rounded-full border border-slate-200 px-3 text-[10px] text-slate-600 hover:bg-slate-50"
                >
                  <Copy className="size-3" />
                  复制
                </button>
                {canEdit &&
                  !reviewMode &&
                  activeAction !== "table_edit" &&
                  activeAction !== "template_controls" && (
                  <button
                    type="button"
                    onClick={insertResult}
                    className="flex h-8 flex-1 items-center justify-center gap-1 rounded-full bg-sky-600 text-[10px] font-semibold text-white hover:bg-sky-700"
                    data-testid="ai-document-insert"
                  >
                    <Plus className="size-3" />
                    插入当前光标
                  </button>
                  )}
                {reviewMode && canEdit && appliedRevisions.length > 0 && (
                  <button
                    type="button"
                    onClick={() => void revertAllRevisions()}
                    className="h-8 rounded-full border border-slate-200 px-3 text-[10px] text-slate-600 hover:bg-slate-50"
                  >
                    拒绝已提交的 {appliedRevisions.length} 条修订
                  </button>
                )}
                {reviewMode && canEdit && (
                  <button
                    type="button"
                    onClick={() => setReviewFollowupOpen(true)}
                    className="h-8 rounded-full border border-sky-200 bg-sky-50 px-3 text-[10px] text-sky-700 hover:bg-sky-100"
                  >
                    继续调整
                  </button>
                )}
                {activeAction === "qa" && (
                  <button
                    type="button"
                    onClick={() => {
                      setQaQuestion("");
                      setQaOpen(true);
                      setPhase("idle");
                    }}
                    className="h-8 rounded-full border border-violet-200 bg-violet-50 px-3 text-[10px] text-violet-700 hover:bg-violet-100"
                    data-testid="ai-document-qa-continue"
                  >
                    继续追问
                  </button>
                )}
                {reviewMode && (
                  <button
                    type="button"
                    onClick={onClose}
                    className="h-8 flex-1 rounded-full bg-slate-800 px-3 text-[10px] font-semibold text-white hover:bg-slate-900"
                  >
                    完成审阅
                  </button>
                )}
                <button
                  type="button"
                  onClick={() => setTraceOpen(true)}
                  className="grid size-8 place-items-center rounded-full border border-slate-200 text-slate-500 hover:bg-slate-50 hover:text-slate-800"
                  aria-label="查看全文 AI 工作详情"
                >
                  <AlignLeft className="size-3" />
                </button>
              </div>
            </>
          )}

          {(phase === "done" || phase === "error") && (
            <div
              className={`mt-2 rounded-xl border px-3 py-2 text-[10px] ${
                phase === "done"
                  ? "border-emerald-200 bg-emerald-50 text-emerald-700"
                  : "border-rose-200 bg-rose-50 text-rose-700"
              }`}
            >
              <div className="flex items-center justify-between gap-2">
                <span>{status}</span>
                {phase === "error" && trace.length > 0 && (
                  <button
                    type="button"
                    onClick={() => setTraceOpen(true)}
                    className="shrink-0 rounded-full border border-rose-200 bg-white px-2 py-1 text-[8px] text-rose-700 hover:bg-rose-50"
                    data-testid="ai-error-trace"
                  >
                    查看原始输出
                  </button>
                )}
              </div>
            </div>
          )}
        </section>
      )}

      <AiTraceDrawer
        open={traceOpen}
        status={status}
        trace={trace}
        startedAt={startedAt}
        onClose={() => setTraceOpen(false)}
      />
    </div>
  );
}

async function getTemplateReplacementStyle(target: string) {
  const active = await getActiveTemplateRules();
  if (!active?.rules.length) return undefined;
  const paragraph = readWordDocumentContext()?.paragraphs.find(
    (item) => item.id === target,
  );
  const fontRule =
    active.rules.find((rule) => {
      const styleNames = rule.selector.styleNames || [];
      const isHeadingRule = styleNames.some((name) =>
        /heading|title|标题/i.test(name),
      );
      return paragraph?.isHeading ? isHeadingRule : !isHeadingRule;
    }) ||
    active.rules.find((rule) =>
      rule.assertions.some((assertion) => assertion.kind === "font"),
    );
  const fontAssertion = fontRule?.assertions.find(
    (assertion) => assertion.kind === "font",
  );
  const lineSpacing = fontRule?.assertions.find(
    (assertion) => assertion.kind === "line_spacing",
  );
  if (!fontAssertion?.fontFamily || !fontAssertion.sizePt) return undefined;
  return {
    fontFamily: fontAssertion.fontFamily,
    fontSizePt: fontAssertion.sizePt,
    lineHeight:
      lineSpacing?.kind === "line_spacing" ? lineSpacing.value : 1.5,
  };
}

function conversationHistoryStorageKey(title: string) {
  return `dms:ai-history:${title || "untitled-document"}`;
}

function isConversationHistoryAction(action: string) {
  return [
    "qa",
    "review",
    "template_apply",
    "template_fill",
    "table_edit",
    "template_controls",
  ].includes(action);
}

function readConversationHistory(key: string) {
  if (typeof window === "undefined") return [];
  try {
    const value = JSON.parse(window.sessionStorage.getItem(key) || "[]");
    return Array.isArray(value)
      ? value
          .filter(
            (item): item is string =>
              typeof item === "string" && Boolean(item.trim()),
          )
          .slice(-6)
      : [];
  } catch {
    return [];
  }
}

function writeConversationHistory(key: string, history: string[]) {
  if (typeof window === "undefined") return;
  try {
    window.sessionStorage.setItem(key, JSON.stringify(history.slice(-6)));
  } catch {
    // Conversation context remains available in component state.
  }
}

function clamp(value: number, min: number, max: number) {
  return Math.min(Math.max(value, min), Math.max(min, max));
}

function currentDocumentName() {
  const runtime = getWordEditorRuntime();
  const runtimeName = runtime?.asc_getDocumentName?.();
  if (runtimeName?.trim()) return runtimeName.trim();
  if (typeof window !== "undefined") {
    const fileName = new URLSearchParams(window.location.search).get(
      "fileName",
    );
    if (fileName?.trim()) return fileName.trim();
  }
  return document.title || "Office 文档";
}

function safeFilePart(value: string) {
  return value
    .replace(/\.(docx|xlsx|pptx)$/i, "")
    .replace(/[\\/:*?"<>|]/g, "-")
    .trim()
    .slice(0, 80) || "Office文档";
}

function formatVersionTime(value: string) {
  const timestamp = Date.parse(value);
  return Number.isFinite(timestamp)
    ? new Intl.DateTimeFormat("zh-CN", {
        month: "2-digit",
        day: "2-digit",
        hour: "2-digit",
        minute: "2-digit",
      }).format(timestamp)
    : value;
}

function formatFileSize(bytes: number) {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}

function escapeHtml(value: string) {
  return value
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function summarizeSupplementContext(text: string) {
  if (!text.trim()) return "";
  const lines = text.split("\n").filter(Boolean);
  const embeddedLines = lines.filter((line) => line.startsWith("[嵌入"));
  const omittedEmbedded = Number(
    text.match(/…其余\s+(\d+)\s+个嵌入对象/)?.[1] || 0,
  );
  const embedded = embeddedLines.length + omittedEmbedded;
  const recognized = embeddedLines.filter(
    (line) =>
      !/(?:无法识别|未知二进制)/.test(line) &&
      /\]\s+大小\s+[\d,\s]+字节；\S/.test(line),
  ).length;
  const external = lines.filter((line) => line.startsWith("[外部链接")).length;
  const footnotes = lines.filter((line) => line.startsWith("[脚注")).length;
  return [
    embedded
      ? `${embedded} 个嵌入对象${
          recognized ? `（已识别 ${recognized}）` : ""
        }`
      : "",
    external ? `${external} 个外部链接` : "",
    footnotes ? `${footnotes} 条脚注` : "",
  ]
    .filter(Boolean)
    .join("、");
}

function annotateFootnoteReferenceLocations(
  text: string,
  paragraphs: Array<{ id: string; text: string }>,
) {
  return text
    .split("\n")
    .map((line) => {
      const markerIndex = line.indexOf("[脚注引用");
      if (markerIndex <= 0 || /^\[P\d+\]/.test(line)) return line;
      const label = line
        .slice(0, markerIndex)
        .replace(/\s+/g, " ")
        .trim();
      if (!label || label.length > 240) return line;
      const matches = paragraphs.filter((paragraph) => {
        const paragraphText = paragraph.text.replace(/\s+/g, " ").trim();
        return paragraphText === label || paragraphText.includes(label);
      });
      const matched =
        matches.find(
          (paragraph) =>
            paragraph.text.replace(/\s+/g, " ").trim() === label,
        ) || matches.at(-1);
      return matched ? `[${matched.id}] ${line}` : line;
    })
    .join("\n");
}

function hashText(value: string) {
  let hash = 2166136261;
  for (let index = 0; index < value.length; index += 1) {
    hash ^= value.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return (hash >>> 0).toString(36);
}
