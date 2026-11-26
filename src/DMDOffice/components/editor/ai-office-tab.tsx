"use client";

import { useEffect, useState } from "react";
import AiDocumentTool from "@/components/editor/ai-document-tool";

interface AiOfficeTabProps {
  documentType: string | null;
  canEdit: boolean;
}

const AI_TAB_ID = "dms-office-ai-tab";
const AI_DOCUMENT_TYPES = new Set(["word", "cell", "slide"]);

export default function AiOfficeTab({
  documentType,
  canEdit,
}: AiOfficeTabProps) {
  const [open, setOpen] = useState(false);
  const [anchor, setAnchor] = useState({ x: 360, y: 110 });

  useEffect(() => {
    if (!documentType || !AI_DOCUMENT_TYPES.has(documentType)) return;
    let disposed = false;
    let observer: MutationObserver | null = null;
    let currentDocument: Document | null = null;
    let clickHandler: ((event: MouseEvent) => void) | null = null;

    const install = () => {
      if (disposed) return;
      const frame = document.querySelector<HTMLIFrameElement>(
        'iframe[name="frameEditor"]',
      );
      const frameDocument = frame?.contentDocument;
      if (!frame || !frameDocument) return;

      const templateTab =
        frameDocument.querySelector<HTMLElement>(
          'li.ribtab[data-layout-name="toolbar-plugins"]',
        ) ||
        frameDocument.querySelector<HTMLElement>(
          'li.ribtab[data-layout-name="toolbar-view"]',
        ) ||
        Array.from(frameDocument.querySelectorAll<HTMLElement>("li.ribtab")).at(
          -1,
        );
      if (!templateTab) return;

      if (!frameDocument.getElementById(AI_TAB_ID)) {
        const item = templateTab.cloneNode(true) as HTMLElement;
        item.id = AI_TAB_ID;
        item.dataset.layoutName = "toolbar-ai";
        item.classList.remove("active");
        item.style.display = "";
        const anchorElement = item.querySelector<HTMLAnchorElement>("a");
        if (!anchorElement) return;
        anchorElement.dataset.tab = "ai";
        anchorElement.dataset.title = "AI";
        anchorElement.dataset.hintTitle = "AI";
        anchorElement.textContent = "AI";
        anchorElement.addEventListener("click", (event) => {
          event.preventDefault();
          event.stopPropagation();
          const itemRect = item.getBoundingClientRect();
          const frameRect = frame.getBoundingClientRect();
          setAnchor({
            x: frameRect.left + itemRect.left,
            y: frameRect.top + itemRect.bottom + 6,
          });
          window.dispatchEvent(new Event("dms:ai-document-tab-open"));
          setOpen((current) => {
            const next = !current;
            if (next) {
              frameDocument
                .querySelectorAll<HTMLElement>("li.ribtab.active")
                .forEach((tab) => tab.classList.remove("active"));
              item.classList.add("active");
            } else {
              item.classList.remove("active");
            }
            return next;
          });
        });
        templateTab.after(item);
      }
      const installedTab = frameDocument.getElementById(AI_TAB_ID);
      if (installedTab) installedTab.style.display = "";

      if (currentDocument !== frameDocument) {
        if (currentDocument && clickHandler) {
          currentDocument.removeEventListener("click", clickHandler, true);
        }
        currentDocument = frameDocument;
        clickHandler = (event: MouseEvent) => {
          const tab = (event.target as Element | null)?.closest<
            HTMLElement
          >("li.ribtab");
          if (!tab || tab.id === AI_TAB_ID) return;
          frameDocument
            .getElementById(AI_TAB_ID)
            ?.classList.remove("active");
          setOpen(false);
        };
        frameDocument.addEventListener("click", clickHandler, true);
        observer?.disconnect();
        observer = new MutationObserver(install);
        observer.observe(frameDocument.body, {
          childList: true,
          subtree: true,
        });
      }
    };

    install();
    const timer = window.setInterval(install, 350);
    return () => {
      disposed = true;
      window.clearInterval(timer);
      observer?.disconnect();
      if (currentDocument && clickHandler) {
        currentDocument.removeEventListener("click", clickHandler, true);
      }
      currentDocument?.getElementById(AI_TAB_ID)?.remove();
    };
  }, [documentType]);

  if (!documentType || !AI_DOCUMENT_TYPES.has(documentType)) return null;

  return (
    <AiDocumentTool
      open={open}
      onClose={() => {
        setOpen(false);
        document
          .querySelector<HTMLIFrameElement>('iframe[name="frameEditor"]')
          ?.contentDocument?.getElementById(AI_TAB_ID)
          ?.classList.remove("active");
      }}
      documentType={documentType}
      canEdit={canEdit}
      anchorX={anchor.x}
      anchorY={anchor.y}
    />
  );
}
