# DMS Workspace 模板与规则管理重构规划

> 日期：2026-10-26  
> 状态：产品与架构评审完成，待进入 P0 开发  
> 核心目标：模板与规则强关联，用户可以按模板查找、查看、修改、启停、复制、测试和删除规则。

## 1. 结论

当前 Workspace 不能直接作为正式规则管理产品交付。

当前至少同时存在三套割裂逻辑：

- 模板卡片通过 `ruleProfileId` 下拉框选择旧的 `RuleProfile`。
- 规则工作室使用新的 `TemplateRuleSet + TemplateRule`。
- 顶层“检查规则”仍展示旧的单体 `RuleProfile` 表单。

这导致用户看到的是“模板配一个检查标准”，而不是“一个模板拥有多条可管理规则”。最低交付标准应统一为：

```text
Template 1 ── 1 RuleSet 1 ── N Rule
                            ├── N Examples
                            └── N Runs

File N ── 1 Template
       └─ 1 RuleSet binding
```

`RuleProfile` 只保留为旧数据迁移兼容层，不再作为 Workspace 主界面概念。

## 2. 当前问题

### 2.1 信息架构错误

- [x] 自定义模板卡片显示“高级固定标准”下拉框，与“规则工作室”重复。
- [x] 顶层“检查规则”看不到某个模板下的多条 `TemplateRule`。
- [x] 规则列表没有模板上下文，无法按模板筛选。
- [x] 内置模板没有持久化规则集绑定能力。
- [x] 文件列表不显示来源模板、规则集和规则待重测状态。

### 2.2 规则生命周期缺失

- [x] 规则支持启停、删除、回归和重新定位。
- [ ] 规则条件、作用域和描述不能可视化修改。
- [ ] 修改规则后没有自动关闭规则并清空测试凭证。
- [ ] 不支持复制规则到当前或其他模板。
- [ ] 不支持单条规则版本历史和恢复。
- [ ] 删除规则时未清理 `ruleRuns`，会留下孤儿测试记录。

### 2.3 大规模使用能力缺失

- [ ] 文件、模板和规则都没有搜索。
- [ ] 没有模板、状态、来源、作用域、严重级别筛选。
- [ ] 没有分页。
- [ ] 没有批量启停、删除、导出或跨模板复制。
- [ ] 没有规则集导入/导出。

### 2.4 内置模板和自定义模板不一致

- 自定义模板会创建或迁移 `TemplateRuleSet`。
- 内置模板创建文件时只记录 `builtin:<filename>`，没有持久绑定独立规则集。
- 用户无法像管理自定义模板一样管理内置模板规则。

## 3. 目标信息架构

Workspace 一级区域统一定为：

```text
我的文件
模板与规则
规则中心
```

### 3.1 我的文件

每个文件显示：

- 文件类型、名称、最后修改时间
- 来源模板
- 规则集版本
- 已启用规则数
- 规则集是否 `active / stale / draft`
- 需要重测或模板已变化的风险提示

操作：

- 打开、删除、重新下载/导出
- 类型筛选、搜索、分页
- 来源模板筛选

### 3.2 模板与规则

模板卡片不再放“高级固定标准”下拉框，改为显示真实规则摘要：

```text
企业实施方案模板
DOCX · 自定义
规则 12 · 启用 9 · 待重测 1 · 已停用 2
[创建文档] [管理规则]
```

模板详情使用独立页面或全宽抽屉，包含：

1. 概览
   - 来源：内置/自定义
   - 文件类型、模板 SHA 短值
   - 规则集版本和状态
   - 文件数、规则数、启用数、待重测数
2. 操作
   - 创建文档
   - 测试选区规则
   - AI 扫描模板
   - 上传正反例
   - 导入/导出规则集
3. 规则列表
   - 默认只显示当前模板规则
   - 支持搜索、状态、来源、作用域、严重级别筛选
4. 测试记录
   - 最近回归结果
   - 正反例通过/命中证据
   - 测试凭证、模板 SHA、时间
5. 版本历史
   - RuleSet 版本
   - 单条规则版本
   - 修改、回滚、重新测试记录

### 3.3 规则中心

规则中心是跨模板管理入口，不替代模板详情。

布局：

