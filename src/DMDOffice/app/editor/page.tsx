"use client";

import { useLayoutEffect, useRef, useEffect, useState } from "react";
import { useAppStore, useResolvedLanguage, useHasHydrated } from "@/store";
import {
  API_JS,
  APP_BASE,
  APP_ROOT,
  getDocumentType,
  PRELOAD_HTML,
} from "@/utils/editor/utils";
import io, { MockSocket } from "@/utils/editor/socket";
import { createFetchProxy } from "@/utils/editor/fetch";
import { createXHRProxy } from "@/utils/editor/xhr";
import { DocEditor } from "@/utils/editor/types";
import {
  stagePendingRestore,
  takePendingRestore,
} from "@/utils/editor/pending-restore";
import AiWriterPanel from "@/components/editor/ai-writer-panel";
import AiCursorTool from "@/components/editor/ai-cursor-tool";
import AiOfficeTab from "@/components/editor/ai-office-tab";
import TemplateRuleCapture from "@/components/editor/template-rule-capture";
import {
  captureWorkspaceVersion,
  createWorkspaceBlankDocument,
  createWorkspaceSaveHandler,
  ensureFilePermission,
  ensureTemplateRuleSet,
  getWorkspaceFile,
  getWorkspaceTemplate,
  setActiveTemplateRuleSetId,
  touchWorkspaceFile,
  updateWorkspaceFileRuleBinding,
  type WorkspaceFileType,
} from "@/utils/workspace-store";

