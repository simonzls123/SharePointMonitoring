import type {
  TemplateRuleExampleCell,
  TemplateRuleExampleFormat,
  TemplateRuleExampleStructure,
  TemplateRuleExampleTable,
  TemplateRuleAssertion,
  TemplateRuleStructureAnchor,
  TemplateRuleStructureLocation,
  TemplateRuleSelector,
} from "@/utils/workspace-store";

interface StructureCandidate {
  anchor: TemplateRuleStructureAnchor;
  priority: number;
  textLength: number;
}

export interface ResolvedTemplateRuleFormat {
  status: "found" | "ambiguous" | "missing";
  candidateCount: number;
  message: string;
  label?: string;
  format?: TemplateRuleExampleFormat;
}

export function locateTemplateRuleExampleStructure(
  structure: TemplateRuleExampleStructure | null | undefined,
  matchedText: string,
  assertions: TemplateRuleAssertion[] = [],
  ruleSelector?: TemplateRuleSelector,
): TemplateRuleStructureLocation {
  if (
    !structure ||
    (structure.schemaVersion !== 1 && structure.schemaVersion !== 2)
  ) {
    return {
      status: "not_applicable",
      candidateCount: 0,
      message: "该示例没有可用的 Word 结构索引",
    };
  }
  if (assertions.some((assertion) => assertion.kind === "page_setup")) {
    const pageSetupLocation = locatePageSetupStructure(structure, ruleSelector);
    if (pageSetupLocation) return pageSetupLocation;
  }
  const match = normalizeStructureText(matchedText);
  const minimumMatchLength =
    ruleSelector?.scopeKind === "header_footer" ? 1 : 2;
  if (Array.from(match).length < minimumMatchLength) {
    return {
      status: "not_found",
      candidateCount: 0,
      message:
        ruleSelector?.scopeKind === "header_footer"
          ? "页眉页脚规则没有提供可定位的文字或类型证据"
          : "AI 返回的匹配原文过短，无法可靠定位结构区域",
    };
  }
  const candidates: StructureCandidate[] = [];
  const seen = new Set<string>();
  const addCandidate = (
    anchor: TemplateRuleStructureAnchor,
    priority: number,
    text: string,
  ) => {
    const key = [
      anchor.scopeKind,
      anchor.tableIndex ?? "",
      anchor.rowIndex ?? "",
      anchor.startColumn ?? "",
      anchor.paragraphIndex ?? "",
      anchor.textHash,
    ].join(":");
    if (seen.has(key)) return;
    seen.add(key);
    candidates.push({
      anchor,
      priority,
      textLength: Array.from(text).length,
    });
  };

  const assertionLocation = locateAssertionStructure(
    structure,
    assertions,
    ruleSelector,
  );
  if (assertionLocation) return assertionLocation;
  const selectorLocation = locateSelectorStructure(structure, ruleSelector);
  if (selectorLocation) return selectorLocation;

  for (const control of structure.contentControls || []) {
    if (ruleSelector && ruleSelector.scopeKind !== "content_control") break;
    const controlText = control.ownText ?? control.text;
    const normalized = normalizeStructureText(controlText);
    if (!matchesStructureText(normalized, match)) continue;
    const controlLabel =
      control.alias || control.tag || control.partName;
    const pathLabel = control.path?.length
      ? `${control.path.join(" → ")} → ${controlLabel}`
      : controlLabel;
    addCandidate(
      {
        scopeKind: "content_control",
        label: `内容控件 · ${pathLabel}`,
        text: controlText,
        textHash:
          control.ownTextHash ||
          control.textHash ||
          hashStructureText(controlText),
        format: normalizeFormat(control.format),
        selector: {
          scopeKind: "content_control",
          textPattern: controlText.slice(0, 240),
          textHash:
            control.ownTextHash ||
            control.textHash ||
            hashStructureText(controlText),
          contentControl: {
            tag: control.tag,
            alias: control.alias,
            nativeKey: control.nativeKey,
            kind: control.kind,
            blockKind: control.blockKind,
          },
        },
      },
      0.5,
      normalized,
    );
  }

  for (const part of structure.headerFooters || []) {
    if (ruleSelector && ruleSelector.scopeKind !== "header_footer") break;
    const target = ruleSelector?.headerFooter;
    if (target?.kind && part.kind !== target.kind) continue;
    if (
      target?.sectionIndex !== undefined &&
      !part.references.some(
        (reference) => reference.sectionIndex === target.sectionIndex,
      )
    ) {
      continue;
    }
    if (
      target?.referenceType &&
      !part.references.some(
        (reference) => reference.type === target.referenceType,
      )
    ) {
      continue;
    }
    const normalized = normalizeStructureText(part.text);
    const headerFooterMatch =
      ruleSelector?.scopeKind === "header_footer" &&
      ruleSelector.textPattern
        ? normalizeStructureText(ruleSelector.textPattern)
        : match;
    if (!matchesStructureText(normalized, headerFooterMatch)) continue;
    const firstParagraph = part.paragraphs.find((paragraph) => paragraph.text);
    const firstCell = part.tables
      .flatMap((table) => table.cells)
      .find((cell) => cell.text);
    addCandidate(
      {
        scopeKind: "header_footer",
        label: `${part.kind === "header" ? "页眉" : "页脚"} · ${
          part.partName
        }`,
        text: part.text,
        textHash: part.textHash || hashStructureText(part.text),
        format: normalizeFormat(firstParagraph?.format || firstCell?.format),
        selector: {
          scopeKind: "header_footer",
          textPattern: part.text.slice(0, 240),
          textHash: part.textHash || hashStructureText(part.text),
          headerFooter: {
            kind: part.kind,
            sectionIndex: part.references[0]?.sectionIndex,
            partName: part.partName,
            referenceType: part.references[0]?.type,
          },
        },
      },
      1.5,
      normalized,
    );
  }

  for (const paragraph of structure.paragraphs) {
    if (ruleSelector && ruleSelector.scopeKind !== "paragraph") break;
    const normalized = normalizeStructureText(paragraph.text);
    if (!matchesStructureText(normalized, match)) continue;
    const headingPath = structureHeadingPath(structure, paragraph.index);
    addCandidate(
      {
        scopeKind: "paragraph",
        label: `段落 ${paragraph.index + 1} · ${
          paragraph.format.styleNames[0] || "Normal"
        }`,
        text: paragraph.text,
        textHash: paragraph.textHash || hashStructureText(paragraph.text),
        format: normalizeFormat(paragraph.format),
        paragraphIndex: paragraph.index,
        selector: {
          scopeKind: "paragraph",
          styleNames: paragraph.format.styleNames,
          headingPath,
          textPattern: paragraph.text,
          textHash: paragraph.textHash || hashStructureText(paragraph.text),
        },
      },
      2,
      normalized,
    );
  }

  for (const table of structure.tables) {
    if (
      ruleSelector &&
      !["table", "table_row", "table_cell"].includes(ruleSelector.scopeKind)
    ) {
      break;
    }
    const tableText = normalizeStructureText(
      table.cells.map((cell) => cell.text).join(" "),
    );
    if (matchesStructureText(tableText, match)) {
      addCandidate(
        tableAnchor(table, tableText),
        3,
        tableText,
      );
    }
    for (let rowIndex = 0; rowIndex < table.rows; rowIndex += 1) {
      const cells = table.cells.filter((cell) => cell.row === rowIndex);
      if (!cells.length) continue;
      const rowText = normalizeStructureText(
        cells.map((cell) => cell.text).join(" "),
      );
      if (!matchesStructureText(rowText, match)) continue;
      addCandidate(
        rowAnchor(table, rowIndex, rowText, cells),
        1,
        rowText,
      );
    }
    for (const cell of table.cells) {
      const cellText = normalizeStructureText(cell.text);
      if (!matchesStructureText(cellText, match)) continue;
      addCandidate(cellAnchor(table, cell, cellText), 0, cellText);
    }
  }

  for (const section of structure.sections || []) {
    if (ruleSelector && ruleSelector.scopeKind !== "section") break;
    const normalized = normalizeStructureText(section.text);
    if (!matchesStructureText(normalized, match)) continue;
    addCandidate(
      {
        scopeKind: "section",
        label: `第 ${section.index + 1} 节`,
        text: section.text,
        textHash: section.textHash || hashStructureText(section.text),
        format: { styleNames: [] },
        selector: {
          scopeKind: "section",
          sectionIndex: section.index,
          textPattern: section.text.slice(0, 240),
          textHash: section.textHash || hashStructureText(section.text),
        },
      },
      4,
      normalized,
    );
  }

  if (!candidates.length) {
    return {
      status: "not_found",
      candidateCount: 0,
      message: structure.truncated
        ? "Word 结构索引已截断，未找到可可靠确认的完整区域"
        : "AI 匹配原文跨越多个不连续结构块，未保存猜测性锚点",
    };
  }
  candidates.sort(
    (left, right) =>
      left.priority - right.priority ||
      left.textLength - right.textLength ||
      left.anchor.label.localeCompare(right.anchor.label, "zh-CN"),
  );
  const best = candidates[0];
  const sameBest = candidates.filter(
    (candidate) =>
      candidate.priority === best.priority &&
      candidate.textLength === best.textLength,
  );
  if (sameBest.length > 1) {
    return {
      status: "ambiguous",
      candidateCount: sameBest.length,
      message: `找到 ${sameBest.length} 个同样匹配的结构区域，未自动选择以避免误绑定`,
      candidates: sameBest.map((candidate) => candidate.anchor),
    };
  }
  return {
    status: "found",
    candidateCount: 1,
    message: `已定位到${best.anchor.label}`,
    anchor: best.anchor,
  };
}

