export type WriterFormat = "report" | "plan" | "minutes";

export type WriterBlock =
  | { kind: "title"; text: string }
  | { kind: "subtitle"; text: string }
  | { kind: "heading"; text: string }
  | { kind: "paragraph"; text: string }
  | { kind: "bullets"; items: string[] }
  | { kind: "steps"; items: string[] }
  | {
      kind: "revision";
      target: string;
      original: string;
      replacement: string;
      reason: string;
      severity: "high" | "medium" | "low";
      sourceRef?: string;
    }
  | {
      kind: "table";
      headers: string[];
      rows: string[][];
    }
  | {
      kind: "table_operation";
      table: number;
      operation:
        | "add_row"
        | "remove_row"
        | "add_column"
        | "remove_column"
        | "set_cell";
      position?: number;
      row?: number;
      column?: number;
      text?: string;
      reason: string;
      sourceRef?: string;
    }
  | {
      kind: "content_control";
      control: number;
      tag: string;
      anchor?: string;
      value: string;
      reason: string;
      sourceRef?: string;
    };

export interface WriterProgress {
  current: number;
  total: number;
  label: string;
}

const BODY_FONT =
  '"Microsoft YaHei","微软雅黑","PingFang SC","Noto Sans CJK SC",Arial,sans-serif';

const formatNames: Record<WriterFormat, string> = {
  report: "研究报告",
  plan: "实施方案",
  minutes: "会议纪要",
};

export function getWriterFormatName(format: WriterFormat) {
  return formatNames[format];
}

