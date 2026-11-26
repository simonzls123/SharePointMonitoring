"use client";

import {
  BadgeCheck,
  FlaskConical,
  Loader2,
  ShieldAlert,
  X,
} from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { evaluateTemplateRuleExamples } from "@/utils/editor/template-rule-evaluator";
import { formatTemplateRuleStructureLocation } from "@/utils/editor/template-rule-structure";
import {
  confirmTemplateRuleExampleStructure,
  hashWorkspaceBlob,
  listTemplateRuleExamples,
  type TemplateRule,
  type TemplateRuleExample,
  type TemplateRuleRun,
  type WorkspaceTemplateRecord,
} from "@/utils/workspace-store";

export default function TemplateRuleRegression({
  rule,
  template,
  templateName,
  onClose,
  onVerified,
}: {
  rule: TemplateRule;
  template: WorkspaceTemplateRecord;
  templateName: string;
  onClose: () => void;
  onVerified: () => void | Promise<void>;
}) {
  const [examples, setExamples] = useState<TemplateRuleExample[]>([]);
  const [loading, setLoading] = useState(true);
  const [running, setRunning] = useState(false);
  const [progress, setProgress] = useState("");
  const [run, setRun] = useState<TemplateRuleRun | null>(null);
  const [error, setError] = useState<string | null>(null);
  const controllerRef = useRef<AbortController | null>(null);

  useEffect(() => {
    let active = true;
    void listTemplateRuleExamples(rule.id)
      .then((rows) => {
        if (active) setExamples(rows);
      })
      .catch((loadError) => {
        if (active) {
          setError(
            loadError instanceof Error
              ? loadError.message
              : String(loadError),
          );
        }
      })
      .finally(() => {
        if (active) setLoading(false);
      });
    return () => {
      active = false;
      controllerRef.current?.abort();
    };
  }, [rule.id]);

  const positiveCount = examples.filter(
    (example) => example.label === "positive",
  ).length;
  const negativeCount = examples.filter(
    (example) => example.label === "negative",
  ).length;

  const runRegression = async (
    evaluationExamples: TemplateRuleExample[] = examples,
  ) => {
    const hasPositive = evaluationExamples.some(
      (example) => example.label === "positive",
    );
    const hasNegative = evaluationExamples.some(
      (example) => example.label === "negative",
    );
    if (!hasPositive || !hasNegative) {
      setError("至少需要一个正例和一个错例");
      return;
    }
    const controller = new AbortController();
    controllerRef.current?.abort();
    controllerRef.current = controller;
    setRunning(true);
    setRun(null);
    setError(null);
    setProgress("正在独立判定全部示例…");
    try {
      const templateFileSha256 = await hashWorkspaceBlob(
        await template.handle.getFile(),
      );
      const nextRun = await evaluateTemplateRuleExamples({
        rule,
        examples: evaluationExamples,
        title: templateName,
        templateFileSha256,
        signal: controller.signal,
        onProgress: (nextProgress) =>
          setProgress(nextProgress.message),
      });
      setRun(nextRun);
      await onVerified();
    } catch (runError) {
      if (controller.signal.aborted) return;
      setProgress("");
      setError(
        runError instanceof Error ? runError.message : String(runError),
      );
    } finally {
      if (controllerRef.current === controller) setRunning(false);
    }
  };

  const confirmAmbiguousAnchor = async (
    resultExampleId: string,
    anchor: Parameters<typeof confirmTemplateRuleExampleStructure>[1],
  ) => {
    const exampleIndex = Number(resultExampleId.replace(/^E/, "")) - 1;
    const example = examples[exampleIndex];
    if (!example) {
      setError(`无法找到示例 ${resultExampleId}`);
      return;
    }
    setError(null);
    try {
      const confirmed = await confirmTemplateRuleExampleStructure(
        example.id,
        anchor,
      );
      const nextExamples = examples.map((item) =>
        item.id === example.id ? confirmed.example : item,
      );
      setExamples(nextExamples);
      await runRegression(nextExamples);
    } catch (confirmError) {
      setError(
        confirmError instanceof Error
          ? confirmError.message
          : String(confirmError),
      );
    }
  };

  return (
    <div className="fixed inset-0 z-[120] grid place-items-center bg-slate-950/30 p-4 backdrop-blur-sm">
      <section
        className="w-full max-w-xl rounded-3xl border border-sky-100 bg-white/94 p-4 text-slate-800 shadow-[0_24px_80px_rgba(15,23,42,0.24)] backdrop-blur-2xl"
        aria-label="规则正反例回归"
        data-testid="template-rule-regression-dialog"
      >
        <header className="flex items-start gap-3">
          <span className="grid size-9 place-items-center rounded-xl bg-sky-50 text-sky-700">
            <FlaskConical className="size-4" />
          </span>
          <div className="min-w-0 flex-1">
            <h3 className="text-sm font-semibold">独立正反例回归</h3>
            <p className="mt-1 truncate text-[10px] text-slate-500">
              {rule.name} · {templateName}
            </p>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="grid size-8 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-700"
            aria-label="关闭回归面板"
          >
            <X className="size-4" />
          </button>
        </header>

        <div className="mt-3 grid grid-cols-2 gap-2">
          <div className="rounded-xl bg-emerald-50 px-3 py-2">
            <p className="text-[9px] text-emerald-600">正确示例</p>
            <p className="mt-0.5 text-sm font-semibold text-emerald-800">
              {positiveCount}
            </p>
          </div>
          <div className="rounded-xl bg-rose-50 px-3 py-2">
            <p className="text-[9px] text-rose-600">错误示例</p>
            <p className="mt-0.5 text-sm font-semibold text-rose-800">
              {negativeCount}
            </p>
          </div>
        </div>

        {loading ? (
          <p className="mt-4 flex items-center gap-2 text-[10px] text-slate-500">
            <Loader2 className="size-3 animate-spin" />
            正在读取示例…
          </p>
        ) : (
          <div className="mt-3 max-h-40 space-y-1 overflow-y-auto">
            {examples.map((example, index) => (
              <div
                key={example.id}
                className="flex items-center gap-2 rounded-lg bg-slate-50 px-2.5 py-1.5 text-[9px]"
              >
                <span
                  className={`rounded-full px-1.5 py-0.5 ${
                    example.label === "positive"
                      ? "bg-emerald-100 text-emerald-700"
                      : "bg-rose-100 text-rose-700"
                  }`}
                >
                  {example.label === "positive" ? "正例" : "错例"} E
                  {index + 1}
                </span>
                <span className="min-w-0 flex-1 truncate text-slate-600">
                  {example.note}
                </span>
                {example.structure && (
                  <span
                    className="shrink-0 rounded-full bg-white px-1.5 py-0.5 text-[8px] text-slate-500"
                    title={`${example.structure.tables.length} 个表格 · ${
                      example.structure.paragraphs.length
                    } 个正文段落 · ${
                      example.structure.contentControls?.length || 0
                    } 个内容控件 · ${
                      example.structure.headerFooters?.length || 0
                    } 个页眉页脚 · ${
                      example.structure.sections?.length || 0
                    } 个节${
                      example.structure.tables.some(
                        (table) => (table.nestedTableCount || 0) > 0,
                      )
                        ? " · 含嵌套表格，已记录父子结构"
                        : ""
                    }`}
                  >
                    {example.structure.tables.length}表/
                    {example.structure.paragraphs.length}段
                    {(example.structure.contentControls?.length || 0) > 0
                      ? `/${example.structure.contentControls?.length}控件`
                      : ""}
                    {(example.structure.headerFooters?.length || 0) > 0
                      ? `/${example.structure.headerFooters?.length}页眉页脚`
                      : ""}
                    {(example.structure.sections?.length || 0) > 0
                      ? `/${example.structure.sections?.length}节`
                      : ""}
                  </span>
                )}
                {example.structureLocation?.status === "found" && (
                  <span
                    className="shrink-0 rounded-full bg-emerald-100 px-1.5 py-0.5 text-[8px] text-emerald-700"
                    title={formatTemplateRuleStructureLocation(
                      example.structureLocation,
                    )}
                  >
                    已定位
                  </span>
                )}
              </div>
            ))}
          </div>
        )}

        <div className="mt-3 flex items-center gap-2">
          <button
            type="button"
            disabled={
              loading ||
              running ||
              positiveCount === 0 ||
              negativeCount === 0
            }
            onClick={() => void runRegression()}
            className="inline-flex h-9 items-center gap-2 rounded-full bg-sky-600 px-4 text-[10px] font-semibold text-white hover:bg-sky-700 disabled:cursor-not-allowed disabled:bg-slate-200 disabled:text-slate-500"
          >
            {running ? (
              <Loader2 className="size-3.5 animate-spin" />
            ) : (
              <FlaskConical className="size-3.5" />
            )}
            运行独立回归
          </button>
          {progress && (
            <span className="min-w-0 flex-1 truncate text-[9px] text-slate-500">
              {progress}
            </span>
          )}
        </div>

        {error && (
          <p className="mt-2 rounded-xl bg-amber-50 px-3 py-2 text-[10px] text-amber-700">
            {error}
          </p>
        )}

        {run && (
          <div
            className={`mt-3 rounded-xl border px-3 py-2 ${
              run.status === "passed"
                ? "border-emerald-200 bg-emerald-50 text-emerald-700"
                : "border-rose-200 bg-rose-50 text-rose-700"
            }`}
            data-testid="template-rule-regression-run"
          >
            <p className="flex items-center gap-1.5 text-[10px] font-semibold">
              {run.status === "passed" ? (
                <BadgeCheck className="size-3.5" />
              ) : (
                <ShieldAlert className="size-3.5" />
              )}
              {run.status === "passed"
                ? "回归通过，可返回列表手动启用"
                : "回归未通过，规则保持关闭"}
            </p>
            <p className="mt-1 text-[9px]">{run.message}</p>
            <div className="mt-2 space-y-1">
              {run.results.map((result) => (
                <div key={result.exampleId} className="text-[8px] opacity-80">
                  <p
                    className="truncate"
                    title={`${result.matchedText}\n${result.evidence}${
                      result.issue ? ` · ${result.issue}` : ""
                    }\n${formatTemplateRuleStructureLocation(
                      result.structureLocation,
                    )}`}
                  >
                    {result.exampleId} ·{" "}
                    {result.verdict === "pass"
                      ? "符合"
                      : result.verdict === "hit"
                        ? "命中问题"
                        : "不确定"}
                    {result.issue ? ` · ${result.issue}` : ""}
                  </p>
                  {result.structureLocation && (
                    <p
                      className={`truncate ${
                        result.structureLocation.status === "found"
                          ? "text-emerald-600"
                          : "text-amber-600"
                      }`}
                    >
                      结构：{formatTemplateRuleStructureLocation(result.structureLocation)}
                    </p>
                  )}
                  {result.structureLocation?.status === "ambiguous" &&
                    result.structureLocation.candidates?.length ? (
                      <div className="mt-1 flex flex-wrap gap-1">
                        {result.structureLocation.candidates
                          .slice(0, 8)
                          .map((candidate, index) => (
                            <button
                              key={`${candidate.scopeKind}:${candidate.textHash}:${index}`}
                              type="button"
                              disabled={running}
                              onClick={() =>
                                void confirmAmbiguousAnchor(
                                  result.exampleId,
                                  candidate,
                                )
                              }
                              className="max-w-full rounded-full border border-amber-200 bg-white/70 px-2 py-1 text-left text-[8px] text-amber-800 hover:bg-white disabled:opacity-50"
                              title={candidate.text}
                              data-testid="template-rule-confirm-ambiguous-anchor"
                            >
                              确认：{candidate.label}
                            </button>
                          ))}
                      </div>
                    ) : null}
                </div>
              ))}
            </div>
          </div>
        )}
      </section>
    </div>
  );
}
