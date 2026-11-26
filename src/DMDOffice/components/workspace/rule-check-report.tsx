"use client";

import {
  AlertCircle,
  ArrowLeft,
  CheckCircle2,
  Clock3,
  FileSearch2,
  Loader2,
  RefreshCw,
  Search,
  ShieldAlert,
  ShieldCheck,
  Sparkles,
  TriangleAlert,
  XCircle,
} from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import { createPortal } from "react-dom";
import { cn } from "@/lib/utils";
import {
  formatWorkspaceDate,
  templateRuleCategoryLabel,
  templateRuleScopeLabel,
  templateRuleSeverityLabel,
  templateRuleSourceLabel,
} from "@/components/workspace/rule-presentation";
import type {
  TemplateRule,
  TemplateRuleSet,
} from "@/utils/workspace-store";

export type RuleAuditStatus = "checking" | "pass" | "fail" | "uncertain";

export interface RuleAuditActivity {
  id: string;
  at: number;
  text: string;
  tone: "info" | "success" | "error";
}

export interface RuleAuditItem {
  ruleId: string;
  ruleKey?: string;
  name: string;
  description: string;
  status: RuleAuditStatus;
  evidence: string;
  matchedText: string;
  structureMessage?: string;
  evaluationMode?: "deterministic" | "semantic";
  confidence?: number;
  rule: TemplateRule;
}

export interface RuleCheckReportData {
  templateName: string;
  templateSha256: string;
  checkedAt: number;
  durationMs: number;
  deterministicDurationMs: number;
  aiDurationMs: number;
  deterministicRuleCount: number;
  semanticRuleCount: number;
  aiModel?: string;
  enabledRuleCount: number;
  auditInProgress: boolean;
  activity: RuleAuditActivity[];
  ruleSet: TemplateRuleSet;
  results: RuleAuditItem[];
}

type Filter = "all" | RuleAuditStatus;

const TRAINING_RULE_KEYS = new Set([
  "training-evidence-types",
  "email-evidence",
  "signin-evidence",
  "reading-evidence",
  "feishu-evidence",
  "public-account-evidence",
  "office-container-evidence",
  "evidence-matrix-columns",
]);