- 左侧：全部模板筛选器，分组为“内置模板 / 我的模板”，显示规则数。
- 顶部：
  - 规则名称/描述搜索
  - 模板筛选
  - 启用状态
  - 验证状态
  - 规则来源
  - 严重级别
  - 作用域
  - 排序
- 主区域：规则列表，默认每页 50 条。

每条规则至少显示：

- 模板
- 规则名称
- 条件摘要
- 作用范围
- 来源：固定/选区/AI 扫描/示例学习
- 验证状态
- 启用开关
- 最后修改时间
- 操作菜单

批量操作：

- 停用
- 删除
- 导出
- 复制到其他模板
- 后续支持批量重测

## 4. 规则详情和编辑

点击规则打开右侧详情抽屉，分为四块：

1. 基本信息
   - 名称、说明、严重级别、来源、模板
2. 目标区域和条件
   - Selector 预览
   - 作用范围
   - 结构化断言芯片
3. 正反例和测试
   - 示例来源
   - 最近一次运行
   - 测试凭证是否有效
4. 版本历史
   - 历史版本、修改时间、差异摘要、恢复

### 4.1 修改规则

规则编辑器不使用“大表单堆字段”，使用：

- 基本信息编辑
- 模板区域预览
- 结构化条件芯片
- 添加/删除条件
- 重新选择区域
- 正反例管理

保存逻辑：

1. 写入旧版本快照。
2. Rule 版本加一。
3. RuleSet 版本加一。
4. `enabled=false`。
5. `verification.status=unverified`。
6. 清除当前测试 proof 绑定。
7. 保留历史测试 run 供审计。
8. 重新完成正反例测试并人工确认后才能启用。

仅修改名称或严重级别属于元数据修改，可不触发重测；修改说明、作用域、selector、assertions 或示例必须重测。为降低误用风险，P0 可先采用“所有规则内容修改均要求重测”，后续再放开纯元数据修改。

### 4.2 启用和停用

- 停用：随时允许。
- 启用：必须同时满足：
  - 当前规则内容 hash 与测试时一致
  - 示例集合与测试时一致
  - 候选集合与确认结果一致
  - 模板当前 SHA 与测试时一致
  - 最新测试 run 为 `passed`
  - 不存在未解决的重复/冲突规则

### 4.3 复制

支持：

- 复制到当前模板
- 复制到其他模板
- 是否同时复制示例

不复制：

- 测试 run
- proof 凭证
- 启用状态
- 历史版本

副本默认关闭、未验证，名称增加“副本”。

### 4.4 删除

删除前显示影响数量：

- 示例数
- 测试记录数
- 规则是否启用

P0 删除应在单个 IndexedDB 事务中级联：

- `templateRules`
- `ruleExamples`
- `ruleRuns`
- 规则版本缓存
- RuleSet 版本加一

正式级建议软删除，保留恢复窗口和审计记录。

## 5. 统一数据模型

### 5.1 Template

统一内置和自定义模板：

```ts
interface WorkspaceTemplate {
  id: string;
  sourceType: "custom" | "builtin";
  name: string;
  type: "docx" | "xlsx" | "pptx";
  sourceRef: FileSystemFileHandle | string;
  contentSha256: string;
  ruleSetId: string;
  fileCount: number;
  ruleCount: number;
  enabledRuleCount: number;
  staleRuleCount: number;
  createdAt: number;
  updatedAt: number;
}
```

### 5.2 RuleSet

每个模板最多一个当前 RuleSet：

```ts
interface TemplateRuleSet {
  id: string;
  templateId: string; // unique
  name: string;
  version: number;
  templateFingerprint: string;
  status: "draft" | "active" | "stale";
  createdAt: number;
  updatedAt: number;
}
```

### 5.3 Rule

在现有 `TemplateRule` 基础上增加：

```ts
interface TemplateRule {
  sortOrder: number;
  category:
    | "format"
    | "page"
    | "structure"
    | "table"
    | "content"
    | "semantic";
  currentHash: string;
  latestPassedRunId: string | null;
  deletedAt: number | null;
}
```

### 5.4 RuleVersion

新增不可变版本表：

```ts
interface TemplateRuleVersion {
  id: string;
  ruleId: string;
  version: number;
  snapshot: TemplateRule;
  exampleIds: string[];
  proofHash: string | null;
  createdAt: number;
  changeReason: "edit" | "copy" | "restore";
}
```