function locateSelectorStructure(
  structure: TemplateRuleExampleStructure,
  selector?: TemplateRuleSelector,
): TemplateRuleStructureLocation | null {
  if (
    selector?.scopeKind !== "table" &&
    selector?.scopeKind !== "table_row" &&
    selector?.scopeKind !== "table_cell"
  ) {
    return null;
  }
  const ranked = rankTemplateRuleExampleTables(structure, selector);
  if (!ranked.length) {
    return {
      status: "not_found",
      candidateCount: 0,
      message: "没有找到与规则整表选择器结构相似的表格",
    };
  }
  const bestSimilarity = ranked[0].similarity;
  const best = ranked.filter(
    (candidate) => Math.abs(candidate.similarity - bestSimilarity) < 0.0001,
  );
  const anchors = best.flatMap(({ table }) => {
    if (selector.scopeKind === "table") {
      return [
        tableAnchor(
          table,
          normalizeStructureText(
            table.cells.map((cell) => cell.text).join(" "),
          ),
        ),
      ];
    }
    const rowIndex = rowIndexForSelector(
      table,
      selector,
      selector.textPattern || "",
    );
    if (rowIndex === null) return [];
    const rowCells = table.cells.filter((cell) => cell.row === rowIndex);
    if (!rowCells.length) return [];
    if (selector.scopeKind === "table_row") {
      return [
        rowAnchor(
          table,
          rowIndex,
          normalizeStructureText(
            rowCells.map((cell) => cell.text).join(" "),
          ),
          rowCells,
        ),
      ];
    }
    const targetHeaders = selector.table?.columnHeaderPath || [];
    const targetColumn =
      (selector.table?.relativeColumn ?? 0) * table.gridColumns;
    const pattern = normalizeStructureText(selector.textPattern || "");
    const textMatches = pattern
      ? rowCells.filter((cell) =>
          matchesStructureText(normalizeStructureText(cell.text), pattern),
        )
      : [];
    const cell = [...(textMatches.length ? textMatches : rowCells)].sort(
      (left, right) =>
        headerPathSimilarity(right.columnHeaderPath, targetHeaders) -
          headerPathSimilarity(left.columnHeaderPath, targetHeaders) ||
        Math.abs(left.startColumn - targetColumn) -
          Math.abs(right.startColumn - targetColumn) ||
        left.startColumn - right.startColumn,
    )[0];
    return cell
      ? [
          cellAnchor(
            table,
            cell,
            normalizeStructureText(cell.text),
          ),
        ]
      : [];
  });
  if (!anchors.length) {
    return {
      status: "not_found",
      candidateCount: 0,
      message: "无法从表结构 selector 唯一确定目标行或单元格",
    };
  }
  if (anchors.length > 1) {
    return {
      status: "ambiguous",
      candidateCount: anchors.length,
      message: `有 ${anchors.length} 张表具有相同整表结构，未自动选择`,
      candidates: anchors,
    };
  }
  return {
    status: "found",
    candidateCount: 1,
    message: `已按整表结构定位到${anchors[0].label}`,
    anchor: anchors[0],
  };
}

