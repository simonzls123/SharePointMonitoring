"use client";

import Image from "next/image";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState } from "react";
import {
  ChevronLeft,
  ChevronRight,
  FilePlus2,
  FileText,
  FolderOpen,
  LayoutTemplate,
  Loader2,
  Plus,
  Search,
  ShieldCheck,
  Trash2,
  Upload,
} from "lucide-react";
import { usePageTitle } from "@/hooks/use-page-title";
import { useAppStore } from "@/store";
import type { Template } from "@/utils/templates";
import TemplateRuleRegression from "@/components/editor/template-rule-regression";
import TemplateRuleReanchor from "@/components/editor/template-rule-reanchor";
import TemplateRuleScan from "@/components/editor/template-rule-scan";
import RuleCenter from "@/components/workspace/rule-center";
import RuleDetailDrawer from "@/components/workspace/rule-detail-drawer";
import RuleCheckReport, {
  type RuleAuditActivity,
  type RuleAuditStatus,
  type RuleCheckReportData,
} from "@/components/workspace/rule-check-report";
import TemplateDetailDrawer from "@/components/workspace/template-detail-drawer";
import {
  templateDisplayName,
  templateRuleSetStatusLabel,
} from "@/components/workspace/rule-presentation";
import { findTemplateRuleConflicts } from "@/utils/editor/template-rule-validation";
import {
  evaluateTemplateRuleExampleDeterministicEvidence,
  evaluateTemplateRuleExamples,
} from "@/utils/editor/template-rule-evaluator";
import { locateTemplateRuleExampleStructure } from "@/utils/editor/template-rule-structure";
import {
  addWorkspaceFile,
  addWorkspaceTemplate,
  bulkDisableTemplateRules,
  captureWorkspaceVersion,
  createWorkspaceBlankDocument,
  createWorkspaceSaveHandler,
  ensureTemplateRuleSet,
  ensureFilePermission,
  getTemplateRuleImpact,
  getWorkspaceTemplate,
  hashWorkspaceBlob,
  installCustomerGenericRulePack,
  listAllTemplateRules,
  listTemplateRuleSets,
  listWorkspaceFiles,
  listWorkspaceTemplates,
  removeTemplateRule,
  removeWorkspaceFile,
  removeWorkspaceTemplate,
  revalidateTemplateRuleSetForText,
  saveTemplateRuleExamplesForVerification,
  saveTemplateRule,
  setActiveTemplateRuleSetId,
  touchWorkspaceFile,
  updateWorkspaceFileRuleBinding,
  type TemplateRule,
  type TemplateRuleExample,
  type TemplateRuleSet,
  type WorkspaceFileRecord,
  type WorkspaceFileType,
  type WorkspaceTemplateRecord,
} from "@/utils/workspace-store";
import {
  extractDocxText,
  streamAiTemplateRuleAudit,
} from "@/utils/editor/ai-client";
import { cn } from "@/lib/utils";

type WorkspaceTab = "files" | "templates" | "rules";

type RuleStudioSnapshot = {
  template: WorkspaceTemplateRecord;
  ruleSet: TemplateRuleSet;
  rules: TemplateRule[];
};

const fileTypeOptions: Array<{
  type: WorkspaceFileType;
  label: string;
}> = [
  { type: "docx", label: "Word 文档" },
  { type: "xlsx", label: "Excel 表格" },
  { type: "pptx", label: "PowerPoint" },
];

