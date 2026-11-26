"use client";

import {
  ChevronDown,
  ChevronUp,
  Pause,
  Play,
  Square,
  WandSparkles,
  X,
} from "lucide-react";
import {
  getWriterFormatName,
  renderWriterBlock,
  splitIntoWritingChunks,
  type WriterBlock,
  type WriterFormat,
} from "@/utils/editor/ai-writer";
import {
  getAiFallbackBlocks,
  streamAiWriting,
} from "@/utils/editor/ai-client";
import AiTraceDrawer from "@/components/editor/ai-trace-drawer";
import {
  captureWordTableAnchors,
  formatNewWordTablesForPagination,
} from "@/utils/editor/word-document";
import { useCallback, useEffect, useRef, useState } from "react";

type WriterPhase = "idle" | "writing" | "paused" | "done" | "error";
type WriterSpeed = "slow" | "normal" | "fast";

interface AiWriterPanelProps {
  documentType: string | null;
  canEdit: boolean;
}

interface AscEditorRuntime {
  Add_NewParagraph?: () => void;
  put_TextPrFontName?: (name: string) => void;
  put_TextPrFontSize?: (size: number) => void;
  put_TextPrBold?: (bold: boolean) => void;
  put_PrAlign?: (align: number) => void;
  put_LineSpacingBeforeAfter?: (where: number, points: number) => void;
  put_KeepNext?: (keep: boolean) => void;
  put_KeepLines?: (keep: boolean) => void;
  put_ListType?: (
    type: number | boolean,
    autoNumType?: number,
    level?: number,
  ) => void;
  pluginMethod_PasteHtml?: (html: string) => void;
  pluginMethod_InputText?: (text: string) => void;
}

interface EditorFrameWindow extends Window {
  Asc?: {
    editor?: AscEditorRuntime;
  };
}

const speedSettings: Record<
  WriterSpeed,
  { chunkSize: number; delay: number; label: string }
> = {
  slow: { chunkSize: 3, delay: 90, label: "演示" },
  normal: { chunkSize: 5, delay: 55, label: "标准" },
  fast: { chunkSize: 8, delay: 30, label: "快速" },
};

const formats: WriterFormat[] = ["report", "plan", "minutes"];

