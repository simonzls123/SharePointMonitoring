"use client";

import {
  CheckSquare2,
  ChevronLeft,
  ChevronRight,
  Filter,
  LayoutTemplate,
  Loader2,
  MoreHorizontal,
  RotateCcw,
  Search,
  ShieldCheck,
  Square,
  Trash2,
} from "lucide-react";
import { useMemo, useState } from "react";
import type { Template } from "@/utils/templates";
import type {
  TemplateRule,
  TemplateRuleSet,
  WorkspaceTemplateRecord,
} from "@/utils/workspace-store";
import {
  formatWorkspaceShortDate,
  templateDisplayName,
  templateRuleAssertionSummary,
  templateRuleScopeLabel,
  templateRuleSeverityLabel,
  templateRuleSourceLabel,
  templateRuleVerificationLabel,
} from "@/components/workspace/rule-presentation";
import { cn } from "@/lib/utils";

interface TemplateFilterOption {
  id: string;
  name: string;
  sourceType: "builtin" | "custom";
  persisted: boolean;
  ruleSet?: TemplateRuleSet;
  rules: TemplateRule[];
}

export default function RuleCenter({
  builtInTemplates,
  templates,
  ruleSets,
  rules,
  busy,
  onOpenBuiltinTemplate,
  onOpenTemplate,
  onOpenRule,
  onToggleRule,
  onBulkDisable,
  onBulkDelete,
}: {
  builtInTemplates: Template[];
  templates: WorkspaceTemplateRecord[];
  ruleSets: TemplateRuleSet[];
  rules: TemplateRule[];
  busy: string | null;
  onOpenBuiltinTemplate: (filename: string) => void | Promise<void>;
  onOpenTemplate: (template: WorkspaceTemplateRecord) => void | Promise<void>;
  onOpenRule: (rule: TemplateRule) => void;
  onToggleRule: (rule: TemplateRule) => void | Promise<void>;
  onBulkDisable: (ruleIds: string[]) => void | Promise<void>;
  onBulkDelete: (ruleIds: string[]) => void | Promise<void>;
}) {
  const [selectedTemplateId, setSelectedTemplateId] = useState("all");
  const [query, setQuery] = useState("");
  const [enabled, setEnabled] = useState("all");
  const [verification, setVerification] = useState("all");
  const [source, setSource] = useState("all");
  const [severity, setSeverity] = useState("all");
  const [scope, setScope] = useState("all");
  const [sort, setSort] = useState("updated");
  const [page, setPage] = useState(1);
  const [selectedRuleIds, setSelectedRuleIds] = useState<Set<string>>(
    () => new Set(),
  );
  const pageSize = 50;

  const templateById = useMemo(
    () => new Map(templates.map((template) => [template.id, template])),
    [templates],
  );
  const ruleSetById = useMemo(
    () => new Map(ruleSets.map((ruleSet) => [ruleSet.id, ruleSet])),
    [ruleSets],
  );
  const rulesBySetId = useMemo(() => {
    const map = new Map<string, TemplateRule[]>();
    for (const rule of rules) {
      const group = map.get(rule.ruleSetId) || [];
      group.push(rule);
      map.set(rule.ruleSetId, group);
    }
    return map;
  }, [rules]);

  const options = useMemo<TemplateFilterOption[]>(() => {
    const builtinOptions = builtInTemplates.map((builtin) => {
      const persisted = templates.find(
        (template) => template.sourceRef === builtin.filename,
      );
      const ruleSet = persisted
        ? ruleSetById.get(persisted.ruleSetId || "")
        : undefined;
      return {
        id: persisted?.id || `builtin:${builtin.filename}`,
        name: builtin.name,
        sourceType: "builtin" as const,
        persisted: Boolean(persisted),
        ruleSet,
        rules: ruleSet ? rulesBySetId.get(ruleSet.id) || [] : [],
      };
    });
    const customOptions = templates
      .filter((template) => template.sourceType !== "builtin")
      .map((template) => {
        const ruleSet = ruleSetById.get(template.ruleSetId || "");
        return {
          id: template.id,
          name: templateDisplayName(template),
          sourceType: "custom" as const,
          persisted: true,
          ruleSet,
          rules: ruleSet ? rulesBySetId.get(ruleSet.id) || [] : [],
        };
      });
    return [...builtinOptions, ...customOptions];
  }, [builtInTemplates, ruleSetById, rulesBySetId, templates]);

  const optionById = useMemo(
    () => new Map(options.map((option) => [option.id, option])),
    [options],
  );

  const filtered = useMemo(() => {
    const normalizedQuery = query.trim().toLocaleLowerCase();
    const rows = rules.filter((rule) => {
      if (selectedTemplateId !== "all" && rule.templateId !== selectedTemplateId) {
        return false;
      }
      if (
        normalizedQuery &&
        !`${rule.name} ${rule.description}`.toLocaleLowerCase().includes(
          normalizedQuery,
        )
      ) {
        return false;
      }
      if (enabled === "enabled" && !rule.enabled) return false;
      if (enabled === "disabled" && rule.enabled) return false;
      if (
        verification !== "all" &&
        rule.verification.status !== verification
      ) {
        return false;
      }
      if (source !== "all" && rule.source !== source) return false;
      if (severity !== "all" && rule.severity !== severity) return false;
      if (scope !== "all" && rule.scope !== scope) return false;
      return true;
    });
    return rows.sort((left, right) => {
      if (sort === "name") return left.name.localeCompare(right.name, "zh-CN");
      if (sort === "severity") {
        const rank = { error: 3, warning: 2, info: 1 };
        return (
          rank[right.severity] - rank[left.severity] ||
          right.updatedAt - left.updatedAt
        );
      }
      if (sort === "oldest") return left.updatedAt - right.updatedAt;
      if (sort === "rule-order") {
        return left.templateId.localeCompare(right.templateId) ||
          left.sortOrder - right.sortOrder;
      }
      return right.updatedAt - left.updatedAt;
    });
  }, [
    enabled,
    query,
    rules,
    scope,
    selectedTemplateId,
    severity,
    sort,
    source,
    verification,
  ]);

  const pageCount = Math.max(1, Math.ceil(filtered.length / pageSize));
  const currentPage = Math.min(page, pageCount);
  const visibleRows = filtered.slice(
    (currentPage - 1) * pageSize,
    currentPage * pageSize,
  );

  const changeFilter = (
    setter: (value: string) => void,
    value: string,
  ) => {
    setter(value);
    setPage(1);
    setSelectedRuleIds(new Set());
  };

  const allVisibleSelected =
    visibleRows.length > 0 &&
    visibleRows.every((rule) => selectedRuleIds.has(rule.id));
  const toggleVisible = () => {
    setSelectedRuleIds((current) => {
      const next = new Set(current);
      if (allVisibleSelected) {
        visibleRows.forEach((rule) => next.delete(rule.id));
      } else {
        visibleRows.forEach((rule) => next.add(rule.id));
      }
      return next;
    });
  };
  const resetFilters = () => {
    setQuery("");
    setEnabled("all");
    setVerification("all");
    setSource("all");
    setSeverity("all");
    setScope("all");
    setSort("updated");
    setSelectedTemplateId("all");
    setPage(1);
    setSelectedRuleIds(new Set());
  };

  return (
    <section className="grid gap-5 md:grid-cols-[230px_minmax(0,1fr)]">
      <aside className="h-fit rounded-2xl border border-border bg-card p-3">
        <div className="flex items-center justify-between px-1">
          <h2 className="text-sm font-semibold">全部模板</h2>
          <span className="text-[10px] text-text-secondary">
            {rules.length} 条规则
          </span>
        </div>
        <button
          type="button"
          onClick={() => changeFilter(setSelectedTemplateId, "all")}
          className={cn(
            "mt-3 flex w-full items-center justify-between rounded-xl px-3 py-2 text-left text-xs",
            selectedTemplateId === "all"
              ? "bg-primary text-primary-foreground"
              : "hover:bg-sidebar-hover",
          )}
        >
          <span className="font-medium">全部规则</span>
          <span>{rules.length}</span>
        </button>
        {(["builtin", "custom"] as const).map((sourceType) => {
          const group = options.filter(
            (option) => option.sourceType === sourceType,
          );
          return (
            <div key={sourceType} className="mt-4">
              <p className="px-2 text-[10px] font-semibold uppercase tracking-wider text-text-secondary">
                {sourceType === "builtin" ? "内置模板" : "我的模板"}
              </p>
              <div className="mt-1 space-y-0.5">
                {group.map((option) => {
                  const persistedTemplate = templateById.get(option.id);
                  return (
                    <button
                      key={`${sourceType}:${option.id}`}
                      type="button"
                      onClick={() =>
                        changeFilter(setSelectedTemplateId, option.id)
                      }
                      onDoubleClick={() => {
                        if (persistedTemplate) {
                          void onOpenTemplate(persistedTemplate);
                        }
                      }}
                      title="单击筛选；双击打开模板详情"
                      className={cn(
                        "flex w-full items-center gap-2 rounded-lg px-2 py-2 text-left text-xs",
                        selectedTemplateId === option.id
                          ? "bg-sky-50 text-sky-800"
                          : "text-text-secondary hover:bg-sidebar-hover hover:text-foreground",
                      )}
                    >
                      <LayoutTemplate className="size-3.5 shrink-0" />
                      <span className="min-w-0 flex-1 truncate">
                        {option.name}
                      </span>
                      <span className="shrink-0 text-[10px]">
                        {option.rules.length}
                      </span>
                    </button>
                  );
                })}
              </div>
            </div>
          );
        })}
      </aside>

      <div className="min-w-0 space-y-4">
        <div className="rounded-2xl border border-border bg-card p-4">
          <div className="flex flex-col gap-3 xl:flex-row xl:items-center">
            <label className="relative min-w-0 flex-1">
              <Search className="absolute left-3 top-1/2 size-4 -translate-y-1/2 text-text-secondary" />
              <input
                value={query}
                onChange={(event) =>
                  changeFilter(setQuery, event.target.value)
                }
                placeholder="搜索规则名称或说明"
                className="h-10 w-full rounded-xl border border-border bg-background pl-9 pr-3 text-sm outline-none focus:border-primary"
              />
            </label>
            <div className="flex items-center gap-2 text-xs text-text-secondary">
              <Filter className="size-4" />
              {filtered.length} 条结果
            </div>
            <button
              type="button"
              onClick={resetFilters}
              className="inline-flex h-9 items-center justify-center gap-1.5 rounded-lg border border-border px-3 text-xs hover:bg-sidebar-hover"
            >
              <RotateCcw className="size-3.5" />
              重置
            </button>
          </div>
          <div className="mt-3 grid gap-2 sm:grid-cols-2 xl:grid-cols-6">
            <FilterSelect
              value={selectedTemplateId}
              onChange={(value) =>
                changeFilter(setSelectedTemplateId, value)
              }
              label="模板"
            >
              <option value="all">全部模板</option>
              <optgroup label="内置模板">
                {options
                  .filter((option) => option.sourceType === "builtin")
                  .map((option) => (
                    <option key={option.id} value={option.id}>
                      {option.name}（{option.rules.length}）
                    </option>
                  ))}
              </optgroup>
              <optgroup label="我的模板">
                {options
                  .filter((option) => option.sourceType === "custom")
                  .map((option) => (
                    <option key={option.id} value={option.id}>
                      {option.name}（{option.rules.length}）
                    </option>
                  ))}
              </optgroup>
            </FilterSelect>
            <FilterSelect
              value={enabled}
              onChange={(value) => changeFilter(setEnabled, value)}
              label="启用"
            >
              <option value="all">全部状态</option>
              <option value="enabled">已启用</option>
              <option value="disabled">已停用</option>
            </FilterSelect>
            <FilterSelect
              value={verification}
              onChange={(value) => changeFilter(setVerification, value)}
              label="验证"
            >
              <option value="all">全部验证状态</option>
              <option value="passed">验证通过</option>
              <option value="unverified">未验证</option>
              <option value="stale">待重测</option>
              <option value="failed">验证失败</option>
            </FilterSelect>
            <FilterSelect
              value={source}
              onChange={(value) => changeFilter(setSource, value)}
              label="来源"
            >
              <option value="all">全部来源</option>
              <option value="manual">固定规则</option>
              <option value="selection_ai">选区 AI</option>
              <option value="template_scan">AI 扫描</option>
              <option value="examples">示例学习</option>
            </FilterSelect>
            <FilterSelect
              value={severity}
              onChange={(value) => changeFilter(setSeverity, value)}
              label="严重级别"
            >
              <option value="all">全部级别</option>
              <option value="error">错误</option>
              <option value="warning">警告</option>
              <option value="info">提示</option>
            </FilterSelect>
            <FilterSelect
              value={scope}
              onChange={(value) => changeFilter(setScope, value)}
              label="作用域"
            >
              <option value="all">全部作用域</option>
              <option value="single_region">仅当前区域</option>
              <option value="similar_regions">所有相似区域</option>
              <option value="section">指定节</option>
              <option value="document">整篇文档</option>
            </FilterSelect>
          </div>
        </div>

        {selectedRuleIds.size > 0 && (
          <div className="flex flex-wrap items-center gap-2 rounded-xl border border-sky-200 bg-sky-50 px-3 py-2 text-xs text-sky-900">
            <span className="mr-auto">已选择 {selectedRuleIds.size} 条规则</span>
            <button
              type="button"
              onClick={() => {
                const ids = [...selectedRuleIds];
                void Promise.resolve(onBulkDisable(ids)).then(() =>
                  setSelectedRuleIds(new Set()),
                );
              }}
              className="rounded-lg border border-sky-200 bg-white px-3 py-1.5 font-medium hover:bg-sky-100"
            >
              批量停用
            </button>
            <button
              type="button"
              onClick={() => {
                const ids = [...selectedRuleIds];
                void Promise.resolve(onBulkDelete(ids)).then(() =>
                  setSelectedRuleIds(new Set()),
                );
              }}
              className="inline-flex items-center gap-1 rounded-lg border border-rose-200 bg-white px-3 py-1.5 font-medium text-rose-700 hover:bg-rose-50"
            >
              <Trash2 className="size-3.5" />
              批量删除
            </button>
            <button
              type="button"
              onClick={() => setSelectedRuleIds(new Set())}
              className="px-2 py-1.5 text-sky-700 hover:underline"
            >
              取消
            </button>
          </div>
        )}

        <div className="overflow-hidden rounded-2xl border border-border bg-card">
          <div className="hidden grid-cols-[32px_minmax(230px,1.2fr)_minmax(220px,1fr)_110px_110px_100px] items-center gap-3 border-b border-border bg-muted/40 px-4 py-2.5 text-[10px] font-semibold uppercase tracking-wider text-text-secondary xl:grid">
            <button
              type="button"
              onClick={toggleVisible}
              aria-label={allVisibleSelected ? "取消选择本页" : "选择本页"}
            >
              {allVisibleSelected ? (
                <CheckSquare2 className="size-4 text-primary" />
              ) : (
                <Square className="size-4" />
              )}
            </button>
            <span>规则与模板</span>
            <span>条件与范围</span>
            <span>验证</span>
            <span>启用 / 级别</span>
            <span className="text-right">操作</span>
          </div>
          {visibleRows.length ? (
            <div className="divide-y divide-border">
              {visibleRows.map((rule) => {
                const template = templateById.get(rule.templateId);
                const ruleSet = ruleSetById.get(rule.ruleSetId);
                const checked = selectedRuleIds.has(rule.id);
                return (
                  <article
                    key={rule.id}
                    className={cn(
                      "grid gap-3 px-4 py-3 transition hover:bg-muted/30 xl:grid-cols-[32px_minmax(230px,1.2fr)_minmax(220px,1fr)_110px_110px_100px] xl:items-center",
                      checked && "bg-sky-50/60",
                    )}
                  >
                    <button
                      type="button"
                      onClick={() =>
                        setSelectedRuleIds((current) => {
                          const next = new Set(current);
                          if (next.has(rule.id)) next.delete(rule.id);
                          else next.add(rule.id);
                          return next;
                        })
                      }
                      className="w-fit"
                      aria-label={checked ? "取消选择规则" : "选择规则"}
                    >
                      {checked ? (
                        <CheckSquare2 className="size-4 text-primary" />
                      ) : (
                        <Square className="size-4 text-text-secondary" />
                      )}
                    </button>
                    <button
                      type="button"
                      onClick={() => onOpenRule(rule)}
                      className="min-w-0 text-left"
                    >
                      <span className="block truncate text-sm font-semibold">
                        {rule.name}
                      </span>
                      <span className="mt-0.5 block truncate text-[11px] text-text-secondary">
                        {template ? templateDisplayName(template) : "模板已移除"}
                        {" · "}
                        {templateRuleSourceLabel(rule.source)}
                        {ruleSet ? ` · v${ruleSet.version}` : ""}
                      </span>
                    </button>
                    <button
                      type="button"
                      onClick={() => onOpenRule(rule)}
                      className="min-w-0 text-left text-[11px] leading-5 text-text-secondary"
                    >
                      <span className="block truncate">
                        {templateRuleAssertionSummary(rule)}
                      </span>
                      <span className="block truncate">
                        {templateRuleScopeLabel(rule.scope)}
                      </span>
                    </button>
                    <div>
                      <StatusPill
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
                      </StatusPill>
                      <p className="mt-1 text-[10px] text-text-secondary">
                        {rule.verification.positivePassed}/
                        {rule.verification.positiveTotal} 正例 ·{" "}
                        {rule.verification.negativeMatched}/
                        {rule.verification.negativeTotal} 错例
                      </p>
                    </div>
                    <div className="flex items-center gap-2">
                      <button
                        type="button"
                        disabled={busy === `rule-${rule.id}`}
                        onClick={() => void onToggleRule(rule)}
                        className={cn(
                          "relative h-5 w-9 rounded-full transition",
                          rule.enabled ? "bg-emerald-500" : "bg-slate-300",
                          !rule.enabled &&
                            rule.verification.status !== "passed" &&
                            "cursor-not-allowed opacity-50",
                        )}
                        aria-label={rule.enabled ? "停用规则" : "启用规则"}
                        title={
                          rule.enabled
                            ? "停用规则"
                            : rule.verification.status === "passed"
                              ? "启用规则"
                              : "完成正反例测试后才能启用"
                        }
                      >
                        <span
                          className={cn(
                            "absolute top-0.5 size-4 rounded-full bg-white transition",
                            rule.enabled ? "left-[18px]" : "left-0.5",
                          )}
                        />
                      </button>
                      <span className="text-[10px] text-text-secondary">
                        {templateRuleSeverityLabel(rule.severity)}
                      </span>
                    </div>
                    <div className="flex items-center justify-end gap-1">
                      <span className="hidden text-[10px] text-text-secondary 2xl:block">
                        {formatWorkspaceShortDate(rule.updatedAt)}
                      </span>
                      <button
                        type="button"
                        onClick={() => onOpenRule(rule)}
                        className="grid size-8 place-items-center rounded-lg text-text-secondary hover:bg-sidebar-hover hover:text-foreground"
                        aria-label={`打开规则 ${rule.name}`}
                      >
                        <MoreHorizontal className="size-4" />
                      </button>
                    </div>
                  </article>
                );
              })}
            </div>
          ) : (
            <div className="grid min-h-56 place-items-center p-8 text-center">
              <div>
                <ShieldCheck className="mx-auto size-8 text-text-secondary" />
                <p className="mt-3 text-sm font-semibold">没有符合条件的规则</p>
                <p className="mt-1 text-xs text-text-secondary">
                  {selectedTemplateId !== "all"
                    ? "该模板还没有规则，或规则被当前筛选条件排除。"
                    : "调整筛选条件，或先从模板测试选区创建规则。"}
                </p>
                {selectedTemplateId !== "all" && (
                  <button
                    type="button"
                    onClick={() => {
                      const option = optionById.get(selectedTemplateId);
                      const template = templateById.get(selectedTemplateId);
                      if (template) void onOpenTemplate(template);
                      else if (option?.sourceType === "builtin") {
                        const filename = selectedTemplateId.replace(
                          /^builtin:/,
                          "",
                        );
                        void onOpenBuiltinTemplate(filename);
                      }
                    }}
                    className="mt-3 rounded-lg bg-primary px-3 py-2 text-xs font-medium text-primary-foreground"
                  >
                    打开模板详情
                  </button>
                )}
              </div>
            </div>
          )}
        </div>

        <div className="flex flex-wrap items-center justify-between gap-3 text-xs text-text-secondary">
          <label className="flex items-center gap-2">
            排序
            <select
              value={sort}
              onChange={(event) => setSort(event.target.value)}
              className="h-8 rounded-lg border border-border bg-card px-2 text-xs"
            >
              <option value="updated">最近修改</option>
              <option value="oldest">最早修改</option>
              <option value="name">规则名称</option>
              <option value="severity">严重级别</option>
              <option value="rule-order">模板内顺序</option>
            </select>
          </label>
          <div className="flex items-center gap-2">
            <span>
              第 {currentPage} / {pageCount} 页，每页 50 条
            </span>
            <button
              type="button"
              disabled={currentPage <= 1}
              onClick={() => setPage(Math.max(1, currentPage - 1))}
              className="grid size-8 place-items-center rounded-lg border border-border bg-card disabled:opacity-40"
              aria-label="上一页"
            >
              <ChevronLeft className="size-4" />
            </button>
            <button
              type="button"
              disabled={currentPage >= pageCount}
              onClick={() => setPage(Math.min(pageCount, currentPage + 1))}
              className="grid size-8 place-items-center rounded-lg border border-border bg-card disabled:opacity-40"
              aria-label="下一页"
            >
              <ChevronRight className="size-4" />
            </button>
          </div>
        </div>
        {busy?.startsWith("bulk-") && (
          <p className="flex items-center gap-2 text-xs text-text-secondary">
            <Loader2 className="size-3.5 animate-spin" />
            正在处理批量操作…
          </p>
        )}
      </div>
    </section>
  );
}

function FilterSelect({
  label,
  value,
  onChange,
  children,
}: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  children: React.ReactNode;
}) {
  return (
    <label className="block">
      <span className="mb-1 block text-[10px] text-text-secondary">{label}</span>
      <select
        value={value}
        onChange={(event) => onChange(event.target.value)}
        className="h-9 w-full rounded-lg border border-border bg-background px-2 text-xs outline-none focus:border-primary"
      >
        {children}
      </select>
    </label>
  );
}

function StatusPill({
  tone,
  children,
}: {
  tone: "good" | "warn" | "bad";
  children: React.ReactNode;
}) {
  return (
    <span
      className={cn(
        "inline-flex rounded-full px-2 py-0.5 text-[10px] font-medium",
        tone === "good" && "bg-emerald-50 text-emerald-700",
        tone === "warn" && "bg-amber-50 text-amber-700",
        tone === "bad" && "bg-rose-50 text-rose-700",
      )}
    >
      {children}
    </span>
  );
}