export default function Page() {
  const server = useAppStore((state) => state.server);
  const language = useResolvedLanguage();
  const theme = useAppStore((state) => state.theme);
  const hasHydrated = useHasHydrated();
  const isDirty = useRef(false);
  const documentEditSequence = useRef(0);
  const blankWorkspaceInitialized = useRef(false);
  const [editorDocumentType, setEditorDocumentType] = useState<string | null>(
    null,
  );
  const [editorCanWrite, setEditorCanWrite] = useState(false);
  const [editorLoadError, setEditorLoadError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [ruleCaptureTarget, setRuleCaptureTarget] = useState<{
    templateId: string;
    ruleSetId: string;
    templateName: string;
  } | null>(null);

  useEffect(() => {
    if (!editorCanWrite) return;
    let shortcutWindow: Window | null = null;
    type SaveEditor = {
      asc_Save?: () => void;
    };
    const handleSaveShortcut = (event: KeyboardEvent) => {
      if (
        (event.ctrlKey || event.metaKey) &&
        event.key.toLowerCase() === "s"
      ) {
        event.preventDefault();
        event.stopImmediatePropagation();
        const frame = document.querySelector<HTMLIFrameElement>(
          'iframe[name="frameEditor"]',
        );
        const editor = (
          frame?.contentWindow as
            | (Window & { Asc?: { editor?: SaveEditor } })
            | null
        )?.Asc?.editor;
        editor?.asc_Save?.();
      }
    };
    const attachShortcut = () => {
      const frame = document.querySelector<HTMLIFrameElement>(
        'iframe[name="frameEditor"]',
      );
      const nextWindow = frame?.contentWindow || null;
      if (nextWindow === shortcutWindow) return;
      shortcutWindow?.removeEventListener(
        "keydown",
        handleSaveShortcut,
        true,
      );
      shortcutWindow = nextWindow;
      shortcutWindow?.addEventListener(
        "keydown",
        handleSaveShortcut,
        true,
      );
    };
    attachShortcut();
    window.addEventListener("keydown", handleSaveShortcut, true);
    const timer = window.setInterval(attachShortcut, 350);
    return () => {
      window.clearInterval(timer);
      window.removeEventListener("keydown", handleSaveShortcut, true);
      shortcutWindow?.removeEventListener(
        "keydown",
        handleSaveShortcut,
        true,
      );
    };
  }, [editorCanWrite]);

  useEffect(() => {
    const handleBeforeUnload = (e: BeforeUnloadEvent) => {
      if (isDirty.current) {
        e.preventDefault();
        e.returnValue = "";
      }
    };
    window.addEventListener("beforeunload", handleBeforeUnload);
    return () => {
      window.removeEventListener("beforeunload", handleBeforeUnload);
    };
  }, []);

  useLayoutEffect(() => {
    if (!hasHydrated) return;
    documentEditSequence.current = 0;
    (
      window as Window & {
        __dmsDocumentEditSequence?: number;
      }
    ).__dmsDocumentEditSequence = 0;

    const apiUrl = APP_ROOT + API_JS;
    const searchParams = new URLSearchParams(window.location.search);

    const fileId = searchParams.get("fileId");
    const templateId = searchParams.get("templateId");
    const ruleSetId = searchParams.get("ruleSetId");
    const captureTemplateId = searchParams.get("ruleCaptureTemplateId");
    const captureRuleSetId = searchParams.get("ruleCaptureRuleSetId");
    const newDoc = searchParams.get("new");
    const fileUrl = searchParams.get("url");
    const writeUrl = searchParams.get("writeUrl") || fileUrl || "";
    const paramEditing = searchParams.get("editing");
    const paramLang = searchParams.get("lang");
    const paramTheme = searchParams.get("theme");

    const editing = paramEditing === null ? true : paramEditing !== "0";
    const lang = paramLang || language;
    const uiTheme = paramTheme || theme;

    let editor: DocEditor | null = null;
    let pendingMediaUrls: Record<string, string> = {};
    let mediaRetryTimer: number | null = null;

    const applyDocumentMediaUrls = () => {
      if (Object.keys(pendingMediaUrls).length === 0) return;
      editor?.sendCommand({
        command: "asc_setImageUrls",
        data: { urls: pendingMediaUrls },
      });
    };

    const applyMediaUntilReady = () => {
      if (mediaRetryTimer !== null) return;
      const expected = Object.keys(pendingMediaUrls).length;
      if (expected === 0) return;
      let attempts = 0;
      const tick = () => {
        const frame = document.querySelector<HTMLIFrameElement>(
          'iframe[name="frameEditor"]',
        );
        const current = Object.keys(
          (frame?.contentWindow as any)?.AscCommon?.g_oDocumentUrls?.urls || {},
        ).length;
        if (current >= expected || attempts >= 100) {
          if (mediaRetryTimer !== null) {
            window.clearInterval(mediaRetryTimer);
            mediaRetryTimer = null;
          }
          return;
        }
        attempts++;
        applyDocumentMediaUrls();
      };
      tick();
      mediaRetryTimer = window.setInterval(tick, 100);
    };

    MockSocket.on("connect", server.handleConnect);
    MockSocket.on("disconnect", server.handleDisconnect);

    const installFrameBridge = (force = false) => {
      const iframe = document.querySelector<HTMLIFrameElement>(
        'iframe[name="frameEditor"]',
      );
      const win = iframe?.contentWindow as
        | (typeof window & { __dmsBridgeInstalled?: boolean })
        | undefined;
      const iframeDoc = iframe?.contentDocument;
      if (!iframeDoc || !win) {
        return false;
      }
      if (!force && win.__dmsBridgeInstalled) return true;

      const xhr = createXHRProxy(win.XMLHttpRequest);
      const fetchProxy = createFetchProxy(win);
      const _Worker = win.Worker;

      xhr.use((request: Request) => {
        return server.handleRequest(request);
      });
      fetchProxy.use((request: Request) => {
        return server.handleRequest(request);
      });
      Object.assign(win, {
        io: io,
        XMLHttpRequest: xhr,
        fetch: fetchProxy,
        Worker: function (url: string, options?: WorkerOptions) {
          const u = new URL(url, location.origin);
          return new _Worker(
            u.href.replace(u.origin, location.origin),
            options,
          );
        },
      });
      win.__dmsBridgeInstalled = true;

      // const script = iframeDoc.createElement("script");
      // script.src = apiUrl;
      // iframeDoc.body.appendChild(script);
      return true;
    };

    const onAppReady = () => {
      if (!installFrameBridge(true)) {
        console.warn("[DMS] editor bridge was not ready at app-ready");
      }
    };

    const createEditor = () => {
      const doc = server.getDocument();
      const user = server.getUser();
      const documentType = getDocumentType(doc.fileType);
      setEditorDocumentType(documentType);
      setEditorCanWrite(editing && documentType === "word");

      server.setClient({
        buildVersion: window.DocsAPI!.DocEditor.version(),
      });
      editor = new window.DocsAPI!.DocEditor("placeholder", {
        document: {
          fileType: doc.fileType,
          key: doc.key,
          title: doc.title,
          url: doc.title,

          permissions: {
            edit: editing && doc.fileType !== "pdf",
            chat: false,
            rename: editing,
            protect: editing,
            review: editing && documentType === "word",
            print: false,
          },
        },
        documentType: documentType,
        editorConfig: {
          lang: lang,
          user: {
            ...user,
          },
          ...(editing
            ? {
                coEditing: {
                  mode: "fast",
                  change: false,
                },
              }
            : {}),
          customization: {
            uiTheme: uiTheme,
            features: {
              spellcheck: {
                change: false,
              },
            },
            logo: {
              image: location.origin + APP_BASE + "/logo-name_black.svg",
              imageDark: location.origin + APP_BASE + "/logo-name_white.svg",
              url: location.origin + APP_BASE + "/",
            },
          },
        },
        events: {
          onAppReady: async () => {
            onAppReady();
            window.parent.postMessage(
              { source: "dms-office", type: "ready" },
              location.origin,
            );
            try {
              const buffer = await server.getEditorBin();
              const mediaUrls = server.getEditorMediaUrls();
              pendingMediaUrls = mediaUrls;
              editor?.sendCommand({
                command: "asc_openDocument",
                data: { buf: buffer },
              });
              // Opening the binary initializes a fresh URL registry in 7.4.
              // Reapply media after the open command and again at document-ready.
              applyMediaUntilReady();
            } catch (error) {
              console.error("Failed to open document buffer", error);
              window.parent.postMessage(
                {
                  source: "dms-office",
                  type: "error",
                  message:
                    error instanceof Error ? error.message : String(error),
                },
                location.origin,
              );
            }
          },
          onDocumentReady: () => {
            applyDocumentMediaUrls();
            window.setTimeout(applyDocumentMediaUrls, 100);
            window.parent.postMessage(
              { source: "dms-office", type: "document-ready" },
              location.origin,
            );
          },
          onDocumentStateChange: (e: { data: boolean; target: unknown }) => {
            if (e.data) {
              isDirty.current = true;
              documentEditSequence.current += 1;
              (
                window as Window & {
                  __dmsDocumentEditSequence?: number;
                }
              ).__dmsDocumentEditSequence =
                documentEditSequence.current;
              window.parent.postMessage(
                { source: "dms-office", type: "dirty" },
                location.origin,
              );
            }
          },
          onRequestOpen: (e: unknown) => {
            void e;
          },
          onError: (e: unknown) => {
            console.error("Editor error", e);
            window.parent.postMessage(
              {
                source: "dms-office",
                type: "error",
                message: String((e as { data?: unknown })?.data || "编辑器错误"),
              },
              location.origin,
            );
          },
          onInfo: (e: unknown) => {
            void e;
          },
          onWarning: (e: unknown) => {
            console.warn("Editor warning", e);
          },
          onRequestSaveAs: (e: unknown) => {
            void e;
          },
          onSaveDocument: (e: unknown) => {
            void e;
            isDirty.current = false;
          },
          onDownloadAs: (e: unknown) => {
            void e;
          },
          onSave: async (e: unknown) => {
            const event = e as {
              data?: {
                data?: {
                  data?: string | Uint8Array | ArrayBuffer | number[];
                  option?: { outputformat?: number };
                };
              };
              option?: { outputformat?: number };
            };
            const editorData = event.data?.data?.data;
            if (!editorData) {
              console.warn("[save] no document data");
              return;
            }
            try {
              const saved = await server.saveEditorBin(
                editorData,
                event.data?.data?.option?.outputformat ??
                  event.option?.outputformat,
              );
              isDirty.current = false;
              setSaveError(null);
              editor?.sendCommand({
                command: "asc_onSaveCallback",
                data: { err_code: 0 },
              });
              window.parent.postMessage(
                {
                  source: "dms-office",
                  type: "saved",
                  size: saved.size,
                  detail: saved.detail,
                },
                location.origin,
              );
            } catch (error) {
              console.error("Save failed", error);
              setSaveError(
                error instanceof Error ? error.message : String(error),
              );
              editor?.sendCommand({
                command: "asc_onSaveCallback",
                data: { err_code: 1 },
              });
              window.parent.postMessage(
                {
                  source: "dms-office",
                  type: "error",
                  message:
                    error instanceof Error ? error.message : String(error),
                },
                location.origin,
              );
            }
          },
          writeFile: async (e: unknown) => {
            void e;
            isDirty.current = false;
          },
        },
        type: "desktop",
        width: "100%",
        height: "100%",
      });
      // OnlyOffice 7.x reports app-ready after its iframe starts booting. Install
      // the bridge immediately so the editor uses our in-memory collaboration
      // server instead of opening a real socket.io connection.
      if (!installFrameBridge()) {
        window.setTimeout(() => installFrameBridge(), 0);
      }
      const attachFrameLoadBridge = () => {
        const iframe = document.querySelector<HTMLIFrameElement>(
          'iframe[name="frameEditor"]',
        );
        if (!iframe) {
          window.setTimeout(attachFrameLoadBridge, 25);
          return;
        }
        iframe.addEventListener("load", () => {
          if (!installFrameBridge(true)) {
            console.warn("[DMS] editor iframe load bridge failed");
          }
        });
      };
      window.setTimeout(attachFrameLoadBridge, 0);
      Object.assign(window, {
        editor,
        __dmsCaptureOfficeCheckpoint: async () => {
          const frame = document.querySelector<HTMLIFrameElement>(
            'iframe[name="frameEditor"]',
          );
          const runtime = (
            frame?.contentWindow as
              | (Window & {
                  Asc?: {
                    editor?: {
                      asc_nativeGetFile2?: () => string;
                    };
                  };
                })
              | null
          )?.Asc?.editor;
          const encoded = runtime?.asc_nativeGetFile2?.();
          if (!encoded) {
            throw new Error("当前编辑器无法生成 Office 检查点");
          }
          const converted = await server.convertEditorBin(
            encoded,
            undefined,
            doc.title,
          );
          return converted.bytes;
        },
        __dmsRestoreOfficeCheckpoint: async (checkpoint: Uint8Array) => {
          // Rebuilding OnlyOffice inside the same renderer retained detached
          // engine workers and grew the JS heap on every rollback. Persist the
          // checkpoint, reset the top-level document, and reapply it during
          // the next editor boot so browser resources are reclaimed.
          await stagePendingRestore(checkpoint, doc.fileType, doc.title);
          isDirty.current = false;
          window.location.reload();
          await new Promise<void>(() => undefined);
        },
      });
      return editor;
    };

    const loadEditor = () => {
      if (window.DocsAPI && window.DocsAPI.DocEditor) {
        createEditor();
        return;
      }
      let script = document.querySelector<HTMLScriptElement>(
        `script[src="${apiUrl}"]`,
      );
      if (!script) {
        script = document.createElement("script");
        script.src = apiUrl;
        document.head.appendChild(script);
      }
      script.onload = () => {
        createEditor();
      };
      script.onerror = (e) => {
        console.error("Failed to load DocsAPI script", e);
      };
    };

    const init = async () => {
      const pendingRestore = await takePendingRestore().catch(() => null);
      const applyPendingRestore = async () => {
        if (!pendingRestore) return;
        await server.restoreDocumentBytes(
          pendingRestore.bytes.slice().buffer as ArrayBuffer,
          {
            fileType: pendingRestore.fileType,
            fileName: pendingRestore.fileName,
          },
        );
        pendingMediaUrls = server.getEditorMediaUrls();
      };
      const applyRuleCaptureOverlay = () => {
        if (!captureTemplateId || !captureRuleSetId) return;
        setRuleCaptureTarget({
          templateId: captureTemplateId,
          ruleSetId: captureRuleSetId,
          templateName: searchParams.get("fileName") || "模板规则选区",
        });
      };
      if (newDoc) {
        if (blankWorkspaceInitialized.current) return;
        blankWorkspaceInitialized.current = true;
        try {
          const supportedTypes = new Set<WorkspaceFileType>([
            "docx",
            "xlsx",
            "pptx",
            "pdf",
          ]);
          const fileType = supportedTypes.has(newDoc as WorkspaceFileType)
            ? (newDoc as WorkspaceFileType)
            : "docx";
          const record = await createWorkspaceBlankDocument(fileType);
          server.openNew(fileType, record.name);
          server.setSaveHandler(createWorkspaceSaveHandler(record));
          setActiveTemplateRuleSetId(undefined);
          const nextUrl = new URL(window.location.href);
          nextUrl.searchParams.delete("new");
          nextUrl.searchParams.set("fileId", record.id);
          window.history.replaceState(null, "", nextUrl);
          await applyPendingRestore();
          loadEditor();
        } catch (error) {
          blankWorkspaceInitialized.current = false;
          const message =
            error instanceof Error
              ? error.message
              : "无法创建本地 Workspace 文件";
          console.error("Failed to initialize blank workspace file", error);
          setEditorLoadError(message);
        }
        return;
      }
      if (templateId && ruleSetId) {
        try {
          const record = await getWorkspaceTemplate(templateId);
          if (!record) {
            throw new Error("模板记录不存在，请从规则工作室重新打开");
          }
          if (!(await ensureFilePermission(record.handle, "read"))) {
            throw new Error("没有获得模板读取权限");
          }
          const file = await record.handle.getFile();
          await server.open(file, {
            fileType: record.type,
            fileName: record.name,
          });
          setActiveTemplateRuleSetId(ruleSetId);
          setRuleCaptureTarget({
            templateId,
            ruleSetId,
            templateName: record.name,
          });
          await applyPendingRestore();
          loadEditor();
        } catch (error) {
          const message =
            error instanceof Error ? error.message : "模板读取失败";
          console.error("Failed to open template rule studio", error);
          setEditorLoadError(message);
          window.parent.postMessage(
            {
              source: "dms-office",
              type: "error",
              message,
            },
            location.origin,
          );
        }
        return;
      }
      if (fileId) {
        try {
          const record = await getWorkspaceFile(fileId);
          if (!record) {
            throw new Error("本地文件记录不存在，请从“我的文件”重新打开");
          }
          if (!(await ensureFilePermission(record.handle))) {
            throw new Error("没有获得文件读写权限，请从“我的文件”重新打开");
          }
          const file = await record.handle.getFile();
          await server.open(file, {
            fileType: record.type,
            fileName: record.name,
          });
          let activeRuleSetId = record.ruleSetId;
          if (record.type === "docx" && record.templateId) {
            const template = await getWorkspaceTemplate(record.templateId);
            if (template) {
              const ruleStudio = await ensureTemplateRuleSet(template);
              activeRuleSetId = ruleStudio.ruleSet.id;
              if (record.ruleSetId !== activeRuleSetId) {
                await updateWorkspaceFileRuleBinding(record.id, activeRuleSetId);
              }
            }
          }
          setActiveTemplateRuleSetId(
            record.type === "docx" ? activeRuleSetId : undefined,
          );
          server.setSaveHandler(createWorkspaceSaveHandler(record));
          void captureWorkspaceVersion(record.id, file, "opened").catch(
            () => undefined,
          );
          void touchWorkspaceFile(record.id).catch(() => undefined);
          await applyPendingRestore();
          applyRuleCaptureOverlay();
          loadEditor();
        } catch (error) {
          const message =
            error instanceof Error ? error.message : "本地文件恢复失败";
          console.error("Failed to restore workspace file", error);
          setEditorLoadError(message);
          window.parent.postMessage(
            {
              source: "dms-office",
              type: "error",
              message,
            },
            location.origin,
          );
        }
        return;
      }
      if (fileUrl && !fileId) {
        const resolvedFileUrl = new URL(fileUrl, location.origin);
        await server.openUrl(resolvedFileUrl.href, {
          fileType: searchParams.get("fileType") || "",
          fileName: searchParams.get("fileName") || "",
          writeUrl,
          loader: async (url) => {
            const response = await fetch(url);
            if (!response.ok) {
              throw new Error(`文件读取失败：HTTP ${response.status}`);
            }
            server.setBaseSha256(response.headers.get("ETag"));
            return response.arrayBuffer();
          },
        });
      }
      await applyPendingRestore();
      applyRuleCaptureOverlay();
      loadEditor();
    }

    void init().catch((error) => {
      const message =
        error instanceof Error ? error.message : "文档载入失败";
      console.error("Failed to initialize editor", error);
      setEditorLoadError(message);
    });

    return () => {
      MockSocket.off("connect", server.handleConnect);
      MockSocket.off("disconnect", server.handleDisconnect);
      if (mediaRetryTimer !== null) {
        window.clearInterval(mediaRetryTimer);
      }
      document
        .querySelector<HTMLIFrameElement>('iframe[name="frameEditor"]')
        ?.remove();
      setEditorDocumentType(null);
      setEditorCanWrite(false);
      setRuleCaptureTarget(null);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [hasHydrated]);

  return (
    <>
    <AiOfficeTab
      documentType={editorDocumentType}
      canEdit={editorCanWrite}
    />
    <AiCursorTool
      documentType={editorDocumentType}
      canEdit={editorCanWrite}
    />
    <AiWriterPanel
      documentType={editorDocumentType}
      canEdit={editorCanWrite}
    />
    {ruleCaptureTarget && (
      <TemplateRuleCapture
        templateId={ruleCaptureTarget.templateId}
        ruleSetId={ruleCaptureTarget.ruleSetId}
        templateName={ruleCaptureTarget.templateName}
      />
    )}
    {saveError && (
      <div
        role="alert"
        className="fixed left-1/2 top-4 z-[120] w-[min(620px,calc(100vw-32px))] -translate-x-1/2 rounded-2xl border border-amber-200/80 bg-white/95 px-4 py-3 text-slate-800 shadow-xl backdrop-blur"
      >
        <div className="flex items-start gap-3">
          <p className="mt-0.5 text-sm font-semibold text-amber-700">
            保存未完成
          </p>
          <p className="min-w-0 flex-1 text-xs leading-5 text-slate-600">
            {saveError}
            {saveError.includes("保存冲突") &&
              " 本地修改仍保留在当前页面；请先导出或复制修改，再重新载入最新版。"}
          </p>
          <button
            type="button"
            className="rounded-full px-2 py-1 text-xs text-slate-500 hover:bg-slate-100"
            onClick={() => setSaveError(null)}
          >
            关闭
          </button>
        </div>
      </div>
    )}
    {editorLoadError && (
      <div className="fixed inset-0 z-[100] grid place-items-center bg-slate-950/35 p-6 backdrop-blur-sm">
        <div className="w-full max-w-md rounded-2xl border border-white/70 bg-white p-6 shadow-2xl">
          <p className="text-base font-semibold text-slate-900">
            无法打开本地文件
          </p>
          <p className="mt-2 text-sm leading-6 text-slate-600">
            {editorLoadError}
          </p>
          <button
            type="button"
            onClick={() => {
              window.location.href = `${APP_ROOT}/workspace`;
            }}
            className="mt-5 rounded-full bg-slate-900 px-4 py-2 text-sm font-medium text-white hover:bg-slate-800"
          >
            返回我的文件
          </button>
        </div>
      </div>
    )}
    <div>
      <div className="w-screen h-screen">
        <div id="placeholder">
          <iframe
            className="w-0 h-0 hidden"
            src={APP_ROOT + PRELOAD_HTML}
          ></iframe>
        </div>
      </div>
    </div>
    </>
  );
}
