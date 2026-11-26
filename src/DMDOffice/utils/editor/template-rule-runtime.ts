import { evaluateTemplateRuleExampleDeterministicEvidence } from "@/utils/editor/template-rule-evaluator";
import type { WriterBlock } from "@/utils/editor/ai-writer";
import { locateTemplateRuleExampleStructure } from "@/utils/editor/template-rule-structure";
import {
  readWordDocumentContext,
  readWordTemplateRuleStructure,
} from "@/utils/editor/word-document";
import type { TemplateRule } from "@/utils/workspace-store";

export interface TemplateRuleRuntimeResult {
  ruleId: string;
  name: string;
  severity: TemplateRule["severity"];
  verdict: "pass" | "hit" | "uncertain";
  issue: string;
  evidence: string;
  matchedText: string;
  targetLabel: string;
}

export function evaluateActiveWordTemplateRules(
  rules: TemplateRule[],
): TemplateRuleRuntimeResult[] {
  const context = readWordDocumentContext();
  const structure = readWordTemplateRuleStructure();
  if (!context || !structure) {
    return rules.map((rule) => ({
      ruleId: rule.id,
      name: rule.name,
      severity: rule.severity,
      verdict: "uncertain",
      issue: "当前文档尚未返回可执行结构",
      evidence: "无法读取 Word 段落、表格、控件或节结构",
      matchedText: "",
      targetLabel: "当前文档",
    }));
  }

  return rules.map((rule) => {
    const location = locateTemplateRuleExampleStructure(
      structure,
      rule.selector.textPattern || context.text.slice(0, 2_000),
      rule.assertions,
      rule.selector,
    );
    if (
      rule.selector.scopeKind !== "document" &&
      location.status !== "found"
    ) {
      return {
        ruleId: rule.id,
        name: rule.name,
        severity: rule.severity,
        verdict: "uncertain" as const,
        issue:
          location.status === "ambiguous"
            ? "规则目标存在多个相似区域，需要人工确认"
            : "没有找到规则对应的当前文档区域",
        evidence: location.message,
        matchedText: "",
        targetLabel: "未定位",
      };
    }
    const targetText =
      location.anchor?.text ||
      (rule.selector.scopeKind === "document" ? context.text : "");
    const evaluated = evaluateTemplateRuleExampleDeterministicEvidence(
      rule.assertions,
      targetText,
      structure,
      rule.selector,
      "positive",
      false,
    );
    if (
      evaluated.verdict === "pass" &&
      rule.assertions.some((assertion) => assertion.kind === "semantic")
    ) {
      return {
        ruleId: rule.id,
        name: rule.name,
        severity: rule.severity,
        verdict: "uncertain" as const,
        issue: "确定性条件已通过，语义条件需要 DeepSeek 判定",
        evidence: evaluated.evidence,
        matchedText: evaluated.matchedText,
        targetLabel: location.anchor?.label || "整篇文档",
      };
    }
    return {
      ruleId: rule.id,
      name: rule.name,
      severity: rule.severity,
      verdict: evaluated.verdict,
      issue: evaluated.issue,
      evidence: evaluated.evidence,
      matchedText: evaluated.matchedText,
      targetLabel: location.anchor?.label || "整篇文档",
    };
  });
}

export function templateRuleRuntimeBlocks(
  results: TemplateRuleRuntimeResult[],
): WriterBlock[] {
  if (!results.length) return [];
  return [
    {
      kind: "heading",
      text: `模板规则检查 · ${results.length} 条`,
    },
    {
      kind: "table",
      headers: ["规则", "结果", "目标", "证据"],
      rows: results.map((result) => [
        result.name,
        result.verdict === "pass"
          ? "通过"
          : result.verdict === "hit"
            ? "发现问题"
            : "待确认",
        result.targetLabel,
        result.issue || result.evidence,
      ]),
    },
    {
      kind: "paragraph",
      text: `确定性规则结果：通过 ${results.filter((result) => result.verdict === "pass").length}，发现问题 ${results.filter((result) => result.verdict === "hit").length}，待确认 ${results.filter((result) => result.verdict === "uncertain").length}。`,
    },
  ];
}
