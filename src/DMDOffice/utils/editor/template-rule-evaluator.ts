import {
  getAiCapabilities,
  streamAiTemplateRuleEvaluation,
  type AiRuleExampleEvaluation,
} from "@/utils/editor/ai-client";
import {
  createTemplateRuleAiCacheKey,
  readTemplateRuleAiCache,
  writeTemplateRuleAiCache,
} from "@/utils/editor/template-rule-ai-cache";
import {
  locateTemplateRuleExampleStructure,
  rankTemplateRuleExampleTables,
  resolveTemplateRuleExampleFormat,
  summarizeTemplateRuleStructureForAi,
  type ResolvedTemplateRuleFormat,
} from "@/utils/editor/template-rule-structure";
import {
  summarizeTemplateRuleRun,
  templateRuleEvaluationProofHash,
} from "@/utils/editor/template-rule-run-policy";
import {
  saveTemplateRuleRun,
  type TemplateRule,
  type TemplateRuleAssertion,
  type TemplateRuleExample,
  type TemplateRuleExampleStructure,
  type TemplateRuleExampleResult,
  type TemplateRuleRun,
  type TemplateRuleSelector,
} from "@/utils/workspace-store";

interface EvaluationProgress {
  completed: number;
  total: number;
  message: string;
}

export async function evaluateTemplateRuleExamples({
  rule,
  examples,
  title,
  signal,
  onProgress,
  templateFileSha256,
}: {
  rule: TemplateRule;
  examples: TemplateRuleExample[];
  title: string;
  signal: AbortSignal;
  onProgress?: (progress: EvaluationProgress) => void;
  templateFileSha256?: string;
}): Promise<TemplateRuleRun> {
  const run = await previewTemplateRuleExamples({
    rule,
    examples,
    title,
    signal,
    onProgress,
    templateFileSha256,
  });
  return saveTemplateRuleRun(run);
}

