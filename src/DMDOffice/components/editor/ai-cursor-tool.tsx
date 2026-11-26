"use client";

import {
  AlignLeft,
  ArrowUp,
  Check,
  Expand,
  Paintbrush,
  PenLine,
  Shrink,
  Sparkles,
  WandSparkles,
  X,
} from "lucide-react";
import {
  renderWriterBlocks,
  type WriterBlock,
} from "@/utils/editor/ai-writer";
import {
  streamAiTransform,
  type AiTransformAction,
} from "@/utils/editor/ai-client";
import AiTraceDrawer from "@/components/editor/ai-trace-drawer";
import WriterBlockPreview from "@/components/editor/writer-block-preview";
import { useCallback, useEffect, useRef, useState } from "react";

type CursorPhase =
  | "idle"
  | "generating"
  | "preview"
  | "applying"
  | "done"
  | "error";

interface AiCursorToolProps {
  documentType: string | null;
  canEdit: boolean;
}

interface AscEditorRuntime {
  getCountPages?: () => number;
  asc_GetSelectedText?: (
    clearText?: boolean,
    properties?: { Numbering?: boolean },
  ) => string;
  asc_GetSelectionBounds?: () => number[][];
  pluginMethod_PasteHtml?: (html: string) => void;
}

interface EditorFrameWindow extends Window {
  Asc?: {
    editor?: AscEditorRuntime;
  };
}

interface EditorContext {
  selection: string;
  x: number;
  y: number;
  visible: boolean;
}

const actions: Array<{
  action: AiTransformAction;
  label: string;
  description: string;
  icon: typeof AlignLeft;
}> = [
  {
    action: "repair_format",
    label: "修复格式",
    description: "重排层级、列表或表格",
    icon: Paintbrush,
  },
  {
    action: "polish",
    label: "润色",
    description: "保持原意，改善表达",
    icon: WandSparkles,
  },
  {
    action: "expand",
    label: "扩写",
    description: "补充动作、对象和指标",
    icon: Expand,
  },
  {
    action: "compress",
    label: "压缩",
    description: "保留事实，去除重复",
    icon: Shrink,
  },
];