export function createWritingPlan(
  topic: string,
  format: WriterFormat,
): WriterBlock[] {
  // Demo provider: this keeps the streaming interaction fully local. A model
  // endpoint can replace this function with an async block stream without
  // changing the editor insertion loop.
  const cleanTopic = topic.trim();
  const today = new Intl.DateTimeFormat("zh-CN", {
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
  }).format(new Date());

  const subtitle: WriterBlock = {
    kind: "subtitle",
    text: `${formatNames[format]}  |  AI 光标写作  |  ${today}`,
  };

  if (format === "minutes") {
    return [
      { kind: "title", text: cleanTopic },
      subtitle,
      {
        kind: "paragraph",
        text: `本纪要围绕“${cleanTopic}”整理讨论结论、行动事项和后续检查点，供参会人员确认并在后续工作中执行。`,
      },
      { kind: "heading", text: "会议目标" },
      {
        kind: "paragraph",
        text: "本次会议需要确认工作范围、当前阻碍、责任人以及下一阶段的时间安排。会议结论以可执行事项为准，未形成一致意见的内容继续保留待确认状态。",
      },
      { kind: "heading", text: "主要结论" },
      {
        kind: "bullets",
        items: [
          `围绕“${cleanTopic}”先完成最小可用版本，验证真实流程后再扩大范围。`,
          "涉及数据、权限和外部依赖的事项，应在上线前完成明确的责任人和验收标准。",
          "每项行动必须包含负责人、截止时间和可检查的完成标准。",
        ],
      },
      { kind: "heading", text: "行动事项" },
      {
        kind: "table",
        headers: ["事项", "负责人", "截止时间", "完成标准"],
        rows: [
          ["确认范围与优先级", "待指定", "本周", "形成签字确认的范围清单"],
          ["完成技术验证", "待指定", "下一检查点", "关键场景测试通过"],
          ["整理风险与依赖", "待指定", "上线前", "每项风险有负责人和处置方案"],
        ],
      },
      { kind: "heading", text: "待确认事项" },
      {
        kind: "steps",
        items: [
          "确认最终使用范围和首批试点用户。",
          "确认数据来源、权限边界和审计要求。",
          "确定下一次检查时间并复盘行动事项。",
        ],
      },
      {
        kind: "paragraph",
        text: "下一次检查以行动事项是否形成可验证结果为准，不以会议讨论次数作为完成依据。",
      },
    ];
  }

  if (format === "plan") {
    return [
      { kind: "title", text: cleanTopic },
      subtitle,
      { kind: "heading", text: "目标与范围" },
      {
        kind: "paragraph",
        text: `本方案用于推进“${cleanTopic}”。首期范围聚焦高频场景、明确数据和权限边界，并以可量化的结果决定是否扩大实施范围。`,
      },
      { kind: "heading", text: "总体思路" },
      {
        kind: "bullets",
        items: [
          "先验证真实业务闭环，再扩展功能和用户范围。",
          "客户端负责交互体验，服务端只承担鉴权、文件流和必要的数据处理。",
          "每个阶段都设置可回退开关和明确的完成标准。",
        ],
      },
      { kind: "heading", text: "实施阶段" },
      {
        kind: "table",
        headers: ["阶段", "重点工作", "交付物", "退出条件"],
        rows: [
          ["阶段一", "冻结场景和验收样本", "范围清单与基线数据", "业务和技术双方确认"],
          ["阶段二", "完成核心功能与回退机制", "可运行版本", "复杂样本通过验收"],
          ["阶段三", "试点并记录性能与问题", "试点报告", "阻断问题清零"],
          ["阶段四", "扩大范围并持续优化", "正式发布包", "运行指标达到目标"],
        ],
      },
      { kind: "heading", text: "风险与控制" },
      {
        kind: "table",
        headers: ["风险", "影响", "控制措施"],
        rows: [
          ["样本与真实文件差异", "验收结果失真", "使用真实复杂文件建立回归样本"],
          ["客户端性能波动", "交互等待过长", "第一页优先、后台继续处理、设置回退阈值"],
          ["权限和缓存策略不清", "数据暴露或重复下载", "按用户和租户隔离缓存并设置过期时间"],
        ],
      },
      { kind: "heading", text: "验收标准" },
      {
        kind: "steps",
        items: [
          "首屏可交互时间达到约定阈值，失败时有明确回退。",
          "复杂 Word、Excel 和 PPT 样本完成完整流程测试。",
          "权限、审计、保存和刷新回读均有可验证记录。",
          "没有阻断级错误后再进入扩大范围阶段。",
        ],
      },
      {
        kind: "paragraph",
        text: `“${cleanTopic}”的推进以真实业务闭环为标准。任何阶段只有在功能、性能和可回退性同时达到要求后，才进入下一阶段。`,
      },
    ];
  }

  return [
    { kind: "title", text: cleanTopic },
    subtitle,
    { kind: "heading", text: "执行摘要" },
    {
      kind: "paragraph",
      text: `本报告评估“${cleanTopic}”的目标、实施条件和主要风险。结论是先用真实场景验证核心价值，再依据可量化结果逐步扩大范围。`,
    },
    {
      kind: "paragraph",
      text: "当前决策应同时关注体验、兼容性和运行成本。单纯依赖一种渲染方式无法覆盖所有文档，因此需要明确快速预览与完整编辑之间的边界。",
    },
    { kind: "heading", text: "背景与目标" },
    {
      kind: "paragraph",
      text: `围绕“${cleanTopic}”，业务侧需要缩短等待时间，同时保证复杂文件能够打开、编辑和正确保存。技术侧需要把文件传输、客户端渲染和编辑能力分开设计，避免任一环节失效后影响完整流程。`,
    },
    {
      kind: "bullets",
      items: [
        "普通文件优先在较短时间内显示第一屏，不等待整份文档处理完成。",
        "复杂文件保留完整编辑能力，并通过自动回退避免出现下载提示或空白页面。",
        "服务器只处理鉴权、文件流和缓存，不承担 Office 页面渲染。",
      ],
    },
    { kind: "heading", text: "关键判断" },
    {
      kind: "table",
      headers: ["判断项", "现状", "建议"],
      rows: [
        ["只读预览", "快速查看器对普通文件更快", "作为默认查看路径"],
        ["复杂编辑", "OnlyOffice 覆盖完整编辑", "仅在进入编辑时加载"],
        ["大文件首屏", "整份处理导致等待", "第一页优先，剩余内容后台继续"],
        ["运行成本", "浏览器承担主要计算", "不增加服务器端渲染"],
      ],
    },
    { kind: "heading", text: "实施路线" },
    {
      kind: "table",
      headers: ["阶段", "关键动作", "结果"],
      rows: [
        ["快速验证", "启用渐进式布局和 Worker", "第一页提前显示"],
        ["产品整合", "增加查看与编辑双路由", "体验和编辑能力并存"],
        ["性能优化", "缓存 X2T、字体和转换结果", "降低重复打开成本"],
        ["范围扩展", "流式解析和 Range 加载", "支持更大文件和更小首包"],
      ],
    },
    { kind: "heading", text: "风险与控制" },
    {
      kind: "bullets",
      items: [
        "版式保真不足时自动进入 OnlyOffice，不用速度换取错误结果。",
        "缓存必须按用户和租户隔离，并设置容量、期限和清理机制。",
        "所有优化都应保留开关和回退路径，避免一次性替换既有链路。",
      ],
    },
    { kind: "heading", text: "验收标准" },
    {
      kind: "steps",
      items: [
        "普通文件第一页在目标时间内可见。",
        "复杂 Word 不再阻塞页面外壳，并提供完整编辑入口。",
        "161,817 行 Excel 和 50 MiB 文档完成真实打开测试。",
        "只读、编辑、保存、刷新回读和控制台错误全部有验收记录。",
      ],
    },
    { kind: "heading", text: "结论" },
    {
      kind: "paragraph",
      text: `“${cleanTopic}”适合采用客户端双通道方案：快速查看优先，完整编辑按需加载。该方案保留现有 Office 能力，同时把用户等待压缩到第一页可见所需的时间。`,
    },
  ];
}