## 6. RuleProfile 迁移

IndexedDB 升级到 v5。

迁移原则：

1. 已被模板引用的 `RuleProfile` 拆成该模板下的多条 `TemplateRule`。
2. 未被模板引用的 `RuleProfile` 进入“待绑定规则包”，不自动删除。
3. 用户选择目标模板后，将规则包复制为该模板规则集下的独立规则。
4. 旧文件的 `ruleProfileId` 通过模板映射补齐 `ruleSetId`。
5. 保留 `sourceRuleId`、迁移时间、原 RuleProfile 版本作为 provenance。
6. 模板卡片的 RuleProfile 下拉框移除。
7. Workspace 主界面只读写 `TemplateRuleSet + TemplateRule`。

单体规则拆分建议：

| 旧字段 | 新规则 |
|---|---|
| 标题层级 | 标题层级规则 |
| 标题/正文字体字号 | 对应字体规则 |
| 行距、段落长度 | 段落格式规则 |
| 页面尺寸、方向、边距 | 页面设置规则 |
| 节级设置 | 每节页面版式规则 |
| 必需章节 | 章节存在规则 |
| 表格题注 | 题注规则 |
| 责任人与时限 | 表格内容规则 |
| 术语、额外要求 | 语义规则 |

## 7. 模板与文件运行关系

- 从模板创建文件时，文件必须持久保存 `templateId + ruleSetId`。
- 内置模板首次管理规则时创建独立持久化 RuleSet，模板源文件保持只读。
- 模板规则集变化不静默修改已创建文件；文件打开时显示规则集版本和重测状态。
- 模板 SHA 变化后：
  - RuleSet 转为 `stale`
  - 全部规则关闭
  - 文件打开时显示“模板规则需重新验证”
  - 不允许继续使用旧 proof 自动检查
- “模板检查”和“按模板修复”只读取当前文件绑定的已通过且启用的规则。

## 8. 搜索、筛选和分页

### 文件

- 文件名搜索
- 类型筛选
- 来源模板筛选
- 规则状态筛选
- 每页 24/48 条

### 模板

- 模板名搜索
- 内置/自定义筛选
- 文件类型筛选
- 规则状态筛选
- 每页 12/24 条

### 规则中心

- 规则文本搜索
- 模板筛选
- 启用状态
- 验证状态
- 来源
- 严重级别
- Selector 作用域
- 每页 50 条

## 9. P0/P1/P2 实施顺序

### P0：最低可交付

1. IndexedDB v5 和统一模型。
2. RuleProfile 迁移，移除旧规则主界面。
3. 模板详情页/全宽抽屉。
4. 模板卡片显示规则统计。
5. 规则中心按模板筛选。
6. 搜索、验证状态筛选和分页。
7. 规则查看、编辑、复制、启停、删除。
8. 修改后自动关闭并清空 proof。
9. 删除时级联清理 Examples、Runs。
10. 内置模板和自定义模板规则能力一致。
11. 从模板创建文件时持久绑定 RuleSet。
12. 更新运行时模板检查，只读取当前 RuleSet 中合格规则。

### P1：智能和效率

1. 模板详情内嵌选区测试、AI 扫描和正反例管理。
2. 结构化条件编辑器。
3. 测试影响预览和冲突解释。
4. Rule/RuleSet 版本历史、回滚。
5. 导入/导出规则集。
6. 批量复制到多个模板。
7. 规则排序、收藏和最近使用。

### P2：团队化

1. 服务端规则库。
2. 跨设备同步。
3. 用户/团队权限。
4. 审批、发布和历史审计。
5. 服务端全文搜索和分页。

## 10. P0 验收标准

- 每个模板卡片显示的规则数，与按该模板筛选出的规则数完全一致。
- 选择任意模板后，规则中心不会混入其他模板规则。
- 规则可查看、编辑、启停、复制、删除，刷新后结果保持。
- 修改作用域、selector、assertions、说明或示例后，规则自动关闭且状态为未验证。
- 未重新完成全部正反例测试时，启用开关不可用。
- 复制规则不继承 proof 或启用状态。
- 删除规则后 Examples、Runs 均无残留。
- 模板 SHA 变化后 RuleSet 变 stale，全部规则关闭。
- 内置模板与自定义模板均可管理规则，且不能破坏内置源文件。
- 从模板创建的文件绑定正确 RuleSet。
- 规则中心支持模板筛选、文本搜索、状态筛选和分页。
- 模板详情、规则中心和运行时使用同一份规则数据，不出现统计不一致。