function locatePageSetupStructure(
  structure: TemplateRuleExampleStructure,
  selector?: TemplateRuleSelector,
): TemplateRuleStructureLocation | null {
  const sections = structure.sections || [];
  if (!sections.length) {
    return {
      status: "not_found",
      candidateCount: 0,
      message: "示例没有 Word 节和页面设置证据",
    };
  }
  const pattern = normalizeStructureText(selector?.textPattern || "");
  const matches =
    selector?.scopeKind === "section"
      ? sections.filter((section) => {
          if (
            selector.sectionIndex !== undefined &&
            section.index !== selector.sectionIndex
          ) {
            return false;
          }
          if (
            selector.textHash &&
            section.textHash &&
            selector.textHash !== section.textHash
          ) {
            return false;
          }
          return !pattern || matchesStructureText(section.text, pattern);
        })
      : sections;
  if (!matches.length) {
    return {
      status: "not_found",
      candidateCount: 0,
      message: "没有找到与页面版式规则对应的 Word 节",
    };
  }
  const candidates = matches.map(sectionAnchor);
  if (selector?.scopeKind === "section" && candidates.length > 1) {
    return {
      status: "ambiguous",
      candidateCount: candidates.length,
      message: `找到 ${candidates.length} 个候选节，未自动选择页面设置证据`,
      candidates,
    };
  }
  return {
    status: "found",
    candidateCount: candidates.length,
    message:
      candidates.length === 1
        ? `已定位到${candidates[0].label}`
        : `已定位到 ${candidates.length} 个节的页面设置`,
    anchor: candidates[0],
  };
}

function sectionAnchor(
  section: NonNullable<TemplateRuleExampleStructure["sections"]>[number],
): TemplateRuleStructureAnchor {
  const text = normalizeStructureText(section.text);
  const textHash = section.textHash || hashStructureText(text);
  return {
    scopeKind: "section",
    label: `第 ${section.index + 1} 节`,
    text,
    textHash,
    format: { styleNames: [] },
    selector: {
      scopeKind: "section",
      sectionIndex: section.index,
      textPattern: text.slice(0, 240),
      textHash,
    },
  };
}

export function rankTemplateRuleExampleTables(
  structure: TemplateRuleExampleStructure,
  selector: TemplateRuleSelector | undefined,
  minimumSimilarity = 0.55,
) {
  const target = selector?.table;
  const textPattern = normalizeStructureText(selector?.textPattern || "");
  return structure.tables
    .map((table) => {
      const text = normalizeStructureText(
        table.cells.map((cell) => cell.text).join(" "),
      );
      return {
        table,
        text,
        similarity: target ? tableStructureSimilarity(table, target) : 1,
      };
    })
    .filter(
      (candidate) =>
        candidate.similarity >= minimumSimilarity &&
        (!textPattern || matchesStructureText(candidate.text, textPattern)),
    )
    .sort(
      (left, right) =>
        right.similarity - left.similarity ||
        left.table.index - right.table.index,
    );
}

