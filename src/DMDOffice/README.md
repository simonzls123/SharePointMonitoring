# DMS Office

DMS Office 是 SharePointMonitoring 中用于企业文档在线预览与编辑的前端。
它提供 Word、Excel、PowerPoint 和 PDF 的打开、预览与编辑能力，并通过
DocPreview Rust 网关读取和写回业务系统文档。

## 开发

环境要求：Node.js 22+、pnpm。

```powershell
pnpm install
pnpm dev
```

默认开发地址为 `http://localhost:3000/office`。

## 构建

```powershell
.\tools\build-dms.ps1
```

构建产物写入 `out/`。Rust 网关默认从 `../DMDOffice/out` 读取静态页面，
从 `../DMDOffice/public` 读取 Office 运行资源。

## 数据访问

编辑器直接读取会话提供的文件 URL，写回仍使用原有版本校验流程。
当前版本不依赖浏览器扩展，也不提供扩展安装入口。
