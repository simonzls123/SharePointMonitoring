"use client";

import {
  BadgeCheck,
  Loader2,
  MapPin,
  RefreshCw,
  ShieldAlert,
  X,
} from "lucide-react";
import { useEffect, useState } from "react";
import { extractDocxText } from "@/utils/editor/ai-client";
import {
  formatTemplateRuleStructureLocation,
  locateTemplateRuleExampleStructure,
} from "@/utils/editor/template-rule-structure";
import {
  reanchorTemplateRule,
  type TemplateRule,
  type TemplateRuleStructureAnchor,
  type TemplateRuleStructureLocation,
  type WorkspaceTemplateRecord,
} from "@/utils/workspace-store";

export default function TemplateRuleReanchor({
  template,
  rule,
  onClose,
  onReanchored,
}: {
  template: WorkspaceTemplateRecord;
  rule: TemplateRule;
  onClose: () => void;
  onReanchored: () => void | Promise<void>;
}) {
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [location, setLocation] =
    useState<TemplateRuleStructureLocation | null>(null);
  const [error, setError] = useState("");
  const [savedAnchor, setSavedAnchor] =
    useState<TemplateRuleStructureAnchor | null>(null);

  const loadCandidates = async () => {
    setLoading(true);
    setError("");
    setSavedAnchor(null);
    try {
      const file = await template.handle.getFile();
      const extracted = await extractDocxText(file);
      if (!extracted.structure) {
        throw new Error("当前模板没有返回可用结构");
      }
      setLocation(
        locateTemplateRuleExampleStructure(
          extracted.structure,
          rule.selector.textPattern || "",
          rule.assertions,
          rule.selector,
        ),
      );
    } catch (loadError) {
      setError(
        loadError instanceof Error ? loadError.message : String(loadError),
      );
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void loadCandidates();
    // The rule and template are stable while this dialog is open.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [rule.id, template.id]);

  const confirmAnchor = async (anchor: TemplateRuleStructureAnchor) => {
    setSaving(true);
    setError("");
    try {
      await reanchorTemplateRule(rule.id, anchor);
      setSavedAnchor(anchor);
      await onReanchored();
    } catch (saveError) {
      setError(
        saveError instanceof Error ? saveError.message : String(saveError),
      );
    } finally {
      setSaving(false);
    }
  };

  const candidates =
    location?.status === "found" && location.anchor
      ? [location.anchor]
      : location?.candidates || [];

  return (
    <div className="fixed inset-0 z-[130] grid place-items-center bg-slate-950/35 p-4 backdrop-blur-sm">
      <section
        className="w-full max-w-xl rounded-3xl border border-sky-100 bg-white/95 p-4 text-slate-800 shadow-[0_24px_80px_rgba(15,23,42,0.24)] backdrop-blur-2xl"
        aria-label="模板规则重新定位"
        data-testid="template-rule-reanchor-dialog"
      >
        <header className="flex items-start gap-3">
          <span className="grid size-9 place-items-center rounded-xl bg-sky-50 text-sky-700">
            <MapPin className="size-4" />
          </span>
          <div className="min-w-0 flex-1">
            <h3 className="text-sm font-semibold">重新定位模板规则</h3>
            <p className="mt-1 truncate text-[10px] text-slate-500">
              {rule.name} · {template.name}
            </p>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="grid size-8 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-700"
            aria-label="关闭重新定位"
          >
            <X className="size-4" />
          </button>
        </header>

        <div className="mt-3 rounded-xl border border-amber-200 bg-amber-50/70 px-3 py-2 text-[10px] leading-5 text-amber-800">
          只查找当前模板中的结构候选，不会自动覆盖旧锚点。确认后规则仍保持关闭并转为
          stale，必须重新运行正反例回归才能启用。
        </div>

        {loading ? (
          <p className="mt-5 flex items-center justify-center gap-2 py-8 text-[10px] text-slate-500">
            <Loader2 className="size-4 animate-spin" />
            正在读取当前模板并查找候选区域…
          </p>
        ) : savedAnchor ? (
          <div
            className="mt-4 rounded-xl border border-emerald-200 bg-emerald-50 px-3 py-3 text-emerald-800"
            data-testid="template-rule-reanchor-saved"
          >
            <p className="flex items-center gap-1.5 text-[11px] font-semibold">
              <BadgeCheck className="size-4" />
              已确认新锚点
            </p>
            <p className="mt-1 text-[9px] leading-4">
              {savedAnchor.label}。规则已关闭，请返回列表运行正反例回归。
            </p>
          </div>
        ) : (
          <>
            <div className="mt-4 rounded-xl bg-slate-50 px-3 py-2">
              <p className="text-[9px] text-slate-500">旧规则定位依据</p>
              <p className="mt-1 text-[10px] text-slate-700">
                {rule.selector.scopeKind} ·{" "}
                {rule.selector.textPattern || "无文本模式"} ·{" "}
                {rule.assertions.length} 个条件
              </p>
              <p className="mt-1 text-[9px] text-slate-500">
                {formatTemplateRuleStructureLocation(location)}
              </p>
            </div>

            {candidates.length ? (
              <div className="mt-3 space-y-2">
                {candidates.slice(0, 8).map((anchor, index) => (
                  <button
                    key={`${anchor.scopeKind}:${anchor.textHash}:${index}`}
                    type="button"
                    disabled={saving}
                    onClick={() => void confirmAnchor(anchor)}
                    className="flex w-full items-start gap-2 rounded-xl border border-sky-200 bg-sky-50/60 px-3 py-2 text-left hover:border-sky-400 disabled:opacity-50"
                    data-testid="template-rule-reanchor-candidate"
                  >
                    <RefreshCw className="mt-0.5 size-3.5 shrink-0 text-sky-600" />
                    <span className="min-w-0 flex-1">
                      <span className="block text-[10px] font-semibold text-sky-900">
                        {anchor.label}
                      </span>
                      <span className="mt-0.5 block line-clamp-2 text-[9px] leading-4 text-sky-700">
                        {anchor.text || "无文字，按结构确认"}
                      </span>
                    </span>
                  </button>
                ))}
              </div>
            ) : (
              <div className="mt-3 flex items-start gap-2 rounded-xl border border-rose-200 bg-rose-50 px-3 py-2 text-[10px] leading-5 text-rose-700">
                <ShieldAlert className="mt-0.5 size-3.5 shrink-0" />
                当前文本和结构证据中找不到可确认的候选。请在模板中重新选区并创建规则，不能把旧规则静默绑定到猜测区域。
              </div>
            )}
          </>
        )}

        {error && (
          <p className="mt-3 rounded-xl bg-rose-50 px-3 py-2 text-[10px] text-rose-700">
            {error}
          </p>
        )}

        <footer className="mt-4 flex justify-end gap-2 border-t border-slate-200 pt-3">
          {!savedAnchor && (
            <button
              type="button"
              disabled={loading || saving}
              onClick={() => void loadCandidates()}
              className="h-8 rounded-full border border-slate-200 px-3 text-[10px] text-slate-600 hover:bg-slate-50 disabled:opacity-50"
            >
              重新查找
            </button>
          )}
          <button
            type="button"
            onClick={onClose}
            className="h-8 rounded-full bg-slate-900 px-4 text-[10px] font-medium text-white hover:bg-slate-800"
          >
            {savedAnchor ? "完成" : "关闭"}
          </button>
        </footer>
      </section>
    </div>
  );
}