export function resolveTemplateRuleExampleFormat(
  structure: TemplateRuleExampleStructure | null | undefined,
  selector: TemplateRuleSelector,
  textPattern = "",
): ResolvedTemplateRuleFormat {
  if (!structure) {
    return {
      status: "missing",
      candidateCount: 0,
      message: "示例没有结构化格式证据",
    };
  }
  const pattern = normalizeStructureText(textPattern);
  if (selector.scopeKind === "content_control") {
    const controls = (structure.contentControls || []).filter((control) => {
      const target = selector.contentControl;
      if (!target) return true;
      if (target.nativeKey && control.nativeKey !== target.nativeKey) {
        return false;
      }
      if (target.tag && control.tag !== target.tag) return false;
      if (target.kind && control.kind !== target.kind) return false;
      if (target.blockKind && control.blockKind !== target.blockKind) {
        return false;
      }
      return (
        !pattern ||
        matchesStructureText(
          normalizeStructureText(control.ownText ?? control.text),
          pattern,
        )
      );
    });
    return resolvedFormatCandidates(
      controls.map((control) => ({
        label: `内容控件 · ${control.tag || control.alias || control.partName}`,
        format: control.format,
      })),
      "内容控件",
    );
  }
  if (selector.scopeKind === "header_footer") {
    const target = selector.headerFooter;
    const parts = (structure.headerFooters || []).filter((part) => {
      if (target?.kind && part.kind !== target.kind) return false;
      if (
        target?.partName &&
        !target.partName.startsWith("runtime:") &&
        part.partName !== target.partName &&
        !part.partName.startsWith("runtime:")
      ) {
        return false;
      }
      if (
        target?.sectionIndex !== undefined &&
        !part.references.some(
          (reference) => reference.sectionIndex === target.sectionIndex,
        )
      ) {
        return false;
      }
      if (
        target?.referenceType &&
        !part.references.some(
          (reference) =>
            reference.type === target.referenceType &&
            (target.sectionIndex === undefined ||
              reference.sectionIndex === target.sectionIndex),
        )
      ) {
        return false;
      }
      return !pattern || matchesStructureText(normalizeStructureText(part.text), pattern);
    });
    return resolvedFormatCandidates(
      parts.map((part) => ({
        label: `${part.kind === "header" ? "页眉" : "页脚"} · ${part.partName}`,
        format: combineFormats([
          ...part.paragraphs.map((paragraph) => paragraph.format),
          ...part.tables.flatMap((table) =>
            table.cells.map((cell) => cell.format),
          ),
        ]),
      })),
      "页眉页脚",
    );
  }
  if (selector.scopeKind === "paragraph") {
    const paragraphs = structure.paragraphs.filter((paragraph) => {
      const normalized = normalizeStructureText(paragraph.text);
      const textMatches =
        !pattern ||
        normalized === pattern ||
        normalized.includes(pattern) ||
        (Boolean(selector.textPattern) &&
          normalized.includes(normalizeStructureText(selector.textPattern || "")));
      const styleMatches =
        !selector.styleNames?.length ||
        selector.styleNames.some((style) =>
          paragraph.format.styleNames.includes(style),
        );
      return textMatches && styleMatches;
    });
    return resolvedFormatCandidates(
      paragraphs.map((paragraph) => ({
        label: `段落 ${paragraph.index + 1}`,
        format: paragraph.format,
      })),
      "段落",
    );
  }
  if (
    selector.scopeKind === "table" ||
    selector.scopeKind === "table_row" ||
    selector.scopeKind === "table_cell"
  ) {
    const ranked = rankTemplateRuleExampleTables(structure, selector);
    if (!ranked.length) {
      return {
        status: "missing",
        candidateCount: 0,
        message: "没有找到与规则选择器结构相似的表格",
      };
    }
    const table = ranked[0].table;
    if (selector.scopeKind === "table") {
      return {
        status: "found",
        candidateCount: ranked.length,
        message: `已解析表格${table.index + 1}格式`,
        label: tableDisplayLabel(table),
        format: combineFormats(table.cells.map((cell) => cell.format)),
      };
    }
    if (selector.scopeKind === "table_row") {
      const rowIndex = rowIndexForSelector(table, selector, pattern);
      if (rowIndex === null) {
        return {
          status: "ambiguous",
          candidateCount: 0,
          message: "无法唯一确定规则目标表格行",
        };
      }
      return {
        status: "found",
        candidateCount: 1,
        message: `已解析表格${table.index + 1}第 ${rowIndex + 1} 行格式`,
        label: `${tableDisplayLabel(table)} · 第 ${rowIndex + 1} 行`,
        format: combineFormats(
          table.cells
            .filter((cell) => cell.row === rowIndex)
            .map((cell) => cell.format),
        ),
      };
    }
    const cells = cellsForSelector(table, selector, pattern);
    return resolvedFormatCandidates(
      cells.map((cell) => ({
        label: `${tableDisplayLabel(table)} · 第 ${cell.row + 1} 行第 ${
          cell.column + 1
        } 个单元格`,
        format: cell.format,
      })),
      "单元格",
    );
  }
  if (selector.scopeKind === "section") {
    const section = structure.sections?.[selector.sectionIndex || 0];
    if (!section) {
      return {
        status: "missing",
        candidateCount: 0,
        message: "示例没有对应的节格式证据",
      };
    }
    return {
      status: "found",
      candidateCount: 1,
      message: `已解析第 ${section.index + 1} 节格式范围`,
      label: `第 ${section.index + 1} 节`,
      format: combineFormats(
        structure.paragraphs
          .filter((paragraph) =>
            normalizeStructureText(section.text).includes(
              normalizeStructureText(paragraph.text),
            ),
          )
          .map((paragraph) => paragraph.format),
      ),
    };
  }
  return {
    status: "missing",
    candidateCount: 0,
    message: "该规则作用域没有可核验的区域格式",
  };
}