export default function AiCursorTool({
  documentType,
  canEdit,
}: AiCursorToolProps) {
  const [context, setContext] = useState<EditorContext>({
    selection: "",
    x: 0,
    y: 0,
    visible: false,
  });
  const [open, setOpen] = useState(false);
  const [phase, setPhase] = useState<CursorPhase>("idle");
  const [instruction, setInstruction] = useState("");
  const [selectionInputOpen, setSelectionInputOpen] = useState(false);
  const [status, setStatus] = useState("选择文字后让 AI 修复，或在光标处续写");
  const [trace, setTrace] = useState<string[]>([]);
  const [preview, setPreview] = useState<WriterBlock[]>([]);
  const [reviewed, setReviewed] = useState(false);
  const [startedAt, setStartedAt] = useState<number | null>(null);
  const [originalSelection, setOriginalSelection] = useState("");
  const [activeAction, setActiveAction] =
    useState<AiTransformAction | null>(null);
  const [writerOverlayOpen, setWriterOverlayOpen] = useState(false);
  const [traceOpen, setTraceOpen] = useState(false);
  const controllerRef = useRef<AbortController | null>(null);
  const openRef = useRef(false);
  const resetRef = useRef<() => void>(() => undefined);
  const setCursorOpenRef = useRef<(value: boolean) => void>(() => undefined);

  useEffect(() => {
    openRef.current = open;
  }, [open]);

  useEffect(() => {
    window.dispatchEvent(
      new CustomEvent("dms:ai-cursor-available", {
        detail: { visible: context.visible && !writerOverlayOpen },
      }),
    );
  }, [context.visible, writerOverlayOpen]);

  useEffect(() => {
    if (documentType !== "word" || !canEdit) return;
    let shortcutWindow: Window | null = null;
    const handleEditorShortcut = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        event.stopImmediatePropagation();
        const latest = readEditorContext();
        if (latest) {
          setContext(latest);
          setSelectionInputOpen(Boolean(latest.selection.trim()));
        }
        setOpen(true);
        window.dispatchEvent(
          new CustomEvent("dms:ai-cursor-open", {
            detail: { open: true },
          }),
        );
      }
      if (event.key === "Escape") {
        setCursorOpenRef.current(false);
        resetRef.current();
      }
    };
    const update = () => {
      const frame = document.querySelector<HTMLIFrameElement>(
        'iframe[name="frameEditor"]',
      );
      const nextShortcutWindow = frame?.contentWindow || null;
      if (nextShortcutWindow !== shortcutWindow) {
        shortcutWindow?.removeEventListener("keydown", handleEditorShortcut, true);
        shortcutWindow = nextShortcutWindow;
        shortcutWindow?.addEventListener("keydown", handleEditorShortcut, true);
      }
      const next = readEditorContext();
      if (!next) {
        if (!openRef.current) {
          setContext((current) => ({ ...current, visible: false }));
        }
        return;
      }
      setContext(next);
    };
    update();
    const timer = window.setInterval(update, 350);
    return () => {
      window.clearInterval(timer);
      shortcutWindow?.removeEventListener("keydown", handleEditorShortcut, true);
      controllerRef.current?.abort();
    };
  }, [canEdit, documentType]);

  const reset = useCallback(() => {
    controllerRef.current?.abort();
    controllerRef.current = null;
    setPhase("idle");
    setTrace([]);
    setPreview([]);
    setReviewed(false);
    setStartedAt(null);
    setTraceOpen(false);
    setOriginalSelection("");
    setActiveAction(null);
    setInstruction("");
    setSelectionInputOpen(false);
    setStatus("选择文字后让 AI 修复，或在光标处续写");
  }, []);

  const setCursorOpen = useCallback((value: boolean) => {
    setOpen(value);
    window.dispatchEvent(
      new CustomEvent("dms:ai-cursor-open", { detail: { open: value } }),
    );
  }, []);

  useEffect(() => {
    resetRef.current = reset;
  }, [reset]);

  useEffect(() => {
    setCursorOpenRef.current = setCursorOpen;
  }, [setCursorOpen]);

  useEffect(() => {
    const closeForDocumentAi = () => {
      setCursorOpen(false);
      reset();
    };
    window.addEventListener(
      "dms:ai-document-tab-open",
      closeForDocumentAi,
    );
    return () => {
      window.removeEventListener(
        "dms:ai-document-tab-open",
        closeForDocumentAi,
      );
    };
  }, [reset, setCursorOpen]);

  useEffect(() => {
    if (documentType !== "word" || !canEdit || writerOverlayOpen) return;
    const handleDocumentShortcut = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "k") {
        const latest = readEditorContext();
        if (!latest?.visible) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        setContext(latest);
        setSelectionInputOpen(Boolean(latest.selection.trim()));
        setCursorOpen(true);
      }
    };
    window.addEventListener("keydown", handleDocumentShortcut, true);
    return () => {
      window.removeEventListener("keydown", handleDocumentShortcut, true);
    };
  }, [canEdit, documentType, setCursorOpen, writerOverlayOpen]);

  useEffect(() => {
    if (phase !== "done") return;
    const timer = window.setTimeout(() => {
      setCursorOpen(false);
      reset();
    }, 2200);
    return () => window.clearTimeout(timer);
  }, [phase, reset, setCursorOpen]);

  useEffect(() => {
    const handleWriterOpen = (event: Event) => {
      const detail = (event as CustomEvent<{ open?: boolean }>).detail;
      setWriterOverlayOpen(Boolean(detail?.open));
      if (detail?.open) {
        setCursorOpen(false);
        reset();
      }
    };
    window.addEventListener("dms:ai-writer-open", handleWriterOpen);
    return () => {
      window.removeEventListener("dms:ai-writer-open", handleWriterOpen);
    };
  }, [reset, setCursorOpen]);

  const runAction = useCallback(
    async (action: AiTransformAction) => {
      const latest = readEditorContext();
      if (!latest) {
        setPhase("error");
        setStatus("编辑器尚未就绪");
        return;
      }
      if (action !== "continue" && !latest.selection.trim()) {
        setPhase("error");
        setStatus("请先在文档中选中需要处理的文字");
        return;
      }
      if (action === "custom" && !instruction.trim()) {
        setStatus("请输入希望 AI 如何调整选区");
        return;
      }

      const controller = new AbortController();
      controllerRef.current?.abort();
      controllerRef.current = controller;
      setActiveAction(action);
      setOriginalSelection(latest.selection);
      setTrace([]);
      setPreview([]);
      setReviewed(false);
      setStartedAt(Date.now());
      setTraceOpen(false);
      setPhase("generating");
      setStatus(
        action === "continue"
          ? "DeepSeek 正在准备续写内容"
          : action === "custom"
            ? "DeepSeek 正在按你的要求调整选区"
            : "DeepSeek 正在处理和自检选区",
      );

      const blocks: WriterBlock[] = [];
      let reviewSummary = "";
      try {
        for await (const event of streamAiTransform(
          action,
          action === "continue" ? latest.selection : latest.selection,
          transformInstruction(action, latest.selection, instruction),
          controller.signal,
        )) {
          if (event.type === "progress") {
            setStatus(event.message);
          } else if (event.type === "block") {
            blocks.push(event.block);
          } else if (event.type === "review") {
            reviewSummary = event.summary;
          } else if (event.type === "trace") {
            setTrace((current) => [...current, event.message]);
          } else if (event.type === "error") {
            throw new Error(event.message);
          }
        }
        if (!blocks.length) {
          throw new Error("AI 没有返回可应用的内容");
        }

        setPreview(blocks);
        setReviewed(Boolean(reviewSummary));
        setPhase("preview");
        setStatus(
          reviewSummary
            ? `AI 已生成并自检：${reviewSummary}`
            : "AI 已生成建议，请确认后应用",
        );
      } catch (error) {
        if (controller.signal.aborted) return;
        setPhase("error");
        setStatus(error instanceof Error ? error.message : "AI 处理失败");
      }
    },
    [instruction],
  );

  const applyResult = useCallback(() => {
    if (!activeAction || !preview.length) return;
    const runtime = getEditorRuntime();
    const latest = readEditorContext();
    if (!runtime || !latest) {
      setPhase("error");
      setStatus("编辑器尚未就绪，无法应用修改");
      return;
    }
    if (
      activeAction !== "continue" &&
      normalizeSelection(latest.selection) !== normalizeSelection(originalSelection)
    ) {
      setPhase("error");
      setStatus("原选区已经变化，请重新选择后再执行");
      return;
    }

    setPhase("applying");
    try {
      runtime.pluginMethod_PasteHtml?.(renderWriterBlocks(preview));
      setPhase("done");
      setStatus(
        activeAction === "continue"
          ? "续写内容已插入当前光标"
          : "AI 修改已替换当前选区",
      );
    } catch (error) {
      setPhase("error");
      setStatus(error instanceof Error ? error.message : "应用修改失败");
    }
  }, [activeAction, originalSelection, preview]);

  useEffect(() => {
    if (phase !== "preview" || activeAction !== "continue") return;
    const handlePredictionShortcut = (event: KeyboardEvent) => {
      if (
        event.key === "Tab" &&
        !event.shiftKey &&
        !event.altKey &&
        !event.ctrlKey &&
        !event.metaKey
      ) {
        event.preventDefault();
        event.stopImmediatePropagation();
        applyResult();
      }
    };
    const frame = document.querySelector<HTMLIFrameElement>(
      'iframe[name="frameEditor"]',
    );
    const frameWindow = frame?.contentWindow;
    window.addEventListener(
      "keydown",
      handlePredictionShortcut,
      true,
    );
    frameWindow?.addEventListener(
      "keydown",
      handlePredictionShortcut,
      true,
    );
    return () => {
      window.removeEventListener(
        "keydown",
        handlePredictionShortcut,
        true,
      );
      frameWindow?.removeEventListener(
        "keydown",
        handlePredictionShortcut,
        true,
      );
    };
  }, [activeAction, applyResult, phase]);

  if (
    documentType !== "word" ||
    !canEdit ||
    !context.visible ||
    writerOverlayOpen
  ) {
    return null;
  }

  const hasSelection = Boolean(context.selection.trim());
  const previewHasTable = preview.some((block) => block.kind === "table");
  const viewportWidth = typeof window === "undefined" ? 1280 : window.innerWidth;
  const viewportHeight =
    typeof window === "undefined" ? 720 : window.innerHeight;
  const bubbleLeft = clamp(context.x + 8, 8, viewportWidth - 48);
  const bubbleTop = clamp(context.y - 34, 8, viewportHeight - 44);
  const inlineWidth = hasSelection ? (selectionInputOpen ? 440 : 410) : 440;
  const panelLeft = clamp(
    context.x + 10,
    12,
    viewportWidth - inlineWidth - 12,
  );
  const panelTop = clamp(context.y + 16, 12, Math.max(12, viewportHeight - 150));
  const reviewLeft = clamp(
    context.x + 10,
    12,
    viewportWidth - (previewHasTable ? 572 : 342),
  );
  const reviewTop = clamp(
    context.y + 16,
    12,
    viewportHeight - (previewHasTable ? 350 : 210),
  );
  const elapsed = startedAt
    ? Math.max(0, Math.floor((Date.now() - startedAt) / 1000))
    : 0;

  return (
    <div className="pointer-events-none fixed inset-0 z-[9999] font-sans">
      {(phase === "generating" || phase === "applying") && (
        <div className="ai-hud-enter pointer-events-auto fixed left-1/2 top-4 flex -translate-x-1/2 items-center gap-2 rounded-full border border-slate-200 bg-white/88 px-3 py-2 text-slate-800 shadow-[0_12px_35px_rgba(15,23,42,0.16)] backdrop-blur-xl">
          <Sparkles className="size-3.5 animate-pulse text-sky-600" />
          <span className="max-w-[360px] truncate text-[11px] text-slate-700">
            {status}
          </span>
          <span className="font-mono text-[9px] text-slate-500">
            {elapsed}s · {trace.length} 行
          </span>
          <button
            type="button"
            onClick={() => setTraceOpen(true)}
            className="rounded-full border border-slate-200 px-2 py-1 text-[9px] text-slate-500 hover:bg-slate-100 hover:text-slate-900"
          >
            详情
          </button>
          {phase === "generating" && (
            <button
              type="button"
              onClick={reset}
              className="grid size-6 place-items-center rounded-full text-slate-400 hover:bg-rose-50 hover:text-rose-600"
              aria-label="停止 AI 操作"
            >
              <X className="size-3" />
            </button>
          )}
        </div>
      )}

      <button
        type="button"
        className={`ai-launcher-float pointer-events-auto absolute grid size-7 place-items-center rounded-full border border-sky-200 bg-white/92 text-sky-600 shadow-[0_8px_24px_rgba(15,23,42,0.16)] backdrop-blur-xl transition duration-300 hover:-translate-y-1 hover:border-sky-300 hover:bg-white ${
          phase === "idle" && !open ? "flex" : "hidden"
        }`}
        style={{ left: bubbleLeft, top: bubbleTop }}
        onClick={() => {
          if (open) {
            setCursorOpen(false);
            reset();
          } else {
            reset();
            setSelectionInputOpen(false);
            setCursorOpen(true);
          }
        }}
        data-testid="ai-cursor-bubble"
        aria-label={hasSelection ? "打开选区 AI" : "打开光标 AI"}
      >
        <Sparkles className="size-3" />
      </button>

      {open && phase === "idle" && hasSelection && (
        <section
          className={`ai-command-panel pointer-events-auto absolute flex h-9 items-center gap-0.5 rounded-full border border-slate-200 bg-white/90 p-1 text-slate-700 shadow-[0_12px_35px_rgba(15,23,42,0.16)] backdrop-blur-xl ${
            selectionInputOpen
              ? "w-[min(440px,calc(100vw-2rem))]"
              : ""
          }`}
          style={{ left: panelLeft, top: panelTop }}
          aria-label="选区 AI 工具"
          data-testid="ai-cursor-panel"
        >
          {selectionInputOpen ? (
            <>
              <Sparkles className="ml-1 size-3.5 shrink-0 text-sky-600" />
              <input
                autoFocus
                maxLength={2000}
                value={instruction}
                onChange={(event) => setInstruction(event.target.value)}
                onKeyDown={(event) => {
                  if (
                    event.key === "Enter" &&
                    !event.shiftKey &&
                    instruction.trim()
                  ) {
                    event.preventDefault();
                    void runAction("custom");
                  }
                }}
                className="h-8 min-w-0 flex-1 bg-transparent text-[11px] text-slate-800 outline-none placeholder:text-slate-400"
                placeholder="告诉 AI 怎么调整选区… Enter 执行"
                data-testid="ai-selection-instruction"
              />
              <button
                type="button"
                onClick={() => void runAction("custom")}
                disabled={!instruction.trim()}
                className="grid size-7 shrink-0 place-items-center rounded-full bg-sky-600 text-white transition hover:bg-sky-700 disabled:cursor-not-allowed disabled:bg-slate-200 disabled:text-slate-400"
                aria-label="执行自由调整"
                data-testid="ai-action-custom"
              >
                <ArrowUp className="size-3.5" />
              </button>
            </>
          ) : (
            <>
              <span className="grid size-7 place-items-center rounded-full text-sky-600">
                <Sparkles className="size-3.5" />
              </span>
              {actions.map((item) => {
                const Icon = item.icon;
                return (
                  <button
                    key={item.action}
                    type="button"
                    onClick={() => void runAction(item.action)}
                    className="flex h-7 items-center gap-1 rounded-full px-2 text-[10px] text-slate-600 transition hover:bg-sky-50 hover:text-slate-950"
                    title={item.description}
                    data-testid={`ai-action-${item.action}`}
                  >
                    <Icon className="size-3 text-sky-600" />
                    {item.label}
                  </button>
                );
              })}
              <button
                type="button"
                onClick={() => setSelectionInputOpen(true)}
                className="flex h-7 items-center gap-1 rounded-full px-2 text-[10px] text-slate-600 transition hover:bg-sky-50 hover:text-slate-950"
                title="输入自己的调整要求"
                data-testid="ai-open-selection-instruction"
              >
                <PenLine className="size-3 text-sky-600" />
                自由调整
              </button>
            </>
          )}
          <button
            type="button"
            className="grid size-7 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-800"
            onClick={() => {
              setCursorOpen(false);
              reset();
            }}
            aria-label="关闭选区 AI"
          >
            <X className="size-3" />
          </button>
        </section>
      )}

      {open && phase === "idle" && !hasSelection && (
        <section
          className="ai-command-panel pointer-events-auto absolute flex w-[min(440px,calc(100vw-2rem))] items-center gap-2 rounded-full border border-slate-200 bg-white/92 px-2 text-slate-800 shadow-[0_12px_35px_rgba(15,23,42,0.16)] backdrop-blur-xl"
          style={{ left: panelLeft, top: panelTop }}
          aria-label="光标 AI 续写"
          data-testid="ai-cursor-panel"
        >
          <Sparkles className="ml-1 size-3.5 shrink-0 text-sky-600" />
          <input
            value={instruction}
            onChange={(event) => setInstruction(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === "Enter" && !event.shiftKey) {
                event.preventDefault();
                void runAction("continue");
              }
            }}
            className="h-10 min-w-0 flex-1 bg-transparent text-xs text-slate-800 outline-none placeholder:text-slate-400"
            placeholder="续写什么？Enter 开始"
            data-testid="ai-cursor-instruction"
          />
          <button
            type="button"
            onClick={() => void runAction("continue")}
            className="grid size-8 shrink-0 place-items-center rounded-full bg-slate-900 text-white"
            aria-label="开始续写"
            data-testid="ai-action-continue"
          >
            <Sparkles className="size-3.5" />
          </button>
          <button
            type="button"
            className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-800"
            onClick={() => {
              setCursorOpen(false);
              reset();
            }}
            aria-label="关闭光标 AI"
          >
            <X className="size-3" />
          </button>
        </section>
      )}

      {phase === "preview" && activeAction === "continue" && (
        <section
          className="ai-command-panel pointer-events-auto absolute w-[min(460px,calc(100vw-2rem))] rounded-2xl border border-sky-100/80 bg-white/78 p-3 text-slate-500 shadow-[0_14px_45px_rgba(15,23,42,0.12)] backdrop-blur-xl"
          style={{ left: panelLeft, top: panelTop }}
          aria-label="AI 光标预测"
          data-testid="ai-cursor-prediction"
        >
          <p className="max-h-28 overflow-auto whitespace-pre-wrap text-[11px] italic leading-5 text-slate-500/80">
            {previewSummary(preview)}
          </p>
          <div className="mt-2 flex items-center justify-between">
            <span className="flex items-center gap-1 text-[9px] text-slate-400">
              <Sparkles className="size-2.5 text-sky-500" />
              DeepSeek 预测 · 尚未写入
            </span>
            <div className="flex items-center gap-1.5">
              <button
                type="button"
                onClick={() => {
                  setCursorOpen(false);
                  reset();
                }}
                className="h-7 rounded-full px-2.5 text-[9px] text-slate-500 hover:bg-slate-100"
              >
                Esc 忽略
              </button>
              <button
                type="button"
                onClick={applyResult}
                className="flex h-7 items-center gap-1 rounded-full bg-sky-600 px-3 text-[9px] font-semibold text-white hover:bg-sky-700"
                data-testid="ai-cursor-prediction-accept"
              >
                <Check className="size-3" />
                Tab 接受
              </button>
            </div>
          </div>
        </section>
      )}

      {phase === "preview" && activeAction !== "continue" && (
        <section
          className={`ai-command-panel pointer-events-auto absolute rounded-2xl border border-slate-200/80 bg-white/90 p-3 text-slate-800 shadow-[0_20px_60px_rgba(15,23,42,0.18)] backdrop-blur-xl ${
            previewHasTable
              ? "w-[min(560px,calc(100vw-2rem))]"
              : "w-[330px]"
          }`}
          style={{
            left: previewHasTable ? reviewLeft : panelLeft,
            top: previewHasTable ? reviewTop : panelTop,
          }}
          aria-label="AI 修改预览"
          data-testid="ai-cursor-preview"
        >
          <div className="flex items-center justify-between">
            <span className="flex items-center gap-1.5 text-[10px] font-medium text-slate-600">
              <Sparkles className="size-3 text-sky-600" />
              AI 修改已就绪
            </span>
            {reviewed && (
              <span className="flex items-center gap-1 text-[9px] text-emerald-600">
                <Check className="size-2.5" />
                已自检
              </span>
            )}
          </div>
          {previewHasTable ? (
            <div className="mt-2 max-h-56 overflow-auto rounded-xl border border-slate-200 bg-white p-2">
              <WriterBlockPreview blocks={preview} />
            </div>
          ) : (
            <div className="mt-2 line-clamp-2 text-[10px] leading-4 text-slate-500">
              {previewSummary(preview)}
            </div>
          )}
          <div className="mt-2.5 flex items-center gap-1.5">
            <button
              type="button"
              onClick={applyResult}
              className="flex h-8 flex-1 items-center justify-center gap-1 rounded-full bg-sky-600 text-[10px] font-semibold text-white"
              data-testid="ai-cursor-apply"
            >
              <Check className="size-3" />
              接受
            </button>
            <button
              type="button"
              onClick={reset}
              className="h-8 rounded-full border border-slate-200 px-3 text-[10px] text-slate-600 hover:bg-slate-50"
            >
              拒绝
            </button>
            <button
              type="button"
              onClick={() => setTraceOpen(true)}
              className="grid size-8 place-items-center rounded-full border border-slate-200 text-slate-500 hover:bg-slate-50 hover:text-slate-800"
              aria-label="查看 AI 工作详情"
            >
              <AlignLeft className="size-3" />
            </button>
          </div>
        </section>
      )}

      {(phase === "done" || phase === "error") && (
        <div
          className={`ai-hud-enter pointer-events-auto fixed left-1/2 top-4 -translate-x-1/2 rounded-full border px-3 py-2 text-[10px] shadow-xl backdrop-blur-xl ${
            phase === "done"
              ? "border-emerald-200 bg-emerald-50/92 text-emerald-700"
              : "border-rose-200 bg-rose-50/92 text-rose-700"
          }`}
          data-testid="ai-cursor-result"
        >
          {status}
        </div>
      )}

      <AiTraceDrawer
        open={traceOpen}
        status={status}
        trace={trace}
        startedAt={startedAt}
        onClose={() => setTraceOpen(false)}
      />
    </div>
  );
}