export default function AiWriterPanel({
  documentType,
  canEdit,
}: AiWriterPanelProps) {
  const [open, setOpen] = useState(false);
  const [topic, setTopic] = useState("");
  const [format, setFormat] = useState<WriterFormat>("report");
  const [speed, setSpeed] = useState<WriterSpeed>("normal");
  const [phase, setPhase] = useState<WriterPhase>("idle");
  const [status, setStatus] = useState("在文档中放置光标，然后输入主题");
  const [progress, setProgress] = useState(0);
  const [insertedChars, setInsertedChars] = useState(0);
  const [totalChars, setTotalChars] = useState(0);
  const [providerLabel, setProviderLabel] = useState("等待 AI 服务");
  const [traceEvents, setTraceEvents] = useState<string[]>([]);
  const [startedAt, setStartedAt] = useState<number | null>(null);
  const [cursorToolOpen, setCursorToolOpen] = useState(false);
  const [traceOpen, setTraceOpen] = useState(false);
  const [optionsOpen, setOptionsOpen] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const pausedRef = useRef(false);
  const stoppedRef = useRef(false);
  const runningRef = useRef(false);
  const runIdRef = useRef(0);
  const abortRef = useRef<AbortController | null>(null);
  const topicRef = useRef<HTMLTextAreaElement | null>(null);

  const setWorkspaceOpen = useCallback((value: boolean) => {
    setOpen(value);
    window.dispatchEvent(
      new CustomEvent("dms:ai-writer-open", { detail: { open: value } }),
    );
  }, []);

  useEffect(() => {
    const handleCursorOpen = (event: Event) => {
      const detail = (event as CustomEvent<{ open?: boolean }>).detail;
      setCursorToolOpen(Boolean(detail?.open));
      if (detail?.open) setOpen(false);
    };
    window.addEventListener("dms:ai-cursor-open", handleCursorOpen);
    return () => {
      window.removeEventListener("dms:ai-cursor-open", handleCursorOpen);
    };
  }, []);

  useEffect(() => {
    const closeForDocumentAi = () => {
      setWorkspaceOpen(false);
      setOptionsOpen(false);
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
  }, [setWorkspaceOpen]);

  useEffect(() => {
    const onShortcut = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        setWorkspaceOpen(false);
        setOptionsOpen(false);
      }
    };
    window.addEventListener("keydown", onShortcut);
    return () => window.removeEventListener("keydown", onShortcut);
  }, [setWorkspaceOpen]);

  useEffect(() => {
    if (!notice) return;
    const timer = window.setTimeout(() => setNotice(null), 2800);
    return () => window.clearTimeout(timer);
  }, [notice]);

  useEffect(() => {
    if (open) {
      window.setTimeout(() => topicRef.current?.focus(), 50);
    }
  }, [open]);

  useEffect(() => {
    return () => {
      stoppedRef.current = true;
      abortRef.current?.abort();
      runIdRef.current += 1;
    };
  }, []);

  const stopWriting = useCallback(() => {
    stoppedRef.current = true;
    pausedRef.current = false;
    runningRef.current = false;
    abortRef.current?.abort();
    abortRef.current = null;
    setTraceOpen(false);
    setPhase("idle");
    setStatus("已停止写入");
  }, []);

  const pauseWriting = useCallback(() => {
    pausedRef.current = true;
    setPhase("paused");
    setStatus("已暂停，点击继续从光标处写入");
  }, []);

  const resumeWriting = useCallback(() => {
    pausedRef.current = false;
    setPhase("writing");
    setStatus("继续写入中");
  }, []);

  const startWriting = useCallback(async () => {
    const cleanTopic = topic.trim();
    if (!cleanTopic || runningRef.current) return;

    const runtime = getEditorRuntime();
    if (!runtime) {
      setPhase("error");
      setStatus("编辑器尚未就绪，请稍后再试");
      return;
    }

    const settings = speedSettings[speed];

    const runId = ++runIdRef.current;
    const controller = new AbortController();
    abortRef.current?.abort();
    abortRef.current = controller;
    stoppedRef.current = false;
    pausedRef.current = false;
    runningRef.current = true;
    setPhase("writing");
    setProgress(0);
    setInsertedChars(0);
    setTotalChars(0);
    setTraceEvents([]);
    setStartedAt(Date.now());
    setTraceOpen(false);
    setProviderLabel("正在连接 DeepSeek");
    setStatus("正在连接 DeepSeek 并规划文档结构");

    let written = 0;
    let knownTotal = 0;
    let blocksWritten = 0;
    let reviewSummary = "";

    const writeBlock = async (block: WriterBlock) => {
      await waitForResume(runId);
      const blockLabel = labelForBlock(block.kind);
      setStatus(`正在写入：${blockLabel}`);
      knownTotal += countBlockCharacters(block);
      setTotalChars(knownTotal);

      if (
        block.kind === "title" ||
        block.kind === "subtitle" ||
        block.kind === "heading" ||
        block.kind === "paragraph"
      ) {
        runtime.newParagraph();
        runtime.resetList();
        const isTitle = block.kind === "title";
        const isHeading = block.kind === "heading";
        const isSubtitle = block.kind === "subtitle";
        runtime.formatText({
          fontSize: isTitle ? 28 : isHeading ? 16 : isSubtitle ? 10.5 : 11,
          bold: isTitle || isHeading,
          keepWithNext: isTitle || isHeading || isSubtitle,
        });

        const chunks = splitIntoWritingChunks(
          block.text,
          settings.chunkSize,
        );
        for (let chunkIndex = 0; chunkIndex < chunks.length; chunkIndex++) {
          await waitForResume(runId);
          const chunk = chunks[chunkIndex];
          runtime.type(chunk);
          if (chunkIndex === 0) {
            runtime.formatLayout({
              align: isTitle || isSubtitle ? 0 : 2,
              after: isTitle ? 6 : isHeading ? 4 : isSubtitle ? 12 : 4,
              before: isHeading ? 8 : 0,
            });
          }
          written += Array.from(chunk).length;
          setInsertedChars(written);
          setProgress(
            Math.min(99, Math.round((written / Math.max(knownTotal, 1)) * 100)),
          );
          await wait(settings.delay, runId);
        }
      } else {
        runtime.newParagraph();
        runtime.resetList();
        runtime.formatText({
          fontSize: block.kind === "table" ? 10.5 : 11,
          bold: false,
          keepWithNext: false,
        });
        const existingTableAnchors =
          block.kind === "table" ? captureWordTableAnchors() : [];
        runtime.paste(renderWriterBlock(block));
        if (block.kind === "table") {
          await wait(40, runId);
          formatNewWordTablesForPagination(existingTableAnchors);
        }
        written += countBlockCharacters(block);
        setInsertedChars(written);
        setProgress(
          Math.min(99, Math.round((written / Math.max(knownTotal, 1)) * 100)),
        );
        await wait(block.kind === "table" ? 950 : 420, runId);
      }
      blocksWritten += 1;
    };

    try {
      for await (const event of streamAiWriting(
        cleanTopic,
        format,
        controller.signal,
      )) {
        if (event.type === "meta") {
          setProviderLabel(
            `${providerDisplayName(event.provider)} · ${event.model}`,
          );
          setStatus("AI 已开始生成，内容将逐块写入");
        } else if (event.type === "block") {
          await writeBlock(event.block);
        } else if (event.type === "review") {
          reviewSummary = event.summary;
          setProviderLabel(
            `${providerDisplayName(event.source)} · 生成与自检`,
          );
          setStatus(`AI 自检：${event.summary}`);
        } else if (event.type === "progress") {
          setStatus(event.message);
        } else if (event.type === "trace") {
          setTraceEvents((current) => [...current, event.message]);
        } else if (event.type === "error") {
          throw new Error(event.message);
        }
      }

      if (blocksWritten === 0) {
        throw new Error("AI 没有返回可写入的内容");
      }

      if (stoppedRef.current || runId !== runIdRef.current) return;
      setProgress(100);
      setPhase("done");
      const doneMessage =
        reviewSummary
          ? `文档已写入当前光标位置 · AI 自检通过`
          : "文档已写入当前光标位置";
      setStatus(doneMessage);
      setNotice(doneMessage);
      setTraceOpen(false);
      setWorkspaceOpen(false);
    } catch (error) {
      if (
        error instanceof WriterCancelled ||
        runId !== runIdRef.current ||
        stoppedRef.current
      ) {
        return;
      }

      if (blocksWritten === 0) {
        const fallbackPlan = getAiFallbackBlocks(cleanTopic, format);
        knownTotal = 0;
        setTotalChars(0);
        setProviderLabel("离线回退 · 本地生成器");
        setStatus("真实 AI 暂不可用，已切换离线演示");
        try {
          for (const block of fallbackPlan) {
            await writeBlock(block);
          }
          if (stoppedRef.current || runId !== runIdRef.current) return;
          setProgress(100);
          setPhase("done");
          const fallbackMessage = "离线演示已写入当前光标位置";
          setStatus(fallbackMessage);
          setNotice(fallbackMessage);
          setTraceOpen(false);
          setWorkspaceOpen(false);
        } catch (fallbackError) {
          if (
            fallbackError instanceof WriterCancelled ||
            runId !== runIdRef.current ||
            stoppedRef.current
          ) {
            return;
          }
          setPhase("error");
          setStatus(
            fallbackError instanceof Error
              ? fallbackError.message
              : "离线写入失败",
          );
        }
      } else {
        setPhase("error");
        setStatus(
          `已写入 ${blocksWritten} 个内容块后中断：${
            error instanceof Error ? error.message : String(error)
          }`,
        );
      }
    } finally {
      if (runId === runIdRef.current) {
        runningRef.current = false;
        pausedRef.current = false;
        abortRef.current = null;
      }
    }
  }, [format, setWorkspaceOpen, speed, topic]);

  const wait = async (_ms: number, runId: number) => {
    await new Promise<void>((resolve) => window.setTimeout(resolve, _ms));
    if (runId !== runIdRef.current) throw new WriterCancelled();
  };

  const waitForResume = async (runId: number) => {
    while (pausedRef.current && !stoppedRef.current) {
      await new Promise<void>((resolve) => window.setTimeout(resolve, 80));
      if (runId !== runIdRef.current) throw new WriterCancelled();
    }
    if (stoppedRef.current || runId !== runIdRef.current) {
      throw new WriterCancelled();
    }
  };

  if (documentType !== "word" || !canEdit) return null;

  const active = phase === "writing" || phase === "paused";

  return (
    <div className="font-sans text-sm">
      {active && (
        <div className="pointer-events-none fixed left-1/2 top-4 z-[10001] flex w-[min(560px,calc(100vw-2rem))] -translate-x-1/2 justify-center px-2">
          <div className="ai-hud-enter pointer-events-auto flex w-full items-center gap-3 rounded-full border border-slate-200 bg-white/88 px-3 py-2 text-slate-800 shadow-[0_12px_35px_rgba(15,23,42,0.16)] backdrop-blur-xl">
            <span className="grid size-8 shrink-0 place-items-center rounded-full bg-sky-50 text-sky-600">
              <WandSparkles className="size-4" />
            </span>
            <div className="min-w-0 flex-1">
              <div className="truncate text-[11px] font-medium text-slate-700">
                {status}
              </div>
              <div className="mt-1 h-1 overflow-hidden rounded-full bg-slate-200">
                <div
                  className="h-full rounded-full bg-gradient-to-r from-sky-500 to-emerald-400 transition-[width] duration-200"
                  style={{ width: `${progress}%` }}
                />
              </div>
            </div>
            <span className="hidden font-mono text-[10px] text-slate-400 sm:block">
              {insertedChars}/{totalChars}
            </span>
            <button
              type="button"
              onClick={() => setTraceOpen(true)}
              className="rounded-full border border-slate-200 px-2.5 py-1 text-[10px] text-slate-500 hover:bg-slate-100 hover:text-slate-900"
              data-testid="ai-writer-details"
            >
              详情
            </button>
            {phase === "paused" ? (
              <button
                type="button"
                onClick={resumeWriting}
                className="grid size-7 place-items-center rounded-full bg-sky-600 text-white"
                aria-label="继续写入"
              >
                <Play className="size-3" />
              </button>
            ) : (
              <button
                type="button"
                onClick={pauseWriting}
                className="grid size-7 place-items-center rounded-full border border-slate-200 text-amber-600 hover:bg-amber-50"
                aria-label="暂停写入"
              >
                <Pause className="size-3" />
              </button>
            )}
            <button
              type="button"
              onClick={stopWriting}
              className="grid size-7 place-items-center rounded-full border border-slate-200 text-slate-400 hover:bg-rose-50 hover:text-rose-600"
              aria-label="停止写入"
            >
              <Square className="size-2.5" />
            </button>
          </div>
        </div>
      )}

      {open && !active ? (
        <div className="pointer-events-none fixed inset-0 z-[10000] flex items-end justify-center px-4 pb-6">
          <section
            className="ai-command-panel pointer-events-auto relative w-[min(560px,calc(100vw-2rem))] overflow-hidden rounded-[22px] border border-slate-200/90 bg-white/90 text-slate-800 shadow-[0_20px_65px_rgba(15,23,42,0.18)] backdrop-blur-2xl"
            aria-label="AI 文档工作台"
            data-testid="ai-writer-panel"
          >
            <div className="pointer-events-none absolute -left-16 -top-20 size-52 rounded-full bg-sky-300/20 blur-3xl" />
            <div className="pointer-events-none absolute -right-16 top-8 size-52 rounded-full bg-violet-300/15 blur-3xl" />
            <div className="relative z-10 p-2.5">
              <div className="flex items-center gap-2 rounded-[18px] border border-slate-200 bg-white/65 px-2 py-1.5">
                <span className="grid size-8 shrink-0 place-items-center rounded-full border border-sky-200 bg-sky-50 text-sky-600">
                  <WandSparkles className="size-3.5" />
                </span>
                  <textarea
                    ref={topicRef}
                    value={topic}
                    onChange={(event) => setTopic(event.target.value)}
                    onKeyDown={(event) => {
                      if (
                        (event.ctrlKey || event.metaKey) &&
                        event.key === "Enter"
                      ) {
                        event.preventDefault();
                        void startWriting();
                      }
                    }}
                    rows={1}
                    className="max-h-24 min-h-8 min-w-0 flex-1 resize-none bg-transparent py-1 text-[14px] leading-6 text-slate-800 outline-none placeholder:text-slate-400"
                    placeholder="描述你要写的内容…"
                    data-testid="ai-writer-topic"
                  />
                <button
                  type="button"
                  onClick={() => setOptionsOpen((value) => !value)}
                  className="hidden shrink-0 items-center gap-1 rounded-full px-2 py-1 text-[10px] text-slate-500 hover:bg-slate-100 hover:text-slate-900 sm:flex"
                  aria-label="展开写作选项"
                >
                  {getWriterFormatName(format)}
                  {optionsOpen ? (
                    <ChevronUp className="size-3" />
                  ) : (
                    <ChevronDown className="size-3" />
                  )}
                </button>
                <button
                  type="button"
                  onClick={() => void startWriting()}
                  disabled={!topic.trim()}
                  className="grid size-8 shrink-0 place-items-center rounded-full bg-gradient-to-br from-sky-500 to-cyan-400 text-white shadow-[0_8px_22px_rgba(14,165,233,0.28)] transition hover:scale-105 disabled:opacity-30"
                  data-testid="ai-writer-start"
                  aria-label="开始生成文档"
                >
                  <Play className="size-3.5 fill-current" />
                </button>
                <button
                  type="button"
                  onClick={() => {
                    setWorkspaceOpen(false);
                    setOptionsOpen(false);
                  }}
                  className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-800"
                  aria-label="关闭 AI 文档工作台"
                >
                  <X className="size-3" />
                </button>
              </div>

              {optionsOpen && (
                <div className="mt-2 flex flex-wrap items-center gap-2 rounded-2xl border border-slate-200 bg-slate-50/80 p-2.5">
                  <span className="text-[9px] uppercase tracking-wide text-slate-500">
                    类型
                  </span>
                  <div className="flex items-center gap-1 rounded-full border border-slate-200 bg-white p-1">
                    {formats.map((item) => (
                      <button
                        key={item}
                        type="button"
                        onClick={() => setFormat(item)}
                        className={`rounded-full px-2.5 py-1 text-[10px] font-medium transition ${
                          format === item
                            ? "bg-sky-600 text-white shadow-sm"
                            : "text-slate-500 hover:bg-slate-100 hover:text-slate-900"
                        }`}
                      >
                        {getWriterFormatName(item)}
                      </button>
                    ))}
                  </div>
                  <span className="ml-2 text-[9px] uppercase tracking-wide text-slate-500">
                    速度
                  </span>
                  <div className="flex items-center gap-1">
                    {Object.entries(speedSettings).map(([value, item]) => (
                      <button
                        key={value}
                        type="button"
                        onClick={() => setSpeed(value as WriterSpeed)}
                        className={`rounded-full px-2 py-1 text-[10px] transition ${
                          speed === value
                            ? "bg-sky-100 text-sky-700"
                            : "text-slate-500 hover:bg-white hover:text-slate-800"
                        }`}
                      >
                        {item.label}
                      </button>
                    ))}
                  </div>
                </div>
              )}

              <div className="mt-1.5 flex items-center justify-between px-2 text-[9px] text-slate-500">
                <span
                  className="flex items-center gap-1.5"
                  data-testid="ai-writer-provider"
                >
                  <span className="size-1.5 animate-pulse rounded-full bg-emerald-400" />
                  {providerLabel}
                </span>
                <span
                  className={phase === "error" ? "text-rose-300" : ""}
                  aria-live="polite"
                  data-testid="ai-writer-status"
                >
                  {status} · Ctrl ↵
                </span>
              </div>
            </div>
          </section>
        </div>
      ) : !active && !cursorToolOpen ? (
        <button
          type="button"
          onClick={() => setWorkspaceOpen(true)}
          className="ai-launcher-float group fixed bottom-5 right-5 grid size-9 place-items-center rounded-full border border-sky-200 bg-white/92 text-sky-600 shadow-[0_10px_30px_rgba(15,23,42,0.16)] backdrop-blur-xl transition duration-300 hover:-translate-y-1 hover:border-sky-300 hover:bg-white"
          data-testid="ai-writer-launcher"
          aria-label="打开 AI 文档指令栏"
          title="AI 文档指令栏"
        >
          <WandSparkles className="size-4" />
          <span className="absolute -right-0.5 -top-0.5 size-2 animate-pulse rounded-full bg-emerald-400" />
        </button>
      ) : null}

      <AiTraceDrawer
        open={traceOpen}
        status={status}
        trace={traceEvents}
        startedAt={startedAt}
        onClose={() => setTraceOpen(false)}
      />

      {notice && (
        <div className="ai-hud-enter fixed bottom-20 left-1/2 -translate-x-1/2 rounded-full border border-emerald-300/20 bg-slate-950/80 px-4 py-2 text-[10px] text-emerald-200 shadow-xl backdrop-blur-xl">
          {notice}
        </div>
      )}
    </div>
  );
}