export function summarizeTemplateRuleStructureForAi(
  structure: TemplateRuleExampleStructure,
  profile: "proposal" | "evaluation" | "full" = "full",
  selector?: TemplateRuleSelector,
) {
  const limits =
    profile === "proposal"
      ? {
          paragraphs: 4,
          tables: 2,
          cells: 6,
          controls: 4,
          headerFooters: 2,
          sections: 4,
          characters: 160,
        }
      : profile === "evaluation"
        ? {
            paragraphs: 8,
            tables: 3,
            cells: 10,
            controls: 8,
            headerFooters: 4,
            sections: 8,
            characters: 240,
          }
        : {
            paragraphs: 8,
            tables: 4,
            cells: 16,
            controls: 12,
            headerFooters: 8,
            sections: 16,
            characters: 240,
          };
  const tableCandidates =
    selector?.scopeKind === "table" ||
    selector?.scopeKind === "table_row" ||
    selector?.scopeKind === "table_cell"
      ? rankTemplateRuleExampleTables(structure, selector).map(
          (candidate) => candidate.table,
        )
      : structure.tables;
  const selectedTables = (
    tableCandidates.length ? tableCandidates : structure.tables
  ).slice(0, limits.tables);
  return {
    schemaVersion: structure.schemaVersion,
    truncated: structure.truncated,
    paragraphs: structure.paragraphs.slice(0, limits.paragraphs).map((paragraph) => ({
      index: paragraph.index,
      text: paragraph.text.slice(0, limits.characters),
      headingLevel: paragraph.headingLevel,
      format: normalizeFormat(paragraph.format),
    })),
    tables: selectedTables.map((table) => ({
      index: table.index,
      depth: table.depth || 0,
      parent: table.parent,
      path: table.path,
      nestedTableIndexes: table.nestedTableIndexes,
      directNestedTableCount: table.directNestedTableCount,
      descendantTableCount: table.descendantTableCount,
      rows: table.rows,
      gridColumns: table.gridColumns,
      headerRowCount: table.headerRowCount,
      repeatHeader: table.repeatHeader,
      nestedTableCount: table.nestedTableCount || 0,
      headerCells: table.headerCells.slice(0, profile === "proposal" ? 12 : 16),
      rowCellCounts: table.rowCellCounts.slice(0, profile === "proposal" ? 12 : 20),
      mergePattern: table.mergePattern.slice(0, profile === "proposal" ? 12 : 20),
      sampleCells: table.cells
        .filter((cell) => cell.text)
        .filter(
          (cell) =>
            cell.row < Math.max(1, table.headerRowCount) ||
            cell.row % Math.max(1, Math.floor(table.rows / 4)) === 0,
        )
        .slice(0, limits.cells)
        .map((cell) => ({
          row: cell.row,
          column: cell.column,
          startColumn: cell.startColumn,
          gridSpan: cell.gridSpan,
          verticalMerge: cell.verticalMerge,
          verticalMergeValue: cell.verticalMergeValue,
          rowSpan: cell.rowSpan,
          text: cell.text.slice(0, limits.characters),
          columnHeaderPath: cell.columnHeaderPath,
          format: normalizeFormat(cell.format),
        })),
    })),
    contentControls: (structure.contentControls || [])
      .slice(0, limits.controls)
      .map((control) => ({
        partName: control.partName,
        depth: control.depth || 0,
        parentIndex: control.parentIndex ?? null,
        childCount: control.childIndexes?.length || 0,
        descendantCount: control.descendantCount || 0,
        path: control.path || [],
        tag: control.tag,
        alias: control.alias,
        kind: control.kind,
        blockKind: control.blockKind,
        ownText: (control.ownText ?? control.text).slice(0, limits.characters),
        aggregateText: control.text.slice(0, limits.characters),
        format: normalizeFormat(control.format),
      })),
    headerFooters: (structure.headerFooters || []).slice(0, limits.headerFooters).map((part) => ({
      partName: part.partName,
      kind: part.kind,
      references: part.references,
      text: part.text.slice(0, profile === "proposal" ? 400 : 1_000),
      paragraphCount: part.paragraphs.length,
      tableCount: part.tables.length,
      contentControlCount: part.contentControls.length,
      truncated: part.truncated,
      sampleCells: part.tables
        .flatMap((table) => table.cells)
        .filter((cell) => cell.text)
        .slice(0, profile === "proposal" ? 3 : 8)
        .map((cell) => ({
          row: cell.row,
          column: cell.column,
          text: cell.text.slice(0, limits.characters),
          format: normalizeFormat(cell.format),
        })),
    })),
    sections: (structure.sections || []).slice(0, limits.sections).map((section) => ({
      index: section.index,
      text: section.text.slice(0, profile === "proposal" ? 400 : 1_000),
      headerParts: section.headers.map((header) => ({
        type: header.type,
        partName: header.partName,
      })),
      footerParts: section.footers.map((footer) => ({
        type: footer.type,
        partName: footer.partName,
      })),
    })),
  };
}

function locateAssertionStructure(
  structure: TemplateRuleExampleStructure,
  assertions: TemplateRuleAssertion[],
  ruleSelector?: TemplateRuleSelector,
): TemplateRuleStructureLocation | null {
  const requiredColumns = assertions.find(
    (assertion) => assertion.kind === "required_columns",
  );
  if (requiredColumns?.kind === "required_columns") {
    const required = requiredColumns.columns.map(normalizeRuleToken);
    const matches = rankTemplateRuleExampleTables(
      structure,
      ruleSelector,
    )
      .map((candidate) => candidate.table)
      .filter((table) => {
        const headers = table.headerCells.map(normalizeRuleToken);
        return required.every((column) => headers.includes(column));
      });
    if (matches.length === 1) {
      const table = matches[0];
      const text = normalizeStructureText(
        table.cells.map((cell) => cell.text).join(" "),
      );
      return {
        status: "found",
        candidateCount: 1,
        message: `已按必需列定位到表格${table.index + 1}`,
        anchor: tableAnchor(table, text),
      };
    }
    if (matches.length > 1) {
      return {
        status: "ambiguous",
        candidateCount: matches.length,
        message: `有 ${matches.length} 张表都包含全部必需列，未自动选择`,
        candidates: matches.map((table) =>
          tableAnchor(
            table,
            normalizeStructureText(table.cells.map((cell) => cell.text).join(" ")),
          ),
        ),
      };
    }
  }
  return null;
}