function readEditorContext(): EditorContext | null {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as EditorFrameWindow | null;
  const editor = frameWindow?.Asc?.editor;
  if (!frame || !frameWindow || !editor?.asc_GetSelectionBounds) {
    return null;
  }

  let pageCount = 0;
  try {
    pageCount = editor.getCountPages?.() || 0;
  } catch {
    return null;
  }
  if (pageCount <= 0) return null;

  let bounds: number[][] = [];
  try {
    bounds = editor.asc_GetSelectionBounds();
  } catch {
    return null;
  }
  const candidates = (bounds || []).filter(
    (point): point is number[] =>
      Array.isArray(point) &&
      Number.isFinite(point[0]) &&
      Number.isFinite(point[1]),
  );
  if (!candidates.length) {
    return null;
  }
  const frameRect = frame.getBoundingClientRect();
  const mainRect =
    frameWindow.document
      .getElementById("id_main")
      ?.getBoundingClientRect() || { left: 0, top: 0 };
  const visibleCandidates = candidates.filter(
    (point) =>
      point[0] > 0 &&
      point[1] > 0 &&
      point[0] < frameRect.width &&
      point[1] < frameRect.height,
  );
  const anchor = visibleCandidates.at(-1) || candidates[0];
  let selection = "";
  try {
    selection =
      editor.asc_GetSelectedText?.(false, { Numbering: false }) || "";
  } catch {
    return null;
  }
  return {
    selection,
    x: frameRect.left + mainRect.left + anchor[0],
    y: frameRect.top + mainRect.top + anchor[1],
    visible: visibleCandidates.length > 0,
  };
}