export async function previewTemplateRuleExamples({
  rule,
  examples,
  title,
  signal,
  onProgress,
  templateFileSha256,
}: {
  rule: TemplateRule;
  examples: TemplateRuleExample[];
  title: string;
  signal: AbortSignal;
  onProgress?: (progress: EvaluationProgress) => void;
  templateFileSha256?: string;
}): Promise<TemplateRuleRun> {
  const orderedExamples = [...examples].sort(
    (left, right) =>
      (left.ordinal ?? Number.MAX_SAFE_INTEGER) -
        (right.ordinal ?? Number.MAX_SAFE_INTEGER) ||
      left.createdAt - right.createdAt ||
      left.id.localeCompare(right.id),
  );
  const positiveTotal = orderedExamples.filter(
    (example) => example.label === "positive",
  ).length;
  const negativeTotal = orderedExamples.filter(
    (example) => example.label === "negative",
  ).length;
  if (!positiveTotal || !negativeTotal) {
    throw new Error("独立回归至少需要一个正例和一个错例");
  }
  const startedAt = Date.now();
  const semanticAssertions = rule.assertions.filter(
    (assertion) => assertion.kind === "semantic",
  );
  let cache:
    | {
        modelIdentity: string;
        model: string;
        key: string;
      }
    | null = null;
  if (semanticAssertions.length) {
    onProgress?.({
      completed: 0,
      total: orderedExamples.length,
      message: "正在检查本地语义测试缓存",
    });
    try {
      const capabilities = await getAiCapabilities();
      const key = await createTemplateRuleAiCacheKey({
        kind: "evaluation",
        promptVersion: "template-rule-example-evaluator-v1",
        provider: capabilities.provider,
        model: capabilities.model,
        title,
        selector: rule.selector,
        assertions: rule.assertions,
        examples: orderedExamples.map((example) => ({
          label: example.label,
          sourceFileSha256: example.sourceFileSha256,
          regionSelector: example.regionSelector,
          sampleText: example.sampleText || "",
          structure: example.structure || null,
          structureAnchor: example.structureAnchor || null,
        })),
      });
      cache = {
        modelIdentity: capabilities.identity,
        model: capabilities.model,
        key,
      };
      const cached = await readTemplateRuleAiCache<TemplateRuleRun>({
        key,
        kind: "evaluation",
        modelIdentity: capabilities.identity,
      });
      if (cached?.status === "passed") {
        const cachedSummary = summarizeTemplateRuleRun({
          rule,
          examples: orderedExamples,
          results: cached.results,
        });
        if (cachedSummary.passed) {
          const proofHash = await templateRuleEvaluationProofHash({
            rule,
            examples: orderedExamples,
            results: cached.results,
            templateFileSha256,
            proofVersion: "v3",
            instruction: rule.description,
            userConfirmedAt: null,
          });
          onProgress?.({
            completed: orderedExamples.length,
            total: orderedExamples.length,
            message: "本地缓存命中：已完成的正反例测试直接复用",
          });
          return {
            ...cached,
            id: `rule-run-${crypto.randomUUID()}`,
            ruleId: rule.id,
            ruleSetId: rule.ruleSetId,
            templateId: rule.templateId,
            startedAt,
            completedAt: Date.now(),
            positivePassed: cachedSummary.positivePassed,
            positiveTotal: cachedSummary.positiveTotal,
            negativeMatched: cachedSummary.negativeMatched,
            negativeTotal: cachedSummary.negativeTotal,
            message: `${cachedSummary.message}（本地缓存）`,
            cacheHit: true,
            proofHash,
            proofVersion: "v3",
            instruction: rule.description,
            userConfirmedAt: null,
            templateFileSha256,
          };
        }
      }
    } catch {
      cache = null;
    }
  }
  let completed = 0;
  let evaluatorModel: string | null = null;
  const outcomes = await mapWithConcurrency(
    orderedExamples.map((example, index) => ({
      exampleId: `E${index + 1}`,
      example,
    })),
    2,
    async ({ exampleId, example }) => {
      let evaluation: AiRuleExampleEvaluation | null = null;
      let duplicate = false;
      let model: string | null = null;
      const text =
        example.sampleText || example.regionSelector.textPattern || "";
      const local = evaluateTemplateRuleExampleDeterministicEvidence(
        rule.assertions,
        text,
        example.structure,
        rule.selector,
        example.label,
        Boolean(example.sourceFileSha256),
      );
      if (local.verdict === "hit") {
        completed += 1;
        onProgress?.({
          completed,
          total: orderedExamples.length,
          message: `已完成 ${completed}/${orderedExamples.length} 个示例判定`,
        });
        return {
          exampleId,
          example,
          evaluation: {
            kind: "template_rule_example_evaluation" as const,
            exampleId,
            verdict: "hit" as const,
            issue: local.issue,
            evidence: local.evidence,
            matchedText: local.matchedText,
            confidence: 1,
          },
          duplicate: false,
          model: "rust-deterministic-evaluator",
        };
      }
      const semanticAssertions = rule.assertions.filter(
        (assertion) => assertion.kind === "semantic",
      );
      if (!semanticAssertions.length) {
        completed += 1;
        onProgress?.({
          completed,
          total: orderedExamples.length,
          message: `已完成 ${completed}/${orderedExamples.length} 个示例判定`,
        });
        return {
          exampleId,
          example,
          evaluation: {
            kind: "template_rule_example_evaluation" as const,
            exampleId,
            verdict: local.verdict,
            issue: local.issue,
            evidence: local.evidence,
            matchedText: local.matchedText,
            confidence: local.verdict === "pass" ? 1 : 0,
          },
          duplicate: false,
          model: "typescript-deterministic-evaluator",
        };
      }
      const evaluationRule: TemplateRule = {
        ...rule,
        assertions: semanticAssertions,
      };
      for await (const event of streamAiTemplateRuleEvaluation(
        {
          title,
          ruleName: evaluationRule.name,
          ruleDescription: evaluationRule.description,
          assertions:
            evaluationRule.assertions as unknown as Array<
              Record<string, unknown>
            >,
          selector:
            evaluationRule.selector as unknown as Record<string, unknown>,
          examples: [
            {
              exampleId,
              label: example.label,
              sourceName: example.note,
              text,
              note: example.note,
              structure: example.structure
                ? summarizeTemplateRuleStructureForAi(
                    example.structure,
                    "evaluation",
                    evaluationRule.selector,
                  )
                : null,
            },
          ],
        },
        signal,
      )) {
        if (event.type === "meta") {
          model = event.model;
        } else if (event.type === "rule_example_evaluation") {
          if (evaluation) duplicate = true;
          evaluation = event.evaluation;
        } else if (event.type === "progress") {
          onProgress?.({
            completed,
            total: orderedExamples.length,
            message: event.message,
          });
        } else if (event.type === "error") {
          throw new Error(event.message);
        }
      }
      completed += 1;
      onProgress?.({
        completed,
        total: orderedExamples.length,
        message: `已完成 ${completed}/${orderedExamples.length} 个示例判定`,
      });
      if (evaluation?.verdict === "pass" && local.verdict === "uncertain") {
        evaluation = {
          ...evaluation,
          verdict: "uncertain",
          issue: local.issue,
          evidence: `${evaluation.evidence}；${local.evidence}`,
          matchedText: local.matchedText,
          confidence: Math.min(evaluation.confidence, 0.5),
        };
      }
      return { exampleId, example, evaluation, duplicate, model };
    },
  );
  for (const outcome of outcomes) {
    if (!evaluatorModel && outcome.model) evaluatorModel = outcome.model;
  }
  const results: TemplateRuleExampleResult[] = outcomes.map((outcome) => {
    if (!outcome.evaluation || outcome.duplicate) {
      return {
        kind: "template_rule_example_evaluation",
        exampleId: outcome.exampleId,
        verdict: "uncertain",
        issue: outcome.duplicate
          ? "同一示例返回了多条判定"
          : "DeepSeek 未返回该示例的唯一判定",
        evidence: "示例判定结果不完整，不能据此启用规则",
        matchedText:
          outcome.example.sampleText ||
          outcome.example.regionSelector.textPattern ||
          "示例原文不可用",
        confidence: 0,
        label: outcome.example.label,
        sourceName: outcome.example.note,
        structureLocation: {
          status: "not_found",
          candidateCount: 0,
          message: "示例判定不完整，未执行结构定位",
        },
      };
    }
    const structureLocation = outcome.example.structureAnchor
      ? {
          status: "found" as const,
          candidateCount: 1,
          message: `使用已确认锚点：${outcome.example.structureAnchor.label}`,
          anchor: outcome.example.structureAnchor,
        }
      : locateTemplateRuleExampleStructure(
          outcome.example.structure,
          outcome.evaluation.matchedText,
          rule.assertions,
          rule.selector,
        );
    return {
      ...outcome.evaluation,
      label: outcome.example.label,
      sourceName: outcome.example.note,
      structureLocation,
    };
  });
  const run: TemplateRuleRun = {
    id: `rule-run-${crypto.randomUUID()}`,
    ruleId: rule.id,
    ruleSetId: rule.ruleSetId,
    templateId: rule.templateId,
    status: "uncertain",
    positivePassed: 0,
    positiveTotal,
    negativeMatched: 0,
    negativeTotal,
    results,
    model: evaluatorModel,
    promptVersion: "template-rule-example-evaluator-v1",
    startedAt,
    completedAt: Date.now(),
    message: "",
  };
  const summary = summarizeTemplateRuleRun({
    rule,
    examples: orderedExamples,
    results,
  });
  const proofHash = await templateRuleEvaluationProofHash({
    rule,
    examples: orderedExamples,
    results,
    templateFileSha256,
    proofVersion: "v3",
    instruction: rule.description,
    userConfirmedAt: null,
  });
  const completedRun: TemplateRuleRun = {
    ...run,
    status: summary.status,
    positivePassed: summary.positivePassed,
    positiveTotal: summary.positiveTotal,
    negativeMatched: summary.negativeMatched,
    negativeTotal: summary.negativeTotal,
    message: summary.message,
    cacheHit: false,
    proofHash,
    proofVersion: "v3",
    instruction: rule.description,
    userConfirmedAt: null,
    templateFileSha256,
  };
  if (
    cache &&
    summary.passed &&
    (!evaluatorModel || evaluatorModel === cache.model)
  ) {
    await writeTemplateRuleAiCache({
      key: cache.key,
      kind: "evaluation",
      modelIdentity: cache.modelIdentity,
      payload: completedRun,
    });
  }
  return completedRun;
}