function resolvedFormatCandidates(
  candidates: Array<{ label: string; format: TemplateRuleExampleFormat }>,
  targetLabel: string,
): ResolvedTemplateRuleFormat {
  if (!candidates.length) {
    return {
      status: "missing",
      candidateCount: 0,
      message: `没有找到与规则${targetLabel}选择器匹配的格式证据`,
    };
  }
  const fingerprints = new Set(
    candidates.map((candidate) =>
      JSON.stringify(normalizeFormat(candidate.format)),
    ),
  );
  if (candidates.length > 1 && fingerprints.size > 1) {
    return {
      status: "ambiguous",
      candidateCount: candidates.length,
      message: `找到 ${candidates.length} 个格式不同的${targetLabel}，无法自动判定`,
    };
  }
  const candidate = candidates[0];
  return {
    status: "found",
    candidateCount: candidates.length,
    message:
      candidates.length === 1
        ? `已解析${targetLabel}格式`
        : `已确认 ${candidates.length} 个${targetLabel}格式一致`,
    label: candidate.label,
    format: normalizeFormat(candidate.format),
  };
}

function cellsForSelector(
  table: TemplateRuleExampleTable,
  selector: TemplateRuleSelector,
  pattern: string,
) {
  const matchingText = pattern
    ? table.cells.filter((cell) =>
        matchesStructureText(normalizeStructureText(cell.text), pattern),
      )
    : table.cells.filter((cell) => cell.text);
  const base = matchingText.length ? matchingText : table.cells;
  const headerPath = selector.table?.columnHeaderPath || [];
  if (headerPath.length) {
    const normalizedTargets = headerPath.map(normalizeRuleToken);
    const matchingHeaders = base.filter((cell) =>
      cell.columnHeaderPath
        .map(normalizeRuleToken)
        .some((header) => normalizedTargets.includes(header)),
    );
    if (matchingHeaders.length) return matchingHeaders;
  }
  if (selector.table?.relativeColumn !== undefined) {
    const target = selector.table.relativeColumn * table.gridColumns;
    return [...base].sort(
      (left, right) =>
        Math.abs(left.startColumn - target) -
          Math.abs(right.startColumn - target) ||
        left.row - right.row,
    );
  }
  return base;
}

function rowIndexForSelector(
  table: TemplateRuleExampleTable,
  selector: TemplateRuleSelector,
  pattern: string,
) {
  if (pattern) {
    const rows = Array.from({ length: table.rows }, (_, rowIndex) =>
      table.cells
        .filter((cell) => cell.row === rowIndex)
        .map((cell) => cell.text)
        .join(" "),
    )
      .map((text, rowIndex) => ({
        rowIndex,
        normalized: normalizeStructureText(text),
      }))
      .filter((row) => matchesStructureText(row.normalized, pattern));
    if (rows.length === 1) return rows[0].rowIndex;
    if (rows.length > 1) return null;
  }
  const relativeRow = selector.table?.relativeRow || 0;
  return Math.min(
    Math.max(table.headerRowCount + relativeRow, 0),
    table.rows - 1,
  );
}

function combineFormats(formats: Array<TemplateRuleExampleFormat | undefined>) {
  const present = formats.filter(
    (format): format is TemplateRuleExampleFormat => Boolean(format),
  );
  if (!present.length) {
    return { styleNames: [], runs: [] } satisfies TemplateRuleExampleFormat;
  }
  const styleNames = Array.from(
    new Set(present.flatMap((format) => format.styleNames)),
  );
  const firstDefined = <T>(
    values: Array<T | undefined>,
  ): T | undefined => values.find((value) => value !== undefined);
  const fontFamilies = new Set(
    present
      .flatMap((format) => [
        format.fontFamily,
        ...(format.runs || []).map((run) => run.fontFamily),
      ])
      .filter((value): value is string => Boolean(value)),
  );
  const sizes = new Set(
    present
      .flatMap((format) => [
        format.sizePt,
        ...(format.runs || []).map((run) => run.sizePt),
      ])
      .filter(
        (value): value is number =>
          typeof value === "number" && Number.isFinite(value),
      ),
  );
  const lineSpacings = new Set(
    present
      .map((format) => format.lineSpacing)
      .filter(
        (value): value is number =>
          typeof value === "number" && Number.isFinite(value),
      ),
  );
  const boldValues = new Set(
    present
      .flatMap((format) => [
        format.bold,
        ...(format.runs || []).map((run) => run.bold),
      ])
      .filter((value): value is boolean => typeof value === "boolean"),
  );
  const italicValues = new Set(
    present
      .flatMap((format) => [
        format.italic,
        ...(format.runs || []).map((run) => run.italic),
      ])
      .filter((value): value is boolean => typeof value === "boolean"),
  );
  return {
    styleNames,
    fontFamily: fontFamilies.size === 1 ? [...fontFamilies][0] : undefined,
    sizePt: sizes.size === 1 ? [...sizes][0] : undefined,
    bold: boldValues.size === 1 ? [...boldValues][0] : undefined,
    italic: italicValues.size === 1 ? [...italicValues][0] : undefined,
    lineSpacing:
      lineSpacings.size === 1 ? [...lineSpacings][0] : undefined,
    alignment: firstDefined(present.map((format) => format.alignment)),
    mixedFormat:
      present.some((format) => format.mixedFormat) ||
      fontFamilies.size > 1 ||
      sizes.size > 1 ||
      boldValues.size > 1 ||
      italicValues.size > 1 ||
      lineSpacings.size > 1,
    runs: present.flatMap((format) => format.runs || []).slice(0, 80),
  } satisfies TemplateRuleExampleFormat;
}

