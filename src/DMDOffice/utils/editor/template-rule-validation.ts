import type { TemplateRule } from "@/utils/workspace-store";

export function findTemplateRuleConflicts(rules: TemplateRule[]) {
  const conflicts = new Map<string, string[]>();
  for (let leftIndex = 0; leftIndex < rules.length; leftIndex += 1) {
    for (
      let rightIndex = leftIndex + 1;
      rightIndex < rules.length;
      rightIndex += 1
    ) {
      const left = rules[leftIndex];
      const right = rules[rightIndex];
      if (!sameSelector(left, right)) continue;
      const rightAssertions = new Set(
        right.assertions.map((assertion) => stableValue(assertion)),
      );
      const duplicate = left.assertions.find((assertion) =>
        rightAssertions.has(stableValue(assertion)),
      );
      if (!duplicate) continue;
      conflicts.set(left.id, [
        ...(conflicts.get(left.id) || []),
        right.name,
      ]);
      conflicts.set(right.id, [
        ...(conflicts.get(right.id) || []),
        left.name,
      ]);
    }
  }
  return conflicts;
}

function sameSelector(left: TemplateRule, right: TemplateRule) {
  const leftSelector = left.selector;
  const rightSelector = right.selector;
  return (
    left.scope === right.scope &&
    leftSelector.scopeKind === rightSelector.scopeKind &&
    leftSelector.textHash === rightSelector.textHash &&
    JSON.stringify(leftSelector.headingPath || []) ===
      JSON.stringify(rightSelector.headingPath || []) &&
    JSON.stringify(leftSelector.table?.headerCells || []) ===
      JSON.stringify(rightSelector.table?.headerCells || []) &&
    leftSelector.contentControl?.tag === rightSelector.contentControl?.tag
  );
}

function stableValue(value: unknown) {
  return JSON.stringify(value);
}
