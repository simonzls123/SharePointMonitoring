import type {
  TemplateRule,
  TemplateRuleAssertion,
  TemplateRuleCategory,
  TemplateRuleScope,
  TemplateRuleSelector,
} from "@/utils/workspace-store";

export const CUSTOMER_GENERIC_RULE_PACK_ID = "customer-check-pack-2026-10-26";

interface CustomerRuleDefinition {
  key: string;
  name: string;
  description: string;
  category: TemplateRuleCategory;
  severity: TemplateRule["severity"];
  selector: TemplateRuleSelector;
  scope: TemplateRuleScope;
  assertions: TemplateRuleAssertion[];
}

const requiredSections = (...sections: string[]): TemplateRuleAssertion[] => [
  { kind: "required_sections", sections },
];

const semanticRequirement = (
  instruction: string,
): TemplateRuleAssertion[] => [{ kind: "semantic", instruction }];

const documentSelector: TemplateRuleSelector = { scopeKind: "document" };

export const customerGenericRuleDefinitions: CustomerRuleDefinition[] = [
  {
    key: "pm-sop-structure",
    name: "PM SOP 基础结构完整",
    description:
      "检查封面、文件修订历史、目录、作业前准备、作业中实施、作业后恢复、参考文件与培训记录验收是否齐全。",
    category: "structure",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "Module PM SOP 通用模板",
      "文件修订历史",
      "目录",
      "作业前准备",
      "作业中实施",
      "作业后恢复",
      "参考文件与一致性",
      "培训记录验收",
    ),
  },
  {
    key: "cover-fields",
    name: "封面与适用范围字段",
    description:
      "检查文件名称、标题、编写部门、编写人、适用范围、保密标识和版本字段。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "文件名称",
      "文件标题",
      "编写部门",
      "编写人",
      "适用范围",
      "保密标识",
      "版本",
    ),
  },
  {
    key: "revision-history-columns",
    name: "修订历史表字段",
    description:
      "检查修订历史表是否包含版本、修订人、生效日期和变更原因及内容概述。",
    category: "table",
    severity: "error",
    selector: {
      scopeKind: "table",
      table: {
        headerCells: ["版本", "修订人"],
      },
    },
    scope: "single_region",
    assertions: [
      {
        kind: "required_columns",
        columns: ["版本", "修订人", "生效日期", "变更原因及内容概述"],
      },
    ],
  },
  {
    key: "version-date-control",
    name: "版本与生效日期控制",
    description:
      "检查整数主版本、页眉版本一致、历史生效日期填写和最新版本日期留空等控制要求。",
    category: "page",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "主版本号必须为 1、2、3 等整数",
      "最新版本号必须与页眉一致",
      "历史生效日期必须填写",
      "最新版本生效日期留空",
    ),
  },
  {
    key: "toc-traceability",
    name: "目录页码与超链接",
    description: "检查目录是否提供页码、超链接和规定的工作阶段顺序。",
    category: "structure",
    severity: "warning",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "页码",
      "超链接",
      "作业前准备",
      "作业中实施",
      "作业后恢复",
    ),
  },
  {
    key: "body-numbering",
    name: "正文章节编号连续",
    description:
      "检查正文是否按 1、1.1、2、2.1、3、3.1 的层级组织工作步骤。",
    category: "structure",
    severity: "warning",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "1. 作业前准备",
      "1.1 资料确认",
      "2. 作业中实施",
      "2.1 执行与记录",
      "3. 作业后恢复",
      "3.1 恢复与关闭",
    ),
  },
  {
    key: "controlled-reference",
    name: "引用文件受控",
    description:
      "检查是否要求引用 DMS 受控文件、可查询来源，并禁止直接嵌入对象。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "DMS 受控文件",
      "官网可查询来源",
      "禁止直接嵌入对象",
    ),
  },
  {
    key: "change-consistency",
    name: "变更说明与一致性",
    description:
      "检查变更摘要是否包含页码或条款号、新旧版本差异、跨文件冲突检查。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "变更原因及内容概述",
      "页码或条款号",
      "新旧版本差异",
      "跨文件冲突检查",
    ),
  },
  {
    key: "training-evidence-types",
    name: "培训证据类型齐全",
    description:
      "检查邮件、签到表、阅读记录、飞书、公众号和 Office 容器证据类型是否齐全。",
    category: "structure",
    severity: "warning",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "邮件宣导",
      "培训签到表",
      "阅读记录",
      "飞书群宣导",
      "公众号宣导",
      "Office 容器证据",
    ),
  },
  {
    key: "email-evidence",
    name: "邮件宣导证据字段",
    description:
      "检查邮件证据是否包含发件人、收件人、发送时间、文件名或编号、版本和文件超链接。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "发件人",
      "收件人",
      "发送时间",
      "文件名称或文件编号",
      "文件超链接",
      "版本",
    ),
  },
  {
    key: "signin-evidence",
    name: "培训签到表证据字段",
    description:
      "检查签到表证据是否包含文件名称或编号、版本号、培训讲师姓名和手写签名。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "文件名称或文件编号",
      "版本号",
      "培训讲师姓名",
      "被培训人员手写签名",
    ),
  },
  {
    key: "reading-evidence",
    name: "阅读记录证据字段",
    description:
      "检查阅读记录是否包含推荐/分发文件名称、所有人、发布日期、阅读比例、推荐或发布版本、当前版本。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "推荐/分发文件名称",
      "所有人",
      "发布日期",
      "阅读比例分子=分母",
      "推荐/发布版本",
      "当前版本",
    ),
  },
  {
    key: "feishu-evidence",
    name: "飞书群宣导证据字段",
    description:
      "检查飞书截图是否包含宣导人、日期、文件名称、版本、所有人、宣导内容以及回复或已读信息。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "宣导人",
      "宣导日期",
      "文件名称",
      "文件版本",
      "所有人",
      "宣导内容",
      "回复人或已读信息",
    ),
  },
  {
    key: "public-account-evidence",
    name: "公众号宣导证据字段",
    description:
      "检查公众号证据是否包含文件名称、DMS 文件超链接并指向可查看的对应版本。",
    category: "content",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "公众号宣导",
      "文件名称",
      "DMS 文件超链接",
      "可查看对应版本",
    ),
  },
  {
    key: "office-container-evidence",
    name: "Office 容器证据完整",
    description:
      "检查 Word、Excel、PPT 容器中的证据是否保留原始截图或邮件，并要求按证据类型复核。",
    category: "content",
    severity: "warning",
    selector: documentSelector,
    scope: "document",
    assertions: requiredSections(
      "Word、EXCEL、PPT",
      "原始截图或邮件保留",
      "按证据类型复核",
    ),
  },
  {
    key: "evidence-matrix-columns",
    name: "培训证据矩阵字段",
    description:
      "检查证据矩阵是否包含证据类型、证据形式、必要字段、DMS 一致性和通过标准。",
    category: "table",
    severity: "error",
    selector: {
      scopeKind: "table",
      textPattern: "邮件宣导",
      table: {
        headerCells: ["证据类型", "证据形式"],
      },
    },
    scope: "single_region",
    assertions: [
      {
        kind: "required_columns",
        columns: [
          "证据类型",
          "证据形式",
          "必要字段",
          "DMS 一致性",
          "通过标准",
        ],
      },
    ],
  },
  {
    key: "naming-scope-semantic",
    name: "文件命名与适用范围一致",
    description:
      "核对文件名称中的厂别、Module、机台厂商、机台型号、PM 类型是否与封面适用范围及正文对象一致。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "判断文件名称、封面适用范围和正文对象是否指向同一厂别、Module、机台厂商、机台型号及 PM 类型。忽略下划线和空格差异；只有文字或字母含义一致才算通过。缺少其中一方信息时判为待确认。",
    ),
  },
  {
    key: "change-summary-semantic",
    name: "变更说明具体且可复核",
    description:
      "检查修订历史中的变更原因是否说明页码或条款号、修改前后差异和实际修改内容，不能只重复字段名或填写空泛套话。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "结合修订历史表判断变更原因是否真正说明改了什么，包括页码或条款号、修改前后差异及实际内容。只出现‘描述内容’‘总结’‘新增’等字段名或提示语不算完成说明；模板中的填写说明不等于实际变更摘要。",
    ),
  },
  {
    key: "toc-body-semantic",
    name: "目录与正文逻辑一致",
    description:
      "检查目录中的主要阶段、编号层级和正文实际标题是否对应，识别目录有项但正文缺失、正文有项但目录遗漏的情况。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "比较目录和正文实际标题。目录项应在正文中存在对应章节，层级和顺序应一致；正文新增或删除的主要阶段也应体现在目录。若文体只是模板示例而无法区分目录与正文，判为待确认。",
    ),
  },
  {
    key: "language-consistency-semantic",
    name: "正文语言一致且可读",
    description:
      "检查正文是否以中文为主，专业术语和英文缩写之外是否存在无必要的中英文混用、语句残缺或不应出现的空白套话。",
    category: "semantic",
    severity: "warning",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "判断正文语言是否以中文为主。专业术语、产品名、标准号和英文缩写可以使用；除这些情况外，明显的无必要中英文混用、残缺句或不可理解套话应指出。",
    ),
  },
  {
    key: "reference-policy-semantic",
    name: "引用文件受控要求无冲突",
    description:
      "检查引用文件相关要求是否明确要求 DMS 受控来源、可查询路径，并禁止直接插入对象；出现相反或弱化要求时不能通过。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "判断文档对引用文件的要求是否含义一致：引用文件应来自 DMS 受控文件或可查询的官方来源，不应允许或鼓励直接嵌入对象。即使出现‘DMS 受控文件’‘官网可查询来源’‘禁止直接嵌入对象’等关键词，只要上下文含义相反、存在例外或弱化要求，也必须判为不通过。",
    ),
  },
  {
    key: "cross-document-conflict",
    name: "体系与法规条款冲突",
    description:
      "与已有体系标准、上级文件及外部法规逐条比对，检查内容冲突、职责越权或未落实要求。该规则需要 DMS/法规检索上下文。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "检查当前文件是否与已有体系标准、上级文件或外部法规存在条款冲突、职责越权或遗漏落实。若输入没有提供相关标准、上级文件或法规正文，必须判为待确认并明确说明缺少哪些比对材料，不得凭常识猜测。",
    ),
  },
  {
    key: "version-diff-semantic",
    name: "新旧版本差异真实完整",
    description:
      "比较当前版本与上一版本，确认修订说明覆盖实际改动的页码、条款和内容差异。该规则需要上一版本正文。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "比较当前版本与上一版本，核对修订说明是否覆盖真实差异。若输入没有上一版本正文，只能判为待确认并说明缺少上一版本，不能仅凭当前修订表推断差异真实存在。",
    ),
  },
  {
    key: "same-topic-cross-file-semantic",
    name: "同事件职责定义一致",
    description:
      "检查多个文件对同一事件、职责、活动或规则的定义是否一致。该规则需要候选文件的检索结果或向量库上下文。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "检查当前文件与候选文件对同一事件、职责、活动或规则的定义是否一致。若输入没有候选文件或检索结果，必须判为待确认并说明需要哪些文件，不能自行假设其他文件内容。",
    ),
  },
  {
    key: "training-evidence-semantic",
    name: "培训证据内容真实对应",
    description:
      "检查邮件、签到表、阅读记录、飞书和公众号证据中的文件名称、编号、版本、所有人及阅读状态是否与 DMS 和截图内容一致。需要 OCR/视觉与 DMS 数据。",
    category: "semantic",
    severity: "error",
    selector: documentSelector,
    scope: "document",
    assertions: semanticRequirement(
      "审核培训证据是否真实且相互对应。必须核对截图或附件中的文件名称/编号、版本、所有人、日期、阅读比例和 DMS 记录。若输入只包含 DOCX 文本而没有截图 OCR、DMS 文件元数据或原始附件，必须判为待确认并说明缺少的证据类型。",
    ),
  },
];