function getEditorRuntime() {
  const frame = document.querySelector<HTMLIFrameElement>(
    'iframe[name="frameEditor"]',
  );
  const frameWindow = frame?.contentWindow as EditorFrameWindow | null;
  const editor = frameWindow?.Asc?.editor;
  if (
    !frameWindow ||
    !editor?.pluginMethod_PasteHtml ||
    !editor.pluginMethod_InputText
  ) {
    return null;
  }

  return {
    focus: () => frameWindow.focus(),
    newParagraph: () => {
      frameWindow.focus();
      editor.Add_NewParagraph?.();
    },
    resetList: () => {
      editor.put_ListType?.(false, 0, 0);
    },
    formatText: ({
      fontSize,
      bold,
      keepWithNext,
    }: {
      fontSize: number;
      bold: boolean;
      keepWithNext: boolean;
    }) => {
      editor.put_TextPrFontName?.("Microsoft YaHei");
      editor.put_TextPrFontSize?.(fontSize);
      editor.put_TextPrBold?.(bold);
      editor.put_KeepNext?.(keepWithNext);
      editor.put_KeepLines?.(keepWithNext);
    },
    formatLayout: ({
      align,
      before,
      after,
    }: {
      align: number;
      before: number;
      after: number;
    }) => {
      const alignmentButton = frameWindow.document.getElementById(
        align === 0
          ? "id-toolbar-btn-align-center"
          : "id-toolbar-btn-align-left",
      ) as HTMLButtonElement | null;
      editor.put_PrAlign?.(align);
      editor.put_LineSpacingBeforeAfter?.(0, before);
      editor.put_LineSpacingBeforeAfter?.(1, after);
      alignmentButton?.click();
    },
    paste: (html: string) => {
      frameWindow.focus();
      editor.pluginMethod_PasteHtml!(html);
    },
    type: (text: string) => {
      frameWindow.focus();
      editor.pluginMethod_InputText!(text);
    },
  };
}

