import type {
  TemplateRule,
  TemplateRuleSet,
  WorkspaceTemplateRecord,
} from "@/utils/workspace-store";

export function templateRuleSourceLabel(source: TemplateRule["source"]) {
  return {
    manual: "固定规则",
    template_scan: "AI 扫描",
    selection_ai: "选区 AI",
    examples: "示例学习",
  }[source];
}

export function templateRuleEvaluatorLabel(
  evaluator: TemplateRule["evaluator"],
) {
  return {
    deterministic: "确定性",
    semantic: "语义",
    hybrid: "混合",
  }[evaluator];
}

export function templateRuleScopeLabel(scope: TemplateRule["scope"]) {
  return {
    single_region: "仅当前区域",
    similar_regions: "所有相似区域",
    section: "指定节",
    document: "整篇文档",
  }[scope];
}

export function templateRuleCategoryLabel(category: TemplateRule["category"]) {
  return {
    format: "格式",
    page: "页面",
    structure: "结构",
    table: "表格",
    content: "内容",
    semantic: "语义",
  }[category];
}

export function templateRuleSeverityLabel(
  severity: TemplateRule["severity"],
) {
  return {
    info: "提示",
    warning: "警告",
    error: "错误",
  }[severity];
}

export function templateRuleVerificationLabel(
  status: TemplateRule["verification"]["status"],
) {
  return {
    unverified: "未验证",
    anchor_passed: "锚点通过",
    passed: "验证通过",
    failed: "验证失败",
    stale: "待重测",
  }[status];
}

export function templateRuleSetStatusLabel(
  status: TemplateRuleSet["status"],
) {
  return {
    draft: "草案",
    active: "生效中",
    stale: "待重验",
  }[status];
}

export function templateRuleAssertionSummary(rule: TemplateRule) {
  if (!rule.assertions.length) return "条件：待配置";
  return `条件：${rule.assertions
    .map((assertion) => {
      if (assertion.kind === "font") {
        return [
          assertion.fontFamily,
          assertion.sizePt ? `${assertion.sizePt}pt` : "",
          assertion.bold === undefined
            ? ""
            : assertion.bold
              ? "粗体"
              : "非粗体",
        ]
          .filter(Boolean)
          .join(" ");
      }
      if (assertion.kind === "page_setup") return "页面版式";
      if (assertion.kind === "required_sections") {
        return `必需章节 ${assertion.sections.join("、")}`;
      }
      if (assertion.kind === "required_columns") {
        return `必需列 ${assertion.columns.join("、")}`;
      }
      if (assertion.kind === "owner_deadline_required") {
        return "责任人与时限";
      }
      if (assertion.kind === "line_spacing") {
        return `行距 ${assertion.value}`;
      }
      if (assertion.kind === "max_chars") {
        return `最多 ${assertion.value} 字`;
      }
      return assertion.instruction;
    })
    .join("；")}`;
}

export function templateRuleSelectorSummary(rule: TemplateRule) {
  const selector = rule.selector;
  const scope = templateRuleScopeLabel(rule.scope);
  if (selector.scopeKind === "document") return `${scope} · 整篇文档`;
  if (selector.scopeKind === "section") {
    return `${scope} · 第 ${(selector.sectionIndex || 0) + 1} 节`;
  }
  if (selector.scopeKind === "header_footer") {
    return `${scope} · ${
      selector.headerFooter?.kind === "footer" ? "页脚" : "页眉"
    } · 第 ${(selector.headerFooter?.sectionIndex || 0) + 1} 节`;
  }
  if (selector.scopeKind === "content_control") {
    const name =
      selector.contentControl?.tag ||
      selector.contentControl?.alias ||
      selector.contentControl?.nativeKey ||
      "内容控件";
    return `${scope} · ${name}`;
  }
  if (
    selector.scopeKind === "table" ||
    selector.scopeKind === "table_row" ||
    selector.scopeKind === "table_cell"
  ) {
    const label = {
      table: "表格",
      table_row: "表格行",
      table_cell: "单元格",
    }[selector.scopeKind];
    const headers = selector.table?.headerCells?.slice(0, 4).join(" / ");
    return `${scope} · ${label}${headers ? ` · 表头 ${headers}` : ""}`;
  }
  const styles = selector.styleNames?.slice(0, 3).join(" / ");
  return `${scope} · 段落${styles ? ` · ${styles}` : ""}`;
}

export function templateDisplayName(template: WorkspaceTemplateRecord) {
  return template.name.replace(/\.(docx|xlsx|pptx|pdf)$/i, "");
}

export function formatWorkspaceDate(timestamp: number) {
  return new Intl.DateTimeFormat("zh-CN", {
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  }).format(new Date(timestamp));
}

export function formatWorkspaceShortDate(timestamp: number) {
  return new Intl.DateTimeFormat("zh-CN", {
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  }).format(new Date(timestamp));
}