export function evaluateTemplateRuleExampleDeterministicEvidence(
  assertions: TemplateRuleAssertion[],
  text: string,
  structure: TemplateRuleExampleStructure | null | undefined,
  selector: TemplateRuleSelector,
  label: TemplateRuleExample["label"],
  uploaded: boolean,
): {
  verdict: "pass" | "hit" | "uncertain";
  issue: string;
  evidence: string;
  matchedText: string;
} {
  const normalized = text.replace(/\s+/g, " ").trim();
  const lower = normalized.toLowerCase();
  const issueDetails: string[] = [];
  const uncertainDetails: string[] = [];
  const passDetails: string[] = [];
  let matchedText = normalized.slice(0, 1_000);
  const resolvedFormat = resolveTemplateRuleExampleFormat(
    structure,
    selector,
    selector.textPattern || text,
  );
  if (resolvedFormat.status === "found") {
    const structuredText = resolvedFormat.format?.runs
      ?.map((run) => run.text)
      .join(" ")
      .slice(0, 1_000);
    matchedText =
      selector.textPattern ||
      structuredText ||
      matchedText;
  }
  for (const assertion of assertions) {
    if (assertion.kind === "font") {
      const formatEvaluation = evaluateFontAssertion(
        assertion,
        resolvedFormat,
      );
      if (formatEvaluation.verdict === "hit") {
        issueDetails.push(formatEvaluation.issue);
      } else if (formatEvaluation.verdict === "uncertain") {
        uncertainDetails.push(formatEvaluation.issue);
      } else {
        passDetails.push(formatEvaluation.evidence);
      }
      continue;
    }
    if (assertion.kind === "line_spacing") {
      const formatEvaluation = evaluateLineSpacingAssertion(
        assertion,
        resolvedFormat,
      );
      if (formatEvaluation.verdict === "hit") {
        issueDetails.push(formatEvaluation.issue);
      } else if (formatEvaluation.verdict === "uncertain") {
        uncertainDetails.push(formatEvaluation.issue);
      } else {
        passDetails.push(formatEvaluation.evidence);
      }
      continue;
    }
    if (assertion.kind === "page_setup") {
      const pageSetupEvaluation = evaluatePageSetupAssertion(
        assertion,
        structure,
        selector,
      );
      if (pageSetupEvaluation.verdict === "hit") {
        issueDetails.push(pageSetupEvaluation.issue);
      } else if (pageSetupEvaluation.verdict === "uncertain") {
        uncertainDetails.push(pageSetupEvaluation.issue);
      } else {
        passDetails.push(pageSetupEvaluation.evidence);
      }
      continue;
    }
    if (assertion.kind === "semantic") continue;
    if (assertion.kind === "max_chars") {
      const length = Array.from(normalized).length;
      if (length > assertion.value) {
        issueDetails.push(
          `示例有 ${length} 个字符，超过上限 ${assertion.value}`,
        );
      } else {
        passDetails.push(`字符数 ${length}/${assertion.value}`);
      }
      continue;
    }
    if (assertion.kind === "required_sections") {
      const missing = assertion.sections.filter(
        (section) => !lower.includes(section.toLowerCase()),
      );
      if (missing.length) {
        issueDetails.push(`缺少必需内容：${missing.join("、")}`);
      } else {
        passDetails.push("必需内容齐全");
      }
      continue;
    }
    if (assertion.kind === "required_columns") {
      const structural = evaluateRequiredColumnsStructure(
        assertion.columns,
        structure,
        selector,
        label,
        uploaded,
      );
      if (structural) {
        if (structural.matchedText) {
          matchedText = structural.matchedText.slice(0, 1_000);
        }
        if (structural.verdict === "hit") {
          issueDetails.push(structural.issue);
        } else if (structural.verdict === "uncertain") {
          uncertainDetails.push(structural.issue);
        } else {
          passDetails.push(structural.evidence);
        }
        continue;
      }
      const missing = assertion.columns.filter(
        (column) => !lower.includes(column.toLowerCase()),
      );
      if (missing.length) {
        issueDetails.push(`缺少列：${missing.join("、")}`);
      } else {
        passDetails.push("必需列齐全");
      }
      continue;
    }
    if (assertion.kind === "owner_deadline_required") {
      const hasOwner =
        /(?:负责人|责任人|owner|assignee)\s*[:：]?\s*\S+/i.test(normalized);
      const hasDeadline =
        /(?:完成时间|截止时间|期限|deadline|due\s*date)[^\n]{0,40}\d{4}[-/.年]\d{1,2}[-/.月]\d{1,2}/i.test(
          normalized,
        );
      if (!hasOwner || !hasDeadline) {
        issueDetails.push(
          !hasOwner && !hasDeadline
            ? "未找到明确责任人和完成时间"
            : !hasOwner
              ? "未找到明确责任人"
              : "未找到明确完成时间",
        );
      } else {
        passDetails.push("责任人和完成时间齐全");
      }
    }
  }
  if (issueDetails.length) {
    return {
      verdict: "hit",
      issue: issueDetails.join("；"),
      evidence: issueDetails.join("；"),
      matchedText: matchedText || "示例原文不可用",
    };
  }
  if (uncertainDetails.length) {
    return {
      verdict: "uncertain",
      issue: uncertainDetails.join("；"),
      evidence: uncertainDetails.join("；"),
      matchedText: matchedText || "示例原文不可用",
    };
  }
  return {
    verdict: "pass",
    issue: "",
    evidence: passDetails.join("；") || "确定性条件通过",
    matchedText: matchedText || "示例原文不可用",
  };
}