function tableStructureSimilarity(
  table: TemplateRuleExampleTable,
  target: NonNullable<TemplateRuleSelector["table"]>,
) {
  let score = 0;
  let total = 0;
  if (target.gridColumns) {
    total += 3;
    const difference = Math.abs(table.gridColumns - target.gridColumns);
    score += difference === 0 ? 3 : difference <= 1 ? 2 : 0;
  }
  if (target.rows) {
    total += 2;
    const difference = Math.abs(table.rows - target.rows);
    score += difference === 0 ? 2 : difference <= 2 ? 1 : 0;
  }
  if (target.headerRowCount) {
    total += 2;
    score +=
      table.headerRowCount === target.headerRowCount
        ? 2
        : Math.abs(table.headerRowCount - target.headerRowCount) <= 1
          ? 1
          : 0;
  }
  const targetHeaders = Array.from(
    new Set(
      [...(target.headerCells || []), ...(target.columnHeaderPath || [])]
        .map(normalizeRuleToken)
        .filter(Boolean),
    ),
  );
  if (targetHeaders.length) {
    total += 4;
    const actualHeaders = new Set(
      [
        ...table.headerCells,
        ...table.cells.flatMap((cell) => cell.columnHeaderPath),
      ]
        .map(normalizeRuleToken)
        .filter(Boolean),
    );
    const overlap = targetHeaders.filter((header) =>
      actualHeaders.has(header),
    ).length;
    score += (4 * overlap) / targetHeaders.length;
  }
  if (target.mergePattern?.length) {
    total += 3;
    const compared = Math.min(
      target.mergePattern.length,
      table.mergePattern.length,
    );
    const matches = Array.from({ length: compared }, (_, index) =>
      target.mergePattern?.[index] === table.mergePattern[index],
    ).filter(Boolean).length;
    score += compared ? (3 * matches) / compared : 0;
  }
  if (target.rowCellCounts?.length) {
    total += 1;
    const compared = Math.min(
      target.rowCellCounts.length,
      table.rowCellCounts.length,
    );
    const matches = Array.from({ length: compared }, (_, index) =>
      target.rowCellCounts?.[index] === table.rowCellCounts[index],
    ).filter(Boolean).length;
    score += compared ? matches / compared : 0;
  }
  if (target.nestedPath?.length) {
    total += 4;
    const actualPath = table.path || [];
    const matches =
      actualPath.length === target.nestedPath.length &&
      target.nestedPath.every((expected, index) => {
        const actual = actualPath[index];
        return (
          actual &&
          (expected.cellTextHash
            ? actual.cellTextHash === expected.cellTextHash
            : actual.startColumn === expected.startColumn) &&
          actual.childTableOrdinal === expected.childTableOrdinal
        );
      });
    score += matches ? 4 : 0;
  }
  return total > 0 ? score / total : 1;
}

function headerPathSimilarity(left: string[], right: string[]) {
  if (!left.length || !right.length) return left.length === right.length ? 1 : 0;
  const leftTokens = new Set(left.map(normalizeRuleToken).filter(Boolean));
  const rightTokens = new Set(right.map(normalizeRuleToken).filter(Boolean));
  if (!leftTokens.size || !rightTokens.size) return 0;
  const overlap = [...leftTokens].filter((token) => rightTokens.has(token)).length;
  return (2 * overlap) / (leftTokens.size + rightTokens.size);
}

export function formatTemplateRuleStructureLocation(
  location: TemplateRuleStructureLocation | null | undefined,
) {
  if (!location) return "";
  if (location.status === "found" && location.anchor) {
    const format = location.anchor.format;
    const style = [
      format.fontFamily,
      format.sizePt ? `${format.sizePt}pt` : "",
      format.bold ? "加粗" : "",
      format.lineSpacing ? `行距 ${format.lineSpacing}` : "",
      format.mixedFormat ? "混合格式" : "",
      (format.runs?.length || 0) > 1 ? `${format.runs?.length} runs` : "",
    ]
      .filter(Boolean)
      .join(" · ");
    const styleLabel =
      location.anchor.scopeKind === "table" && style
        ? `首格样式 ${style}`
        : style;
    return `${location.anchor.label}${styleLabel ? ` · ${styleLabel}` : ""}`;
  }
  return location.message;
}

function cellAnchor(
  table: TemplateRuleExampleTable,
  cell: TemplateRuleExampleCell,
  text: string,
): TemplateRuleStructureAnchor {
  const columnHeaderPath = cell.columnHeaderPath.slice(-4);
  return {
    scopeKind: "table_cell",
    label: `${tableDisplayLabel(table)} · 第 ${cell.row + 1} 行第 ${
      cell.column + 1
    } 个单元格`,
    text,
    textHash: cell.textHash || hashStructureText(text),
    format: normalizeFormat(cell.format),
    tableIndex: table.index,
    rowIndex: cell.row,
    columnIndex: cell.column,
    startColumn: cell.startColumn,
    columnHeaderPath,
    selector: {
      scopeKind: "table_cell",
      textPattern: text,
      textHash: cell.textHash || hashStructureText(text),
      table: tableSelectorFields(table, cell.row, cell.startColumn, {
        cellGridSpan: cell.gridSpan,
        verticalMerge: cell.verticalMerge,
        verticalMergeValue: cell.verticalMergeValue,
        rowSpan: cell.rowSpan,
        columnHeaderPath,
      }),
    },
  };
}

function rowAnchor(
  table: TemplateRuleExampleTable,
  rowIndex: number,
  text: string,
  cells: TemplateRuleExampleCell[],
): TemplateRuleStructureAnchor {
  const first = cells[0];
  return {
    scopeKind: "table_row",
    label: `${tableDisplayLabel(table)} · 第 ${rowIndex + 1} 行`,
    text,
    textHash: hashStructureText(text),
    format: normalizeFormat(first?.format),
    tableIndex: table.index,
    rowIndex,
    startColumn: first?.startColumn ?? 0,
    selector: {
      scopeKind: "table_row",
      textPattern: text.slice(0, 240),
      textHash: hashStructureText(text),
      table: tableSelectorFields(table, rowIndex, first?.startColumn ?? 0, {
          cellGridSpan: first?.gridSpan,
          verticalMerge: first?.verticalMerge,
          verticalMergeValue: first?.verticalMergeValue,
          rowSpan: first?.rowSpan,
          columnHeaderPath: first?.columnHeaderPath.slice(-4),
        }),
    },
  };
}

