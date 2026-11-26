import type { Metadata } from "next";
import WorkspaceView from "@/components/main/workspace-view";
import { getTemplates } from "@/utils/templates";

export const metadata: Metadata = {
  title: "Workspace 工作区 — DMS Office",
  description:
    "统一管理可编辑 Office 文件、模板规则集、规则测试凭证和版本。",
};

export default function WorkspacePage() {
  return <WorkspaceView builtInTemplates={getTemplates()} />;
}
