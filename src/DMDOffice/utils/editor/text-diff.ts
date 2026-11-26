export interface DeterministicTextDiff {
  added: string[];
  removed: string[];
  unchanged: number;
}

export function buildDeterministicTextDiff(
  currentText: string,
  compareText: string,
): DeterministicTextDiff {
  const current = normalizeLines(currentText);
  const compared = normalizeLines(compareText);
  if (current.length * compared.length > 160_000) {
    return {
      added: current.filter((line) => !compared.includes(line)),
      removed: compared.filter((line) => !current.includes(line)),
      unchanged: current.filter((line) => compared.includes(line)).length,
    };
  }

  const rows = current.length + 1;
  const columns = compared.length + 1;
  const matrix = Array.from({ length: rows }, () =>
    new Uint16Array(columns),
  );
  for (let currentIndex = 1; currentIndex < rows; currentIndex += 1) {
    for (let compareIndex = 1; compareIndex < columns; compareIndex += 1) {
      matrix[currentIndex][compareIndex] =
        current[currentIndex - 1] === compared[compareIndex - 1]
          ? matrix[currentIndex - 1][compareIndex - 1] + 1
          : Math.max(
              matrix[currentIndex - 1][compareIndex],
              matrix[currentIndex][compareIndex - 1],
            );
    }
  }

  const added: string[] = [];
  const removed: string[] = [];
  let unchanged = 0;
  let currentIndex = current.length;
  let compareIndex = compared.length;
  while (currentIndex > 0 || compareIndex > 0) {
    if (
      currentIndex > 0 &&
      compareIndex > 0 &&
      current[currentIndex - 1] === compared[compareIndex - 1]
    ) {
      unchanged += 1;
      currentIndex -= 1;
      compareIndex -= 1;
    } else if (
      currentIndex > 0 &&
      (compareIndex === 0 ||
        matrix[currentIndex - 1][compareIndex] >=
          matrix[currentIndex][compareIndex - 1])
    ) {
      added.unshift(current[currentIndex - 1]);
      currentIndex -= 1;
    } else {
      removed.unshift(compared[compareIndex - 1]);
      compareIndex -= 1;
    }
  }
  return { added, removed, unchanged };
}

export function formatDeterministicDiff(diff: DeterministicTextDiff) {
  return [
    `确定性差异：新增 ${diff.added.length} 段，删除 ${diff.removed.length} 段，未变化 ${diff.unchanged} 段。`,
    diff.added.length
      ? `当前版本新增段落：\n${diff.added.slice(0, 20).map((line) => `- ${line}`).join("\n")}`
      : "当前版本没有新增段落。",
    diff.removed.length
      ? `对比版本独有段落：\n${diff.removed.slice(0, 20).map((line) => `- ${line}`).join("\n")}`
      : "对比版本没有独有段落。",
  ].join("\n");
}

function normalizeLines(text: string) {
  return text
    .split(/\r?\n/)
    .map((line) =>
      line
        .replace(/^\[P\d+\](?:\[标题\])?(?:\[表格\])?\s*/, "")
        .trim(),
    )
    .filter(Boolean);
}