function labelForBlock(kind: string) {
  switch (kind) {
    case "title":
      return "文档标题";
    case "subtitle":
      return "文档信息";
    case "heading":
      return "章节标题";
    case "bullets":
      return "要点列表";
    case "steps":
      return "步骤清单";
    case "table":
      return "结构化表格";
    default:
      return "正文内容";
  }
}

function providerDisplayName(provider: string) {
  if (provider === "dsh" || provider === "deepseek") return "DeepSeek";
  if (provider === "ollama") return "Ollama";
  return "真实模型";
}

function countBlockCharacters(block: WriterBlock) {
  if (
    block.kind === "title" ||
    block.kind === "subtitle" ||
    block.kind === "heading" ||
    block.kind === "paragraph"
  ) {
    return Array.from(block.text).length;
  }
  if (block.kind === "bullets" || block.kind === "steps") {
    return block.items.reduce(
      (sum, item) => sum + Array.from(item).length,
      0,
    );
  }
  if (block.kind === "revision") {
    return Array.from(block.replacement).length;
  }
  if (block.kind === "table_operation") {
    return Array.from(block.text || block.reason).length;
  }
  if (block.kind === "content_control") {
    return Array.from(block.value).length;
  }
  return block.rows.reduce(
    (sum, row) =>
      sum +
      row.reduce(
        (cellSum, cell) => cellSum + Array.from(cell).length,
        0,
      ),
    0,
  );
}

class WriterCancelled extends Error {
  constructor() {
    super("writer cancelled");
  }
}