export function renderWriterBlock(block: WriterBlock): string {
  switch (block.kind) {
    case "title":
      return `<p style="font-family:${BODY_FONT};font-size:28pt;line-height:1.2;font-weight:700;color:#000000;margin:0 0 8pt 0;text-align:center">${escapeHtml(block.text)}</p>`;
    case "subtitle":
      return `<p style="font-family:${BODY_FONT};font-size:10.5pt;line-height:1.5;color:#596273;margin:0 0 22pt 0">${escapeHtml(block.text)}</p>`;
    case "heading":
      return `<p style="font-family:${BODY_FONT};font-size:16pt;line-height:1.35;font-weight:700;color:#000000;margin:16pt 0 7pt 0">${escapeHtml(block.text)}</p>`;
    case "paragraph":
      return "";
    case "bullets":
      return `<ul style="font-family:${BODY_FONT};font-size:11pt;line-height:1.65;margin:5pt 0 10pt 20pt">${block.items
        .map(
          (item) =>
            `<li style="margin:0 0 4pt 0">${escapeHtml(item)}</li>`,
        )
        .join("")}</ul>`;
    case "steps":
      return `<ol style="font-family:${BODY_FONT};font-size:11pt;line-height:1.65;margin:5pt 0 10pt 20pt">${block.items
        .map(
          (item) =>
            `<li style="margin:0 0 4pt 0">${escapeHtml(item)}</li>`,
        )
        .join("")}</ol>`;
    case "table":
      return renderTable(block.headers, block.rows);
    case "revision":
    case "table_operation":
    case "content_control":
      return "";
  }
}

export function renderWriterBlocks(blocks: WriterBlock[]): string {
  return blocks
    .map((block) =>
      block.kind === "paragraph"
        ? `<p style="font-family:${BODY_FONT};font-size:11pt;line-height:1.65;margin:0 0 6pt 0;color:#111827">${escapeHtml(block.text)}</p>`
        : renderWriterBlock(block),
    )
    .join("");
}

export function splitIntoWritingChunks(text: string, size = 5): string[] {
  const chars = Array.from(text);
  const chunks: string[] = [];
  for (let index = 0; index < chars.length; index += size) {
    chunks.push(chars.slice(index, index + size).join(""));
  }
  return chunks;
}

export function countWritableCharacters(topic: string, format: WriterFormat) {
  return createWritingPlan(topic, format).reduce((total, block) => {
    if (
      block.kind === "paragraph" ||
      block.kind === "title" ||
      block.kind === "subtitle" ||
      block.kind === "heading"
    ) {
      return total + Array.from(block.text).length;
    }
    if (block.kind === "bullets" || block.kind === "steps") {
      return (
        total +
        block.items.reduce(
          (itemsTotal, item) => itemsTotal + Array.from(item).length,
          0,
        )
      );
    }
    if (block.kind === "revision") {
      return total + Array.from(block.replacement).length;
    }
    if (block.kind === "table_operation") {
      return total + Array.from(block.text || block.reason).length;
    }
    if (block.kind === "content_control") {
      return total + Array.from(block.value).length;
    }
    if (block.kind === "table") {
      return (
        total +
        block.headers.reduce(
          (headerTotal, header) =>
            headerTotal + Array.from(header).length,
          0,
        ) +
        block.rows.reduce(
          (rowTotal, row) =>
            rowTotal +
            row.reduce(
              (cellTotal, cell) => cellTotal + Array.from(cell).length,
              0,
            ),
          0,
        )
      );
    }
    return total;
  }, 0);
}

function renderTable(headers: string[], rows: string[][]) {
  const header = headers
    .map(
      (cell) =>
        `<th style="border:1px solid #D9D9D9;background:#1F4E78;color:#FFFFFF;padding:6pt 7pt;text-align:left;vertical-align:middle;font-size:10.5pt;font-weight:700">${escapeHtml(cell)}</th>`,
    )
    .join("");

  const body = rows
    .map(
      (row, rowIndex) =>
        `<tr style="page-break-inside:avoid;break-inside:avoid">${row
          .map(
            (cell) =>
              `<td style="border:1px solid #D9D9D9;background:${rowIndex % 2 === 1 ? "#F5F8FB" : "#FFFFFF"};color:#111827;padding:6pt 7pt;vertical-align:middle;font-size:10.5pt;line-height:1.45">${escapeHtml(cell)}</td>`,
          )
          .join("")}</tr>`,
    )
    .join("");

  return `<table cellspacing="0" cellpadding="0" style="width:92%;border-collapse:collapse;margin:6pt auto 12pt auto;font-family:${BODY_FONT}"><thead><tr style="page-break-inside:avoid;break-inside:avoid">${header}</tr></thead><tbody>${body}</tbody></table>`;
}

function escapeHtml(value: string) {
  return value
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}