export default function RuleCheckReport({
  report,
  busy,
  onClose,
  onRerun,
}: {
  report: RuleCheckReportData;
  busy: boolean;
  onClose: () => void;
  onRerun: () => void | Promise<void>;
}) {
  const [filter, setFilter] = useState<Filter>("all");
  const [query, setQuery] = useState("");
  const [expandedRuleId, setExpandedRuleId] = useState<string | null>(null);
  const [clockNow, setClockNow] = useState(report.checkedAt);
  useEffect(() => {
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    return () => {
      document.body.style.overflow = previousOverflow;
    };
  }, []);
  useEffect(() => {
    if (!report.auditInProgress) return;
    const timer = window.setInterval(() => setClockNow(Date.now()), 1_000);
    return () => window.clearInterval(timer);
  }, [report.auditInProgress]);
  const counts = useMemo(
    () => ({
      checking: report.results.filter((item) => item.status === "checking")
        .length,
      pass: report.results.filter((item) => item.status === "pass").length,
      fail: report.results.filter((item) => item.status === "fail").length,
      uncertain: report.results.filter(
        (item) => item.status === "uncertain",
      ).length,
    }),
    [report.results],
  );
  const score = report.results.length
    ? Math.round((counts.pass / report.results.length) * 100)
    : 0;
  const overallStatus =
    report.auditInProgress
      ? "checking"
      : counts.fail > 0
      ? "fail"
      : counts.uncertain > 0
        ? "uncertain"
        : "pass";
  const filtered = report.results.filter((item) => {
    if (filter !== "all" && item.status !== filter) return false;
    if (
      query.trim() &&
      !`${item.name} ${item.description}`
        .toLocaleLowerCase()
        .includes(query.trim().toLocaleLowerCase())
    ) {
      return false;
    }
    return true;
  });
  const pmRules = report.results.filter(
    (item) =>
      !TRAINING_RULE_KEYS.has(item.rule.provenance.rulePackKey || ""),
  );
  const trainingRules = report.results.filter(
    (item) =>
      TRAINING_RULE_KEYS.has(item.rule.provenance.rulePackKey || ""),
  );
  const visibleActivity = useMemo(() => {
    const unique: RuleAuditActivity[] = [];
    const seen = new Set<string>();
    for (let index = report.activity.length - 1; index >= 0; index -= 1) {
      const entry = report.activity[index];
      if (seen.has(entry.text)) continue;
      seen.add(entry.text);
      unique.push(entry);
    }
    return unique.reverse().slice(-12);
  }, [report.activity]);

  const content = (
    <div className="fixed inset-0 z-[160] overflow-y-auto bg-[#f3f6fa] text-slate-900">
      <header className="sticky top-0 z-20 border-b border-slate-200/80 bg-white/90 px-4 py-3 backdrop-blur-xl">
        <div className="mx-auto flex max-w-6xl items-center gap-3">
          <button
            type="button"
            onClick={onClose}
            className="grid size-9 shrink-0 place-items-center rounded-xl border border-slate-200 bg-white text-slate-600 transition hover:border-slate-300 hover:bg-slate-50"
            aria-label="返回模板详情"
          >
            <ArrowLeft className="size-4" />
          </button>
          <div className="min-w-0 flex-1">
            <p className="flex items-center gap-1.5 truncate text-xs text-slate-500">
              <Sparkles className="size-3.5 text-violet-500" />
              AI 审核报告
            </p>
            <h1 className="truncate text-base font-semibold">
              {report.templateName}
            </h1>
          </div>
          <button
            type="button"
            onClick={() => void onRerun()}
            disabled={busy}
            className="inline-flex h-9 items-center gap-2 rounded-xl border border-slate-200 bg-white px-3 text-xs font-medium text-slate-700 transition hover:border-sky-300 hover:text-sky-700 disabled:opacity-50"
          >
            {busy ? (
              <Loader2 className="size-3.5 animate-spin" />
            ) : (
              <RefreshCw className="size-3.5" />
            )}
            {busy ? "AI 审核中" : "重新审核"}
          </button>
        </div>
      </header>

      <main className="mx-auto max-w-6xl px-4 py-6 sm:px-6 lg:py-8">
        <section className="overflow-hidden rounded-[28px] bg-gradient-to-br from-slate-950 via-slate-900 to-sky-950 p-6 text-white shadow-[0_24px_80px_rgba(15,23,42,0.18)] sm:p-8">
          <div className="flex flex-col gap-8 lg:flex-row lg:items-center">
            <div className="min-w-0 flex-1">
              <p className="flex items-center gap-2 text-xs font-medium uppercase tracking-[0.2em] text-violet-300">
                <Sparkles className="size-3.5" />
                AI Compliance Review
              </p>
              <div className="mt-3 flex flex-wrap items-center gap-2">
                <h2 className="text-2xl font-semibold sm:text-3xl">
                  {overallStatus === "checking"
                    ? "AI 正在逐项审核"
                    : overallStatus === "pass"
                    ? "AI 审核通过"
                    : overallStatus === "fail"
                      ? "AI 审核发现未达标项"
                      : "AI 审核需人工复核"}
                </h2>
                <span className="inline-flex items-center gap-1 rounded-full bg-violet-400/15 px-2.5 py-1 text-[11px] font-medium text-violet-200">
                  <Sparkles className="size-3" />
                  {report.auditInProgress ? "审核进行中" : "AI 审核完成"}
                </span>
                <span
                  className={cn(
                    "rounded-full px-2.5 py-1 text-[11px] font-medium",
                    overallStatus === "pass" &&
                      "bg-emerald-400/15 text-emerald-300",
                    overallStatus === "checking" &&
                      "bg-sky-400/15 text-sky-200",
                    overallStatus === "fail" &&
                      "bg-rose-400/15 text-rose-300",
                    overallStatus === "uncertain" &&
                      "bg-amber-400/15 text-amber-300",
                  )}
                >
                  {report.auditInProgress
                    ? `${counts.pass + counts.fail + counts.uncertain} 已返回 · ${counts.checking} 检查中`
                    : `${counts.pass} 达标 · ${counts.fail} 未达标 · ${counts.uncertain} 待复核`}
                </span>
              </div>
              <p className="mt-3 max-w-2xl text-sm leading-6 text-slate-300">
                {report.auditInProgress
                  ? "结构检查已返回；AI 正在逐条理解文档语义，每返回一条就立即更新结果和证据。"
                  : "确定性检查与 AI 语义检查已按规则逐项返回并记录证据。"}
                外部 DMS 事实、截图真伪和手写签名不在本次本地判定能力内。
              </p>
              <div className="mt-5 flex flex-wrap gap-2 text-[11px] text-slate-300">
                <span className="rounded-full border border-white/10 bg-white/5 px-3 py-1.5">
                  规则集 v{report.ruleSet.version}
                </span>
                <span className="rounded-full border border-white/10 bg-white/5 px-3 py-1.5">
                  模板 SHA {report.templateSha256.slice(0, 12)}
                </span>
                <span className="flex items-center gap-1.5 rounded-full border border-white/10 bg-white/5 px-3 py-1.5">
                  <Clock3 className="size-3" />
                  {formatWorkspaceDate(report.checkedAt)}
                </span>
                <span className="rounded-full border border-white/10 bg-white/5 px-3 py-1.5">
                  {report.auditInProgress
                    ? `已用时 ${formatAuditDuration(
                        Math.max(1, (clockNow || report.checkedAt) - report.checkedAt),
                      )}`
                    : `实际用时 ${formatAuditDuration(report.durationMs)}`}
                </span>
              </div>
            </div>
            <div className="flex shrink-0 items-center justify-center">
              <div
                className="grid size-40 place-items-center rounded-full p-[7px]"
                style={{
                  background: `conic-gradient(${
                    counts.fail
                      ? "#fb7185"
                      : report.auditInProgress
                        ? "#38bdf8"
                      : counts.uncertain
                        ? "#fbbf24"
                        : "#34d399"
                  } ${score * 3.6}deg, rgba(255,255,255,0.12) 0deg)`,
                }}
              >
                <div className="grid size-full place-items-center rounded-full bg-slate-950/90 text-center">
                  <div>
                    <p className="text-4xl font-semibold tracking-tight">
                      {score}
                    </p>
                    <p className="mt-1 text-[10px] uppercase tracking-[0.18em] text-slate-400">
                      score
                    </p>
                  </div>
                </div>
              </div>
            </div>
          </div>
        </section>

        <section className="mt-4 flex flex-col gap-3 rounded-2xl border border-sky-200 bg-sky-50 px-4 py-3 text-sky-950 shadow-sm sm:flex-row sm:items-center sm:justify-between">
          <div className="flex items-start gap-2.5">
            <ShieldCheck className="mt-0.5 size-4 shrink-0 text-sky-700" />
            <div>
              <p className="text-xs leading-5">
                本次直接执行 <strong>{report.results.length}</strong> 条客户规则，
                编辑时启用 <strong>{report.enabledRuleCount}</strong> 条。批量审核
                不依赖启用开关；启用只影响创建文档后的编辑时检查。
              </p>
              <div className="mt-2 flex flex-wrap gap-1.5 text-[10px]">
                <span className="rounded-full border border-sky-200 bg-white px-2 py-1">
                  确定性 {report.deterministicRuleCount} 条 ·{" "}
                  {formatAuditDuration(report.deterministicDurationMs)}
                </span>
                <span className="rounded-full border border-violet-200 bg-white px-2 py-1 text-violet-700">
                  AI 语义 {report.semanticRuleCount} 条 ·{" "}
                  {report.aiModel || "模型未返回"} ·{" "}
                  {report.auditInProgress
                    ? "调用中"
                    : formatAuditDuration(report.aiDurationMs)}
                </span>
              </div>
            </div>
          </div>
          <span className="shrink-0 rounded-full border border-sky-200 bg-white px-2.5 py-1 text-[10px] text-sky-700">
            结构本地执行 · 语义 AI 判定
          </span>
        </section>

        {(report.auditInProgress || report.activity.length > 0) && (
          <section className="mt-4 rounded-2xl border border-slate-200/80 bg-white p-4 shadow-sm">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex items-center gap-2">
                {report.auditInProgress ? (
                  <Loader2 className="size-4 animate-spin text-sky-600" />
                ) : (
                  <CheckCircle2 className="size-4 text-emerald-600" />
                )}
                <h3 className="text-sm font-semibold">AI 执行记录</h3>
              </div>
              <span className="text-[10px] text-slate-500">
                已返回{" "}
                {counts.pass + counts.fail + counts.uncertain}/
                {report.results.length}
                {counts.checking
                  ? ` · ${counts.checking} 项检查中`
                  : " · 全部返回"}
              </span>
            </div>
            <div className="mt-3 h-1.5 overflow-hidden rounded-full bg-slate-100">
              <div
                className="h-full rounded-full bg-gradient-to-r from-sky-500 to-violet-500 transition-all duration-500"
                style={{
                  width: `${
                    report.results.length
                      ? Math.round(
                          ((counts.pass + counts.fail + counts.uncertain) /
                            report.results.length) *
                            100,
                        )
                      : 0
                  }%`,
                }}
              />
            </div>
            <div className="mt-3 grid gap-1.5">
              {visibleActivity.map((entry) => (
                <div
                  key={entry.id}
                  className={cn(
                    "flex items-start gap-2 rounded-lg px-2.5 py-1.5 text-[11px] leading-5",
                    entry.tone === "success" && "bg-emerald-50 text-emerald-800",
                    entry.tone === "error" && "bg-rose-50 text-rose-800",
                    entry.tone === "info" && "bg-slate-50 text-slate-600",
                  )}
                >
                  <span className="shrink-0 font-mono text-[9px] text-slate-400">
                    {new Date(entry.at).toLocaleTimeString("zh-CN", {
                      hour12: false,
                    })}
                  </span>
                  <span className="min-w-0 flex-1">{entry.text}</span>
                </div>
              ))}
            </div>
          </section>
        )}

        <section className="mt-4 grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
          <SummaryCard
            icon={FileSearch2}
            label="检查规则"
            value={report.results.length}
            note="客户规则包"
            tone="neutral"
          />
          <SummaryCard
            icon={CheckCircle2}
            label="达标"
            value={counts.pass}
            note="结构与字段满足"
            tone="good"
          />
          <SummaryCard
            icon={XCircle}
            label="未达标"
            value={counts.fail}
            note="需要修改"
            tone="bad"
          />
          <SummaryCard
            icon={AlertCircle}
            label="待复核"
            value={counts.uncertain}
            note="结构证据不足"
            tone="warn"
          />
        </section>

        <section className="mt-4 grid gap-4 lg:grid-cols-[minmax(0,1fr)_320px]">
          <div className="rounded-2xl border border-slate-200/80 bg-white p-4 shadow-sm">
            <div className="flex items-center justify-between">
              <h3 className="text-sm font-semibold">AI 审核覆盖</h3>
              <span className="text-[10px] text-slate-400">
                按当前规则包统计
              </span>
            </div>
            <div className="mt-4 grid gap-4 sm:grid-cols-2">
              <CoverageBar
                label="PM SOP 规则"
                passed={pmRules.filter((item) => item.status === "pass").length}
                total={pmRules.length}
              />
              <CoverageBar
                label="培训记录规则"
                passed={
                  trainingRules.filter((item) => item.status === "pass").length
                }
                total={trainingRules.length}
              />
            </div>
          </div>
          <div className="rounded-2xl border border-slate-200/80 bg-white p-4 shadow-sm">
            <div className="flex items-center gap-2">
              {overallStatus === "checking" ? (
                <Loader2 className="size-4 animate-spin text-sky-600" />
              ) : overallStatus === "pass" ? (
                <ShieldCheck className="size-4 text-emerald-600" />
              ) : (
                <ShieldAlert className="size-4 text-rose-600" />
              )}
              <h3 className="text-sm font-semibold">AI 审核结论</h3>
            </div>
            <p className="mt-2 text-xs leading-5 text-slate-500">
              {overallStatus === "checking"
                ? "AI 正在逐条判断需要理解上下文的规则，结果返回一项就更新一项。"
                : overallStatus === "pass"
                ? "当前模板满足所有可确定性检查的客户规则，可进入人工确认和规则启用阶段。"
                : overallStatus === "fail"
                  ? "请展开未达标规则查看缺失内容。修正后重新检查。"
                  : "存在无法自动确认的结构证据，请展开规则详情并人工复核。"}
            </p>
          </div>
        </section>

        <section className="mt-6">
          <div className="flex flex-col gap-3 rounded-2xl border border-slate-200/80 bg-white p-3 shadow-sm sm:flex-row sm:items-center">
            <div className="flex min-w-0 flex-1 gap-1 overflow-x-auto rounded-xl bg-slate-100 p-1">
              {(
                [
                  ["all", "全部", report.results.length],
                  ["checking", "检查中", counts.checking],
                  ["pass", "达标", counts.pass],
                  ["fail", "未达标", counts.fail],
                  ["uncertain", "待复核", counts.uncertain],
                ] as const
              ).map(([value, label, count]) => (
                <button
                  key={value}
                  type="button"
                  onClick={() => setFilter(value)}
                  className={cn(
                    "shrink-0 rounded-lg px-3 py-2 text-xs font-medium transition",
                    filter === value
                      ? "bg-white text-slate-900 shadow-sm"
                      : "text-slate-500 hover:text-slate-800",
                  )}
                >
                  {label}
                  <span className="ml-1.5 text-[10px] text-slate-400">
                    {count}
                  </span>
                </button>
              ))}
            </div>
            <label className="relative min-w-0 sm:w-64">
              <Search className="absolute left-3 top-1/2 size-3.5 -translate-y-1/2 text-slate-400" />
              <input
                value={query}
                onChange={(event) => setQuery(event.target.value)}
                placeholder="搜索检查项"
                className="h-9 w-full rounded-xl border border-slate-200 bg-white pl-9 pr-3 text-xs outline-none transition focus:border-sky-400 focus:ring-2 focus:ring-sky-100"
              />
            </label>
          </div>

          <div className="mt-3 space-y-2">
            {filtered.map((item) => {
              const expanded = expandedRuleId === item.ruleId;
              const status = auditStatusMeta(item.status);
              const resultNumber =
                report.results.findIndex(
                  (result) => result.ruleId === item.ruleId,
                ) + 1;
              const matchedText = compactMatchedText(item.matchedText);
              return (
                <article
                  key={item.ruleId}
                  className={cn(
                    "overflow-hidden rounded-2xl border bg-white shadow-sm transition",
                    item.status === "pass"
                      ? "border-slate-200/80"
                      : item.status === "fail"
                        ? "border-rose-200"
                        : "border-amber-200",
                  )}
                >
                  <button
                    type="button"
                    onClick={() =>
                      setExpandedRuleId(expanded ? null : item.ruleId)
                    }
                    aria-expanded={expanded}
                    className="flex w-full items-start gap-3 px-4 py-3.5 text-left"
                  >
                    <span
                      className={cn(
                        "mt-0.5 grid size-9 shrink-0 place-items-center rounded-xl",
                        status.bg,
                        status.text,
                      )}
                    >
                      <status.icon
                        className={cn(
                          "size-4",
                          "spin" in status && status.spin && "animate-spin",
                        )}
                      />
                    </span>
                    <span className="min-w-0 flex-1">
                      <span className="flex flex-wrap items-center gap-2">
                        <span className="text-sm font-semibold">
                          {String(resultNumber).padStart(2, "0")} · {item.name}
                        </span>
                        <span
                          className={cn(
                            "rounded-full px-2 py-0.5 text-[10px] font-medium",
                            status.bg,
                            status.text,
                          )}
                        >
                          {status.label}
                        </span>
                      </span>
                      <span className="mt-1 block truncate text-xs text-slate-500">
                        {item.evidence}
                      </span>
                      <span className="mt-1.5 flex flex-wrap gap-1.5 text-[9px] text-slate-400">
                        <Tag>
                          {item.evaluationMode === "semantic"
                            ? "AI 语义"
                            : "本地确定性"}
                        </Tag>
                        {item.confidence !== undefined && (
                          <Tag>
                            置信度 {Math.round(item.confidence * 100)}%
                          </Tag>
                        )}
                        <Tag>{templateRuleSourceLabel(item.rule.source)}</Tag>
                        <Tag>{templateRuleCategoryLabel(item.rule.category)}</Tag>
                        <Tag>{templateRuleScopeLabel(item.rule.scope)}</Tag>
                        <Tag>
                          {templateRuleSeverityLabel(item.rule.severity)}
                        </Tag>
                      </span>
                    </span>
                    <span className="shrink-0 text-[10px] text-slate-400">
                      {expanded ? "收起" : "查看证据"}
                    </span>
                  </button>
                  {expanded && (
                    <div className="border-t border-slate-100 bg-slate-50/70 px-4 py-4">
                      <div className="grid gap-4 lg:grid-cols-2">
                        <DetailBlock
                          label="规则要求"
                          text={item.description || "未填写补充说明"}
                        />
                        <DetailBlock
                          label={item.status === "pass" ? "检查证据" : "未通过原因"}
                          text={item.evidence || "无可用证据"}
                        />
                      </div>
                      {matchedText && (
                        <div className="mt-3">
                          <p className="text-[10px] font-semibold uppercase tracking-wider text-slate-400">
                            相关表头或片段
                          </p>
                          <p className="mt-1 rounded-xl border border-slate-200 bg-white px-3 py-2 text-xs leading-5 text-slate-600">
                            {matchedText}
                          </p>
                        </div>
                      )}
                      {item.structureMessage && (
                        <p className="mt-3 flex items-center gap-1.5 text-[10px] text-slate-400">
                          <FileSearch2 className="size-3" />
                          {item.structureMessage}
                        </p>
                      )}
                    </div>
                  )}
                </article>
              );
            })}
            {!filtered.length && (
              <div className="grid min-h-52 place-items-center rounded-2xl border border-dashed border-slate-300 bg-white text-center">
                <div>
                  <FileSearch2 className="mx-auto size-8 text-slate-300" />
                  <p className="mt-2 text-sm font-semibold">没有符合条件的检查项</p>
                  <p className="mt-1 text-xs text-slate-400">
                    调整状态筛选或搜索词。
                  </p>
                </div>
              </div>
            )}
          </div>
        </section>

        <footer className="mt-8 flex flex-col gap-2 border-t border-slate-200 py-5 text-[10px] text-slate-400 sm:flex-row sm:items-center sm:justify-between">
          <span>
            AI 审核逻辑：RuleSet v{report.ruleSet.version} · 本地确定性规则 +
            语义模型
          </span>
          <span>
            AI 审核边界：截图 OCR、手写签名、DMS 链接状态和跨文件业务冲突需接入外部服务复核
          </span>
        </footer>
      </main>
    </div>
  );
  return typeof document === "undefined"
    ? content
    : createPortal(content, document.body);
}

