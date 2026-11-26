"use client";

import { Bot, Radio, X } from "lucide-react";
import { useEffect, useRef, useState } from "react";

interface AiTraceDrawerProps {
  open: boolean;
  status: string;
  trace: string[];
  startedAt: number | null;
  onClose: () => void;
}

export default function AiTraceDrawer({
  open,
  status,
  trace,
  startedAt,
  onClose,
}: AiTraceDrawerProps) {
  const [now, setNow] = useState(() => Date.now());
  const logRef = useRef<HTMLPreElement | null>(null);

  useEffect(() => {
    if (!open) return;
    const timer = window.setInterval(() => setNow(Date.now()), 500);
    return () => window.clearInterval(timer);
  }, [open]);

  useEffect(() => {
    if (logRef.current) {
      logRef.current.scrollTop = logRef.current.scrollHeight;
    }
  }, [trace.length]);

  if (!open) return null;

  const elapsed = startedAt
    ? Math.max(0, Math.floor((now - startedAt) / 1000))
    : 0;

  return (
    <aside
      className="ai-trace-drawer fixed bottom-3 right-3 top-3 z-[10005] flex w-[min(360px,calc(100vw-1.5rem))] flex-col overflow-hidden rounded-[24px] border border-slate-200 bg-white/92 text-slate-800 shadow-[0_24px_70px_rgba(15,23,42,0.18)] backdrop-blur-2xl"
      aria-label="DeepSeek 工作详情"
      data-testid="ai-trace-drawer"
    >
      <header className="flex items-start justify-between border-b border-slate-200 px-4 py-3.5">
        <div className="flex items-center gap-2.5">
          <span className="grid size-8 place-items-center rounded-xl border border-sky-200 bg-sky-50 text-sky-600">
            <Bot className="size-4" />
          </span>
          <div>
            <div className="text-xs font-semibold text-slate-800">
              DeepSeek 工作详情
            </div>
            <div className="mt-0.5 flex items-center gap-2 font-mono text-[9px] text-slate-500">
              <span className="flex items-center gap-1 text-emerald-600">
                <Radio className="size-2.5" />
                RAW STDERR
              </span>
              <span>{elapsed}s</span>
              <span>{trace.length} 行</span>
            </div>
          </div>
        </div>
        <button
          type="button"
          onClick={onClose}
          className="grid size-7 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-800"
          aria-label="关闭工作详情"
        >
          <X className="size-3.5" />
        </button>
      </header>
      <div className="border-b border-slate-200 px-4 py-2 text-[10px] text-slate-500">
        {status}
      </div>
      <pre
        ref={logRef}
        className="ai-log-scroll min-h-0 flex-1 overflow-auto whitespace-pre-wrap break-words bg-slate-50/70 px-4 py-3 font-mono text-[10px] leading-[1.7] text-slate-700"
      >
        {trace.join("\n") || "正在等待 DeepSeek 输出..."}
      </pre>
    </aside>
  );
}
