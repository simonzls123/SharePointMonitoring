import type { Metadata } from "next";
import { OpenView } from "@/components/main/open-view";
import { getRecommendedTemplates } from "@/utils/templates";

export const metadata: Metadata = {
  title: "DMS Office — 企业文档预览与编辑",
  description:
    "在 DMS Office 中打开、查看和编辑 Word、Excel、PowerPoint 与 PDF 文档。",
  keywords: [
    "online office editor",
    "free Word editor online",
    "free Excel editor online",
    "free PowerPoint editor online",
    "open docx online",
    "edit xlsx in browser",
    "edit pptx in browser",
    "no upload document editor",
    "privacy first office",
    "DMS Office",
  ],
  openGraph: {
    title: "DMS Office — 企业文档预览与编辑",
    description: "在浏览器中安全地查看和编辑企业文档。",
    type: "website",
  },
  twitter: {
    card: "summary_large_image",
    title: "DMS Office — 企业文档预览与编辑",
    description: "在浏览器中安全地查看和编辑企业文档。",
  },
};

export default function HomePage() {
  const templates = getRecommendedTemplates();
  return <OpenView recommendedTemplates={templates} />;
}