function evaluateRequiredColumnsStructure(
  columns: string[],
  structure: TemplateRuleExampleStructure | null | undefined,
  selector: TemplateRuleSelector,
  label: TemplateRuleExample["label"],
  uploaded: boolean,
) {
  if (!structure) {
    if (!uploaded) return null;
    return {
      verdict: "uncertain" as const,
      issue: "上传示例缺少 Word 结构索引，不能只靠全文子串验证必需列",
      evidence: "",
      matchedText: "",
    };
  }
  const required = columns.map(normalizeRuleToken);
  const candidates = rankTemplateRuleExampleTables(structure, selector);
  if (!candidates.length) {
    return {
      verdict: "uncertain" as const,
      issue: structure.truncated
        ? "结构索引已截断，无法确认是否存在目标表格"
        : "示例中没有与规则目标结构相似的表格",
      evidence: "",
      matchedText: "",
    };
  }
  const evaluations = candidates.map(({ table, similarity }) => {
    const headers = new Set(table.headerCells.map(normalizeRuleToken));
    const missing = columns.filter(
      (_column, index) => !headers.has(required[index]),
    );
    return {
      table,
      similarity,
      missing,
      text: table.cells
        .map((cell) => cell.text)
        .filter(Boolean)
        .join(" ")
        .slice(0, 1_000),
    };
  });
  const violated = evaluations.filter(
    (evaluation) => evaluation.missing.length,
  );
  if (label === "positive" && violated.length) {
    const first = violated[0];
    return {
      verdict: "hit" as const,
      issue: `目标表格表头缺少：${first.missing.join("、")}`,
      evidence: `表格${first.table.index + 1} 的网格为 ${
        first.table.rows
      }×${first.table.gridColumns}，结构相似度 ${Math.round(
        first.similarity * 100,
      )}%`,
      matchedText: first.text,
    };
  }
  if (label === "negative" && violated.length) {
    const first = violated[0];
    return {
      verdict: "hit" as const,
      issue: `目标表格表头缺少：${first.missing.join("、")}`,
      evidence: `表格${first.table.index + 1} 的表头为 ${first.table.headerCells.join(
        "、",
      )}`,
      matchedText: first.text,
    };
  }
  const first = evaluations[0];
  return {
    verdict: "pass" as const,
    issue: "",
    evidence: `表格${first.table.index + 1} 的表头包含全部必需列，结构相似度 ${Math.round(
      first.similarity * 100,
    )}%`,
    matchedText: first.text,
  };
}

