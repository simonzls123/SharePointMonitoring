"use client";

import {
  Loader2,
  ScanSearch,
  ShieldCheck,
  Sparkles,
  X,
} from "lucide-react";
import { useRef, useState } from "react";
import {
  extractDocxText,
  streamAiTemplateRuleScan,
  type AiRuleProposal,
} from "@/utils/editor/ai-client";
import { findTemplateRuleConflicts } from "@/utils/editor/template-rule-validation";
import {
  ensureFilePermission,
  inferTemplateRuleCategory,
  type TemplateRuleAssertion,
  type TemplateRuleSelector,
  type WorkspaceTemplateRecord,
} from "@/utils/workspace-store";

interface ScanCandidate {
  proposal: AiRuleProposal;
  selector: TemplateRuleSelector;
  matched: boolean;
}

export default function TemplateRuleScan({
  template,
  ruleSetId,
  onClose,
  onStartSelection,
}: {
  template: WorkspaceTemplateRecord;
  ruleSetId: string;
  onClose: () => void;
  onStartSelection: () => void;
}) {
  const [instruction, setInstruction] = useState(
    "查找责任、时限、必需列、空值、术语和格式一致性等问题",
  );
  const [running, setRunning] = useState(false);
  const [progress, setProgress] = useState("");
  const [trace, setTrace] = useState<string[]>([]);
  const [candidates, setCandidates] = useState<ScanCandidate[]>([]);
  const [selected, setSelected] = useState<Set<number>>(new Set());
  const [error, setError] = useState<string | null>(null);
  const controllerRef = useRef<AbortController | null>(null);

  const runScan = async () => {
    if (!instruction.trim()) {
      setError("请说明希望扫描的检查类型");
      return;
    }
    const controller = new AbortController();
    controllerRef.current?.abort();
    controllerRef.current = controller;
    setRunning(true);
    setCandidates([]);
    setSelected(new Set());
    setTrace([]);
    setError(null);
    setProgress("正在读取模板结构…");
    try {
      if (!(await ensureFilePermission(template.handle, "read"))) {
        throw new Error("没有获得模板读取权限");
      }
      const file = await template.handle.getFile();
      const extracted = await extractDocxText(file);
      setProgress(
        `已读取 ${extracted.characters} 个字符，DeepSeek 正在扫描…`,
      );
      const found: ScanCandidate[] = [];
      for await (const event of streamAiTemplateRuleScan(
        {
          title: template.name,
          instruction: instruction.trim(),
          documentText: extracted.text,
        },
        controller.signal,
      )) {
        if (event.type === "progress") {
          setProgress(event.message);
        } else if (event.type === "trace") {
          setTrace((current) => [...current.slice(-6), event.message]);
        } else if (event.type === "rule_proposal") {
          const selector = normalizeScanSelector(event.proposal.selector);
          if (!selector) continue;
          found.push({
            proposal: event.proposal,
            selector,
            matched: selectorMatchesText(selector, extracted.text),
          });
          setCandidates([...found]);
        } else if (event.type === "error") {
          throw new Error(event.message);
        }
      }
      const matchedIndexes = found.flatMap((candidate, index) =>
        candidate.matched ? [index] : [],
      );
      setSelected(new Set(matchedIndexes));
      setProgress(
        found.length
          ? `发现 ${found.length} 条候选，其中 ${matchedIndexes.length} 条命中模板证据`
          : "未发现可安全生成的候选规则",
      );
    } catch (scanError) {
      if (controller.signal.aborted) return;
      setProgress("");
      setError(
        scanError instanceof Error
          ? scanError.message
          : String(scanError),
      );
    } finally {
      if (controllerRef.current === controller) setRunning(false);
    }
  };

  const copySelected = async () => {
    if (!selected.size) {
      setError("请至少选择一条候选");
      return;
    }
    setError(null);
    try {
      const text = [...selected]
        .map((index) => candidates[index])
        .filter(Boolean)
        .map(
          (candidate) =>
            `${candidate.proposal.name}\n${candidate.proposal.description}\n条件：${JSON.stringify(candidate.proposal.assertions)}`,
        )
        .join("\n\n");
      await navigator.clipboard.writeText(text);
      setProgress(
        `已复制 ${selected.size} 条候选条件；请到选区工作台完成测试`,
      );
    } catch (copyError) {
      setError(copyError instanceof Error ? copyError.message : "复制候选失败");
    }
  };

  return (
    <div className="fixed inset-0 z-[120] grid place-items-center bg-slate-950/30 p-4 backdrop-blur-sm">
      <section
        className="flex max-h-[86vh] w-full max-w-2xl flex-col overflow-hidden rounded-3xl border border-sky-100 bg-white/94 text-slate-800 shadow-[0_24px_80px_rgba(15,23,42,0.24)] backdrop-blur-2xl"
        aria-label="AI 扫描模板规则"
        data-testid="template-rule-scan-dialog"
      >
        <header className="flex items-start gap-3 border-b border-slate-200/70 px-4 py-3">
          <span className="grid size-9 place-items-center rounded-xl bg-sky-50 text-sky-700">
            <ScanSearch className="size-4" />
          </span>
          <div className="min-w-0 flex-1">
            <h3 className="text-sm font-semibold">AI 扫描整份模板</h3>
            <p className="mt-1 truncate text-[10px] text-slate-500">
              {template.name}
            </p>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="grid size-8 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-700"
            aria-label="关闭模板扫描"
          >
            <X className="size-4" />
          </button>
        </header>

        <div className="min-h-0 flex-1 overflow-y-auto px-4 py-3">
          <label className="text-[10px] font-medium text-slate-500">
            扫描关注点
            <textarea
              rows={2}
              value={instruction}
              onChange={(event) => setInstruction(event.target.value)}
              className="mt-1 w-full resize-none rounded-xl border border-slate-200 bg-white px-3 py-2 text-xs leading-5 outline-none focus:border-sky-400"
            />
          </label>
          <div className="mt-2 flex items-center gap-2">
            <button
              type="button"
              disabled={running}
              onClick={() => void runScan()}
              className="inline-flex h-9 items-center gap-2 rounded-full bg-sky-600 px-4 text-[10px] font-semibold text-white hover:bg-sky-700 disabled:bg-slate-300"
            >
              {running ? (
                <Loader2 className="size-3.5 animate-spin" />
              ) : (
                <Sparkles className="size-3.5" />
              )}
              开始扫描
            </button>
            {progress && (
              <span className="min-w-0 flex-1 truncate text-[9px] text-slate-500">
                {progress}
              </span>
            )}
            {trace.length > 0 && running && (
              <span
                className="max-w-[240px] truncate text-[8px] text-sky-500"
                title={trace.join("\n")}
              >
                {trace.at(-1)}
              </span>
            )}
          </div>

          {error && (
            <p className="mt-2 rounded-xl bg-amber-50 px-3 py-2 text-[10px] text-amber-700">
              {error}
            </p>
          )}

          <div className="mt-3 space-y-2">
            {candidates.map((candidate, index) => {
              const conflict = findTemplateRuleConflicts(
                candidates.map((item, candidateIndex) => ({
                  id: `candidate-${candidateIndex}`,
                  ruleSetId,
                  templateId: template.id,
                  sortOrder: candidateIndex + 1,
                  category: inferTemplateRuleCategory({
                    selector: candidate.selector,
                    assertions:
                      candidate.proposal
                        .assertions as unknown as TemplateRuleAssertion[],
                  }),
                  name: item.proposal.name,
                  description: item.proposal.description,
                  source: "template_scan",
                  evaluator: "hybrid",
                  scope: item.proposal.scope,
                  selector: item.selector,
                  assertions:
                    item.proposal.assertions as unknown as TemplateRuleAssertion[],
                  severity: item.proposal.severity,
                  enabled: false,
                  verification: {
                    status: "unverified",
                    positivePassed: 0,
                    positiveTotal: 0,
                    negativeMatched: 0,
                    negativeTotal: 0,
                    message: "",
                    verifiedAt: null,
                  },
                  provenance: {},
                  currentHash: "",
                  latestPassedRunId: null,
                  deletedAt: null,
                  version: 1,
                  createdAt: 0,
                  updatedAt: 0,
                })),
              ).has(`candidate-${index}`);
              return (
                <label
                  key={`${candidate.proposal.name}:${index}`}
                  className={`flex cursor-pointer items-start gap-2 rounded-xl border px-3 py-2.5 ${
                    candidate.matched
                      ? "border-slate-200 bg-white"
                      : "border-amber-200 bg-amber-50/60"
                  }`}
                >
                  <input
                    type="checkbox"
                    className="mt-0.5"
                    checked={selected.has(index)}
                    disabled={!candidate.matched || conflict}
                    onChange={() =>
                      setSelected((current) => {
                        const next = new Set(current);
                        if (next.has(index)) next.delete(index);
                        else next.add(index);
                        return next;
                      })
                    }
                  />
                  <span className="min-w-0 flex-1">
                    <span className="flex flex-wrap items-center gap-1.5">
                      <strong className="text-[11px]">
                        {candidate.proposal.name}
                      </strong>
                      <span className="rounded-full bg-sky-50 px-1.5 py-0.5 text-[8px] text-sky-700">
                        {candidate.proposal.scope}
                      </span>
                      {conflict && (
                        <span className="rounded-full bg-amber-100 px-1.5 py-0.5 text-[8px] text-amber-700">
                          重复候选
                        </span>
                      )}
                    </span>
                    <span className="mt-1 block text-[9px] leading-4 text-slate-500">
                      {candidate.proposal.description}
                    </span>
                    <span className="mt-1 block text-[8px] text-slate-400">
                      {candidate.matched
                        ? `已命中 ${candidate.selector.scopeKind} 模板证据`
                        : "Rust 已接受结构字段，但前端未在文本中发现完整证据"}
                    </span>
                  </span>
                </label>
              );
            })}
          </div>
        </div>

        <footer className="flex items-center justify-between border-t border-slate-200/70 px-4 py-3">
          <p className="max-w-[360px] text-[9px] leading-4 text-slate-400">
            扫描只发现候选，不写入规则库。创建前必须回到选区工作台完成正反例测试。
          </p>
          <div className="flex items-center gap-2">
            <button
              type="button"
              disabled={!selected.size}
              onClick={() => void copySelected()}
              className="h-9 rounded-full border border-slate-200 bg-white px-3 text-[9px] text-slate-600 hover:bg-slate-50 disabled:text-slate-300"
            >
              复制候选条件
            </button>
            <button
              type="button"
              onClick={onStartSelection}
              className="inline-flex h-9 items-center gap-1.5 rounded-full bg-slate-900 px-4 text-[10px] font-medium text-white hover:bg-slate-800"
            >
              <ShieldCheck className="size-3" />
              去选区测试
            </button>
          </div>
        </footer>
      </section>
    </div>
  );
}

