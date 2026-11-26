"use client";

import {
  Check,
  Clock3,
  Copy,
  FileCheck2,
  History,
  Loader2,
  MapPin,
  Pencil,
  Save,
  ShieldAlert,
  Trash2,
  X,
} from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import {
  copyTemplateRuleToRuleSet,
  getTemplateRuleImpact,
  listTemplateRuleExamples,
  listTemplateRuleRuns,
  listTemplateRuleVersions,
  saveTemplateRule,
  type TemplateRule,
  type TemplateRuleExample,
  type TemplateRuleRun,
  type TemplateRuleSet,
  type TemplateRuleVersion,
  type WorkspaceTemplateRecord,
} from "@/utils/workspace-store";
import {
  formatWorkspaceDate,
  templateDisplayName,
  templateRuleAssertionSummary,
  templateRuleCategoryLabel,
  templateRuleEvaluatorLabel,
  templateRuleScopeLabel,
  templateRuleSelectorSummary,
  templateRuleSeverityLabel,
  templateRuleSourceLabel,
  templateRuleVerificationLabel,
} from "@/components/workspace/rule-presentation";
import { cn } from "@/lib/utils";

type DetailTab = "detail" | "examples" | "history";

export default function RuleDetailDrawer({
  rule,
  template,
  ruleSet,
  templates,
  ruleSets,
  busy,
  onClose,
  onChanged,
  onToggle,
  onDelete,
  onRegression,
  onReanchor,
}: {
  rule: TemplateRule;
  template: WorkspaceTemplateRecord;
  ruleSet: TemplateRuleSet;
  templates: WorkspaceTemplateRecord[];
  ruleSets: TemplateRuleSet[];
  busy: string | null;
  onClose: () => void;
  onChanged: () => void | Promise<void>;
  onToggle: (rule: TemplateRule) => void | Promise<void>;
  onDelete: (rule: TemplateRule) => void | Promise<void>;
  onRegression: (rule: TemplateRule) => void;
  onReanchor: (rule: TemplateRule) => void;
}) {
  const [workingRule, setWorkingRule] = useState(rule);
  const [tab, setTab] = useState<DetailTab>("detail");
  const [editing, setEditing] = useState(false);
  const [name, setName] = useState(rule.name);
  const [description, setDescription] = useState(rule.description);
  const [severity, setSeverity] = useState(rule.severity);
  const [scope, setScope] = useState(rule.scope);
  const [assertionJson, setAssertionJson] = useState(
    JSON.stringify(rule.assertions, null, 2),
  );
  const [selectorJson, setSelectorJson] = useState(
    JSON.stringify(rule.selector, null, 2),
  );
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [examples, setExamples] = useState<TemplateRuleExample[]>([]);
  const [runs, setRuns] = useState<TemplateRuleRun[]>([]);
  const [versions, setVersions] = useState<TemplateRuleVersion[]>([]);
  const [copyTargetRuleSetId, setCopyTargetRuleSetId] = useState(ruleSet.id);
  const [copyExamples, setCopyExamples] = useState(true);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<string | null>(null);

  useEffect(() => {
    setWorkingRule(rule);
    setName(rule.name);
    setDescription(rule.description);
    setSeverity(rule.severity);
    setScope(rule.scope);
    setAssertionJson(JSON.stringify(rule.assertions, null, 2));
    setSelectorJson(JSON.stringify(rule.selector, null, 2));
  }, [rule]);

  useEffect(() => {
    void Promise.all([
      listTemplateRuleExamples(rule.id),
      listTemplateRuleRuns(rule.id),
      listTemplateRuleVersions(rule.id),
    ]).then(([nextExamples, nextRuns, nextVersions]) => {
      setExamples(nextExamples);
      setRuns(nextRuns);
      setVersions(nextVersions);
    });
  }, [rule.id, rule.version]);

  const templateById = useMemo(
    () => new Map(templates.map((item) => [item.id, item])),
    [templates],
  );
  const copyTargets = ruleSets
    .map((targetSet) => ({
      ruleSet: targetSet,
      template: templateById.get(targetSet.templateId),
    }))
    .filter(
      (
        item,
      ): item is {
        ruleSet: TemplateRuleSet;
        template: WorkspaceTemplateRecord;
      } => Boolean(item.template),
    );

  const save = async () => {
    setSaving(true);
    setMessage(null);
    try {
      const assertions = JSON.parse(assertionJson) as TemplateRule["assertions"];
      const selector = JSON.parse(selectorJson) as TemplateRule["selector"];
      if (!Array.isArray(assertions)) {
        throw new Error("条件必须是 JSON 数组");
      }
      if (!selector || typeof selector !== "object" || !selector.scopeKind) {
        throw new Error("目标区域必须包含 scopeKind");
      }
      const saved = await saveTemplateRule({
        ...workingRule,
        name: name.trim() || workingRule.name,
        description: description.trim(),
        severity,
        scope,
        selector,
        assertions,
        enabled: false,
      });
      setWorkingRule(saved);
      setEditing(false);
      setMessage("规则已保存并停用，旧测试凭证已失效；请重新运行正反例后再启用。");
      await onChanged();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : String(error));
    } finally {
      setSaving(false);
    }
  };

  const copyRule = async () => {
    setSaving(true);
    setMessage(null);
    try {
      const targetRuleSet = ruleSets.find(
        (item) => item.id === copyTargetRuleSetId,
      );
      if (!targetRuleSet) throw new Error("请选择目标模板");
      await copyTemplateRuleToRuleSet(
        workingRule.id,
        targetRuleSet.id,
        copyExamples,
      );
      const target = templateById.get(targetRuleSet.templateId);
      setMessage(
        `已复制到 ${target ? templateDisplayName(target) : "目标模板"}，副本默认关闭且未验证。`,
      );
      await onChanged();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : String(error));
    } finally {
      setSaving(false);
    }
  };

  const confirmDelete = async () => {
    const impact = await getTemplateRuleImpact(workingRule.id);
    if (
      !window.confirm(
        `删除“${workingRule.name}”将同时清理 ${impact.exampleCount} 个示例、${impact.runCount} 条测试记录和 ${impact.versionCount} 个历史版本。${
          impact.enabled ? "该规则当前处于启用状态。" : ""
        }\n\n确定删除？`,
      )
    ) {
      return;
    }
    await onDelete(workingRule);
  };

  return (
    <div className="fixed inset-0 z-[130] flex justify-end bg-slate-950/30 backdrop-blur-[1px]">
      <button
        type="button"
        className="absolute inset-0 cursor-default"
        onClick={onClose}
        aria-label="关闭规则详情"
      />
      <aside className="relative flex h-full w-full max-w-2xl flex-col border-l border-border bg-background shadow-2xl">
        <header className="border-b border-border px-5 py-4">
          <div className="flex items-start gap-3">
            <span className="grid size-10 shrink-0 place-items-center rounded-xl bg-sky-50 text-sky-700">
              <FileCheck2 className="size-5" />
            </span>
            <div className="min-w-0 flex-1">
              <p className="truncate text-[11px] text-text-secondary">
                {templateDisplayName(template)} · 规则集 v{ruleSet.version}
              </p>
              <h2 className="mt-0.5 truncate text-lg font-semibold">
                {workingRule.name}
              </h2>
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
          <div className="mt-4 flex gap-1 rounded-xl bg-muted/50 p-1">
            {[
              { id: "detail" as const, label: "规则详情" },
              { id: "examples" as const, label: `示例与测试 ${examples.length}` },
              { id: "history" as const, label: `版本 ${versions.length}` },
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
        </header>

        <div className="min-h-0 flex-1 overflow-y-auto px-5 py-4">
          {message && (
            <div className="mb-4 rounded-xl border border-sky-200 bg-sky-50 px-3 py-2 text-xs leading-5 text-sky-800">
              {message}
            </div>
          )}

          {tab === "detail" && (
            <div className="space-y-4">
              <div className="flex flex-wrap items-center gap-2">
                <Badge>
                  {templateRuleSourceLabel(workingRule.source)}
                </Badge>
                <Badge>{templateRuleCategoryLabel(workingRule.category)}</Badge>
                <Badge>
                  {templateRuleEvaluatorLabel(workingRule.evaluator)}
                </Badge>
                <Badge
                  tone={
                    workingRule.verification.status === "passed"
                      ? "good"
                      : workingRule.verification.status === "failed"
                        ? "bad"
                        : "warn"
                  }
                >
                  {templateRuleVerificationLabel(
                    workingRule.verification.status,
                  )}
                </Badge>
                <Badge tone={workingRule.enabled ? "good" : "neutral"}>
                  {workingRule.enabled ? "已启用" : "已停用"}
                </Badge>
              </div>

              <section className="rounded-2xl border border-border bg-card p-4">
                <div className="flex items-center justify-between gap-3">
                  <h3 className="text-sm font-semibold">基本信息</h3>
                  <button
                    type="button"
                    onClick={() => setEditing((value) => !value)}
                    className="inline-flex h-8 items-center gap-1.5 rounded-lg border border-border px-2.5 text-xs hover:bg-sidebar-hover"
                  >
                    {editing ? <X className="size-3.5" /> : <Pencil className="size-3.5" />}
                    {editing ? "取消编辑" : "编辑规则"}
                  </button>
                </div>
                {editing ? (
                  <div className="mt-4 grid gap-3 sm:grid-cols-2">
                    <Field label="规则名称">
                      <input
                        value={name}
                        onChange={(event) => setName(event.target.value)}
                        className={inputClass}
                      />
                    </Field>
                    <Field label="严重级别">
                      <select
                        value={severity}
                        onChange={(event) =>
                          setSeverity(event.target.value as typeof severity)
                        }
                        className={inputClass}
                      >
                        <option value="error">错误</option>
                        <option value="warning">警告</option>
                        <option value="info">提示</option>
                      </select>
                    </Field>
                    <Field label="作用范围">
                      <select
                        value={scope}
                        onChange={(event) =>
                          setScope(event.target.value as typeof scope)
                        }
                        className={inputClass}
                      >
                        <option value="single_region">仅当前区域</option>
                        <option value="similar_regions">所有相似区域</option>
                        <option value="section">指定节</option>
                        <option value="document">整篇文档</option>
                      </select>
                    </Field>
                    <div className="sm:col-span-2">
                      <Field label="规则说明">
                        <textarea
                          rows={3}
                          value={description}
                          onChange={(event) => setDescription(event.target.value)}
                          className={textareaClass}
                        />
                      </Field>
                    </div>
                    <div className="sm:col-span-2">
                      <button
                        type="button"
                        onClick={() => setShowAdvanced((value) => !value)}
                        className="text-xs font-medium text-sky-700 hover:underline"
                      >
                        {showAdvanced ? "收起结构化条件" : "编辑选择器与断言"}
                      </button>
                      {showAdvanced && (
                        <div className="mt-3 grid gap-3">
                          <Field label="目标区域 selector（JSON）">
                            <textarea
                              rows={7}
                              value={selectorJson}
                              onChange={(event) =>
                                setSelectorJson(event.target.value)
                              }
                              className={`${textareaClass} font-mono text-[11px]`}
                            />
                          </Field>
                          <Field label="检查条件 assertions（JSON 数组）">
                            <textarea
                              rows={9}
                              value={assertionJson}
                              onChange={(event) =>
                                setAssertionJson(event.target.value)
                              }
                              className={`${textareaClass} font-mono text-[11px]`}
                            />
                          </Field>
                        </div>
                      )}
                    </div>
                    <div className="sm:col-span-2 rounded-xl border border-amber-200 bg-amber-50 px-3 py-2 text-[11px] leading-5 text-amber-800">
                      保存后规则会立即关闭、版本递增、测试凭证清空。必须重新完成全部正反例测试后才能启用。
                    </div>
                    <div className="sm:col-span-2 flex justify-end">
                      <button
                        type="button"
                        disabled={saving}
                        onClick={() => void save()}
                        className="inline-flex h-9 items-center gap-2 rounded-lg bg-primary px-4 text-xs font-medium text-primary-foreground disabled:opacity-50"
                      >
                        {saving ? (
                          <Loader2 className="size-3.5 animate-spin" />
                        ) : (
                          <Save className="size-3.5" />
                        )}
                        保存并停用规则
                      </button>
                    </div>
                  </div>
                ) : (
                  <div className="mt-3 grid gap-3 text-xs sm:grid-cols-2">
                    <Info label="模板" value={templateDisplayName(template)} />
                    <Info
                      label="规则版本"
                      value={`v${workingRule.version}`}
                    />
                    <Info
                      label="严重级别"
                      value={templateRuleSeverityLabel(workingRule.severity)}
                    />
                    <Info
                      label="作用范围"
                      value={templateRuleScopeLabel(workingRule.scope)}
                    />
                    <div className="sm:col-span-2">
                      <Info
                        label="规则说明"
                        value={workingRule.description || "未填写"}
                      />
                    </div>
                  </div>
                )}
              </section>

              <section className="rounded-2xl border border-border bg-card p-4">
                <div className="flex items-center gap-2">
                  <MapPin className="size-4 text-sky-700" />
                  <h3 className="text-sm font-semibold">目标区域与条件</h3>
                </div>
                <p className="mt-3 rounded-xl bg-muted/60 px-3 py-2 text-xs leading-5">
                  {templateRuleSelectorSummary(workingRule)}
                </p>
                <div className="mt-3 flex flex-wrap gap-1.5">
                  {workingRule.assertions.map((assertion, index) => (
                    <span
                      key={`${assertion.kind}:${index}`}
                      className="rounded-full border border-sky-200 bg-sky-50 px-2.5 py-1 text-[11px] text-sky-800"
                    >
                      {assertion.kind}
                    </span>
                  ))}
                </div>
                <p className="mt-2 text-[11px] leading-5 text-text-secondary">
                  {templateRuleAssertionSummary(workingRule)}
                </p>
              </section>

              <section className="rounded-2xl border border-border bg-card p-4">
                <h3 className="text-sm font-semibold">规则操作</h3>
                <div className="mt-3 flex flex-wrap gap-2">
                  <button
                    type="button"
                    onClick={() => {
                      if (
                        !workingRule.enabled &&
                        workingRule.verification.status !== "passed"
                      ) {
                        setMessage("未通过全部正反例测试，启用开关不可用。");
                        return;
                      }
                      void onToggle(workingRule);
                    }}
                    disabled={
                      busy === `rule-${workingRule.id}` ||
                      (!workingRule.enabled &&
                        workingRule.verification.status !== "passed")
                    }
                    className="inline-flex h-9 items-center gap-1.5 rounded-lg border border-border px-3 text-xs disabled:cursor-not-allowed disabled:opacity-50"
                  >
                    <Check className="size-3.5" />
                    {workingRule.enabled ? "停用规则" : "启用规则"}
                  </button>
                  <button
                    type="button"
                    onClick={() => onRegression(workingRule)}
                    className="inline-flex h-9 items-center gap-1.5 rounded-lg bg-sky-700 px-3 text-xs font-medium text-white hover:bg-sky-800"
                  >
                    <FileCheck2 className="size-3.5" />
                    正反例回归
                  </button>
                  {["stale", "failed"].includes(
                    workingRule.verification.status,
                  ) && (
                    <button
                      type="button"
                      onClick={() => onReanchor(workingRule)}
                      className="inline-flex h-9 items-center gap-1.5 rounded-lg border border-amber-200 bg-amber-50 px-3 text-xs text-amber-800"
                    >
                      <MapPin className="size-3.5" />
                      重新定位
                    </button>
                  )}
                  <button
                    type="button"
                    onClick={() => void confirmDelete()}
                    className="inline-flex h-9 items-center gap-1.5 rounded-lg border border-rose-200 px-3 text-xs text-rose-700 hover:bg-rose-50"
                  >
                    <Trash2 className="size-3.5" />
                    删除
                  </button>
                </div>
              </section>

              <section className="rounded-2xl border border-border bg-card p-4">
                <div className="flex items-center gap-2">
                  <Copy className="size-4 text-sky-700" />
                  <h3 className="text-sm font-semibold">复制规则</h3>
                </div>
                <div className="mt-3 grid gap-2 sm:grid-cols-[minmax(0,1fr)_auto]">
                  <select
                    value={copyTargetRuleSetId}
                    onChange={(event) =>
                      setCopyTargetRuleSetId(event.target.value)
                    }
                    className={inputClass}
                  >
                    {copyTargets.map((target) => (
                      <option
                        key={target.ruleSet.id}
                        value={target.ruleSet.id}
                      >
                        {templateDisplayName(target.template)}
                        {target.ruleSet.id === ruleSet.id ? "（当前模板）" : ""}
                      </option>
                    ))}
                  </select>
                  <button
                    type="button"
                    disabled={saving}
                    onClick={() => void copyRule()}
                    className="inline-flex h-10 items-center justify-center gap-2 rounded-lg border border-border px-4 text-xs font-medium hover:bg-sidebar-hover disabled:opacity-50"
                  >
                    <Copy className="size-3.5" />
                    复制规则
                  </button>
                </div>
                <label className="mt-2 flex items-center gap-2 text-xs text-text-secondary">
                  <input
                    type="checkbox"
                    checked={copyExamples}
                    onChange={(event) => setCopyExamples(event.target.checked)}
                  />
                  同时复制正反例（不复制测试记录、凭证和启用状态）
                </label>
              </section>
            </div>
          )}

          {tab === "examples" && (
            <div className="space-y-4">
              <section className="rounded-2xl border border-border bg-card p-4">
                <h3 className="text-sm font-semibold">正反例</h3>
                {examples.length ? (
                  <div className="mt-3 space-y-2">
                    {examples.map((example, index) => (
                      <div
                        key={example.id}
                        className="rounded-xl border border-border px-3 py-2"
                      >
                        <div className="flex items-center gap-2">
                          <Badge
                            tone={
                              example.label === "positive" ? "good" : "bad"
                            }
                          >
                            {example.label === "positive" ? "正例" : "错例"}
                          </Badge>
                          <span className="text-xs font-medium">
                            示例 {index + 1}
                          </span>
                          {example.structureLocation && (
                            <span className="text-[10px] text-text-secondary">
                              {example.structureLocation.status}
                            </span>
                          )}
                        </div>
                        <p className="mt-1 line-clamp-2 text-[11px] leading-5 text-text-secondary">
                          {example.locatedText ||
                            example.sampleText ||
                            example.note ||
                            "无文本摘要"}
                        </p>
                      </div>
                    ))}
                  </div>
                ) : (
                  <EmptyDetail text="这条规则还没有保存正反例。" />
                )}
              </section>
              <section className="rounded-2xl border border-border bg-card p-4">
                <h3 className="text-sm font-semibold">最近测试记录</h3>
                {runs.length ? (
                  <div className="mt-3 space-y-2">
                    {runs.slice(0, 10).map((run) => (
                      <div
                        key={run.id}
                        className="flex items-start gap-3 rounded-xl border border-border px-3 py-2"
                      >
                        <Badge
                          tone={
                            run.status === "passed"
                              ? "good"
                              : run.status === "failed"
                                ? "bad"
                                : "warn"
                          }
                        >
                          {run.status}
                        </Badge>
                        <div className="min-w-0 flex-1">
                          <p className="text-[11px] leading-5">{run.message}</p>
                          <p className="mt-0.5 text-[10px] text-text-secondary">
                            {formatWorkspaceDate(run.completedAt)} · 正例{" "}
                            {run.positivePassed}/{run.positiveTotal} · 错例{" "}
                            {run.negativeMatched}/{run.negativeTotal}
                          </p>
                        </div>
                        {workingRule.latestPassedRunId === run.id && (
                          <span className="shrink-0 text-[10px] font-medium text-emerald-700">
                            当前凭证
                          </span>
                        )}
                      </div>
                    ))}
                  </div>
                ) : (
                  <EmptyDetail text="还没有测试运行记录。" />
                )}
              </section>
            </div>
          )}

          {tab === "history" && (
            <section className="rounded-2xl border border-border bg-card p-4">
              <div className="flex items-center gap-2">
                <History className="size-4 text-sky-700" />
                <h3 className="text-sm font-semibold">不可变版本快照</h3>
              </div>
              {versions.length ? (
                <div className="mt-3 space-y-2">
                  {versions.map((version) => (
                    <div
                      key={version.id}
                      className="rounded-xl border border-border px-3 py-3"
                    >
                      <div className="flex items-center justify-between gap-2">
                        <p className="text-xs font-semibold">
                          v{version.version} · {version.snapshot.name}
                        </p>
                        <span className="text-[10px] text-text-secondary">
                          {version.changeReason === "edit"
                            ? "编辑前快照"
                            : version.changeReason === "copy"
                              ? "复制"
                              : "恢复"}
                        </span>
                      </div>
                      <p className="mt-1 text-[10px] leading-5 text-text-secondary">
                        {formatWorkspaceDate(version.createdAt)} ·{" "}
                        {version.exampleIds.length} 个示例
                        {version.proofHash ? " · 含测试凭证哈希" : " · 无测试凭证"}
                      </p>
                      <details className="mt-2">
                        <summary className="cursor-pointer text-[10px] text-sky-700">
                          查看差异摘要
                        </summary>
                        <pre className="mt-2 max-h-44 overflow-auto rounded-lg bg-slate-950 p-3 text-[10px] leading-5 text-slate-100">
{JSON.stringify(
  {
    description: version.snapshot.description,
    scope: version.snapshot.scope,
    selector: version.snapshot.selector,
    assertions: version.snapshot.assertions,
  },
  null,
  2,
)}
                        </pre>
                      </details>
                    </div>
                  ))}
                </div>
              ) : (
                <EmptyDetail text="尚未发生内容编辑，因此还没有历史快照。" />
              )}
            </section>
          )}
        </div>

        <footer className="flex items-center justify-between gap-3 border-t border-border bg-card/80 px-5 py-3 text-[10px] text-text-secondary">
          <span className="flex items-center gap-1.5">
            <Clock3 className="size-3.5" />
            最后修改 {formatWorkspaceDate(workingRule.updatedAt)}
          </span>
          <span className="flex items-center gap-1.5">
            <ShieldAlert className="size-3.5" />
            内容哈希 {workingRule.currentHash.slice(0, 12) || "尚未生成"}
          </span>
        </footer>
      </aside>
    </div>
  );
}

function Field({
  label,
  children,
}: {
  label: string;
  children: React.ReactNode;
}) {
  return (
    <label className="block">
      <span className="mb-1 block text-[10px] font-medium text-text-secondary">
        {label}
      </span>
      {children}
    </label>
  );
}

function Info({ label, value }: { label: string; value: string }) {
  return (
    <div>
      <p className="text-[10px] text-text-secondary">{label}</p>
      <p className="mt-1 break-words text-xs leading-5">{value}</p>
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

function EmptyDetail({ text }: { text: string }) {
  return (
    <p className="mt-3 rounded-xl border border-dashed border-border px-3 py-6 text-center text-xs text-text-secondary">
      {text}
    </p>
  );
}

const inputClass =
  "h-10 w-full rounded-lg border border-border bg-background px-3 text-xs outline-none focus:border-primary";
const textareaClass =
  "w-full rounded-lg border border-border bg-background px-3 py-2 text-xs outline-none focus:border-primary";