function evaluatePageSetupAssertion(
  assertion: Extract<TemplateRuleAssertion, { kind: "page_setup" }>,
  structure: TemplateRuleExampleStructure | null | undefined,
  selector: TemplateRuleSelector,
) {
  if (!structure?.sections?.length) {
    return {
      verdict: "uncertain" as const,
      issue: "示例缺少 Word 节和页面设置证据",
      evidence: "",
    };
  }
  const sections =
    selector.scopeKind === "section"
      ? structure.sections.filter((section) => {
          if (
            selector.sectionIndex !== undefined &&
            section.index !== selector.sectionIndex
          ) {
            return false;
          }
          if (
            selector.textHash &&
            section.textHash &&
            section.textHash !== selector.textHash
          ) {
            return false;
          }
          return true;
        })
      : structure.sections;
  if (!sections.length) {
    return {
      verdict: "uncertain" as const,
      issue: "没有找到规则选择器对应的 Word 节",
      evidence: "",
    };
  }
  interface PageSetupField {
    label: string;
    setting: string;
    expected: number | string | undefined;
    numericTolerance?: number;
  }
  const allFields: PageSetupField[] = [
    {
      label: "页面宽度",
      setting: "pageWidthCm",
      expected: assertion.widthCm,
      numericTolerance: 0.02,
    },
    {
      label: "页面高度",
      setting: "pageHeightCm",
      expected: assertion.heightCm,
      numericTolerance: 0.02,
    },
    {
      label: "页面方向",
      setting: "pageOrientation",
      expected: assertion.orientation,
    },
    {
      label: "分栏数",
      setting: "pageColumns",
      expected: assertion.columns,
    },
    {
      label: "上边距",
      setting: "marginTopCm",
      expected: assertion.marginTopCm,
      numericTolerance: 0.02,
    },
    {
      label: "下边距",
      setting: "marginBottomCm",
      expected: assertion.marginBottomCm,
      numericTolerance: 0.02,
    },
    {
      label: "左边距",
      setting: "marginLeftCm",
      expected: assertion.marginLeftCm,
      numericTolerance: 0.02,
    },
    {
      label: "右边距",
      setting: "marginRightCm",
      expected: assertion.marginRightCm,
      numericTolerance: 0.02,
    },
    {
      label: "页眉距离",
      setting: "headerDistanceCm",
      expected: assertion.headerDistanceCm,
      numericTolerance: 0.02,
    },
    {
      label: "页脚距离",
      setting: "footerDistanceCm",
      expected: assertion.footerDistanceCm,
      numericTolerance: 0.02,
    },
  ];
  const configuredFields = allFields.filter(
    (
      field,
    ): field is PageSetupField & { expected: number | string } =>
      field.expected !== undefined,
  );
  if (!configuredFields.length) {
    return {
      verdict: "uncertain" as const,
      issue: "页面版式规则没有可执行字段",
      evidence: "",
    };
  }
  const mismatches: string[] = [];
  const unknowns: string[] = [];
  for (const section of sections) {
    const settings = section.settings || {};
    for (const field of configuredFields) {
      const actual = settings[field.setting];
      if (actual === null || actual === undefined) {
        unknowns.push(`第 ${section.index + 1} 节缺少${field.label}证据`);
        continue;
      }
      if (
        typeof field.expected === "number" &&
        typeof actual === "number"
      ) {
        if (
          Math.abs(actual - field.expected) >
          (field.numericTolerance || 0)
        ) {
          mismatches.push(
            `第 ${section.index + 1} 节${field.label}为 ${actual}，要求 ${field.expected}`,
          );
        }
      } else if (String(actual) !== String(field.expected)) {
        mismatches.push(
          `第 ${section.index + 1} 节${field.label}为 ${String(
            actual,
          )}，要求 ${String(field.expected)}`,
        );
      }
    }
  }
  if (mismatches.length) {
    return {
      verdict: "hit" as const,
      issue: mismatches.slice(0, 6).join("；"),
      evidence: `检查 ${sections.length} 个节、${configuredFields.length} 项页面设置`,
    };
  }
  if (unknowns.length) {
    return {
      verdict: "uncertain" as const,
      issue: unknowns.slice(0, 6).join("；"),
      evidence: "",
    };
  }
  return {
    verdict: "pass" as const,
    issue: "",
    evidence: `${sections.length} 个节的 ${configuredFields.length} 项页面设置均匹配`,
  };
}