function normalizeScanSelector(
  value: Record<string, unknown> | null,
): TemplateRuleSelector | null {
  if (!value) return null;
  const scopeKind = value.scopeKind;
  if (scopeKind === "document") return { scopeKind };
  if (
    scopeKind === "paragraph" &&
    typeof value.textPattern === "string" &&
    value.textPattern.trim()
  ) {
    return {
      scopeKind,
      textPattern: value.textPattern.trim(),
    };
  }
  if (scopeKind === "table") {
    const table =
      value.table && typeof value.table === "object"
        ? (value.table as Record<string, unknown>)
        : null;
    const headerCells = Array.isArray(table?.headerCells)
      ? table.headerCells.filter(
          (cell): cell is string =>
            typeof cell === "string" && Boolean(cell.trim()),
        )
      : [];
    if (headerCells.length) {
      return {
        scopeKind,
        table: {
          columns: headerCells.length,
          headerCells,
        },
      };
    }
  }
  return null;
}

function selectorMatchesText(selector: TemplateRuleSelector, text: string) {
  const normalized = text.replace(/\s+/g, " ").toLowerCase();
  if (selector.scopeKind === "document") return true;
  if (selector.scopeKind === "paragraph") {
    return Boolean(
      selector.textPattern &&
        normalized.includes(
          selector.textPattern.replace(/\s+/g, " ").toLowerCase(),
        ),
    );
  }
  if (selector.scopeKind === "table") {
    return Boolean(
      selector.table?.headerCells?.every((header) =>
        normalized.includes(header.toLowerCase()),
      ),
    );
  }
  return false;
}