function getEditorRuntime() {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as EditorFrameWindow | null;
  return frameWindow?.Asc?.editor || null;
}

function normalizeSelection(value: string) {
  return value.replace(/\r\n/g, "\n").trim();
}

function looksLikeTable(value: string) {
  return (
    value.includes("\t") ||
    /(事项|现状|责任人|完成时间|风险|触发信号|应对措施)/.test(value)
  );
}

function transformInstruction(
  action: AiTransformAction,
  selection: string,
  instruction: string,
) {
  if (action === "continue") {
    return instruction.trim() || "紧接当前位置继续写下一段，保持上下文连贯";
  }
  if (action === "custom") {
    return instruction.trim();
  }
  if (action === "repair_format" && looksLikeTable(selection)) {
    return "识别选区中的表格结构，保留原有事实，输出完整可替换的 table block；表头与每行单元格数必须一致，不要把表格压成纯文本。";
  }
  if (action === "repair_format") {
    return "保留原有事实，修复段落层级、列表或表格格式，输出完整可替换内容。";
  }
  return "";
}

function previewSummary(blocks: WriterBlock[]) {
  const text = blocks
    .map((block) => {
      if (
        block.kind === "title" ||
        block.kind === "subtitle" ||
        block.kind === "heading" ||
        block.kind === "paragraph"
      ) {
        return block.text;
      }
      if (block.kind === "bullets" || block.kind === "steps") {
        return block.items.join("；");
      }
      if (block.kind === "revision") {
        return `${block.target}：${block.replacement}`;
      }
      if (block.kind === "table_operation") {
        return `表格 ${block.table}：${block.reason}`;
      }
      if (block.kind === "content_control") {
        return `控件 ${block.control}：${block.value}`;
      }
      return `表格：${block.headers.join(" / ")}，共 ${block.rows.length} 行`;
    })
    .join(" ");
  return `${text.slice(0, 150)}${text.length > 150 ? "…" : ""}`;
}

function clamp(value: number, min: number, max: number) {
  return Math.min(Math.max(value, min), Math.max(min, max));
}