function evaluateFontAssertion(
  assertion: Extract<TemplateRuleAssertion, { kind: "font" }>,
  resolved: ResolvedTemplateRuleFormat,
) {
  if (resolved.status !== "found" || !resolved.format) {
    return {
      verdict: "uncertain" as const,
      issue:
        resolved.status === "ambiguous"
          ? resolved.message
          : "示例没有可核验的字体格式区域",
      evidence: "",
    };
  }
  const targetRuns = resolved.format.runs?.length
    ? resolved.format.runs
    : [
        {
          text: resolved.label || "目标区域",
          fontFamily: resolved.format.fontFamily,
          sizePt: resolved.format.sizePt,
          bold: resolved.format.bold,
        },
      ];
  const mismatches: string[] = [];
  const unknowns: string[] = [];
  for (const run of targetRuns) {
    const text = run.text || resolved.label || "目标区域";
    if (
      assertion.fontFamily &&
      normalizeFontFamily(run.fontFamily) !==
        normalizeFontFamily(assertion.fontFamily)
    ) {
      if (!run.fontFamily) unknowns.push(`${text} 缺少字体证据`);
      else {
        mismatches.push(
          `${text} 字体为 ${run.fontFamily}，要求 ${assertion.fontFamily}`,
        );
      }
    }
    if (assertion.sizePt !== undefined) {
      if (run.sizePt === undefined) unknowns.push(`${text} 缺少字号证据`);
      else if (Math.abs(run.sizePt - assertion.sizePt) > 0.1) {
        mismatches.push(
          `${text} 字号为 ${run.sizePt}pt，要求 ${assertion.sizePt}pt`,
        );
      }
    }
    if (assertion.bold !== undefined) {
      if (run.bold === undefined) unknowns.push(`${text} 缺少加粗证据`);
      else if (run.bold !== assertion.bold) {
        mismatches.push(
          `${text} ${run.bold ? "为加粗" : "未加粗"}，要求${
            assertion.bold ? "加粗" : "不加粗"
          }`,
        );
      }
    }
  }
  if (mismatches.length) {
    return {
      verdict: "hit" as const,
      issue: `${resolved.label || "目标区域"}格式不符：${mismatches
        .slice(0, 4)
        .join("；")}`,
      evidence: `检查 ${targetRuns.length} 个 run`,
    };
  }
  if (unknowns.length) {
    return {
      verdict: "uncertain" as const,
      issue: unknowns.slice(0, 4).join("；"),
      evidence: "",
    };
  }
  return {
    verdict: "pass" as const,
    issue: "",
    evidence: `${resolved.label || "目标区域"}的 ${
      targetRuns.length
    } 个 run 格式均匹配`,
  };
}

