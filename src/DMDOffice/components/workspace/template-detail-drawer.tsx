"use client";

import {
  ArrowRight,
  CheckCircle2,
  FileText,
  FileSearch2,
  FlaskConical,
  History,
  LayoutTemplate,
  Loader2,
  Plus,
  Search,
  ShieldCheck,
  Sparkles,
  X,
} from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import type {
  TemplateRule,
  TemplateRuleRun,
  TemplateRuleSet,
  WorkspaceTemplateRecord,
} from "@/utils/workspace-store";
import { listTemplateRuleRunsForTemplate } from "@/utils/workspace-store";
import {
  formatWorkspaceDate,
  templateDisplayName,
  templateRuleAssertionSummary,
  templateRuleScopeLabel,
  templateRuleSetStatusLabel,
  templateRuleSourceLabel,
  templateRuleVerificationLabel,
} from "@/components/workspace/rule-presentation";
import { cn } from "@/lib/utils";

type DetailTab = "overview" | "rules" | "tests";

export default function TemplateDetailDrawer({
  template,
  ruleSet,
  rules,
  fileCount,
  busy,
  auditStage,
  onClose,
  onCreateDocument,
  onStartSelection,
  onScan,
  onApplyRulePack,
  onVerifyRulePack,
  onCheckTemplate,
  onOpenRule,
  onRegression,
  onReanchor,
  onToggle,
  onDelete,
}: {
  template: WorkspaceTemplateRecord;
  ruleSet: TemplateRuleSet;
  rules: TemplateRule[];
  fileCount: number;
  busy: string | null;
  auditStage?: string | null;
  onClose: () => void;
  onCreateDocument: () => void | Promise<void>;
  onStartSelection: () => void | Promise<void>;
  onScan: () => void;
  onApplyRulePack: () => void | Promise<void>;
  onVerifyRulePack: (negativeFile: File) => void | Promise<void>;
  onCheckTemplate: () => void | Promise<void>;
  onOpenRule: (rule: TemplateRule) => void;
  onRegression: (rule: TemplateRule) => void;
  onReanchor: (rule: TemplateRule) => void;
  onToggle: (rule: TemplateRule) => void | Promise<void>;
  onDelete: (rule: TemplateRule) => void | Promise<void>;
}) {
  const [tab, setTab] = useState<DetailTab>("overview");
  const [runs, setRuns] = useState<TemplateRuleRun[]>([]);
  const [query, setQuery] = useState("");
  const [status, setStatus] = useState("all");
  const [runsLoading, setRunsLoading] = useState(true);
  const negativeCaseInputRef = useRef<HTMLInputElement | null>(null);

  useEffect(() => {
    void listTemplateRuleRunsForTemplate(template.id)
      .then(setRuns)
      .finally(() => setRunsLoading(false));
  }, [template.id, rules]);

  const enabledCount = rules.filter((rule) => rule.enabled).length;
  const passedCount = rules.filter(
    (rule) => rule.verification.status === "passed",
  ).length;
  const staleCount = rules.filter((rule) =>
    ["stale", "failed"].includes(rule.verification.status),
  ).length;
  const unverifiedCount = rules.filter(
    (rule) => rule.verification.status === "unverified",
  ).length;
  const hasCustomerRulePack = rules.some(
    (rule) => rule.provenance.rulePackId === "customer-check-pack-2026-10-26",
  );
  const filteredRules = useMemo(() => {
    const normalizedQuery = query.trim().toLocaleLowerCase();
    return rules.filter((rule) => {
      if (
        normalizedQuery &&
        !`${rule.name} ${rule.description}`.toLocaleLowerCase().includes(
          normalizedQuery,
        )
      ) {
        return false;
      }
      if (status === "enabled") return rule.enabled;
      if (status === "disabled") return !rule.enabled;
      if (status !== "all") return rule.verification.status === status;
      return true;
    });
  }, [query, rules, status]);

  return (
    <div className="fixed inset-0 z-[110] flex justify-end bg-slate-950/30 backdrop-blur-[1px]">
      <button
        type="button"
        className="absolute inset-0 cursor-default"
        onClick={onClose}
        aria-label="关闭模板详情"
      />
      <aside className="relative flex h-full w-full max-w-6xl flex-col border-l border-border bg-background shadow-2xl">
        <header className="border-b border-border px-5 py-4">
          <div className="flex flex-wrap items-start gap-3">
            <span className="grid size-11 shrink-0 place-items-center rounded-xl bg-sky-50 text-sky-700">
              <LayoutTemplate className="size-5" />
            </span>
            <div className="min-w-0 flex-1">
              <div className="flex flex-wrap items-center gap-2">
                <h2 className="truncate text-lg font-semibold">
                  {templateDisplayName(template)}
                </h2>
                <Badge>
                  {template.sourceType === "builtin" ? "内置模板" : "我的模板"}
                </Badge>
                <Badge
                  tone={
                    ruleSet.status === "active"
                      ? "good"
                      : ruleSet.status === "stale"
                        ? "warn"
                        : "neutral"
                  }
                >
                  规则集 v{ruleSet.version} ·{" "}
                  {templateRuleSetStatusLabel(ruleSet.status)}
                </Badge>
              </div>
              <p className="mt-1 text-xs text-text-secondary">
                {template.type.toUpperCase()} · {rules.length} 条规则 ·{" "}
                {enabledCount} 条启用 · {staleCount} 条待重测
              </p>
            </div>
            <button
              type="button"
              onClick={onClose}
              className="grid size-8 place-items-center rounded-full text-text-secondary hover:bg-sidebar-hover"
              aria-label="关闭"
            >
              <X className="size-4" />
            </button>
          </div>
          <div className="mt-4 flex flex-col gap-3 xl:flex-row xl:items-center">
            <div className="flex flex-1 gap-1 rounded-xl bg-muted/50 p-1">
              {[
                { id: "overview" as const, label: "概览" },
                { id: "rules" as const, label: `规则 ${rules.length}` },
                {
                  id: "tests" as const,
                  label: `测试记录 ${runs.length}`,
                },
              ].map((item) => (
                <button
                  key={item.id}
                  type="button"
                  onClick={() => setTab(item.id)}
                  className={cn(
                    "h-8 flex-1 rounded-lg text-xs font-medium",
                    tab === item.id
                      ? "bg-card text-foreground shadow-sm"
                      : "text-text-secondary",
                  )}
                >
                  {item.label}
                </button>
              ))}
            </div>
            <div className="flex flex-wrap gap-2">
              <input
                ref={negativeCaseInputRef}
                type="file"
                accept=".docx"
                className="hidden"
                data-testid="customer-rule-pack-negative-input"
                onChange={(event) => {
                  const file = event.target.files?.[0];
                  event.target.value = "";
                  if (file) void onVerifyRulePack(file);
                }}
              />
              <button
                type="button"
                onClick={() => void onCreateDocument()}
                className="inline-flex h-9 items-center gap-1.5 rounded-lg bg-primary px-3 text-xs font-medium text-primary-foreground"
              >
                <FileText className="size-3.5" />
                创建文档
              </button>
              <button
                type="button"
                onClick={() => void onStartSelection()}
                className="inline-flex h-9 items-center gap-1.5 rounded-lg border border-border px-3 text-xs font-medium hover:bg-sidebar-hover"
              >
                <Plus className="size-3.5" />
                测试选区规则
              </button>
              <button
                type="button"
                onClick={onScan}
                className="inline-flex h-9 items-center gap-1.5 rounded-lg border border-border px-3 text-xs font-medium hover:bg-sidebar-hover"
              >
                <Sparkles className="size-3.5" />
                AI 扫描
              </button>
              <button
                type="button"
                onClick={() => void onApplyRulePack()}
                disabled={busy === `pack-${template.id}`}
                className="inline-flex h-9 items-center gap-1.5 rounded-lg border border-sky-200 bg-sky-50 px-3 text-xs font-medium text-sky-800 hover:bg-sky-100 disabled:opacity-50"
              >
                {busy === `pack-${template.id}` ? (
                  <Loader2 className="size-3.5 animate-spin" />
                ) : (
                  <ShieldCheck className="size-3.5" />
                )}
                客户通用规则
              </button>
              {hasCustomerRulePack && (
                <button
                  type="button"
                  onClick={() => void onCheckTemplate()}
                  disabled={busy === `audit-${template.id}`}
                  className="inline-flex h-9 items-center gap-1.5 rounded-lg bg-emerald-600 px-3 text-xs font-medium text-white hover:bg-emerald-700 disabled:opacity-50"
                >
                  {busy === `audit-${template.id}` ? (
                    <Loader2 className="size-3.5 animate-spin" />
                  ) : (
                    <FileSearch2 className="size-3.5" />
                  )}
                  {busy === `audit-${template.id}`
                    ? auditStage || "AI 审核中"
                    : "AI 审核模板"}
                </button>
              )}
              {hasCustomerRulePack && (
                <button
                  type="button"
                  onClick={() => negativeCaseInputRef.current?.click()}
                  disabled={busy === `pack-verify-${template.id}`}
                  className="inline-flex h-9 items-center gap-1.5 rounded-lg bg-sky-700 px-3 text-xs font-medium text-white hover:bg-sky-800 disabled:opacity-50"
                >
                  {busy === `pack-verify-${template.id}` ? (
                    <Loader2 className="size-3.5 animate-spin" />
                  ) : (
                    <FlaskConical className="size-3.5" />
                  )}
                  用错例验证规则
                </button>
              )}
            </div>
            {hasCustomerRulePack && (
              <div className="flex items-start gap-2 rounded-xl border border-sky-200 bg-sky-50 px-3 py-2.5 text-[11px] leading-5 text-sky-900">
                <ShieldCheck className="mt-0.5 size-3.5 shrink-0 text-sky-700" />
                <p>
                  “AI 审核模板”会直接执行已导入的客户规则，不要求先勾选“启用”。
                  “启用”开关只控制创建文档后的编辑时检查；结构条件在本地执行，
                  需要理解上下文的规则会等待真实模型返回逐条证据。
                </p>
              </div>
            )}
          </div>
        </header>

        <div className="min-h-0 flex-1 overflow-y-auto px-5 py-5">
          {tab === "overview" && (
            <div className="space-y-5">
              <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-6">
                <Metric label="模板来源" value={template.sourceType === "builtin" ? "内置" : "自定义"} />
                <Metric label="文件数" value={String(fileCount)} />
                <Metric label="规则总数" value={String(rules.length)} />
                <Metric label="已启用" value={String(enabledCount)} />
                <Metric label="验证通过" value={String(passedCount)} />
                <Metric label="待重测 / 失败" value={String(staleCount)} tone={staleCount ? "warn" : "default"} />
              </div>

              <div className="grid gap-4 lg:grid-cols-[minmax(0,1.35fr)_minmax(280px,0.65fr)]">
                <section className="rounded-2xl border border-border bg-card p-4">
                  <h3 className="text-sm font-semibold">规则健康度</h3>
                  <div className="mt-4 space-y-3">
                    <HealthBar
                      label="验证通过"
                      value={passedCount}
                      total={rules.length}
                      tone="good"
                    />
                    <HealthBar
                      label="未验证"
                      value={unverifiedCount}
                      total={rules.length}
                      tone="neutral"
                    />
                    <HealthBar
                      label="待重测或失败"
                      value={staleCount}
                      total={rules.length}
                      tone="warn"
                    />
                  </div>
                  <p className="mt-4 rounded-xl bg-muted/60 px-3 py-2 text-[11px] leading-5 text-text-secondary">
                    启用规则必须同时满足：内容哈希一致、示例一致、最新测试通过、模板 SHA 一致。
                    模板变化后规则集会自动转待重验，不会继续使用旧凭证。
                  </p>
                </section>

                <section className="rounded-2xl border border-border bg-card p-4">
                  <h3 className="text-sm font-semibold">模板指纹与来源</h3>
                  <div className="mt-3 space-y-3 text-xs">
                    <Info
                      label="模板 SHA-256"
                      value={
                        ruleSet.templateFingerprint
                          ? `${ruleSet.templateFingerprint.slice(0, 20)}…`
                          : "首次打开时计算"
                      }
                      mono
                    />
                    <Info
                      label="来源标识"
                      value={template.sourceRef || template.name}
                    />
                    <Info
                      label="最近更新"
                      value={formatWorkspaceDate(template.updatedAt)}
                    />
                  </div>
                  {template.sourceType === "builtin" && (
                    <p className="mt-4 rounded-xl border border-emerald-200 bg-emerald-50 px-3 py-2 text-[10px] leading-5 text-emerald-800">
                      内置模板源文件保持只读；规则和测试记录保存在浏览器独立工作区。
                    </p>
                  )}
                </section>
              </div>

              <section className="rounded-2xl border border-border bg-card p-4">
                <div className="flex items-center justify-between">
                  <h3 className="text-sm font-semibold">最近规则变化</h3>
                  <button
                    type="button"
                    onClick={() => setTab("rules")}
                    className="inline-flex items-center gap-1 text-xs text-sky-700 hover:underline"
                  >
                    查看全部规则
                    <ArrowRight className="size-3.5" />
                  </button>
                </div>
                <div className="mt-3 grid gap-2 md:grid-cols-2">
                  {rules
                    .slice()
                    .sort((left, right) => right.updatedAt - left.updatedAt)
                    .slice(0, 6)
                    .map((rule) => (
                      <button
                        key={rule.id}
                        type="button"
                        onClick={() => onOpenRule(rule)}
                        className="flex items-start gap-3 rounded-xl border border-border px-3 py-2.5 text-left hover:border-sky-300"
                      >
                        <span
                          className={cn(
                            "mt-1 size-2 shrink-0 rounded-full",
                            rule.verification.status === "passed"
                              ? "bg-emerald-500"
                              : rule.verification.status === "failed"
                                ? "bg-rose-500"
                                : "bg-amber-400",
                          )}
                        />
                        <span className="min-w-0 flex-1">
                          <span className="block truncate text-xs font-semibold">
                            {rule.name}
                          </span>
                          <span className="mt-0.5 block truncate text-[10px] text-text-secondary">
                            {templateRuleSourceLabel(rule.source)} ·{" "}
                            {formatWorkspaceDate(rule.updatedAt)}
                          </span>
                        </span>
                        <Badge
                          tone={
                            rule.verification.status === "passed"
                              ? "good"
                              : rule.verification.status === "failed"
                                ? "bad"
                                : "warn"
                          }
                        >
                          {templateRuleVerificationLabel(
                            rule.verification.status,
                          )}
                        </Badge>
                      </button>
                    ))}
                  {!rules.length && (
                    <div className="md:col-span-2 rounded-xl border border-dashed border-border px-4 py-8 text-center text-xs text-text-secondary">
                      该模板还没有规则。先测试选区，通过正反例后再创建。
                    </div>
                  )}
                </div>
              </section>
            </div>
          )}

          {tab === "rules" && (
            <div className="space-y-4">
              <div className="flex flex-col gap-2 rounded-2xl border border-border bg-card p-3 sm:flex-row">
                <label className="relative min-w-0 flex-1">
                  <Search className="absolute left-3 top-1/2 size-4 -translate-y-1/2 text-text-secondary" />
                  <input
                    value={query}
                    onChange={(event) => setQuery(event.target.value)}
                    placeholder="搜索当前模板规则"
                    className="h-9 w-full rounded-lg border border-border bg-background pl-9 pr-3 text-xs outline-none focus:border-primary"
                  />
                </label>
                <select
                  value={status}
                  onChange={(event) => setStatus(event.target.value)}
                  className="h-9 rounded-lg border border-border bg-background px-3 text-xs"
                >
                  <option value="all">全部状态</option>
                  <option value="enabled">已启用</option>
                  <option value="disabled">已停用</option>
                  <option value="passed">验证通过</option>
                  <option value="unverified">未验证</option>
                  <option value="stale">待重测</option>
                  <option value="failed">验证失败</option>
                </select>
                <span className="grid h-9 place-items-center rounded-lg bg-muted px-3 text-xs text-text-secondary">
                  {filteredRules.length} / {rules.length}
                </span>
              </div>
              {filteredRules.length ? (
                <div className="grid gap-3 lg:grid-cols-2">
                  {filteredRules.map((rule) => (
                    <article
                      key={rule.id}
                      className="rounded-2xl border border-border bg-card p-4"
                    >
                      <div className="flex items-start gap-3">
                        <button
                          type="button"
                          onClick={() => onOpenRule(rule)}
                          className="min-w-0 flex-1 text-left"
                        >
                          <div className="flex flex-wrap items-center gap-1.5">
                            <h3 className="text-sm font-semibold">{rule.name}</h3>
                            <Badge
                              tone={
                                rule.verification.status === "passed"
                                  ? "good"
                                  : rule.verification.status === "failed"
                                    ? "bad"
                                    : "warn"
                              }
                            >
                              {templateRuleVerificationLabel(
                                rule.verification.status,
                              )}
                            </Badge>
                            <Badge>{templateRuleSourceLabel(rule.source)}</Badge>
                          </div>
                          <p className="mt-1 line-clamp-2 text-xs leading-5 text-text-secondary">
                            {rule.description || "未填写规则说明"}
                          </p>
                        </button>
                        <label className="flex shrink-0 items-center gap-1 text-[11px] text-text-secondary">
                          <input
                            type="checkbox"
                            checked={rule.enabled}
                            disabled={
                              busy === `rule-${rule.id}` ||
                              (!rule.enabled &&
                                rule.verification.status !== "passed")
                            }
                            onChange={() => void onToggle(rule)}
                            title={
                              rule.enabled
                                ? "停用规则"
                                : rule.verification.status === "passed"
                                  ? "启用规则"
                                  : "完成正反例测试后才能启用"
                            }
                          />
                          启用
                        </label>
                      </div>
                      <div className="mt-3 rounded-xl bg-muted/60 px-3 py-2 text-[11px] leading-5 text-text-secondary">
                        <p>{templateRuleScopeLabel(rule.scope)}</p>
                        <p>{templateRuleAssertionSummary(rule)}</p>
                      </div>
                      <div className="mt-3 flex flex-wrap items-center justify-between gap-2">
                        <span className="text-[10px] text-text-secondary">
                          正例 {rule.verification.positivePassed}/
                          {rule.verification.positiveTotal} · 错例{" "}
                          {rule.verification.negativeMatched}/
                          {rule.verification.negativeTotal}
                        </span>
                        <div className="flex items-center gap-1.5">
                          {["stale", "failed"].includes(
                            rule.verification.status,
                          ) && (
                            <button
                              type="button"
                              onClick={() => onReanchor(rule)}
                              className="rounded-full bg-amber-50 px-2.5 py-1 text-[10px] text-amber-700 hover:bg-amber-100"
                            >
                              重新定位
                            </button>
                          )}
                          <button
                            type="button"
                            onClick={() => onRegression(rule)}
                            className="rounded-full bg-sky-50 px-2.5 py-1 text-[10px] text-sky-700 hover:bg-sky-100"
                          >
                            正反例回归
                          </button>
                          <button
                            type="button"
                            onClick={() => void onDelete(rule)}
                            disabled={busy === `rule-${rule.id}`}
                            className="rounded-full px-2 py-1 text-[10px] text-text-secondary hover:bg-rose-50 hover:text-rose-700"
                          >
                            删除
                          </button>
                        </div>
                      </div>
                    </article>
                  ))}
                </div>
              ) : (
                <div className="grid min-h-48 place-items-center rounded-2xl border border-dashed border-border text-center">
                  <div>
                    <ShieldCheck className="mx-auto size-7 text-text-secondary" />
                    <p className="mt-2 text-sm font-semibold">没有符合条件的规则</p>
                    <p className="mt-1 text-xs text-text-secondary">
                      调整搜索或状态筛选，或通过选区和 AI 扫描创建规则。
                    </p>
                  </div>
                </div>
              )}
            </div>
          )}

          {tab === "tests" && (
            <div className="space-y-4">
              <div className="grid gap-3 sm:grid-cols-3">
                <Metric label="测试运行" value={String(runs.length)} />
                <Metric
                  label="通过"
                  value={String(runs.filter((run) => run.status === "passed").length)}
                  tone="good"
                />
                <Metric
                  label="失败 / 不确定"
                  value={String(runs.filter((run) => run.status !== "passed").length)}
                  tone="warn"
                />
              </div>
              <section className="rounded-2xl border border-border bg-card p-4">
                <div className="flex items-center gap-2">
                  <FlaskConical className="size-4 text-sky-700" />
                  <h3 className="text-sm font-semibold">最近回归结果</h3>
                </div>
                {runsLoading ? (
                  <div className="grid min-h-36 place-items-center">
                    <Loader2 className="size-5 animate-spin text-primary" />
                  </div>
                ) : runs.length ? (
                  <div className="mt-3 divide-y divide-border">
                    {runs.slice(0, 100).map((run) => {
                      const rule = rules.find((item) => item.id === run.ruleId);
                      return (
                        <div
                          key={run.id}
                          className="grid gap-2 py-3 sm:grid-cols-[minmax(180px,1fr)_120px_170px] sm:items-center"
                        >
                          <div className="min-w-0">
                            <p className="truncate text-xs font-medium">
                              {rule?.name || "已删除规则"}
                            </p>
                            <p className="mt-0.5 line-clamp-2 text-[10px] leading-5 text-text-secondary">
                              {run.message}
                            </p>
                          </div>
                          <Badge
                            tone={
                              run.status === "passed"
                                ? "good"
                                : run.status === "failed"
                                  ? "bad"
                                  : "warn"
                            }
                          >
                            {run.status} · 正例 {run.positivePassed}/
                            {run.positiveTotal}
                          </Badge>
                          <div className="text-left text-[10px] text-text-secondary sm:text-right">
                            <p>{formatWorkspaceDate(run.completedAt)}</p>
                            <p className="mt-0.5 truncate font-mono">
                              SHA {run.templateFileSha256?.slice(0, 12) || "无"}
                            </p>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                ) : (
                  <p className="mt-3 rounded-xl border border-dashed border-border px-4 py-10 text-center text-xs text-text-secondary">
                    还没有测试记录。每条规则创建或回归后会在此留下模板 SHA、凭证和逐例结果。
                  </p>
                )}
              </section>
            </div>
          )}
        </div>

        <footer className="flex flex-wrap items-center justify-between gap-2 border-t border-border bg-card/80 px-5 py-3 text-[10px] text-text-secondary">
          <span className="flex items-center gap-1.5">
            <CheckCircle2 className="size-3.5" />
            模板详情、规则中心与运行时共享同一个 RuleSet
          </span>
          <span className="flex items-center gap-1.5">
            <History className="size-3.5" />
            规则内容修改会自动关闭并清空测试凭证
          </span>
          {rules.some((rule) => rule.enabled) && (
            <span className="flex items-center gap-1.5 text-emerald-700">
              <ShieldCheck className="size-3.5" />
              {enabledCount} 条规则可用于模板检查
            </span>
          )}
        </footer>
      </aside>
    </div>
  );
}

function Metric({
  label,
  value,
  tone = "default",
}: {
  label: string;
  value: string;
  tone?: "default" | "good" | "warn";
}) {
  return (
    <div
      className={cn(
        "rounded-2xl border bg-card px-4 py-3",
        tone === "good"
          ? "border-emerald-200"
          : tone === "warn"
            ? "border-amber-200"
            : "border-border",
      )}
    >
      <p className="text-[10px] text-text-secondary">{label}</p>
      <p
        className={cn(
          "mt-1 text-xl font-semibold",
          tone === "good" && "text-emerald-700",
          tone === "warn" && "text-amber-700",
        )}
      >
        {value}
      </p>
    </div>
  );
}

function HealthBar({
  label,
  value,
  total,
  tone,
}: {
  label: string;
  value: number;
  total: number;
  tone: "good" | "warn" | "neutral";
}) {
  const percentage = total ? Math.round((value / total) * 100) : 0;
  return (
    <div>
      <div className="flex items-center justify-between text-[11px]">
        <span>{label}</span>
        <span className="text-text-secondary">
          {value} / {total}
        </span>
      </div>
      <div className="mt-1 h-2 overflow-hidden rounded-full bg-muted">
        <div
          className={cn(
            "h-full rounded-full",
            tone === "good" && "bg-emerald-500",
            tone === "warn" && "bg-amber-400",
            tone === "neutral" && "bg-slate-400",
          )}
          style={{ width: `${percentage}%` }}
        />
      </div>
    </div>
  );
}

function Info({
  label,
  value,
  mono,
}: {
  label: string;
  value: string;
  mono?: boolean;
}) {
  return (
    <div>
      <p className="text-[10px] text-text-secondary">{label}</p>
      <p className={cn("mt-1 break-all leading-5", mono && "font-mono text-[11px]")}>
        {value}
      </p>
    </div>
  );
}

function Badge({
  children,
  tone = "neutral",
}: {
  children: React.ReactNode;
  tone?: "neutral" | "good" | "warn" | "bad";
}) {
  return (
    <span
      className={cn(
        "inline-flex rounded-full px-2 py-0.5 text-[10px] font-medium",
        tone === "neutral" && "bg-muted text-text-secondary",
        tone === "good" && "bg-emerald-50 text-emerald-700",
        tone === "warn" && "bg-amber-50 text-amber-700",
        tone === "bad" && "bg-rose-50 text-rose-700",
      )}
    >
      {children}
    </span>
  );
}