export default function WorkspaceView({
  builtInTemplates,
}: {
  builtInTemplates: Template[];
}) {
  usePageTitle("Workspace 工作区 — DMS Office");
  const router = useRouter();
  const server = useAppStore((state) => state.server);
  const importInputRef = useRef<HTMLInputElement | null>(null);
  const templateInputRef = useRef<HTMLInputElement | null>(null);
  const [tab, setTab] = useState<WorkspaceTab>("files");
  const [files, setFiles] = useState<WorkspaceFileRecord[]>([]);
  const [templates, setTemplates] = useState<WorkspaceTemplateRecord[]>([]);
  const [ruleSets, setRuleSets] = useState<TemplateRuleSet[]>([]);
  const [templateRules, setTemplateRules] = useState<TemplateRule[]>([]);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState<string | null>(null);
  const [auditStage, setAuditStage] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [studio, setStudio] = useState<RuleStudioSnapshot | null>(null);
  const [regressionRule, setRegressionRule] =
    useState<TemplateRule | null>(null);
  const [reanchorRule, setReanchorRule] = useState<TemplateRule | null>(null);
  const [scanStudio, setScanStudio] = useState(false);
  const [ruleDetail, setRuleDetail] = useState<TemplateRule | null>(null);
  const [ruleCheckReport, setRuleCheckReport] =
    useState<RuleCheckReportData | null>(null);
  const [fileQuery, setFileQuery] = useState("");
  const [fileTypeFilter, setFileTypeFilter] = useState("all");
  const [fileTemplateFilter, setFileTemplateFilter] = useState("all");
  const [fileRuleStatusFilter, setFileRuleStatusFilter] = useState("all");
  const [filePage, setFilePage] = useState(1);
  const [filePageSize, setFilePageSize] = useState(24);
  const [templateQuery, setTemplateQuery] = useState("");
  const [templateSourceFilter, setTemplateSourceFilter] = useState("all");
  const [templateTypeFilter, setTemplateTypeFilter] = useState("all");
  const [templateRuleStatusFilter, setTemplateRuleStatusFilter] =
    useState("all");
  const [templatePage, setTemplatePage] = useState(1);
  const [templatePageSize, setTemplatePageSize] = useState(12);

  useEffect(() => {
    const requestedTab = new URLSearchParams(window.location.search).get("tab");
    if (requestedTab === "templates" || requestedTab === "rules") {
      setTab(requestedTab);
    }
  }, []);

  const reload = async () => {
    setLoading(true);
    try {
      const [nextFiles, nextTemplates] = await Promise.all([
        listWorkspaceFiles(),
        listWorkspaceTemplates(),
      ]);
      const [nextRuleSets, nextRules] = await Promise.all([
        listTemplateRuleSets(),
        listAllTemplateRules(),
      ]);
      setFiles(nextFiles);
      setTemplates(nextTemplates);
      setRuleSets(nextRuleSets);
      setTemplateRules(nextRules);
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void reload();
  }, []);

  const openRuleStudio = async (template: WorkspaceTemplateRecord) => {
    setBusy(`studio-${template.id}`);
    try {
      const migrated = await ensureTemplateRuleSet(template);
      let currentStudio = migrated;
      try {
        if (await ensureFilePermission(template.handle, "read")) {
          const file = await template.handle.getFile();
          const fingerprint = await hashWorkspaceBlob(file);
          const needsAnchorCheck = Boolean(
            migrated.ruleSet.templateFingerprint &&
              migrated.ruleSet.templateFingerprint !== fingerprint,
          );
          let extractedText = "";
          let extractionWarning = "";
          if (needsAnchorCheck) {
            try {
              extractedText = (await extractDocxText(file)).text;
            } catch (anchorError) {
              extractionWarning =
                anchorError instanceof Error
                  ? anchorError.message
                  : String(anchorError);
            }
          }
          const revalidated = await revalidateTemplateRuleSetForText(
            migrated.template,
            fingerprint,
            extractedText,
          );
          currentStudio = {
            template: revalidated.template,
            ruleSet: revalidated.ruleSet,
            rules: revalidated.rules,
          };
          if (revalidated.fingerprintChanged) {
            setMessage(
              extractionWarning
                ? `模板文件已变化，规则集已强制转为待重验；文本锚点暂不可用（${extractionWarning}）`
                : "模板文件已变化，规则已转为待确认；请检查锚点并重新运行正反例",
            );
          }
        }
      } catch (anchorError) {
        setMessage(
          `模板锚点检查失败：${
            anchorError instanceof Error
              ? anchorError.message
              : String(anchorError)
          }`,
        );
      }
      setStudio(currentStudio);
      setTemplates((currentTemplates) =>
        currentTemplates.map((item) =>
          item.id === currentStudio.template.id
            ? currentStudio.template
            : item,
        ),
      );
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const startRuleSelection = async () => {
    if (!studio) return;
    setBusy("start-rule-selection");
    try {
      if (!(await ensureFilePermission(studio.template.handle, "read"))) {
        throw new Error("没有获得模板读取权限");
      }
      router.push(
        `/editor?templateId=${encodeURIComponent(
          studio.template.id,
        )}&ruleSetId=${encodeURIComponent(
          studio.ruleSet.id,
        )}&editing=0`,
      );
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const ruleSetById = new Map(ruleSets.map((ruleSet) => [ruleSet.id, ruleSet]));
  const ruleSetByTemplateId = new Map(
    ruleSets.map((ruleSet) => [ruleSet.templateId, ruleSet]),
  );
  const rulesByRuleSetId = new Map<string, TemplateRule[]>();
  for (const rule of templateRules) {
    const group = rulesByRuleSetId.get(rule.ruleSetId) || [];
    group.push(rule);
    rulesByRuleSetId.set(rule.ruleSetId, group);
  }
  const templateById = new Map(
    templates.map((template) => [template.id, template]),
  );
  const builtinTemplateByRef = new Map(
    builtInTemplates.map((template) => [template.filename, template]),
  );

  const getRulesForTemplate = (templateId: string) => {
    const ruleSet = ruleSetByTemplateId.get(templateId);
    return ruleSet ? rulesByRuleSetId.get(ruleSet.id) || [] : [];
  };

  const toggleTemplateRule = async (rule: TemplateRule) => {
    if (!rule.enabled && rule.verification.status !== "passed") {
      setMessage("规则必须先通过全部正例和错例回归，才能启用");
      return;
    }
    const siblings = rulesByRuleSetId.get(rule.ruleSetId) || [];
    if (
      !rule.enabled &&
      findTemplateRuleConflicts(siblings).has(rule.id)
    ) {
      setMessage("该规则与同一选区上的其他规则存在重复条件，请先调整规则");
      return;
    }
    setBusy(`rule-${rule.id}`);
    try {
      await saveTemplateRule({ ...rule, enabled: !rule.enabled });
      setMessage(rule.enabled ? "规则已停用" : "规则已启用");
      setRuleDetail(null);
      if (studio && studio.template.id === rule.templateId) {
        setStudio(await ensureTemplateRuleSet(studio.template));
      }
      await reload();
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const deleteTemplateRule = async (
    rule: TemplateRule,
    options: { alreadyConfirmed?: boolean } = {},
  ) => {
    setBusy(`rule-${rule.id}`);
    try {
      if (!options.alreadyConfirmed) {
        const impact = await getTemplateRuleImpact(rule.id);
        const confirmed = window.confirm(
          `删除“${rule.name}”会级联删除 ${impact.exampleCount} 个示例、${impact.runCount} 条测试记录和 ${impact.versionCount} 个历史版本。${
            impact.enabled ? "\n该规则当前已启用。" : ""
          }\n\n确定删除？`,
        );
        if (!confirmed) return;
      }
      await removeTemplateRule(rule.id);
      setRuleDetail(null);
      setMessage(`已删除规则“${rule.name}”及相关示例、测试记录和版本快照`);
      if (studio && studio.template.id === rule.templateId) {
        setStudio(await ensureTemplateRuleSet(studio.template));
      }
      await reload();
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const refreshStudioRule = async () => {
    if (!studio) return;
    setStudio(await ensureTemplateRuleSet(studio.template));
    await reload();
  };

  const applyCustomerRulePack = async () => {
    if (!studio) return;
    setBusy(`pack-${studio.template.id}`);
    try {
      const installed = await installCustomerGenericRulePack(
        studio.ruleSet.id,
      );
      setStudio(await ensureTemplateRuleSet(studio.template));
      await reload();
      setMessage(
        installed.installedCount
          ? `已导入 ${installed.installedCount} 条客户通用规则；规则默认关闭，完成正反例回归后可启用`
          : "客户通用规则包已经导入，无需重复添加",
      );
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const verifyCustomerRulePack = async (negativeFile: File) => {
    if (!studio) return;
    if (studio.template.type !== "docx" || !negativeFile.name.endsWith(".docx")) {
      setMessage("客户通用规则包当前使用 Word 正反例验证，请上传 DOCX 错例");
      return;
    }
    setBusy(`pack-verify-${studio.template.id}`);
    try {
      const packRules = studio.rules.filter(
        (rule) =>
          rule.provenance.rulePackId === "customer-check-pack-2026-10-26",
      );
      if (!packRules.length) {
        throw new Error("请先导入客户通用规则包");
      }
      const positiveFile = await studio.template.handle.getFile();
      const [positive, negative, positiveSha256, negativeSha256] =
        await Promise.all([
          extractDocxText(positiveFile),
          extractDocxText(negativeFile),
          hashWorkspaceBlob(positiveFile),
          hashWorkspaceBlob(negativeFile),
        ]);
      const controller = new AbortController();
      const failedRules: string[] = [];
      let passedCount = 0;
      for (const rule of packRules) {
        const now = Date.now();
        const examples: TemplateRuleExample[] = [
          {
            id: crypto.randomUUID(),
            ruleId: rule.id,
            ordinal: 1,
            label: "positive",
            sourceFileSha256: positiveSha256,
            regionSelector: rule.selector,
            sampleText: positive.text,
            structure: positive.structure || null,
            structureAnchor: null,
            structureLocation: null,
            expectedIssue: null,
            note: `合格模板：${studio.template.name}`,
            createdAt: now,
          },
          {
            id: crypto.randomUUID(),
            ruleId: rule.id,
            ordinal: 2,
            label: "negative",
            sourceFileSha256: negativeSha256,
            regionSelector: rule.selector,
            sampleText: negative.text,
            structure: negative.structure || null,
            structureAnchor: null,
            structureLocation: null,
            expectedIssue: "缺少客户通用检查要求的结构或字段",
            note: `不合格错例：${negativeFile.name}`,
            createdAt: now + 1,
          },
        ];
        await saveTemplateRuleExamplesForVerification(rule.id, examples);
        const run = await evaluateTemplateRuleExamples({
          rule,
          examples,
          title: `客户通用规则包验证 · ${rule.name}`,
          signal: controller.signal,
          templateFileSha256: positiveSha256,
        });
        if (run.status === "passed") {
          passedCount += 1;
        } else {
          failedRules.push(rule.name);
        }
      }
      const refreshed = await ensureTemplateRuleSet(studio.template);
      setStudio(refreshed);
      await reload();
      setMessage(
        failedRules.length
          ? `客户通用规则通过 ${passedCount}/${packRules.length}；未通过：${failedRules.join("、")}`
          : `客户通用规则 ${passedCount}/${packRules.length} 全部通过；规则仍保持关闭，可由你逐条启用`,
      );
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const checkCustomerRuleTemplate = async (
    targetStudio: RuleStudioSnapshot | null = studio,
  ) => {
    if (!targetStudio) return;
    if (targetStudio.template.type !== "docx") {
      setMessage("客户通用规则报告当前只支持 Word 模板");
      return;
    }
    const auditStartedAt = performance.now();
    setBusy(`audit-${targetStudio.template.id}`);
    setAuditStage("正在读取 Word 模板");
    await yieldForPaint();
    try {
      const packRules = targetStudio.rules
        .filter(
          (rule) =>
            rule.provenance.rulePackId === "customer-check-pack-2026-10-26",
        )
        .sort((left, right) => left.sortOrder - right.sortOrder);
      if (!packRules.length) {
        throw new Error("请先导入客户通用规则包");
      }
      const file = await targetStudio.template.handle.getFile();
      setAuditStage("正在解析正文、表格和样式结构");
      await yieldForPaint();
      const [templateSha256, extracted] = await Promise.all([
        hashWorkspaceBlob(file),
        extractDocxText(file),
      ]);
      const deterministicStartedAt = performance.now();
      setAuditStage(`正在执行 ${packRules.length} 条规则的确定性检查`);
      await yieldForPaint();
      const ruleEvaluationById = new Map<
        string,
        ReturnType<typeof evaluateTemplateRuleExampleDeterministicEvidence>
      >();
      const ruleLocationById = new Map<
        string,
        ReturnType<typeof locateTemplateRuleExampleStructure>
      >();
      const baseResults = packRules.map((rule) => {
        const evaluation = evaluateTemplateRuleExampleDeterministicEvidence(
          rule.assertions,
          extracted.text,
          extracted.structure || null,
          rule.selector,
          "positive",
          true,
        );
        const location = locateTemplateRuleExampleStructure(
          extracted.structure || null,
          evaluation.matchedText,
          rule.assertions,
          rule.selector,
        );
        ruleEvaluationById.set(rule.id, evaluation);
        ruleLocationById.set(rule.id, location);
        const hasSemantic = rule.assertions.some(
          (assertion) => assertion.kind === "semantic",
        );
        const requiresStructure =
          rule.selector.scopeKind !== "document" ||
          rule.assertions.some(
            (assertion) =>
              assertion.kind === "font" ||
              assertion.kind === "line_spacing" ||
              assertion.kind === "page_setup",
          );
        let status: RuleAuditStatus = hasSemantic
          ? "checking"
          : evaluation.verdict === "pass"
            ? "pass"
            : evaluation.verdict === "hit"
              ? "fail"
              : "uncertain";
        if (
          status === "pass" &&
          requiresStructure &&
          location.status !== "found"
        ) {
          status = "uncertain";
        }
        return {
          ruleId: rule.id,
          ruleKey: rule.provenance.rulePackKey,
          name: rule.name,
          description: rule.description,
          status,
          evidence: hasSemantic
            ? "已进入 AI 语义审核队列"
            : status === "uncertain" && location.status !== "found"
              ? `${evaluation.evidence}；${location.message}`
              : evaluation.evidence,
          matchedText: evaluation.matchedText,
          structureMessage: location.message,
          evaluationMode: hasSemantic
            ? ("semantic" as const)
            : ("deterministic" as const),
          rule,
        };
      });
      const deterministicDurationMs =
        performance.now() - deterministicStartedAt;
      const semanticRules = packRules.filter((rule) =>
        rule.assertions.some((assertion) => assertion.kind === "semantic"),
      );
      const checkedAt = Date.now();
      const activity: RuleAuditActivity[] = [
        {
          id: crypto.randomUUID(),
          at: checkedAt,
          text: `Word 解析和 ${packRules.length - semanticRules.length} 条确定性规则已完成，用时 ${Math.round(deterministicDurationMs)} ms。`,
          tone: "success",
        },
      ];
      const activityTexts = new Set(activity.map((entry) => entry.text));
      if (semanticRules.length) {
        activity.push({
          id: crypto.randomUUID(),
          at: Date.now(),
          text: `已提交 ${semanticRules.length} 条语义规则，等待模型逐条返回。`,
          tone: "info",
        });
      }
      setRuleCheckReport({
        templateName: targetStudio.template.name,
        templateSha256,
        checkedAt,
        durationMs: Math.round(performance.now() - auditStartedAt),
        deterministicDurationMs: Math.round(deterministicDurationMs),
        aiDurationMs: 0,
        deterministicRuleCount: packRules.length - semanticRules.length,
        semanticRuleCount: semanticRules.length,
        enabledRuleCount: packRules.filter((rule) => rule.enabled).length,
        auditInProgress: semanticRules.length > 0,
        activity,
        ruleSet: targetStudio.ruleSet,
        results: baseResults,
      });
      await yieldForPaint();
      const aiResults = new Map<
        string,
        {
          verdict: "pass" | "hit" | "uncertain";
          issue: string;
          evidence: string;
          matchedText: string;
          confidence: number;
        }
      >();
      let aiModel = "";
      let aiDurationMs = 0;
      let aiError = "";
      const appendActivity = (
        text: string,
        tone: RuleAuditActivity["tone"] = "info",
      ) => {
        if (activityTexts.has(text)) return;
        activityTexts.add(text);
        const entry: RuleAuditActivity = {
          id: crypto.randomUUID(),
          at: Date.now(),
          text,
          tone,
        };
        activity.push(entry);
        setRuleCheckReport((current) =>
          current
            ? {
                ...current,
                activity: [...current.activity, entry],
              }
            : current,
        );
      };
      const applyAiResult = (
        rule: TemplateRule,
        evaluation: {
          verdict: "pass" | "hit" | "uncertain";
          issue: string;
          evidence: string;
          matchedText: string;
          confidence: number;
        },
      ) => {
        const status: RuleAuditStatus =
          evaluation.verdict === "pass"
            ? "pass"
            : evaluation.verdict === "hit"
              ? "fail"
              : "uncertain";
        setRuleCheckReport((current) =>
          current
            ? {
                ...current,
                results: current.results.map((item) =>
                  item.ruleId === rule.id
                    ? {
                        ...item,
                        status,
                        evidence:
                          evaluation.issue ||
                          evaluation.evidence ||
                          "AI 已返回结果",
                        matchedText: evaluation.matchedText,
                        confidence: evaluation.confidence,
                      }
                    : item,
                ),
              }
            : current,
        );
        appendActivity(
          `AI 返回「${rule.name}」：${
            status === "pass"
              ? "达标"
              : status === "fail"
                ? "未达标"
                : "待复核"
          }。${evaluation.issue || evaluation.evidence}`,
          status === "pass"
            ? "success"
            : status === "fail"
              ? "error"
              : "info",
        );
      };
      if (semanticRules.length) {
        const aiStartedAt = performance.now();
        const runSingleRuleAudit = async (
          rule: TemplateRule,
          ruleLabel: string,
        ): Promise<string | null> => {
          setAuditStage(`${ruleLabel} DeepSeek：${rule.name}`);
          await yieldForPaint();
          try {
            const controller = new AbortController();
            const evaluation = ruleEvaluationById.get(rule.id);
            const location = ruleLocationById.get(rule.id);
            const semanticInstruction = rule.assertions
              .filter((assertion) => assertion.kind === "semantic")
              .map((assertion) =>
                assertion.kind === "semantic" ? assertion.instruction : "",
              )
              .filter(Boolean)
              .join("；");
            const targetText =
              rule.selector.scopeKind === "document"
                ? extracted.text
                : location?.anchor?.text ||
                  evaluation?.matchedText ||
                  "未定位到规则目标区域";
            const auditRule = {
              ruleId: rule.id,
              name: rule.name,
              description: rule.description,
              instruction: semanticInstruction,
              targetText,
            };
            for await (const event of streamAiTemplateRuleAudit(
              {
                title: targetStudio.template.name,
                documentText:
                  rule.selector.scopeKind === "document"
                    ? ""
                    : extracted.text,
                rules: [auditRule],
              },
              controller.signal,
            )) {
              if (event.type === "meta") {
                const nextModel = `${event.provider} / ${event.model}`;
                if (aiModel !== nextModel) {
                  aiModel = nextModel;
                  setRuleCheckReport((current) =>
                    current ? { ...current, aiModel } : current,
                  );
                  appendActivity(`AI 模型已连接：${aiModel}`, "info");
                }
              } else if (event.type === "progress") {
                setAuditStage(`AI ${ruleLabel}：${event.message}`);
                appendActivity(
                  `${ruleLabel}「${rule.name}」：${event.message}`,
                  "info",
                );
              } else if (event.type === "rule_example_evaluation") {
                const aiEvaluation = {
                  verdict: event.evaluation.verdict,
                  issue: event.evaluation.issue,
                  evidence: event.evaluation.evidence,
                  matchedText: event.evaluation.matchedText,
                  confidence: event.evaluation.confidence,
                };
                aiResults.set(rule.id, aiEvaluation);
                applyAiResult(rule, aiEvaluation);
              } else if (event.type === "error") {
                throw new Error(event.message);
              }
            }
            return aiResults.has(rule.id)
              ? null
              : "模型没有提交经过校验的结构化判定";
          } catch (error) {
            return toErrorMessage(error);
          }
        };
        try {
          for (
            let ruleIndex = 0;
            ruleIndex < semanticRules.length;
            ruleIndex += 1
          ) {
            const rule = semanticRules[ruleIndex];
            const ruleLabel = `第 ${ruleIndex + 1}/${semanticRules.length} 条`;
            appendActivity(
              `${ruleLabel}开始：${rule.name}`,
              "info",
            );
            const firstError = await runSingleRuleAudit(rule, ruleLabel);
            if (firstError) {
              aiError = firstError;
              appendActivity(
                `${ruleLabel}「${rule.name}」首次失败：${firstError}，自动重试一次。`,
                "error",
              );
              const retryError = await runSingleRuleAudit(
                rule,
                `${ruleLabel}重试`,
              );
              if (retryError) {
                aiError = retryError;
                appendActivity(
                  `${ruleLabel}「${rule.name}」重试失败：${retryError}`,
                  "error",
                );
              }
            }
          }
        } finally {
          aiDurationMs = performance.now() - aiStartedAt;
        }
      }

      const results = baseResults.map((result) => {
        if (result.evaluationMode !== "semantic") return result;
        const ai = aiResults.get(result.rule.id);
        if (!ai) {
          return {
            ...result,
            status: "uncertain" as const,
            evidence: aiError
              ? `AI 语义审核未完成：${aiError}`
              : "AI 未返回该规则的独立判定",
            confidence: 0,
          };
        }
        return {
          ...result,
          status:
            ai.verdict === "pass"
              ? ("pass" as const)
              : ai.verdict === "hit"
                ? ("fail" as const)
                : ("uncertain" as const),
          evidence: ai.issue || ai.evidence,
          matchedText: ai.matchedText,
          confidence: ai.confidence,
        };
      });

      if (semanticRules.length) {
        const returnedCount = semanticRules.filter((rule) =>
          aiResults.has(rule.id),
        ).length;
        appendActivity(
          `AI 语义审核结束：成功返回 ${returnedCount}/${semanticRules.length} 条，用时 ${Math.round(
            aiDurationMs,
          )} ms。`,
          returnedCount === semanticRules.length ? "success" : "error",
        );
      }
      setAuditStage("正在生成混合审核报告");
      await yieldForPaint();
      setRuleCheckReport({
        templateName: targetStudio.template.name,
        templateSha256,
        checkedAt: Date.now(),
        durationMs: Math.round(performance.now() - auditStartedAt),
        deterministicDurationMs: Math.round(deterministicDurationMs),
        aiDurationMs: Math.round(aiDurationMs),
        deterministicRuleCount: packRules.length - semanticRules.length,
        semanticRuleCount: semanticRules.length,
        aiModel: aiModel || undefined,
        enabledRuleCount: packRules.filter((rule) => rule.enabled).length,
        auditInProgress: false,
        activity,
        ruleSet: targetStudio.ruleSet,
        results,
      });
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
      setAuditStage(null);
    }
  };

  const openRuleDetail = (rule: TemplateRule) => {
    if (!templateById.has(rule.templateId) || !ruleSetById.has(rule.ruleSetId)) {
      setMessage("规则所属模板或规则集已不存在");
      return;
    }
    setRuleDetail(rule);
  };

  const openRuleRegression = (rule: TemplateRule) => {
    const template = templateById.get(rule.templateId);
    if (!template) {
      setMessage("模板不存在，无法运行回归");
      return;
    }
    setRuleDetail(null);
    void openRuleStudio(template).then(() => setRegressionRule(rule));
  };

  const openRuleReanchor = (rule: TemplateRule) => {
    const template = templateById.get(rule.templateId);
    if (!template) {
      setMessage("模板不存在，无法重新定位");
      return;
    }
    setRuleDetail(null);
    void openRuleStudio(template).then(() => setReanchorRule(rule));
  };

  const bulkDisableRules = async (ruleIds: string[]) => {
    setBusy("bulk-disable");
    try {
      const count = await bulkDisableTemplateRules(ruleIds);
      setMessage(`已批量停用 ${count} 条规则`);
      setRuleDetail(null);
      await reload();
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const bulkDeleteRules = async (ruleIds: string[]) => {
    if (
      !window.confirm(
        `将删除 ${ruleIds.length} 条规则，并级联清理它们的示例、测试记录和版本快照。该操作不可撤销，是否继续？`,
      )
    ) {
      return;
    }
    setBusy("bulk-delete");
    try {
      for (const ruleId of ruleIds) {
        await removeTemplateRule(ruleId);
      }
      setRuleDetail(null);
      setMessage(`已删除 ${ruleIds.length} 条规则及相关测试数据`);
      await reload();
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const deleteTemplate = async (template: WorkspaceTemplateRecord) => {
    if (
      !window.confirm(
        `移除模板“${templateDisplayName(template)}”会同时清理其规则集、规则、示例和测试记录。已创建文件不会删除，但会失去模板来源关联。确定继续？`,
      )
    ) {
      return;
    }
    await removeWorkspaceTemplate(template.id);
    if (studio?.template.id === template.id) setStudio(null);
    await reload();
    setMessage("模板及其规则数据已移除");
  };

  const ensureBuiltinTemplateRecord = async (builtin: Template) => {
    const existing = templates.find(
      (template) => template.sourceRef === builtin.filename,
    );
    if (existing) return existing;
    const response = await fetch(
      `/files/${encodeURIComponent(builtin.filename)}`,
    );
    if (!response.ok) throw new Error("读取内置模板失败");
    const blob = await response.blob();
    const contentSha256 = await hashWorkspaceBlob(blob);
    const handle = await createWorkspaceFileHandle(
      builtin.filename,
      blob,
      templates.map((template) => template.name),
      "templates",
    );
    const record = await addWorkspaceTemplate(handle, {
      id: `builtin:${builtin.filename}`,
      name: `${builtin.name}.${builtin.type}`,
      sourceType: "builtin",
      sourceRef: builtin.filename,
      contentSha256,
    });
    setTemplates((current) => {
      const exists = current.some((template) => template.id === record.id);
      return exists
        ? current.map((template) =>
            template.id === record.id ? record : template,
          )
        : [record, ...current];
    });
    return record;
  };

  const openBuiltinTemplate = async (filename: string) => {
    const builtin = builtinTemplateByRef.get(filename);
    if (!builtin) {
      setMessage("内置模板不存在");
      return;
    }
    setBusy(`builtin-open-${filename}`);
    try {
      const record = await ensureBuiltinTemplateRecord(builtin);
      await openRuleStudio(record);
      await reload();
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const openWorkspaceFile = async (record: WorkspaceFileRecord) => {
    setBusy(record.id);
    try {
      if (!(await ensureFilePermission(record.handle))) {
        throw new Error("没有获得文件读写权限");
      }
      const file = await record.handle.getFile();
      void captureWorkspaceVersion(record.id, file, "opened").catch(
        () => undefined,
      );
      await server.open(file, {
        fileType: record.type,
        fileName: record.name,
      });
      let ruleSetId = record.ruleSetId;
      if (record.type === "docx" && record.templateId) {
        let template = await getWorkspaceTemplate(record.templateId);
        if (!template && record.templateId.startsWith("builtin:")) {
          const filename = record.templateId.slice("builtin:".length);
          const builtin = builtinTemplateByRef.get(filename);
          if (builtin) template = await ensureBuiltinTemplateRecord(builtin);
        }
        if (template) {
          const ruleStudio = await ensureTemplateRuleSet(template);
          ruleSetId = ruleStudio.ruleSet.id;
          if (record.ruleSetId !== ruleSetId) {
            await updateWorkspaceFileRuleBinding(record.id, ruleSetId);
          }
          try {
            const templateFile = await template.handle.getFile();
            const fingerprint = await hashWorkspaceBlob(templateFile);
            const needsAnchorCheck = Boolean(
              ruleStudio.ruleSet.templateFingerprint &&
                ruleStudio.ruleSet.templateFingerprint !== fingerprint,
            );
            let extractedText = "";
            if (needsAnchorCheck) {
              try {
                extractedText = (await extractDocxText(templateFile)).text;
              } catch {
                extractedText = "";
              }
            }
            await revalidateTemplateRuleSetForText(
              template,
              fingerprint,
              extractedText,
            );
          } catch {
            // Opening the file remains available if template fingerprinting is blocked.
          }
        }
      }
      setActiveTemplateRuleSetId(
        record.type === "docx" ? ruleSetId : undefined,
      );
      server.setSaveHandler(createWorkspaceSaveHandler(record));
      await touchWorkspaceFile(record.id);
      router.push(`/editor?fileId=${encodeURIComponent(record.id)}`);
    } catch (error) {
      setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const createBlank = async (type: WorkspaceFileType) => {
    setBusy(`new-${type}`);
    try {
      const record = await createWorkspaceBlankDocument(type);
      setActiveTemplateRuleSetId(undefined);
      await server.openNew(type, record.name);
      server.setSaveHandler(createWorkspaceSaveHandler(record));
      await reload();
      setMessage("已在浏览器工作区创建新文档");
      router.push(`/editor?fileId=${encodeURIComponent(record.id)}`);
    } catch (error) {
      if (!isAbortError(error)) setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const importFile = () => {
    importInputRef.current?.click();
  };

  const importSelectedFile = async (file: File) => {
    setBusy("import");
    try {
      const handle = await createWorkspaceFileHandle(
        file.name,
        file,
        files.map((item) => item.name),
      );
      const record = await addWorkspaceFile(handle);
      await reload();
      setMessage(`已导入 ${file.name} 到浏览器工作区`);
      await openWorkspaceFile(record);
    } catch (error) {
      if (!isAbortError(error)) setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const createFromBuiltIn = async (template: Template) => {
    setBusy(`builtin-${template.filename}`);
    try {
      const templateRecord = await ensureBuiltinTemplateRecord(template);
      await createFromTemplate(templateRecord);
    } catch (error) {
      if (!isAbortError(error)) setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const uploadTemplate = () => {
    templateInputRef.current?.click();
  };

  const uploadSelectedTemplate = async (file: File) => {
    setBusy("upload-template");
    try {
      const handle = await createWorkspaceFileHandle(
        file.name,
        file,
        templates.map((template) => template.name),
        "templates",
      );
      await addWorkspaceTemplate(handle, {
        sourceType: "custom",
        contentSha256: await hashWorkspaceBlob(file),
      });
      await reload();
      setMessage("模板已加入，并创建独立规则集");
    } catch (error) {
      if (!isAbortError(error)) setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const createFromTemplate = async (template: WorkspaceTemplateRecord) => {
    setBusy(`template-${template.id}`);
    try {
      if (!(await ensureFilePermission(template.handle, "read"))) {
        throw new Error("没有获得模板读取权限");
      }
      const source = await template.handle.getFile();
      const handle = await createWorkspaceFileHandle(
        template.name
          .replace(/\.(docx|xlsx|pptx)$/i, "") +
          "." +
          template.type,
        source,
        files.map((file) => file.name),
      );
      const ruleStudio = await ensureTemplateRuleSet(template);
      const record = await addWorkspaceFile(handle, {
        templateId: template.id,
        ruleSetId: ruleStudio.ruleSet.id,
      });
      setActiveTemplateRuleSetId(record.ruleSetId);
      await reload();
      setMessage(`已根据模板 ${template.name} 创建文档`);
      await openWorkspaceFile(record);
    } catch (error) {
      if (!isAbortError(error)) setMessage(toErrorMessage(error));
    } finally {
      setBusy(null);
    }
  };

  const fileTemplateName = (record: WorkspaceFileRecord) => {
    if (!record.templateId) return "无模板";
    const template = templateById.get(record.templateId);
    if (template) return templateDisplayName(template);
    if (record.templateId.startsWith("builtin:")) {
      const filename = record.templateId.slice("builtin:".length);
      return builtinTemplateByRef.get(filename)?.name || filename;
    }
    return "模板已移除";
  };

  const fileRuleState = (record: WorkspaceFileRecord) => {
    const ruleSet = record.ruleSetId
      ? ruleSetById.get(record.ruleSetId)
      : record.templateId
        ? ruleSetByTemplateId.get(record.templateId)
        : undefined;
    const rules = ruleSet ? rulesByRuleSetId.get(ruleSet.id) || [] : [];
    const enabledCount = rules.filter((rule) => rule.enabled).length;
    const retestCount = rules.filter((rule) =>
      ["stale", "failed"].includes(rule.verification.status),
    ).length;
    return {
      ruleSet,
      rules,
      enabledCount,
      retestCount,
      state: !ruleSet
        ? "unbound"
        : ruleSet.status === "stale" || retestCount > 0
          ? "stale"
          : rules.length
            ? "active"
            : "empty",
    };
  };

  const filteredFiles = files.filter((record) => {
    const query = fileQuery.trim().toLocaleLowerCase();
    if (query && !record.name.toLocaleLowerCase().includes(query)) return false;
    if (fileTypeFilter !== "all" && record.type !== fileTypeFilter) return false;
    if (
      fileTemplateFilter !== "all" &&
      (fileTemplateFilter === "none"
        ? Boolean(record.templateId)
        : record.templateId !== fileTemplateFilter)
    ) {
      return false;
    }
    if (fileRuleStatusFilter !== "all") {
      const state = fileRuleState(record).state;
      if (state !== fileRuleStatusFilter) return false;
    }
    return true;
  });
  const filePageCount = Math.max(
    1,
    Math.ceil(filteredFiles.length / filePageSize),
  );
  const fileCurrentPage = Math.min(filePage, filePageCount);
  const visibleFiles = filteredFiles.slice(
    (fileCurrentPage - 1) * filePageSize,
    fileCurrentPage * filePageSize,
  );

  type TemplateCard =
    | {
        key: string;
        kind: "builtin";
        builtin: Template;
        record?: WorkspaceTemplateRecord;
      }
    | {
        key: string;
        kind: "custom";
        record: WorkspaceTemplateRecord;
      };
  const templateCards: TemplateCard[] = [
    ...builtInTemplates.map((builtin) => ({
      key: `builtin:${builtin.filename}`,
      kind: "builtin" as const,
      builtin,
      record: templates.find(
        (template) => template.sourceRef === builtin.filename,
      ),
    })),
    ...templates
      .filter((template) => template.sourceType !== "builtin")
      .map((record) => ({
        key: record.id,
        kind: "custom" as const,
        record,
      })),
  ];
  const filteredTemplateCards = templateCards.filter((card) => {
    const record = card.record;
    const name =
      card.kind === "builtin" ? card.builtin.name : templateDisplayName(record!);
    const type =
      card.kind === "builtin" ? card.builtin.type : record!.type;
    const source = card.kind === "builtin" ? "builtin" : "custom";
    const ruleSet = record ? ruleSetByTemplateId.get(record.id) : undefined;
    const rules = record ? getRulesForTemplate(record.id) : [];
    const staleCount = rules.filter((rule) =>
      ["stale", "failed"].includes(rule.verification.status),
    ).length;
    if (
      templateQuery.trim() &&
      !name.toLocaleLowerCase().includes(
        templateQuery.trim().toLocaleLowerCase(),
      )
    ) {
      return false;
    }
    if (templateSourceFilter !== "all" && source !== templateSourceFilter) {
      return false;
    }
    if (templateTypeFilter !== "all" && type !== templateTypeFilter) {
      return false;
    }
    if (templateRuleStatusFilter !== "all") {
      if (templateRuleStatusFilter === "unbound" && ruleSet) return false;
      if (templateRuleStatusFilter === "active" && ruleSet?.status !== "active") {
        return false;
      }
      if (templateRuleStatusFilter === "stale" && !staleCount) return false;
      if (
        templateRuleStatusFilter === "passed" &&
        !rules.some((rule) => rule.verification.status === "passed")
      ) {
        return false;
      }
    }
    return true;
  });
  const templatePageCount = Math.max(
    1,
    Math.ceil(filteredTemplateCards.length / templatePageSize),
  );
  const templateCurrentPage = Math.min(templatePage, templatePageCount);
  const visibleTemplateCards = filteredTemplateCards.slice(
    (templateCurrentPage - 1) * templatePageSize,
    templateCurrentPage * templatePageSize,
  );
  const detailRuleTemplate = ruleDetail
    ? templateById.get(ruleDetail.templateId)
    : undefined;
  const detailRuleSet = ruleDetail
    ? ruleSetById.get(ruleDetail.ruleSetId)
    : undefined;

  return (
    <div className="space-y-6 animate-in fade-in slide-in-from-bottom-4 duration-500">
      <input
        ref={importInputRef}
        type="file"
        accept=".docx,.xlsx,.pptx,.pdf"
        className="hidden"
        data-testid="workspace-import-input"
        onChange={(event) => {
          const file = event.target.files?.[0];
          event.target.value = "";
          if (file) void importSelectedFile(file);
        }}
      />
      <input
        ref={templateInputRef}
        type="file"
        accept=".docx,.xlsx,.pptx"
        className="hidden"
        data-testid="workspace-template-input"
        onChange={(event) => {
          const file = event.target.files?.[0];
          event.target.value = "";
          if (file) void uploadSelectedTemplate(file);
        }}
      />
      <header className="flex flex-col gap-3 md:flex-row md:items-end md:justify-between">
        <div>
          <h1 className="text-2xl font-bold tracking-tight">Workspace 工作区</h1>
          <p className="mt-1 text-sm text-text-secondary">
            文件、模板和规则使用同一套 RuleSet 数据与测试凭证。
          </p>
        </div>
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            onClick={() => void importFile()}
            className="inline-flex h-9 items-center gap-2 rounded-lg border border-border bg-card px-3 text-sm font-medium hover:bg-sidebar-hover"
          >
            <Upload className="size-4" />
            导入文件
          </button>
          {fileTypeOptions.map((item) => (
            <button
              key={item.type}
              type="button"
              onClick={() => void createBlank(item.type)}
              className="inline-flex h-9 items-center gap-2 rounded-lg bg-primary px-3 text-sm font-medium text-primary-foreground hover:bg-primary/90"
            >
              {busy === `new-${item.type}` ? (
                <Loader2 className="size-4 animate-spin" />
              ) : (
                <Plus className="size-4" />
              )}
              {item.label}
            </button>
          ))}
        </div>
      </header>

      {message && (
        <div className="flex items-center justify-between rounded-xl border border-sky-200 bg-sky-50 px-4 py-3 text-sm text-sky-800">
          <span>{message}</span>
          <button
            type="button"
            onClick={() => setMessage(null)}
            className="text-xs font-medium hover:underline"
          >
            关闭
          </button>
        </div>
      )}

      {auditStage && busy && (
        <div className="fixed bottom-5 right-5 z-[150] flex max-w-sm items-start gap-3 rounded-2xl border border-emerald-200 bg-white px-4 py-3 shadow-[0_16px_50px_rgba(15,23,42,0.18)]">
          <span className="mt-0.5 grid size-8 shrink-0 place-items-center rounded-xl bg-emerald-50 text-emerald-700">
            <Loader2 className="size-4 animate-spin" />
          </span>
          <span>
            <span className="block text-xs font-semibold text-slate-900">
              {auditStage}
            </span>
            <span className="mt-0.5 block text-[10px] text-slate-500">
              {auditStage.includes("AI") ||
              auditStage.includes("DeepSeek") ||
              auditStage.includes("模型")
                ? "正在等待真实模型返回结构化判定与证据"
                : "浏览器本地执行，不是预设结果或假进度"}
            </span>
          </span>
        </div>
      )}

      <div className="flex gap-1 rounded-xl border border-border bg-muted/40 p-1">
        {[
          { id: "files" as const, label: "我的文件", icon: FolderOpen },
          {
            id: "templates" as const,
            label: "模板与规则",
            icon: LayoutTemplate,
          },
          { id: "rules" as const, label: "规则中心", icon: ShieldCheck },
        ].map((item) => (
          <button
            key={item.id}
            type="button"
            onClick={() => setTab(item.id)}
            className={cn(
              "flex h-9 flex-1 items-center justify-center gap-2 rounded-lg text-sm font-medium transition",
              tab === item.id
                ? "bg-card text-foreground shadow-sm"
                : "text-text-secondary hover:text-foreground",
            )}
          >
            <item.icon className="size-4" />
            {item.label}
          </button>
        ))}
      </div>

      {loading ? (
        <div className="flex min-h-52 items-center justify-center rounded-2xl border border-border bg-card">
          <Loader2 className="size-6 animate-spin text-primary" />
        </div>
      ) : (
        <>
          {tab === "files" && (
            <section className="space-y-4">
              <div className="flex flex-wrap items-end justify-between gap-3">
                <div>
                  <h2 className="text-lg font-semibold">我的文件</h2>
                  <p className="mt-1 text-xs text-text-secondary">
                    显示来源模板、绑定规则集和重测风险。
                  </p>
                </div>
                <span className="text-xs text-text-secondary">
                  {filteredFiles.length} / {files.length} 个文件
                </span>
              </div>
              <div className="grid gap-2 rounded-2xl border border-border bg-card p-3 sm:grid-cols-2 xl:grid-cols-[minmax(240px,1fr)_130px_180px_150px_auto_auto]">
                <label className="relative">
                  <Search className="absolute left-3 top-1/2 size-4 -translate-y-1/2 text-text-secondary" />
                  <input
                    value={fileQuery}
                    onChange={(event) => {
                      setFileQuery(event.target.value);
                      setFilePage(1);
                    }}
                    placeholder="搜索文件名"
                    className="h-9 w-full rounded-lg border border-border bg-background pl-9 pr-3 text-xs outline-none focus:border-primary"
                  />
                </label>
                <select
                  value={fileTypeFilter}
                  onChange={(event) => {
                    setFileTypeFilter(event.target.value);
                    setFilePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="文件类型筛选"
                >
                  <option value="all">全部类型</option>
                  <option value="docx">Word</option>
                  <option value="xlsx">Excel</option>
                  <option value="pptx">PowerPoint</option>
                  <option value="pdf">PDF</option>
                </select>
                <select
                  value={fileTemplateFilter}
                  onChange={(event) => {
                    setFileTemplateFilter(event.target.value);
                    setFilePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="来源模板筛选"
                >
                  <option value="all">全部来源模板</option>
                  <option value="none">无模板</option>
                  <optgroup label="内置模板">
                    {builtInTemplates.map((template) => (
                      <option
                        key={template.filename}
                        value={`builtin:${template.filename}`}
                      >
                        {template.name}
                      </option>
                    ))}
                  </optgroup>
                  <optgroup label="我的模板">
                    {templates
                      .filter((template) => template.sourceType !== "builtin")
                      .map((template) => (
                        <option key={template.id} value={template.id}>
                          {templateDisplayName(template)}
                        </option>
                      ))}
                  </optgroup>
                </select>
                <select
                  value={fileRuleStatusFilter}
                  onChange={(event) => {
                    setFileRuleStatusFilter(event.target.value);
                    setFilePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="规则状态筛选"
                >
                  <option value="all">全部规则状态</option>
                  <option value="active">可直接检查</option>
                  <option value="stale">需要重测</option>
                  <option value="unbound">未绑定规则集</option>
                  <option value="empty">规则集为空</option>
                </select>
                <select
                  value={filePageSize}
                  onChange={(event) => {
                    setFilePageSize(Number(event.target.value));
                    setFilePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="文件每页数量"
                >
                  <option value={24}>每页 24</option>
                  <option value={48}>每页 48</option>
                </select>
                <button
                  type="button"
                  onClick={() => {
                    setFileQuery("");
                    setFileTypeFilter("all");
                    setFileTemplateFilter("all");
                    setFileRuleStatusFilter("all");
                    setFilePage(1);
                  }}
                  className="h-9 rounded-lg border border-border px-3 text-xs hover:bg-sidebar-hover"
                >
                  重置
                </button>
              </div>
              {visibleFiles.length ? (
                <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-3">
                  {visibleFiles.map((file) => {
                    const ruleState = fileRuleState(file);
                    return (
                      <article
                        key={file.id}
                        className="group rounded-2xl border border-border bg-card p-4 transition hover:-translate-y-0.5 hover:border-primary/30 hover:shadow-lg"
                      >
                        <div className="flex items-start gap-3">
                          <span
                            className={cn(
                              "grid size-10 shrink-0 place-items-center rounded-xl border",
                              typeColor(file.type),
                            )}
                          >
                            <FileText className="size-5" />
                          </span>
                          <div className="min-w-0 flex-1">
                            <h3 className="truncate text-sm font-semibold">
                              {file.name}
                            </h3>
                            <p className="mt-1 text-[11px] uppercase text-text-secondary">
                              {file.type} · {formatDate(file.updatedAt)}
                            </p>
                          </div>
                        </div>
                        <div className="mt-3 space-y-1 rounded-xl bg-muted/60 px-3 py-2 text-[10px] leading-5 text-text-secondary">
                          <p className="truncate">
                            来源模板：{fileTemplateName(file)}
                          </p>
                          <p>
                            规则集：{" "}
                            {ruleState.ruleSet
                              ? `v${ruleState.ruleSet.version} · ${templateRuleSetStatusLabel(ruleState.ruleSet.status)}`
                              : "未绑定"}
                            {ruleState.ruleSet
                              ? ` · 启用 ${ruleState.enabledCount}/${ruleState.rules.length}`
                              : ""}
                          </p>
                          {ruleState.retestCount > 0 && (
                            <p className="font-medium text-amber-700">
                              有 {ruleState.retestCount} 条规则需要重新验证
                            </p>
                          )}
                        </div>
                        <div className="mt-4 flex items-center gap-2">
                          <button
                            type="button"
                            onClick={() => void openWorkspaceFile(file)}
                            className="inline-flex h-8 flex-1 items-center justify-center gap-1.5 rounded-lg bg-primary text-xs font-medium text-primary-foreground"
                          >
                            {busy === file.id ? (
                              <Loader2 className="size-3.5 animate-spin" />
                            ) : (
                              <FilePlus2 className="size-3.5" />
                            )}
                            打开
                          </button>
                          <button
                            type="button"
                            onClick={async () => {
                              await removeWorkspaceFile(file.id);
                              await reload();
                            }}
                            className="grid size-8 place-items-center rounded-lg text-text-secondary hover:bg-rose-50 hover:text-rose-600"
                            aria-label={`移除 ${file.name}`}
                          >
                            <Trash2 className="size-3.5" />
                          </button>
                        </div>
                      </article>
                    );
                  })}
                </div>
              ) : (
                <EmptyState
                  icon={FolderOpen}
                  title={files.length ? "没有符合条件的文件" : "还没有文件"}
                  detail={
                    files.length
                      ? "调整文件名、类型、模板或规则状态筛选。"
                      : "新建空白文档、导入现有文件，或从模板创建。"
                  }
                />
              )}
              <Pagination
                page={fileCurrentPage}
                pageCount={filePageCount}
                total={filteredFiles.length}
                pageSize={filePageSize}
                onPageChange={setFilePage}
              />
            </section>
          )}

          {tab === "templates" && (
            <section className="space-y-5">
              <div className="flex flex-wrap items-end justify-between gap-3">
                <div>
                  <h2 className="text-lg font-semibold">模板与规则</h2>
                  <p className="mt-1 text-xs text-text-secondary">
                    内置和自定义模板统一展示规则集、启用数、待重测数和关联文件。
                  </p>
                </div>
                <button
                  type="button"
                  onClick={() => void uploadTemplate()}
                  className="inline-flex h-9 items-center gap-2 rounded-lg border border-border bg-card px-3 text-sm font-medium hover:bg-sidebar-hover"
                >
                  {busy === "upload-template" ? (
                    <Loader2 className="size-4 animate-spin" />
                  ) : (
                    <Upload className="size-4" />
                  )}
                  上传模板
                </button>
              </div>
              <div className="grid gap-2 rounded-2xl border border-border bg-card p-3 sm:grid-cols-2 xl:grid-cols-[minmax(220px,1fr)_140px_130px_160px_auto_auto]">
                <label className="relative">
                  <Search className="absolute left-3 top-1/2 size-4 -translate-y-1/2 text-text-secondary" />
                  <input
                    value={templateQuery}
                    onChange={(event) => {
                      setTemplateQuery(event.target.value);
                      setTemplatePage(1);
                    }}
                    placeholder="搜索模板名称"
                    className="h-9 w-full rounded-lg border border-border bg-background pl-9 pr-3 text-xs outline-none focus:border-primary"
                  />
                </label>
                <select
                  value={templateSourceFilter}
                  onChange={(event) => {
                    setTemplateSourceFilter(event.target.value);
                    setTemplatePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="模板来源筛选"
                >
                  <option value="all">全部来源</option>
                  <option value="builtin">内置模板</option>
                  <option value="custom">我的模板</option>
                </select>
                <select
                  value={templateTypeFilter}
                  onChange={(event) => {
                    setTemplateTypeFilter(event.target.value);
                    setTemplatePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="模板文件类型筛选"
                >
                  <option value="all">全部类型</option>
                  <option value="docx">DOCX</option>
                  <option value="xlsx">XLSX</option>
                  <option value="pptx">PPTX</option>
                </select>
                <select
                  value={templateRuleStatusFilter}
                  onChange={(event) => {
                    setTemplateRuleStatusFilter(event.target.value);
                    setTemplatePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="模板规则状态筛选"
                >
                  <option value="all">全部规则状态</option>
                  <option value="active">规则集生效</option>
                  <option value="passed">含验证通过规则</option>
                  <option value="stale">需要重测</option>
                  <option value="unbound">尚未建立规则集</option>
                </select>
                <select
                  value={templatePageSize}
                  onChange={(event) => {
                    setTemplatePageSize(Number(event.target.value));
                    setTemplatePage(1);
                  }}
                  className={filterSelectClass}
                  aria-label="模板每页数量"
                >
                  <option value={12}>每页 12</option>
                  <option value={24}>每页 24</option>
                </select>
                <button
                  type="button"
                  onClick={() => {
                    setTemplateQuery("");
                    setTemplateSourceFilter("all");
                    setTemplateTypeFilter("all");
                    setTemplateRuleStatusFilter("all");
                    setTemplatePage(1);
                  }}
                  className="h-9 rounded-lg border border-border px-3 text-xs hover:bg-sidebar-hover"
                >
                  重置
                </button>
              </div>
              {visibleTemplateCards.length ? (
                <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-3">
                  {visibleTemplateCards.map((card) => {
                    const record = card.record;
                    const ruleSet = record
                      ? ruleSetByTemplateId.get(record.id)
                      : undefined;
                    const cardRules = record
                      ? getRulesForTemplate(record.id)
                      : [];
                    const enabledCount = cardRules.filter(
                      (rule) => rule.enabled,
                    ).length;
                    const staleCount = cardRules.filter((rule) =>
                      ["stale", "failed"].includes(
                        rule.verification.status,
                      ),
                    ).length;
                    const fileCount = record
                      ? files.filter((file) => file.templateId === record.id)
                          .length
                      : 0;
                    const name =
                      card.kind === "builtin"
                        ? card.builtin.name
                        : templateDisplayName(card.record);
                    const type =
                      card.kind === "builtin" ? card.builtin.type : record!.type;
                    return (
                      <article
                        key={card.key}
                        className="overflow-hidden rounded-2xl border border-border bg-card"
                      >
                        {card.kind === "builtin" && (
                          <div className="relative aspect-[16/7] bg-muted">
                            <Image
                              src={`/files/${encodeURIComponent(card.builtin.preview)}`}
                              alt={name}
                              fill
                              className="object-cover"
                              sizes="(max-width: 768px) 100vw, 33vw"
                            />
                          </div>
                        )}
                        <div className="p-4">
                          <div className="flex items-center gap-3">
                            {card.kind !== "builtin" && (
                              <span className="grid size-10 place-items-center rounded-xl bg-sky-50 text-sky-700">
                                <LayoutTemplate className="size-5" />
                              </span>
                            )}
                            <div className="min-w-0 flex-1">
                              <h3 className="truncate text-sm font-semibold">
                                {name}
                              </h3>
                              <p className="mt-1 text-[11px] uppercase text-text-secondary">
                                {type} ·{" "}
                                {card.kind === "builtin" ? "内置模板" : "我的模板"}
                                {" · "}
                                {ruleSet
                                  ? templateRuleSetStatusLabel(ruleSet.status)
                                  : "未建立规则集"}
                              </p>
                            </div>
                          </div>
                          <div className="mt-3 rounded-xl bg-muted/60 px-3 py-2 text-[11px] leading-5 text-text-secondary">
                            <p className="font-medium text-foreground">
                              规则 {cardRules.length} · 启用 {enabledCount} · 待重测{" "}
                              {staleCount}
                            </p>
                            <p>
                              {fileCount} 个文件
                              {ruleSet ? ` · 规则集 v${ruleSet.version}` : ""}
                            </p>
                          </div>
                          <div className="mt-3 flex gap-2">
                            <button
                              type="button"
                              onClick={() => {
                                if (record) {
                                  void createFromTemplate(record);
                                } else if (card.kind === "builtin") {
                                  void createFromBuiltIn(card.builtin);
                                }
                              }}
                              className="h-8 flex-1 rounded-lg bg-primary text-xs font-medium text-primary-foreground"
                            >
                              创建文档
                            </button>
                            <button
                              type="button"
                              onClick={() => {
                                if (record) {
                                  void openRuleStudio(record);
                                } else if (card.kind === "builtin") {
                                  void openBuiltinTemplate(card.builtin.filename);
                                }
                              }}
                              className="h-8 flex-1 rounded-lg border border-border text-xs font-medium hover:bg-sidebar-hover"
                            >
                              管理规则
                            </button>
                            {card.kind === "custom" && (
                              <button
                                type="button"
                                onClick={() => void deleteTemplate(card.record)}
                                className="grid size-8 place-items-center rounded-lg text-text-secondary hover:bg-rose-50 hover:text-rose-600"
                                aria-label={`移除模板 ${name}`}
                              >
                                <Trash2 className="size-3.5" />
                              </button>
                            )}
                          </div>
                        </div>
                      </article>
                    );
                  })}
                </div>
              ) : (
                <EmptyState
                  icon={LayoutTemplate}
                  title="没有符合条件的模板"
                  detail="调整名称、来源、类型或规则状态筛选。"
                />
              )}
              <Pagination
                page={templateCurrentPage}
                pageCount={templatePageCount}
                total={filteredTemplateCards.length}
                pageSize={templatePageSize}
                onPageChange={setTemplatePage}
              />
            </section>
          )}

          {tab === "rules" && (
            <RuleCenter
              builtInTemplates={builtInTemplates}
              templates={templates}
              ruleSets={ruleSets}
              rules={templateRules}
              busy={busy}
              onOpenBuiltinTemplate={openBuiltinTemplate}
              onOpenTemplate={openRuleStudio}
              onOpenRule={openRuleDetail}
              onToggleRule={toggleTemplateRule}
              onBulkDisable={bulkDisableRules}
              onBulkDelete={bulkDeleteRules}
            />
          )}
        </>
      )}
      {studio && (
        <TemplateDetailDrawer
          template={studio.template}
          ruleSet={studio.ruleSet}
          rules={studio.rules}
          fileCount={
            files.filter((file) => file.templateId === studio.template.id)
              .length
          }
          busy={busy}
          auditStage={auditStage}
          onClose={() => {
            setStudio(null);
            setScanStudio(false);
            setRegressionRule(null);
            setReanchorRule(null);
          }}
          onCreateDocument={() => createFromTemplate(studio.template)}
          onStartSelection={startRuleSelection}
          onScan={() => setScanStudio(true)}
          onApplyRulePack={applyCustomerRulePack}
          onVerifyRulePack={verifyCustomerRulePack}
          onCheckTemplate={checkCustomerRuleTemplate}
          onOpenRule={openRuleDetail}
          onRegression={setRegressionRule}
          onReanchor={setReanchorRule}
          onToggle={toggleTemplateRule}
          onDelete={deleteTemplateRule}
        />
      )}
      {ruleDetail && detailRuleTemplate && detailRuleSet && (
        <RuleDetailDrawer
          rule={ruleDetail}
          template={detailRuleTemplate}
          ruleSet={detailRuleSet}
          templates={templates}
          ruleSets={ruleSets}
          busy={busy}
          onClose={() => setRuleDetail(null)}
          onChanged={async () => {
            const refreshed = await ensureTemplateRuleSet(detailRuleTemplate);
            if (studio?.template.id === detailRuleTemplate.id) {
              setStudio(refreshed);
            }
            await reload();
            setRuleDetail(
              refreshed.rules.find((rule) => rule.id === ruleDetail?.id) ||
                null,
            );
          }}
          onToggle={toggleTemplateRule}
          onDelete={(rule) =>
            deleteTemplateRule(rule, { alreadyConfirmed: true })
          }
          onRegression={openRuleRegression}
          onReanchor={openRuleReanchor}
        />
      )}
      {studio && regressionRule && (
        <TemplateRuleRegression
          rule={regressionRule}
          template={studio.template}
          templateName={studio.template.name}
          onClose={() => setRegressionRule(null)}
          onVerified={refreshStudioRule}
        />
      )}
      {studio && reanchorRule && (
        <TemplateRuleReanchor
          template={studio.template}
          rule={reanchorRule}
          onClose={() => setReanchorRule(null)}
          onReanchored={async () => {
            await refreshStudioRule();
          }}
        />
      )}
      {studio && scanStudio && (
        <TemplateRuleScan
          template={studio.template}
          ruleSetId={studio.ruleSet.id}
          onClose={() => setScanStudio(false)}
          onStartSelection={() => {
            setScanStudio(false);
            void startRuleSelection();
          }}
        />
      )}
      {ruleCheckReport && (
        <RuleCheckReport
          report={ruleCheckReport}
          busy={Boolean(
            studio?.template.id &&
              busy === `audit-${studio.template.id}`,
          )}
          onClose={() => setRuleCheckReport(null)}
          onRerun={checkCustomerRuleTemplate}
        />
      )}
    </div>
  );
}

async function createWorkspaceFileHandle(
  fileName: string,
  data: Blob,
  usedNames: Iterable<string>,
  namespace: "files" | "templates" = "files",
) {
  const root = await navigator.storage.getDirectory();
  const workspaceDirectory = await root.getDirectoryHandle(
    "dms-workspace",
    { create: true },
  );
  const directory = await workspaceDirectory.getDirectoryHandle(namespace, {
    create: true,
  });
  const name = nextAvailableFileName(fileName, usedNames);
  const handle = await directory.getFileHandle(name, { create: true });
  await writeBlob(handle, data);
  return handle;
}

function yieldForPaint() {
  return new Promise<void>((resolve) => {
    window.requestAnimationFrame(() => resolve());
  });
}

function nextAvailableFileName(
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

async function writeBlob(handle: FileSystemFileHandle, data: Blob) {
  const writable = await handle.createWritable();
  await writable.write(data);
  await writable.close();
}

function typeColor(type: WorkspaceFileType) {
  if (type === "xlsx") {
    return "border-emerald-200 bg-emerald-50 text-emerald-700";
  }
  if (type === "pptx") {
    return "border-orange-200 bg-orange-50 text-orange-700";
  }
  if (type === "pdf") {
    return "border-rose-200 bg-rose-50 text-rose-700";
  }
  return "border-blue-200 bg-blue-50 text-blue-700";
}

function formatDate(timestamp: number) {
  return new Intl.DateTimeFormat("zh-CN", {
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  }).format(new Date(timestamp));
}

function EmptyState({
  icon: Icon,
  title,
  detail,
}: {
  icon: typeof FolderOpen;
  title: string;
  detail: string;
}) {
  return (
    <div className="flex min-h-52 flex-col items-center justify-center rounded-2xl border border-dashed border-border bg-card/60 p-8 text-center">
      <span className="grid size-12 place-items-center rounded-full bg-muted text-text-secondary">
        <Icon className="size-5" />
      </span>
      <h3 className="mt-3 text-sm font-semibold">{title}</h3>
      <p className="mt-1 max-w-md text-xs leading-5 text-text-secondary">
        {detail}
      </p>
    </div>
  );
}

function Pagination({
  page,
  pageCount,
  total,
  pageSize,
  onPageChange,
}: {
  page: number;
  pageCount: number;
  total: number;
  pageSize: number;
  onPageChange: (page: number) => void;
}) {
  return (
    <div className="flex flex-wrap items-center justify-end gap-2 text-xs text-text-secondary">
      <span>
        共 {total} 条 · 第 {page} / {pageCount} 页 · 每页 {pageSize} 条
      </span>
      <button
        type="button"
        disabled={page <= 1}
        onClick={() => onPageChange(Math.max(1, page - 1))}
        className="grid size-8 place-items-center rounded-lg border border-border bg-card disabled:opacity-40"
        aria-label="上一页"
      >
        <ChevronLeft className="size-4" />
      </button>
      <button
        type="button"
        disabled={page >= pageCount}
        onClick={() => onPageChange(Math.min(pageCount, page + 1))}
        className="grid size-8 place-items-center rounded-lg border border-border bg-card disabled:opacity-40"
        aria-label="下一页"
      >
        <ChevronRight className="size-4" />
      </button>
    </div>
  );
}

function toErrorMessage(error: unknown) {
  return error instanceof Error ? error.message : String(error);
}

function isAbortError(error: unknown) {
  return error instanceof DOMException && error.name === "AbortError";
}

const filterSelectClass =
  "h-9 w-full rounded-lg border border-border bg-background px-2 text-xs outline-none focus:border-primary";