function evaluateLineSpacingAssertion(
  assertion: Extract<TemplateRuleAssertion, { kind: "line_spacing" }>,
  resolved: ResolvedTemplateRuleFormat,
) {
  if (resolved.status !== "found" || !resolved.format) {
    return {
      verdict: "uncertain" as const,
      issue:
        resolved.status === "ambiguous"
          ? resolved.message
          : "示例没有可核验的行距区域",
      evidence: "",
    };
  }
  if (resolved.format.lineSpacing === undefined) {
    return {
      verdict: "uncertain" as const,
      issue: `${resolved.label || "目标区域"}缺少统一行距证据`,
      evidence: "",
    };
  }
  if (
    Math.abs(resolved.format.lineSpacing - assertion.value) > 0.05
  ) {
    return {
      verdict: "hit" as const,
      issue: `${resolved.label || "目标区域"}行距为 ${
        resolved.format.lineSpacing
      }，要求 ${assertion.value}`,
      evidence: "",
    };
  }
  return {
    verdict: "pass" as const,
    issue: "",
    evidence: `${resolved.label || "目标区域"}行距 ${
      resolved.format.lineSpacing
    } 符合要求`,
  };
}

function normalizeFontFamily(value: string | undefined) {
  return value?.trim().toLocaleLowerCase("en-US") || "";
}

function normalizeRuleToken(value: string) {
  return value
    .normalize("NFKC")
    .replace(/\s+/g, " ")
    .trim()
    .toLocaleLowerCase("en-US");
}

async function mapWithConcurrency<T, R>(
  items: T[],
  limit: number,
  worker: (item: T, index: number) => Promise<R>,
) {
  const results = new Array<R>(items.length);
  let nextIndex = 0;
  const workers = Array.from(
    { length: Math.min(Math.max(1, limit), items.length) },
    async () => {
      while (true) {
        const index = nextIndex;
        nextIndex += 1;
        if (index >= items.length) return;
        results[index] = await worker(items[index], index);
      }
    },
  );
  await Promise.all(workers);
  return results;
}