## 11. 子 Agent 评审结论

产品、数据模型和验收视角的一致结论：

- 一个模板对应一个 RuleSet，RuleSet 包含多条 Rule，是正确长期结构。
- 旧 RuleProfile 必须退出主 UI，只作为迁移兼容层。
- 不应一开始做复杂多模板共享规则；先使用复制、导入/导出规则包满足复用。
- 规则编辑必须与测试凭证同源，修改后不能沿用旧的通过状态。
- 当前首要交付不是更大的表单，而是“模板详情 + 可筛选规则中心 + 完整规则生命周期”。

## 12. 2026-10-26 P0 实施记录

P0 已在 `src/DMDOffice` 落地：

- IndexedDB 升级到 v5，新增 `ruleVersions`；`TemplateRule` 补齐排序、分类、内容哈希、最近通过运行和软删除字段。
- 旧 v4 `RuleProfile` 在首次读取模板时迁移为 `TemplateRuleSet + TemplateRule`，未引用档案保留在旧表中，不再作为 Workspace 主界面概念。
- Workspace 一级区域统一为“我的文件 / 模板与规则 / 规则中心”；模板卡片的旧 RuleProfile 下拉框已移除。
- 模板卡片、文件卡片和规则中心共享同一份 RuleSet/Rule 数据，并显示规则数、启用数、待重测数、规则集版本和模板来源。
- 新增全宽模板详情、跨模板规则中心、规则详情编辑抽屉、不可变编辑前版本快照和级联删除。
- 规则内容修改会关闭规则、清空 `latestPassedRunId`、标记未验证并递增 Rule 与 RuleSet 版本；历史 Run 保留用于审计。
- 复制规则不继承 Run、proof、启用状态和历史版本；副本默认关闭、未验证。
- 删除规则在同一 IndexedDB 事务中级联 `templateRules`、`ruleExamples`、`ruleRuns`、`ruleVersions`。
- 内置模板首次管理时在 OPFS 建立独立只读源副本和持久 RuleSet；创建文件会同时保存 `templateId + ruleSetId`。
- 模板 SHA 变化时，即使文本锚点服务不可用，也会兜底将 RuleSet 转为 stale、关闭全部规则并清空当前 proof；运行时再校验模板 SHA、最新 Run 和 proof。
- 文件、模板和规则均支持搜索、状态筛选与分页；规则中心另支持模板、来源、严重级别、作用域筛选和批量停用/删除。

浏览器验收使用真实 Edge：

- v4 模板成功升级到 DB v5，生成 1 个 RuleSet 和 5 条带 64 字符 SHA-256 内容哈希的规则。
- 内置模板建立 RuleSet 后，模板卡片与规则中心均显示 5 条规则。
- 规则编辑后 Rule 从 v1 升至 v2、RuleSet 升至 v2、状态变为未验证，并生成 1 条编辑前版本快照。
- 复制副本保持关闭、未验证且无测试凭证。
- 删除前确认显示 1 个示例、1 条 Run、2 个版本；删除后对应三类记录均为 0。
- 模板文件 SHA 变化后 RuleSet 转为 stale，5 条规则全部关闭并标记待重测；静态测试服务器无 AI 文本锚点 API 时该兜底仍成功。
- 从迁移模板创建文件后，文件记录同时包含正确的 `templateId` 和 `ruleSetId`。
- 最终页面无控制台错误；构建、TypeScript 和 ESLint（仅保留项目原有 warning）通过。
- 修复 `/editor?new=docx` 等全局新建入口绕过 Workspace 映射的问题：首次打开时会自动创建持久文件、写入 `fileId`、安装保存处理器，并用有效空白 DOCX 作为结构保真基线。
- 真实 Edge 已验证“新建 Word → 输入 111111 → Ctrl+S → 重新加载”：文件从 1005 字节基线保存为 21468 字节 DOCX，生成版本快照，重新打开后正文仍为 `111111`，Workspace 文件列表可见 `新建文档.docx`。
