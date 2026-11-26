import type { Metadata } from "next";
import { TemplateView } from "@/components/main/template-view";
import { getTemplates } from "@/utils/templates";

export const metadata: Metadata = {
  title: "Office Templates — DMS Office",
  description:
    "Download free professional templates for Word documents, Excel spreadsheets, and PowerPoint presentations. No login required — open and edit directly in your browser.",
  keywords: [
    "free office templates",
    "free Word template",
    "free Excel template",
    "free PowerPoint template",
    "resume template free",
    "spreadsheet template free",
    "presentation template free",
    "document template online",
    "DMS Office",
  ],
  openGraph: {
    title: "Office Templates — DMS Office",
    description: "DMS Office 内置文档模板。",
    type: "website",
  },
  twitter: {
    card: "summary_large_image",
    title: "Office Templates — DMS Office",
    description: "DMS Office 内置文档模板。",
  },
};

export default function TemplatePage() {
  const templates = getTemplates();
  return <TemplateView initialTemplates={templates} />;
}