function SummaryCard({
  icon: Icon,
  label,
  value,
  note,
  tone,
}: {
  icon: typeof FileSearch2;
  label: string;
  value: number;
  note: string;
  tone: "neutral" | "good" | "bad" | "warn";
}) {
  return (
    <div className="rounded-2xl border border-slate-200/80 bg-white p-4 shadow-sm">
      <div className="flex items-center justify-between">
        <p className="text-[11px] font-medium text-slate-500">{label}</p>
        <Icon
          className={cn(
            "size-4",
            tone === "neutral" && "text-slate-400",
            tone === "good" && "text-emerald-500",
            tone === "bad" && "text-rose-500",
            tone === "warn" && "text-amber-500",
          )}
        />
      </div>
      <p className="mt-3 text-3xl font-semibold tracking-tight">{value}</p>
      <p className="mt-1 text-[10px] text-slate-400">{note}</p>
    </div>
  );
}

function CoverageBar({
  label,
  passed,
  total,
}: {
  label: string;
  passed: number;
  total: number;
}) {
  const percentage = total ? Math.round((passed / total) * 100) : 0;
  return (
    <div>
      <div className="flex items-center justify-between text-xs">
        <span className="font-medium">{label}</span>
        <span className="text-slate-400">
          {passed}/{total}
        </span>
      </div>
      <div className="mt-2 h-2 overflow-hidden rounded-full bg-slate-100">
        <div
          className="h-full rounded-full bg-gradient-to-r from-sky-500 to-emerald-400"
          style={{ width: `${percentage}%` }}
        />
      </div>
    </div>
  );
}

