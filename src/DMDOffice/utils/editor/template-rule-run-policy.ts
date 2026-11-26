import type {
  TemplateRule,
  TemplateRuleExample,
  TemplateRuleExampleResult,
  TemplateRuleRun,
} from "@/utils/workspace-store";

export async function templateRuleEvaluationProofHash({
  rule,
  examples,
  results,
  candidateKeys = [],
  templateFileSha256 = "",
  proofVersion = "v2",
  instruction = "",
  userConfirmedAt = null,
}: {
  rule: TemplateRule;
  examples: TemplateRuleExample[];
  results: TemplateRuleExampleResult[];
  candidateKeys?: string[];
  templateFileSha256?: string;
  proofVersion?: "v2" | "v3";
  instruction?: string;
  userConfirmedAt?: number | null;
}) {
  const orderedExamples = [...examples].sort(
    (left, right) =>
      (left.ordinal ?? Number.MAX_SAFE_INTEGER) -
        (right.ordinal ?? Number.MAX_SAFE_INTEGER) ||
      left.createdAt - right.createdAt ||
      left.id.localeCompare(right.id),
  );
  const common = {
    templateId: rule.templateId,
    templateFileSha256,
    ruleSetId: rule.ruleSetId,
    scope: rule.scope,
    selector: rule.selector,
    assertions: rule.assertions,
    candidateKeys: [...candidateKeys].sort(),
    examples: orderedExamples.map((example) => ({
      label: example.label,
      sourceFileSha256: example.sourceFileSha256,
      sampleText: example.sampleText || "",
      structure: example.structure || null,
    })),
    results: [...results]
      .sort((left, right) => left.exampleId.localeCompare(right.exampleId))
      .map((result) => ({
        exampleId: result.exampleId,
        verdict: result.verdict,
        issue: result.issue,
        evidence: result.evidence,
        matchedText: result.matchedText,
        confidence: result.confidence,
        structureLocation: result.structureLocation || null,
      })),
  };
  if (proofVersion === "v2") {
    return hashProofValue({
      version: "template-rule-proof-v2",
      ...common,
    });
  }
  return hashProofValue({
    version: "template-rule-proof-v3",
    ...common,
    description: rule.description,
    evaluator: rule.evaluator,
    promptVersion: rule.provenance.promptVersion || "",
    instruction,
    userConfirmedAt,
  });
}

async function hashProofValue(value: unknown) {
  const canonical = stableJson(value);
  const digest = await crypto.subtle.digest(
    "SHA-256",
    new TextEncoder().encode(canonical),
  );
  return `sha256-${[...new Uint8Array(digest)]
    .map((value) => value.toString(16).padStart(2, "0"))
    .join("")}`;
}

function stableJson(value: unknown): string {
  if (value === null || typeof value !== "object") {
    return JSON.stringify(value);
  }
  if (Array.isArray(value)) {
    return `[${value.map(stableJson).join(",")}]`;
  }
  const record = value as Record<string, unknown>;
  return `{${Object.keys(record)
    .sort()
    .map((key) => `${JSON.stringify(key)}:${stableJson(record[key])}`)
    .join(",")}}`;
}

export function summarizeTemplateRuleRun({
  rule,
  examples,
  results,
}: {
  rule: TemplateRule;
  examples: TemplateRuleExample[];
  results: TemplateRuleExampleResult[];
}) {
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
  const positivePassed = results.filter(
    (result) =>
      result.label === "positive" && result.verdict === "pass",
  ).length;
  const negativeMatched = results.filter(
    (result) =>
      result.label === "negative" && result.verdict === "hit",
  ).length;
  const hasUncertain = results.some(
    (result) =>
      result.verdict === "uncertain" ||
      (result.label === "positive" && result.verdict !== "pass") ||
      (result.label === "negative" && result.verdict !== "hit"),
  );
  const requiresStructureEvidence =
    rule.selector.scopeKind !== "document" ||
    rule.assertions.some(
      (assertion) =>
        assertion.kind === "font" ||
        assertion.kind === "line_spacing" ||
        assertion.kind === "page_setup",
    );
  const examplesById = new Map(
    orderedExamples.map((example) => [example.id, example]),
  );
  const structureFailures = results.filter((result) => {
    const example = examplesById.get(
      storedExampleIdForRunResult(result, orderedExamples),
    );
    if (!example?.sourceFileSha256 || !requiresStructureEvidence) return false;
    if (
      rule.selector.scopeKind === "header_footer" &&
      result.label === "negative" &&
      result.verdict === "hit" &&
      result.structureLocation?.status === "not_found"
    ) {
      return false;
    }
    return result.structureLocation?.status !== "found";
  });
  const passed =
    positivePassed === positiveTotal &&
    negativeMatched === negativeTotal &&
    !hasUncertain &&
    !structureFailures.length;
  const status: TemplateRuleRun["status"] = passed
    ? "passed"
    : hasUncertain || structureFailures.length
      ? "uncertain"
      : "failed";
  const message = passed
    ? `全部 ${positiveTotal} 个正例通过，全部 ${negativeTotal} 个错例命中`
    : structureFailures.length
      ? `结构定位未完成：${structureFailures
          .map((result) => result.exampleId)
          .join("、")}；规则不能启用`
      : `正例 ${positivePassed}/${positiveTotal} 通过，错例 ${negativeMatched}/${negativeTotal} 命中`;
  return {
    passed,
    status,
    positivePassed,
    positiveTotal,
    negativeMatched,
    negativeTotal,
    structureFailures,
    message,
  };
}

function storedExampleIdForRunResult(
  result: TemplateRuleExampleResult,
  examples: TemplateRuleExample[],
) {
  const index = Number(result.exampleId.replace(/^E/, ""));
  return Number.isInteger(index) && index > 0 ? examples[index - 1]?.id || "" : "";
}