function tableAnchor(
  table: TemplateRuleExampleTable,
  text: string,
): TemplateRuleStructureAnchor {
  const firstCell = table.cells.find((cell) => cell.text) || table.cells[0];
  return {
    scopeKind: "table",
    label: `${tableDisplayLabel(table)} · ${table.rows} 行 × ${
      table.gridColumns
    } 列`,
    text,
    textHash: hashStructureText(text),
    format: normalizeFormat(firstCell?.format),
    tableIndex: table.index,
    selector: {
      scopeKind: "table",
      textPattern: text.slice(0, 240),
      textHash: hashStructureText(text),
      table: tableSelectorFields(table, 0, 0),
    },
  };
}

function tableDisplayLabel(table: TemplateRuleExampleTable) {
  if (!table.parent) return `表格${table.index + 1}`;
  return `表格${table.parent.tableIndex + 1} · 第 ${
    table.parent.row + 1
  } 行第 ${table.parent.column + 1} 列内嵌表格${
    (table.parent.childTableOrdinal || 0) + 1
  }（表格${table.index + 1}）`;
}

function tableSelectorFields(
  table: TemplateRuleExampleTable,
  rowIndex: number,
  startColumn: number,
  cell?: {
    cellGridSpan?: number;
    verticalMerge?: boolean;
    verticalMergeValue?: "restart" | "continue";
    rowSpan?: number;
    columnHeaderPath?: string[];
  },
): NonNullable<TemplateRuleSelector["table"]> {
  return {
    rows: table.rows,
    columns: table.gridColumns,
    gridColumns: table.gridColumns,
    headerCells: table.headerCells,
    headerRowCount: table.headerRowCount,
    rowCellCounts: table.rowCellCounts,
    rowGridSpans: table.rowGridSpans,
    mergePattern: table.mergePattern,
    repeatHeader: table.repeatHeader,
    rowRole:
      rowIndex < table.headerRowCount
        ? "header"
        : rowIndex >= table.rows - 1
          ? "footer"
          : "body",
    relativeRow: Math.max(0, rowIndex - table.headerRowCount),
    relativeColumn:
      table.gridColumns > 0
        ? Number((startColumn / table.gridColumns).toFixed(4))
        : undefined,
    cellGridSpan: cell?.cellGridSpan,
    verticalMerge: cell?.verticalMerge,
    verticalMergeValue: cell?.verticalMergeValue,
    rowSpan: cell?.rowSpan,
    tableDepth: table.depth || 0,
    nestedPath: table.path,
    columnHeaderPath: cell?.columnHeaderPath || table.headerCells.slice(0, 4),
  };
}

function structureHeadingPath(
  structure: TemplateRuleExampleStructure,
  paragraphIndex: number,
) {
  const path: Array<{ level: number; text: string }> = [];
  for (const paragraph of structure.paragraphs) {
    if (paragraph.index > paragraphIndex) break;
    const level = paragraph.headingLevel;
    if (!level) continue;
    while (path.length && path[path.length - 1].level >= level) {
      path.pop();
    }
    path.push({ level, text: paragraph.text });
  }
  return path.map((item) => item.text).slice(-6);
}

function normalizeFormat(
  format: TemplateRuleExampleFormat | null | undefined,
): TemplateRuleExampleFormat {
  return {
    styleNames: Array.isArray(format?.styleNames)
      ? format.styleNames.filter(Boolean).slice(0, 8)
      : [],
    fontFamily: format?.fontFamily || undefined,
    sizePt:
      typeof format?.sizePt === "number" && Number.isFinite(format.sizePt)
        ? format.sizePt
        : undefined,
    bold: typeof format?.bold === "boolean" ? format.bold : undefined,
    italic: typeof format?.italic === "boolean" ? format.italic : undefined,
    lineSpacing:
      typeof format?.lineSpacing === "number" &&
      Number.isFinite(format.lineSpacing)
        ? format.lineSpacing
        : undefined,
    alignment: format?.alignment || undefined,
    mixedFormat:
      typeof format?.mixedFormat === "boolean"
        ? format.mixedFormat
        : undefined,
    formatFingerprint: format?.formatFingerprint || undefined,
    runs: Array.isArray(format?.runs)
      ? format.runs.slice(0, 40).map((run) => ({
          text: run.text.slice(0, 240),
          fontFamily: run.fontFamily || undefined,
          sizePt:
            typeof run.sizePt === "number" && Number.isFinite(run.sizePt)
              ? run.sizePt
              : undefined,
          bold: typeof run.bold === "boolean" ? run.bold : undefined,
          italic: typeof run.italic === "boolean" ? run.italic : undefined,
        }))
      : undefined,
  };
}

function matchesStructureText(candidate: string, match: string) {
  return candidate === match || candidate.includes(match);
}

function normalizeStructureText(value: string) {
  return value.normalize("NFKC").replace(/\s+/g, " ").trim();
}

function normalizeRuleToken(value: string) {
  return normalizeStructureText(value).toLocaleLowerCase("en-US");
}

function hashStructureText(value: string) {
  let hash = 0x811c9dc5;
  for (const character of normalizeStructureText(value)) {
    hash ^= character.codePointAt(0) || 0;
    hash = Math.imul(hash, 0x01000193);
  }
  return (hash >>> 0).toString(16).padStart(8, "0");
}