function DetailBlock({ label, text }: { label: string; text: string }) {
  return (
    <div>
      <p className="text-[10px] font-semibold uppercase tracking-wider text-slate-400">
        {label}
      </p>
      <p className="mt-1 text-xs leading-5 text-slate-600">{text}</p>
    </div>
  );
}

function Tag({ children }: { children: React.ReactNode }) {
  return (
    <span className="rounded-full border border-slate-200 bg-slate-50 px-2 py-0.5">
      {children}
    </span>
  );
}

function compactMatchedText(value: string) {
  const normalized = value.replace(/\s+/g, " ").trim();
  if (!normalized || normalized === "示例原文不可用") return "";
  return normalized.length <= 240 ? normalized : "";
}

function formatAuditDuration(durationMs: number) {
  if (durationMs < 1_000) return `${Math.max(1, durationMs)} ms`;
  return `${(durationMs / 1_000).toFixed(2)} s`;
}

function auditStatusMeta(status: RuleAuditStatus) {
  if (status === "checking") {
    return {
      label: "检查中",
      icon: Loader2,
      text: "text-sky-700",
      bg: "bg-sky-50",
      spin: true,
    };
  }
  if (status === "pass") {
    return {
      label: "达标",
      icon: CheckCircle2,
      text: "text-emerald-700",
      bg: "bg-emerald-50",
    };
  }
  if (status === "fail") {
    return {
      label: "未达标",
      icon: XCircle,
      text: "text-rose-700",
      bg: "bg-rose-50",
    };
  }
  return {
    label: "待复核",
    icon: TriangleAlert,
    text: "text-amber-700",
    bg: "bg-amber-50",
  };
}