export function buildCustomerGenericRules({
  templateId,
  ruleSetId,
  startOrder,
}: {
  templateId: string;
  ruleSetId: string;
  startOrder: number;
}) {
  const now = Date.now();
  return customerGenericRuleDefinitions.map((definition, index) => {
    const hasSemantic = definition.assertions.some(
      (assertion) => assertion.kind === "semantic",
    );
    const hasDeterministic = definition.assertions.some(
      (assertion) => assertion.kind !== "semantic",
    );
    const rule: TemplateRule = {
      id: crypto.randomUUID(),
      ruleSetId,
      templateId,
      sortOrder: startOrder + index,
      category: definition.category,
      name: definition.name,
      description: definition.description,
      source: hasSemantic ? "selection_ai" : "manual",
      evaluator: hasSemantic
        ? hasDeterministic
          ? "hybrid"
          : "semantic"
        : "deterministic",
      scope: definition.scope,
      selector: definition.selector,
      assertions: definition.assertions,
      severity: definition.severity,
      enabled: false,
      verification: {
        status: "unverified",
        positivePassed: 0,
        positiveTotal: 0,
        negativeMatched: 0,
        negativeTotal: 0,
        message: "客户通用规则已导入，等待正反例回归",
        verifiedAt: null,
      },
      provenance: {
        promptVersion: CUSTOMER_GENERIC_RULE_PACK_ID,
        rulePackId: CUSTOMER_GENERIC_RULE_PACK_ID,
        rulePackKey: definition.key,
      },
      currentHash: "",
      latestPassedRunId: null,
      deletedAt: null,
      version: 1,
      createdAt: now,
      updatedAt: now,
    };
    return rule;
  });
}
