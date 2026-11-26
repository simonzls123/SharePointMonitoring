"use client";

import {
  ArrowRight,
  BadgeCheck,
  CheckCircle2,
  ChevronDown,
  CircleAlert,
  FlaskConical,
  LockKeyhole,
  Loader2,
  MousePointer2,
  RotateCcw,
  ShieldCheck,
  Sparkles,
  Upload,
  X,
} from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import {
  extractOfficeText,
  getAiCapabilities,
  streamAiTemplateRule,
  type AiRuleProposal,
} from "@/utils/editor/ai-client";
import { previewTemplateRuleExamples } from "@/utils/editor/template-rule-evaluator";
import {
  createTemplateRuleAiCacheKey,
  readTemplateRuleAiCache,
  writeTemplateRuleAiCache,
} from "@/utils/editor/template-rule-ai-cache";
import {
  formatTemplateRuleStructureLocation,
  summarizeTemplateRuleStructureForAi,
} from "@/utils/editor/template-rule-structure";
import {
  collectSimilarWordRegionAnchors,
  findSimilarWordRegions,
  locateSimilarWordRegion,
  readCurrentWordSectionEvidence,
  readWordSelectionAnchor,
  readWordSelectionEvidence,
  type WordSimilarRegion,
  type WordSimilarRegionAnchor,
  type WordSelectionEvidence,
} from "@/utils/editor/word-document";
import {
  getWorkspaceTemplate,
  saveTestedTemplateRuleWithExamples,
  inferTemplateRuleCategory,
  type TemplateRuleExample,
  type TemplateRuleExampleStructure,
  type TemplateRuleStructureAnchor,
  type TemplateRuleStructureLocation,
  type TemplateRuleRun,
  type TemplateRule,
  type TemplateRuleAssertion,
  type TemplateRuleSelector,
} from "@/utils/workspace-store";
import { templateRuleEvaluationProofHash } from "@/utils/editor/template-rule-run-policy";

type RegionMode = "auto" | "cell" | "row" | "table";
type ExampleLabel = "positive" | "negative";
type CaptureStep = "test" | "create";

interface DraftExample {
  id: string;
  label: ExampleLabel;
  sourceName: string;
  sha256: string;
  selector: TemplateRuleSelector | null;
  selectedText: string;
  note: string;
  structure?: TemplateRuleExampleStructure | null;
  structureLocation?: TemplateRuleStructureLocation | null;
  structureAnchor?: TemplateRuleStructureAnchor | null;
  locatedText?: string;
  locatedAt?: number;
}

interface RuleAnchorTest {
  candidates: WordSimilarRegion[];
  strongCount: number;
  reviewCount: number;
  status: "passed" | "review" | "failed";
  message: string;
  preflight: TemplateRuleRun;
  cacheHit: boolean;
  testedAt: number;
  templateFileSha256: string;
}

interface ConfirmedHitTest {
  signature: string;
  testedAt: number;
  confirmedAt: number;
}

function buildDraftRuleBundle({
  ruleId,
  templateId,
  ruleSetId,
  selector,
  scope,
  assertions,
  examples,
  instruction,
}: {
  ruleId: string;
  templateId: string;
  ruleSetId: string;
  selector: TemplateRuleSelector;
  scope: TemplateRule["scope"];
  assertions: TemplateRuleAssertion[];
  examples: DraftExample[];
  instruction: string;
}): { rule: TemplateRule; examples: TemplateRuleExample[] } {
  const now = Date.now();
  const rule: TemplateRule = {
    id: ruleId,
    ruleSetId,
    templateId,
    sortOrder: 1,
    category: inferTemplateRuleCategory({ selector, assertions }),
    name: "真实命中测试草案",
    description: instruction.trim(),
    source: assertions.some((assertion) => assertion.kind === "semantic")
      ? "selection_ai"
      : "manual",
    evaluator: assertions.some((assertion) => assertion.kind === "semantic")
      ? "hybrid"
      : "deterministic",
    scope,
    selector,
    assertions,
    severity: "warning",
    enabled: false,
    verification: {
      status: "unverified",
      positivePassed: 0,
      positiveTotal: examples.filter((example) => example.label === "positive")
        .length,
      negativeMatched: 0,
      negativeTotal: examples.filter((example) => example.label === "negative")
        .length,
      message: "等待真实命中测试",
      verifiedAt: null,
    },
    provenance: {
      promptVersion: "single-authoritative-test-v3",
      templateFingerprint: selector.textHash,
    },
    currentHash: "",
    latestPassedRunId: null,
    deletedAt: null,
    version: 1,
    createdAt: now,
    updatedAt: now,
  };
  return {
    rule,
    examples: templateRuleExamplesFromDraft(ruleId, examples),
  };
}

function templateRuleExamplesFromDraft(
  ruleId: string,
  examples: DraftExample[],
): TemplateRuleExample[] {
  const now = Date.now();
  return examples.map((example, index) => ({
    id: example.id,
    ruleId,
    ordinal: index + 1,
    label: example.label,
    sourceFileSha256: example.sha256,
    regionSelector:
      example.structureAnchor?.selector ||
      example.selector ||
      ({ scopeKind: "document" } satisfies TemplateRuleSelector),
    sampleText: example.selectedText || undefined,
    structure: example.structure || null,
    structureAnchor: example.structureAnchor || null,
    structureLocation: example.structureLocation || null,
    locatedText: example.locatedText,
    locatedAt: example.locatedAt,
    expectedIssue:
      example.label === "negative"
        ? "由真实测试证明该示例应命中了规则问题"
        : null,
    note: `${example.note} · ${example.sourceName}`,
    createdAt: now,
  }));
}

function exampleForAi(
  example: DraftExample,
  selector: TemplateRuleSelector,
) {
  return {
    sourceName: example.sourceName,
    selectedText: example.selectedText,
    note: example.note,
    structure: example.structure
      ? summarizeTemplateRuleStructureForAi(
          example.structure,
          "proposal",
          selector,
        )
      : null,
  };
}

export default function TemplateRuleCapture({
  templateId,
  ruleSetId,
  templateName,
}: {
  templateId: string;
  ruleSetId: string;
  templateName: string;
}) {
  const [evidence, setEvidence] = useState<WordSelectionEvidence | null>(null);
  const [candidatePreview, setCandidatePreview] = useState<WordSimilarRegion[]>(
    [],
  );
  const [candidateAnchors, setCandidateAnchors] = useState<
    WordSimilarRegionAnchor[]
  >([]);
  const [anchor, setAnchor] = useState<{ x: number; y: number } | null>(null);
  const [expanded, setExpanded] = useState(false);
  const [regionMode, setRegionMode] = useState<RegionMode>("auto");
  const [name, setName] = useState("");
  const [instruction, setInstruction] = useState("");
  const [scope, setScope] =
    useState<TemplateRule["scope"]>("similar_regions");
  const [examples, setExamples] = useState<DraftExample[]>([]);
  const [testResult, setTestResult] = useState<RuleAnchorTest | null>(null);
  const [selectedCandidates, setSelectedCandidates] = useState<Set<string>>(
    new Set(),
  );
  const [captureStep, setCaptureStep] = useState<CaptureStep>("test");
  const [confirmedHitTest, setConfirmedHitTest] =
    useState<ConfirmedHitTest | null>(null);
  const [testing, setTesting] = useState(false);
  const [uploadingExamples, setUploadingExamples] = useState(0);
  const [preparingCurrentExample, setPreparingCurrentExample] =
    useState(false);
  const [aiProposal, setAiProposal] = useState<AiRuleProposal | null>(null);
  const [aiMeta, setAiMeta] = useState<{ provider: string; model: string } | null>(
    null,
  );
  const [aiProgress, setAiProgress] = useState("");
  const [aiTrace, setAiTrace] = useState<string[]>([]);
  const [preparedAssertions, setPreparedAssertions] = useState<
    TemplateRuleAssertion[] | null
  >(null);
  const [saving, setSaving] = useState(false);
  const [createdRuleBundle, setCreatedRuleBundle] = useState<{
    rule: TemplateRule;
    examples: TemplateRuleExample[];
  } | null>(null);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const uploadLabelRef = useRef<ExampleLabel>("positive");
  const uploadInputRef = useRef<HTMLInputElement | null>(null);
  const templateExampleContextRef = useRef<
    Promise<{
      sha256: string;
      structure: TemplateRuleExampleStructure | null;
    } | null> | null
  >(null);
  const aiControllerRef = useRef<AbortController | null>(null);

  const effectiveSelector = useMemo<TemplateRuleSelector | null>(() => {
    if (!evidence) return null;
    const selector = evidence.selector as TemplateRuleSelector;
    if (
      selector.scopeKind !== "table_cell" &&
      selector.scopeKind !== "table_row" &&
      selector.scopeKind !== "table"
    ) {
      return selector;
    }
    if (regionMode === "auto") return selector;
    return {
      ...selector,
      scopeKind:
        regionMode === "cell"
          ? "table_cell"
          : regionMode === "row"
            ? "table_row"
            : "table",
    };
  }, [evidence, regionMode]);

  const currentTestSignature = useMemo(() => {
    if (
      !testResult ||
      !evidence ||
      !effectiveSelector ||
      !preparedAssertions?.length
    ) {
      return null;
    }
    return JSON.stringify({
      testedAt: testResult.testedAt,
      selector: effectiveSelector,
      scope,
      selectedCandidates: [...selectedCandidates].sort(),
      instruction: instruction.trim(),
      assertions: preparedAssertions,
      preflightResults: testResult.preflight.results.map((result) => ({
        exampleId: result.exampleId,
        verdict: result.verdict,
        structureStatus: result.structureLocation?.status,
        structureAnchor: result.structureLocation?.anchor?.label,
      })),
      examples: examples
        .map(
          (example) =>
            `${example.id}:${example.label}:${example.structureAnchor?.label || ""}`,
        )
        .sort(),
    });
  }, [
    effectiveSelector,
    evidence,
    examples,
    instruction,
    preparedAssertions,
    selectedCandidates,
    scope,
    testResult,
  ]);

  const hitTestConfirmed =
    Boolean(currentTestSignature) &&
    confirmedHitTest?.signature === currentTestSignature;

  const clearDownstreamRuleData = () => {
    setCaptureStep("test");
    setConfirmedHitTest(null);
    aiControllerRef.current?.abort();
    setAiProposal(null);
    setAiMeta(null);
    setAiProgress("");
    setAiTrace([]);
    setPreparedAssertions(null);
    setCreatedRuleBundle(null);
    setSaved(false);
    setError(null);
  };

  const resetRuleCreation = () => {
    setTestResult(null);
    setCandidateAnchors([]);
    setSelectedCandidates(new Set());
    clearDownstreamRuleData();
  };

  useEffect(() => {
    let attachedWindow: Window | null = null;
    let pendingTimer: number | null = null;
    const captureSelection = (attempt = 0) => {
      if (pendingTimer !== null) window.clearTimeout(pendingTimer);
      pendingTimer = window.setTimeout(() => {
        pendingTimer = null;
        const next = readWordSelectionEvidence();
        if (!next) {
          if (attempt < 3) {
            captureSelection(attempt + 1);
            return;
          }
          setEvidence(null);
          setCandidatePreview([]);
          setCandidateAnchors([]);
          setAnchor(null);
          setExpanded(false);
          setTestResult(null);
          setCaptureStep("test");
          setConfirmedHitTest(null);
          return;
        }
        const nextSelector = next.selector as TemplateRuleSelector;
        const candidates = findSimilarWordRegions(next.selector);
        setEvidence(next);
        setCandidatePreview(candidates);
        setCandidateAnchors([]);
        setAnchor(readWordSelectionAnchor());
        setRegionMode("auto");
        setTestResult(null);
        setSelectedCandidates(new Set());
        setCaptureStep("test");
        setConfirmedHitTest(null);
        aiControllerRef.current?.abort();
        setAiProposal(null);
        setAiMeta(null);
        setAiProgress("");
        setAiTrace([]);
        setPreparedAssertions(null);
        setCreatedRuleBundle(null);
        setExpanded(false);
        setSaved(false);
        setError(null);
        setName(
          (current) =>
            current || `规则 · ${next.summary.replace(/\s+/g, " ").slice(0, 28)}`,
        );
        if (
          nextSelector.scopeKind === "table" ||
          nextSelector.scopeKind === "table_row" ||
          nextSelector.scopeKind === "table_cell"
        ) {
          setScope("similar_regions");
        }
      }, attempt === 0 ? 40 : 90);
    };
    const handleSelectionEvent = () => captureSelection();
    const attachSelectionEvents = () => {
      const frame = document.querySelector<HTMLIFrameElement>(
        'iframe[name="frameEditor"]',
      );
      const nextWindow = frame?.contentWindow || null;
      if (!nextWindow || nextWindow === attachedWindow) return;
      attachedWindow?.removeEventListener("mouseup", handleSelectionEvent, true);
      attachedWindow?.removeEventListener("pointerup", handleSelectionEvent, true);
      attachedWindow?.removeEventListener("keyup", handleSelectionEvent, true);
      attachedWindow = nextWindow;
      attachedWindow.addEventListener("mouseup", handleSelectionEvent, true);
      attachedWindow.addEventListener("pointerup", handleSelectionEvent, true);
      attachedWindow.addEventListener("keyup", handleSelectionEvent, true);
    };
    attachSelectionEvents();
    const timer = window.setInterval(attachSelectionEvents, 500);
    return () => {
      window.clearInterval(timer);
      if (pendingTimer !== null) window.clearTimeout(pendingTimer);
      attachedWindow?.removeEventListener("mouseup", handleSelectionEvent, true);
      attachedWindow?.removeEventListener("pointerup", handleSelectionEvent, true);
      attachedWindow?.removeEventListener("keyup", handleSelectionEvent, true);
      aiControllerRef.current?.abort();
    };
  }, []);

  const loadTemplateExampleContext = () => {
    if (!templateExampleContextRef.current) {
      templateExampleContextRef.current = (async () => {
        const template = await getWorkspaceTemplate(templateId);
        if (!template?.handle) return null;
        const file = await template.handle.getFile();
        const [sha256, extracted] = await Promise.all([
          hashFile(file),
          extractOfficeText(file, "word"),
        ]);
        return {
          sha256,
          structure: extracted.structure || null,
        };
      })();
    }
    return templateExampleContextRef.current;
  };

  const readCurrentTemplateFileSha256 = async () => {
    const template = await getWorkspaceTemplate(templateId);
    if (!template?.handle) {
      throw new Error("无法读取当前模板文件版本");
    }
    return hashFile(await template.handle.getFile());
  };

  const addCurrentExample = async (label: ExampleLabel) => {
    if (!effectiveSelector || !evidence) return;
    const key = `${label}:${evidence.selectedText}:${JSON.stringify(
      effectiveSelector,
    )}`;
    if (
      examples.some(
        (example) =>
          `${example.label}:${example.selectedText}:${JSON.stringify(
            example.selector,
          )}` === key,
      )
    ) {
      return;
    }
    setPreparingCurrentExample(true);
    setError(null);
    try {
      const context = await loadTemplateExampleContext();
      resetRuleCreation();
      setExamples((current) => [
        ...current,
        {
          id: crypto.randomUUID(),
          label,
          sourceName: `${templateName} · 当前选区`,
          sha256: context?.sha256 || "",
          selector: effectiveSelector,
          selectedText: evidence.selectedText.slice(0, 2_000),
          note:
            label === "positive"
              ? "模板内标记的正确区域"
              : "模板内标记的错误区域",
          structure: context?.structure || null,
          structureLocation: context?.structure
            ? {
                status: "not_applicable",
                candidateCount: 0,
                message: "模板结构已读取，等待命中测试绑定当前区域",
              }
            : {
                status: "not_found",
                candidateCount: 0,
                message: "当前选区未取得完整模板结构，涉及格式的条件会保持不确定",
              },
        },
      ]);
    } catch (contextError) {
      templateExampleContextRef.current = null;
      setError(
        `当前模板结构读取失败：${
          contextError instanceof Error
            ? contextError.message
            : String(contextError)
        }。可直接上传同一 DOCX 作为示例。`,
      );
    } finally {
      setPreparingCurrentExample(false);
    }
  };

  const useCurrentSectionEvidence = () => {
    const sectionEvidence = readCurrentWordSectionEvidence();
    if (!sectionEvidence) {
      setError("请先在文档中选中当前节内的一段文字");
      return;
    }
    clearDownstreamRuleData();
    setEvidence(sectionEvidence);
    setCandidatePreview(
      findSimilarWordRegions(sectionEvidence.selector),
    );
    setCandidateAnchors([]);
    setSelectedCandidates(new Set());
    setTestResult(null);
    setRegionMode("auto");
    setCaptureStep("test");
    setExpanded(true);
    if (!instruction.trim()) {
      setInstruction("页面版式必须与当前模板一致");
    }
    if (!name.trim() || name.startsWith("规则 · ")) {
      setName(`页面版式 · 第 ${(sectionEvidence.selector.sectionIndex || 0) + 1} 节`);
    }
    setError(null);
  };

  const chooseUpload = (label: ExampleLabel) => {
    uploadLabelRef.current = label;
    uploadInputRef.current?.click();
  };

  const uploadExample = async (file: File) => {
    const label = uploadLabelRef.current;
    setUploadingExamples((current) => current + 1);
    setError(null);
    try {
      const [sha256, extracted] = await Promise.all([
        hashFile(file),
        extractOfficeText(file, "word"),
      ]);
      resetRuleCreation();
      setExamples((current) => [
        ...current,
        {
          id: crypto.randomUUID(),
          label,
          sourceName: file.name,
          sha256,
          selector: null,
          selectedText: extracted.text.slice(0, 8_000),
          note: "外部 DOCX 示例文本，等待 AI 定位对应区域",
          structure: extracted.structure || null,
          structureLocation: extracted.structure
            ? {
                status: "not_applicable",
                candidateCount: 0,
                message: "结构已提取，等待 AI 返回命中原文后定位",
              }
            : {
                status: "not_found",
                candidateCount: 0,
                message: extracted.structureError
                  ? `Word 结构提取失败：${extracted.structureError}`
                  : "该文件没有返回可用的 Word 结构索引",
              },
        },
      ]);
    } catch (uploadError) {
      setError(
        uploadError instanceof Error ? uploadError.message : String(uploadError),
      );
    } finally {
      setUploadingExamples((current) => Math.max(0, current - 1));
    }
  };

  const runAnchorTest = async () => {
    if (!effectiveSelector) {
      setError("请先选择模板中的一个区域");
      return;
    }
    if (!instruction.trim()) {
      setError("请用一句话说明要检查什么");
      return;
    }
    if (
      !examples.some((example) => example.label === "positive") ||
      !examples.some((example) => example.label === "negative")
    ) {
      setError("真实命中测试至少需要一个正例和一个错例");
      return;
    }
    setTesting(true);
    clearDownstreamRuleData();
    setTestResult(null);
    await waitForPaint();
    const controller = new AbortController();
    aiControllerRef.current?.abort();
    aiControllerRef.current = controller;
    try {
      const templateFileSha256 = await readCurrentTemplateFileSha256();
      const candidates = findSimilarWordRegions(effectiveSelector);
      const strongCount = candidates.filter(
        (candidate) => candidate.confidence !== "review",
      ).length;
      const reviewCount = candidates.length - strongCount;
      if (!candidates.length) {
        const assertions = assertionsFromInstruction(
          instruction,
          effectiveSelector,
          evidence?.pageSettings,
        );
        const ruleId = `rule-preview-${crypto.randomUUID()}`;
        const draft = buildDraftRuleBundle({
          ruleId,
          templateId,
          ruleSetId,
          selector: effectiveSelector,
          scope,
          assertions,
          examples,
          instruction,
        });
        const preflight = await previewTemplateRuleExamples({
          rule: draft.rule,
          examples: draft.examples,
          title: templateName,
          signal: controller.signal,
          onProgress: (progress) => setAiProgress(progress.message),
        });
        setPreparedAssertions(assertions);
        setTestResult({
          candidates,
          strongCount,
          reviewCount,
          status: "failed",
          message: `没有找到可绑定区域；示例判定：${preflight.message}`,
          preflight,
          cacheHit: Boolean(preflight.cacheHit),
          testedAt: Date.now(),
          templateFileSha256,
        });
        setCandidateAnchors([]);
        setSelectedCandidates(new Set());
        return;
      }

      let proposal: AiRuleProposal | null = null;
      let proposalFromCache = false;
      let assertions = assertionsFromInstruction(
        instruction,
        effectiveSelector,
        evidence?.pageSettings,
      );
      if (assertions.some((assertion) => assertion.kind === "semantic")) {
        const proposalInput = {
          title: templateName,
          instruction: instruction.trim(),
          selectedText: evidence?.selectedText.slice(0, 2_000) || "",
          selector: effectiveSelector as unknown as Record<string, unknown>,
          confirmedRegions: candidates
            .filter((candidate) => candidate.confidence !== "review")
            .slice(0, 12)
            .map((candidate) => ({
              label: candidate.label,
              confidence: candidate.confidence,
              score: candidate.score,
            })),
          positiveExamples: examples
            .filter((example) => example.label === "positive")
            .map((example) => exampleForAi(example, effectiveSelector)),
          negativeExamples: examples
            .filter((example) => example.label === "negative")
            .map((example) => exampleForAi(example, effectiveSelector)),
        };
        setAiProgress("正在检查本地规则提案缓存…");
        setAiTrace([]);
        setAiMeta(null);
        let cacheContext:
          | {
              key: string;
              modelIdentity: string;
            }
          | null = null;
        try {
          const capabilities = await getAiCapabilities();
          const cacheKey = await createTemplateRuleAiCacheKey({
            kind: "proposal",
            promptVersion: "template-rule-proposal-v1",
            provider: capabilities.provider,
            model: capabilities.model,
            input: proposalInput,
          });
          cacheContext = {
            key: cacheKey,
            modelIdentity: capabilities.identity,
          };
          const cachedProposal = await readTemplateRuleAiCache<AiRuleProposal>({
            key: cacheKey,
            kind: "proposal",
            modelIdentity: capabilities.identity,
          });
          proposal =
            cachedProposal &&
            normalizeProposalAssertions(cachedProposal.assertions)?.length
              ? cachedProposal
              : null;
          if (proposal) {
            proposalFromCache = true;
            setAiMeta({
              provider: capabilities.provider,
              model: capabilities.model,
            });
            setAiTrace(["本地缓存命中：复用 Rust 已校验的规则条件"]);
            setAiProgress("已从本地缓存恢复类型化规则条件");
          }
        } catch {
          cacheContext = null;
        }
        if (!proposal) {
          setAiProgress("DeepSeek 正在把检查要求编译为可执行条件…");
          for await (const event of streamAiTemplateRule(
            proposalInput,
            controller.signal,
          )) {
            if (event.type === "meta") {
              setAiMeta({ provider: event.provider, model: event.model });
            } else if (event.type === "progress") {
              setAiProgress(event.message);
            } else if (event.type === "trace") {
              setAiTrace((current) => [...current.slice(-5), event.message]);
            } else if (event.type === "rule_proposal") {
              proposal = event.proposal;
            } else if (event.type === "error") {
              throw new Error(event.message);
            }
          }
        }
        if (!proposal) {
          throw new Error("DeepSeek 没有返回可校验的规则条件");
        }
        const normalized = normalizeProposalAssertions(proposal.assertions);
        if (!normalized?.length) {
          throw new Error("DeepSeek 返回的检查条件未通过类型校验");
        }
        assertions = normalized;
        setAiProposal(proposal);
        if (cacheContext) {
          await writeTemplateRuleAiCache({
            key: cacheContext.key,
            kind: "proposal",
            modelIdentity: cacheContext.modelIdentity,
            payload: proposal,
          });
        }
        if (
          !name.trim() ||
          name.startsWith("规则 · ") ||
          name.startsWith("选区规则 · ")
        ) {
          setName(proposal.name);
        }
      } else {
        setAiProgress("已生成确定性检查条件，无需模型判断");
      }

      const ruleId = `rule-preview-${crypto.randomUUID()}`;
      const draft = buildDraftRuleBundle({
        ruleId,
        templateId,
        ruleSetId,
        selector: effectiveSelector,
        scope,
        assertions,
        examples,
        instruction,
      });
      setAiProgress("正在用正例和错例执行真实命中测试…");
      const preflight = await previewTemplateRuleExamples({
        rule: draft.rule,
        examples: draft.examples,
        title: templateName,
        signal: controller.signal,
        onProgress: (progress) => setAiProgress(progress.message),
      });
      const status =
        preflight.status === "passed"
          ? strongCount > 0
            ? "passed"
            : "review"
          : preflight.status === "uncertain"
            ? "review"
            : "failed";
      setTestResult({
        candidates,
        strongCount,
        reviewCount,
        status,
        message: `结构命中 ${candidates.length} 个区域；${preflight.message}`,
        preflight,
        cacheHit:
          Boolean(preflight.cacheHit) ||
          (proposalFromCache &&
            !assertions.some((assertion) => assertion.kind === "semantic")),
        testedAt: Date.now(),
        templateFileSha256,
      });
      setPreparedAssertions(assertions);
      setCandidateAnchors(collectSimilarWordRegionAnchors(candidates));
      setSelectedCandidates(
        new Set(
          candidates
            .filter((candidate) => candidate.confidence !== "review")
            .map(candidateKey),
        ),
      );
      setAiProgress(
        preflight.status === "passed"
          ? "正例通过、错例命中，真实命中测试已完成"
          : "示例证据不足或未命中，创建阶段保持锁定",
      );
    } catch (testError) {
      if (controller.signal.aborted) return;
      setError(
        testError instanceof Error ? testError.message : String(testError),
      );
      setAiProgress("");
    } finally {
      if (aiControllerRef.current === controller) {
        setTesting(false);
      }
    }
  };

  const confirmHitTest = () => {
    if (!currentTestSignature || !testResult) {
      setError("请先运行命中测试");
      return;
    }
    if (testResult.preflight.status !== "passed") {
      setError("正例必须全部通过、错例必须全部命中，才能确认测试");
      return;
    }
    if (testResult.status === "failed" || !selectedCandidates.size) {
      setError("至少确认一个真正命中的区域后才能继续");
      return;
    }
    setConfirmedHitTest({
      signature: currentTestSignature,
      testedAt: testResult.testedAt,
      confirmedAt: Date.now(),
    });
    setError(null);
  };

  const enterCreateStep = () => {
    if (!hitTestConfirmed) {
      setError("请先确认命中测试结果");
      return;
    }
    setCaptureStep("create");
    setError(null);
  };

  const confirmPreflightExampleAnchor = async (
    resultExampleId: string,
    anchor: TemplateRuleStructureAnchor,
  ) => {
    if (
      !effectiveSelector ||
      !preparedAssertions?.length ||
      !testResult ||
      !evidence
    ) {
      setError("测试条件已经失效，请重新运行真实命中测试");
      return;
    }
    const exampleIndex = Number(resultExampleId.replace(/^E/, "")) - 1;
    const example = examples[exampleIndex];
    if (!example) {
      setError(`无法找到示例 ${resultExampleId}`);
      return;
    }
    const nextExamples = examples.map((item, index) =>
      index === exampleIndex
        ? {
            ...item,
            structureAnchor: anchor,
            structureLocation: {
              status: "found" as const,
              candidateCount: 1,
              message: `用户确认${anchor.label}`,
              anchor,
            },
            locatedText: anchor.text,
            locatedAt: Date.now(),
          }
        : item,
    );
    setExamples(nextExamples);
    setConfirmedHitTest(null);
    setTesting(true);
    setError(null);
    const controller = new AbortController();
    aiControllerRef.current?.abort();
    aiControllerRef.current = controller;
    try {
      const ruleId = `rule-preview-${crypto.randomUUID()}`;
      const draft = buildDraftRuleBundle({
        ruleId,
        templateId,
        ruleSetId,
        selector: effectiveSelector,
        scope,
        assertions: preparedAssertions,
        examples: nextExamples,
        instruction,
      });
      const preflight = await previewTemplateRuleExamples({
        rule: draft.rule,
        examples: draft.examples,
        title: templateName,
        signal: controller.signal,
        onProgress: (progress) => setAiProgress(progress.message),
      });
      setTestResult({
        ...testResult,
        status:
          preflight.status === "passed"
            ? testResult.strongCount > 0
              ? "passed"
              : "review"
            : preflight.status === "uncertain"
              ? "review"
              : "failed",
        message: `结构命中 ${testResult.candidates.length} 个区域；${preflight.message}`,
        preflight,
        cacheHit: testResult.cacheHit || Boolean(preflight.cacheHit),
        testedAt: Date.now(),
        templateFileSha256: testResult.templateFileSha256,
      });
      setAiProgress(
        preflight.status === "passed"
          ? "歧义区域已确认，真实命中测试已通过"
          : "区域已确认，但仍需解决其余测试证据",
      );
    } catch (anchorError) {
      if (controller.signal.aborted) return;
      setError(
        anchorError instanceof Error
          ? anchorError.message
          : String(anchorError),
      );
    } finally {
      if (aiControllerRef.current === controller) {
        setTesting(false);
      }
    }
  };

  const createTestedRule = async () => {
    if (
      !evidence ||
      !effectiveSelector ||
      !testResult ||
      !hitTestConfirmed ||
      !preparedAssertions?.length
    ) {
      setError("请先完成并确认命中测试");
      return;
    }
    if (testResult.preflight.status !== "passed") {
      setError("真实命中测试没有通过，不能创建规则");
      return;
    }
    if (!selectedCandidates.size) {
      setError("请至少确认一个命中的区域");
      return;
    }
    if (!confirmedHitTest?.confirmedAt) {
      setError("用户确认凭证已失效，请重新确认命中测试");
      return;
    }
    setSaving(true);
    setError(null);
    try {
      const now = Date.now();
      const usesAi = Boolean(aiProposal);
      const assertions = preparedAssertions;
      const ruleId = `rule-selection-${crypto.randomUUID()}`;
      const ruleDraft: Omit<TemplateRule, "createdAt" | "updatedAt"> = {
          id: ruleId,
          ruleSetId,
          templateId,
          sortOrder: 1,
          category: inferTemplateRuleCategory({
            selector: effectiveSelector,
            assertions,
          }),
          name:
            aiProposal?.name ||
            name.trim() ||
            "模板选区规则",
          description:
            aiProposal?.description || instruction.trim(),
          source: usesAi ? "selection_ai" : "manual",
          evaluator: assertions.some(
            (assertion) => assertion.kind === "semantic",
          )
            ? "hybrid"
            : "deterministic",
          scope,
          selector: effectiveSelector,
          assertions,
          severity: aiProposal?.severity || "warning",
          enabled: false,
          verification: {
            status: "passed",
            positivePassed: testResult.preflight.positivePassed,
            positiveTotal: testResult.preflight.positiveTotal,
            negativeMatched: testResult.preflight.negativeMatched,
            negativeTotal: testResult.preflight.negativeTotal,
            message: testResult.preflight.message,
            verifiedAt: testResult.preflight.completedAt,
          },
          provenance: {
            promptVersion: "single-authoritative-test-v3",
            templateFingerprint: evidence.selector.textHash,
            model: aiMeta?.model,
          },
          currentHash: "",
          latestPassedRunId: null,
          deletedAt: null,
          version: 1,
        };
      const exampleDrafts = templateRuleExamplesFromDraft(ruleId, examples);
      const candidateKeys = [...selectedCandidates].sort();
      if (!testResult.templateFileSha256) {
        throw new Error("无法读取当前模板 SHA-256，不能创建可信规则");
      }
      const currentTemplateFileSha256 =
        await readCurrentTemplateFileSha256();
      if (currentTemplateFileSha256 !== testResult.templateFileSha256) {
        throw new Error("模板文件在测试后已经变化，请重新测试正反例");
      }
      const proofHash = await templateRuleEvaluationProofHash({
        rule: {
          ...ruleDraft,
          createdAt: now,
          updatedAt: now,
        },
        examples: exampleDrafts,
        results: testResult.preflight.results,
        candidateKeys,
        templateFileSha256: testResult.templateFileSha256,
        proofVersion: "v3",
        instruction: instruction.trim(),
        userConfirmedAt: confirmedHitTest.confirmedAt,
      });
      const testRun = {
        ...testResult.preflight,
        candidateKeys,
        templateFileSha256: testResult.templateFileSha256,
        proofVersion: "v3" as const,
        instruction: instruction.trim(),
        userConfirmedAt: confirmedHitTest.confirmedAt,
        proofHash,
      };
      const bundle = await saveTestedTemplateRuleWithExamples(
        {
          ...ruleDraft,
          createdAt: now,
          updatedAt: now,
        },
        exampleDrafts,
        testRun,
      );
      setCreatedRuleBundle({ rule: bundle.rule, examples: bundle.examples });
      setAiProgress("已完成真实命中测试，并原子保存规则、示例和测试证据");
      setSaved(true);
    } catch (saveError) {
      setError(
        saveError instanceof Error ? saveError.message : String(saveError),
      );
    } finally {
      setSaving(false);
    }
  };

  const viewportWidth =
    typeof window === "undefined" ? 1280 : window.innerWidth;
  const viewportHeight =
    typeof window === "undefined" ? 720 : window.innerHeight;
  const bubbleLeft = clamp(anchor?.x ? anchor.x + 10 : 18, 12, viewportWidth - 330);
  const bubbleTop = clamp(
    anchor?.y ? anchor.y + 22 : viewportHeight - 74,
    12,
    viewportHeight - 70,
  );
  const savedPositiveCount =
    createdRuleBundle?.examples.filter(
      (example) => example.label === "positive",
    ).length || 0;
  const savedNegativeCount =
    createdRuleBundle?.examples.filter(
      (example) => example.label === "negative",
    ).length || 0;
  const savedRule = createdRuleBundle?.rule;

  if (saved) {
    return (
      <div className="fixed bottom-4 left-1/2 z-[100] w-[min(440px,calc(100vw-24px))] -translate-x-1/2 rounded-2xl border border-emerald-200/80 bg-white/92 p-4 text-slate-800 shadow-[0_20px_60px_rgba(15,23,42,0.2)] backdrop-blur-xl">
        <div className="flex items-start gap-3">
          <span className="grid size-10 shrink-0 place-items-center rounded-2xl bg-emerald-50 text-emerald-600">
            <CheckCircle2 className="size-5" />
          </span>
          <div className="min-w-0 flex-1">
            <p className="text-sm font-semibold">真实命中测试通过，规则已创建</p>
            <p className="mt-1 text-xs leading-5 text-slate-600">
              测试证据已随规则保存。规则保持关闭，可在规则库直接启用，不需要再次运行同一组示例。
            </p>
          </div>
        </div>
        <div className="mt-3 grid grid-cols-3 gap-2 rounded-xl bg-slate-50 px-3 py-2 text-[10px] text-slate-600">
          <span>正例 {savedRule?.verification.positivePassed}/{savedPositiveCount} 通过</span>
          <span>错例 {savedRule?.verification.negativeMatched}/{savedNegativeCount} 命中</span>
          <span>{savedRule?.assertions.length || 0} 个条件</span>
        </div>
        <div className="mt-3 flex justify-end gap-2">
          <button
            type="button"
            onClick={() => {
              resetRuleCreation();
              setSaved(false);
              setCaptureStep("test");
              setExpanded(true);
            }}
            className="h-8 rounded-full px-3 text-xs text-slate-600 hover:bg-slate-100"
          >
            继续测试
          </button>
          <button
            type="button"
            onClick={() => {
              window.location.href = "/office/workspace";
            }}
            className="h-8 rounded-full bg-sky-600 px-4 text-xs font-medium text-white hover:bg-sky-700"
          >
            返回规则库
          </button>
        </div>
      </div>
    );
  }

  if (!expanded) {
    return (
      <>
        <CandidateAnchorMap
          anchors={candidateAnchors}
          selectedCandidates={selectedCandidates}
          onLocate={(region) => {
            locateSimilarWordRegion(region);
            setCaptureStep("test");
            setExpanded(true);
          }}
        />
        <div
          className="fixed z-[100] flex max-w-[min(520px,calc(100vw-24px))] items-center gap-1.5 rounded-full border border-sky-200/80 bg-white/88 p-1.5 text-slate-700 shadow-[0_16px_45px_rgba(15,23,42,0.18)] backdrop-blur-xl"
          style={{ left: bubbleLeft, top: bubbleTop }}
          data-testid="template-rule-test-bubble"
        >
        <span className="grid size-7 shrink-0 place-items-center rounded-full bg-sky-50 text-sky-700">
          <FlaskConical className="size-3.5" />
        </span>
        <div className="min-w-0 flex-1 px-1">
          <p className="truncate text-[11px] font-medium">
            {hitTestConfirmed
              ? `命中已验证 · ${selectedCandidates.size} 个区域`
              : evidence
                ? evidence.summary
                : "在模板中选择区域，先测试再创建"}
          </p>
          {evidence && (
            <p className="mt-0.5 text-[9px] text-slate-400">
              {hitTestConfirmed
                ? "下一步只需命名并创建规则"
                : `${selectorScopeLabel(effectiveSelector?.scopeKind)} · 候选 ${
                    candidatePreview.length
                  }`}
            </p>
          )}
        </div>
        <button
          type="button"
          disabled={!evidence}
          onClick={() => {
            setCaptureStep(hitTestConfirmed ? "create" : "test");
            setExpanded(true);
          }}
          className="h-7 shrink-0 rounded-full bg-sky-600 px-3 text-[10px] font-medium text-white hover:bg-sky-700 disabled:bg-slate-200 disabled:text-slate-500"
          data-testid="template-rule-test-open"
        >
          {hitTestConfirmed
            ? "创建规则"
            : testResult
              ? "查看命中结果"
              : "测试这个区域"}
        </button>
        <button
          type="button"
          onClick={() => {
            window.location.href = "/office/workspace";
          }}
          className="grid size-7 shrink-0 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-700"
          aria-label="退出规则测试"
        >
          <X className="size-3.5" />
        </button>
        </div>
      </>
    );
  }

  return (
    <>
      <CandidateAnchorMap
        anchors={candidateAnchors}
        selectedCandidates={selectedCandidates}
        onLocate={locateSimilarWordRegion}
      />
      <section
        className="fixed bottom-3 left-1/2 z-[100] flex max-h-[min(72vh,610px)] w-[min(720px,calc(100vw-24px))] -translate-x-1/2 flex-col overflow-hidden rounded-3xl border border-sky-100/80 bg-white/90 text-slate-800 shadow-[0_24px_80px_rgba(15,23,42,0.24)] backdrop-blur-2xl"
        aria-label="模板规则测试台"
        data-testid="template-rule-test-bench"
      >
      <header className="flex items-center gap-3 border-b border-slate-200/70 px-4 py-3">
        <span className="grid size-8 place-items-center rounded-xl bg-sky-50 text-sky-700">
          <FlaskConical className="size-4" />
        </span>
        <div className="min-w-0 flex-1">
          <div className="flex items-center gap-2">
            <h3 className="text-sm font-semibold">模板规则工作室</h3>
            <span className="rounded-full bg-slate-100 px-2 py-0.5 text-[9px] text-slate-500">
              测试与创建分开
            </span>
          </div>
          <div className="mt-1 flex items-center gap-1.5">
            <button
              type="button"
              onClick={() => setCaptureStep("test")}
              className={`inline-flex h-6 items-center gap-1 rounded-full px-2 text-[9px] font-medium transition ${
                captureStep === "test"
                  ? "bg-sky-600 text-white"
                  : "bg-sky-50 text-sky-700 hover:bg-sky-100"
              }`}
              data-testid="template-rule-step-test"
            >
              <span className="grid size-3.5 place-items-center rounded-full bg-white/20 text-[8px]">
                1
              </span>
              测试命中
            </button>
            <span className="h-px w-4 bg-slate-200" />
            <button
              type="button"
              disabled={!hitTestConfirmed}
              onClick={enterCreateStep}
              className={`inline-flex h-6 items-center gap-1 rounded-full px-2 text-[9px] font-medium transition ${
                captureStep === "create"
                  ? "bg-slate-900 text-white"
                  : hitTestConfirmed
                    ? "bg-emerald-50 text-emerald-700 hover:bg-emerald-100"
                    : "cursor-not-allowed bg-slate-50 text-slate-400"
              }`}
              data-testid="template-rule-step-create"
            >
              {hitTestConfirmed ? (
                <span className="grid size-3.5 place-items-center rounded-full bg-white/20 text-[8px]">
                  2
                </span>
              ) : (
                <LockKeyhole className="size-2.5" />
              )}
              创建规则
            </button>
            <span className="ml-1 truncate text-[8px] text-slate-400">
              {templateName}
            </span>
          </div>
        </div>
        <button
          type="button"
          onClick={() => setExpanded(false)}
          className="grid size-8 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-700"
          aria-label="收起规则测试台"
        >
          <ChevronDown className="size-4" />
        </button>
        <button
          type="button"
          onClick={() => {
            window.location.href = "/office/workspace";
          }}
          className="grid size-8 place-items-center rounded-full text-slate-400 hover:bg-slate-100 hover:text-slate-700"
          aria-label="退出规则测试"
        >
          <X className="size-4" />
        </button>
      </header>

      <div className="min-h-0 flex-1 overflow-y-auto px-4 py-3">
        {captureStep === "test" ? (
          <>
        <div className="flex items-start gap-3 rounded-2xl bg-sky-50/65 px-3 py-2.5">
          <MousePointer2 className="mt-0.5 size-4 shrink-0 text-sky-600" />
          <div className="min-w-0 flex-1">
            <p className="text-[11px] font-medium text-slate-700">
              {evidence?.summary || "请回到文档选择区域"}
            </p>
            <div className="mt-1.5 flex flex-wrap items-center gap-1.5">
              <span className="rounded-full bg-white px-2 py-0.5 text-[9px] text-slate-500">
                {selectorScopeLabel(effectiveSelector?.scopeKind)}
              </span>
              <span className="rounded-full bg-white px-2 py-0.5 text-[9px] text-slate-500">
                预览候选 {candidatePreview.length}
              </span>
              {tableModeAvailable(effectiveSelector) && (
                <div className="ml-auto flex rounded-full bg-white p-0.5">
                  {(
                    [
                      ["auto", "自动"],
                      ["cell", "单元格"],
                      ["row", "整行"],
                      ["table", "整表"],
                    ] as const
                  ).map(([value, label]) => (
                    <button
                      key={value}
                      type="button"
                      onClick={() => {
                        clearDownstreamRuleData();
                        setRegionMode(value);
                        setTestResult(null);
                      }}
                      className={`rounded-full px-2 py-1 text-[9px] ${
                        regionMode === value
                          ? "bg-sky-100 text-sky-700"
                          : "text-slate-500 hover:text-slate-800"
                      }`}
                    >
                      {label}
                    </button>
                  ))}
                </div>
              )}
              <button
                type="button"
                onClick={useCurrentSectionEvidence}
                className={`h-7 rounded-full px-2.5 text-[9px] font-medium transition ${
                  effectiveSelector?.scopeKind === "section"
                    ? "bg-slate-900 text-white"
                    : "bg-white text-slate-600 hover:bg-slate-100"
                } ${tableModeAvailable(effectiveSelector) ? "" : "ml-auto"}`}
                data-testid="template-rule-use-current-section"
              >
                当前节页面版式
              </button>
            </div>
          </div>
        </div>

        <div className="mt-3 grid gap-3 md:grid-cols-[1fr_210px]">
          <label className="block min-w-0">
            <span className="text-[10px] font-medium text-slate-500">
              检查要求
            </span>
            <textarea
              value={instruction}
              onChange={(event) => {
                resetRuleCreation();
                setInstruction(event.target.value);
              }}
              rows={2}
              className="mt-1 w-full resize-none rounded-xl border border-slate-200 bg-white/80 px-3 py-2 text-xs leading-5 outline-none placeholder:text-slate-400 focus:border-sky-400"
              placeholder="例如：责任人和完成时间不能为空；每个项目状态必须使用统一术语"
              data-testid="template-rule-instruction"
            />
            <div className="mt-2 flex items-center gap-2 text-[9px] text-slate-500">
              <span>规则作用范围</span>
              <select
                value={scope}
                onChange={(event) => {
                  resetRuleCreation();
                  setScope(event.target.value as TemplateRule["scope"]);
                }}
                className="h-7 rounded-lg border border-slate-200 bg-white px-2 text-[9px] text-slate-700 outline-none focus:border-sky-400"
                data-testid="template-rule-scope"
              >
                <option value="similar_regions">已确认的相似区域</option>
                <option value="single_region">仅当前区域</option>
                <option value="section">当前节</option>
                <option value="document">整篇文档</option>
              </select>
            </div>
          </label>
          <div>
            <p className="text-[10px] font-medium text-slate-500">正反例</p>
            <div className="mt-1 grid grid-cols-2 gap-1.5">
              <button
                type="button"
                disabled={!evidence || preparingCurrentExample}
                onClick={() => void addCurrentExample("positive")}
                className="h-8 rounded-lg border border-emerald-200 bg-emerald-50/70 text-[9px] text-emerald-700 hover:bg-emerald-50"
              >
                {preparingCurrentExample ? "读取模板结构…" : "当前为正例"}
              </button>
              <button
                type="button"
                disabled={!evidence || preparingCurrentExample}
                onClick={() => void addCurrentExample("negative")}
                className="h-8 rounded-lg border border-rose-200 bg-rose-50/70 text-[9px] text-rose-700 hover:bg-rose-50"
              >
                {preparingCurrentExample ? "读取模板结构…" : "当前为错例"}
              </button>
              <button
                type="button"
                onClick={() => chooseUpload("positive")}
                className="flex h-8 items-center justify-center gap-1 rounded-lg border border-slate-200 bg-white text-[9px] text-slate-600 hover:bg-slate-50"
              >
                <Upload className="size-3" />
                正确示例
              </button>
              <button
                type="button"
                onClick={() => chooseUpload("negative")}
                className="flex h-8 items-center justify-center gap-1 rounded-lg border border-slate-200 bg-white text-[9px] text-slate-600 hover:bg-slate-50"
              >
                <Upload className="size-3" />
                错误示例
              </button>
            </div>
            <input
              ref={uploadInputRef}
              type="file"
              accept=".docx,application/vnd.openxmlformats-officedocument.wordprocessingml.document"
              className="hidden"
              onChange={(event) => {
                const file = event.target.files?.[0];
                event.target.value = "";
                if (file) void uploadExample(file);
              }}
            />
          </div>
        </div>

        {examples.length > 0 && (
          <div className="mt-2 flex flex-wrap gap-1.5">
            {examples.map((example) => (
              <span
                key={example.id}
                className={`inline-flex max-w-full items-center gap-1 rounded-full border px-2 py-1 text-[9px] ${
                  example.label === "positive"
                    ? "border-emerald-200 bg-emerald-50 text-emerald-700"
                    : "border-rose-200 bg-rose-50 text-rose-700"
                }`}
              >
                {example.label === "positive" ? "正例" : "错例"} ·{" "}
                <span className="max-w-[190px] truncate">
                  {example.sourceName}
                </span>
                {example.structure && (
                  <span
                    className="shrink-0 rounded-full bg-white/70 px-1.5 py-0.5 text-[8px]"
                    title={`${example.structure.tables.length} 个表格 · ${
                      example.structure.paragraphs.length
                    } 个正文段落 · ${
                      example.structure.contentControls?.length || 0
                    } 个内容控件 · ${
                      example.structure.headerFooters?.length || 0
                    } 个页眉页脚 · ${
                      example.structure.sections?.length || 0
                    } 个节${
                      example.structure.truncated ? " · 结构索引已截断" : ""
                    }${
                      example.structure.tables.some(
                        (table) => (table.nestedTableCount || 0) > 0,
                      )
                        ? " · 含嵌套表格，已记录父子结构"
                        : ""
                    }`}
                  >
                    {example.structure.tables.length}表/
                    {example.structure.paragraphs.length}段
                    {(example.structure.contentControls?.length || 0) > 0
                      ? `/${example.structure.contentControls?.length}控件`
                      : ""}
                    {(example.structure.headerFooters?.length || 0) > 0
                      ? `/${example.structure.headerFooters?.length}页眉页脚`
                      : ""}
                    {(example.structure.sections?.length || 0) > 0
                      ? `/${example.structure.sections?.length}节`
                      : ""}
                  </span>
                )}
                <button
                  type="button"
                  onClick={() => {
                    resetRuleCreation();
                    setExamples((current) =>
                      current.filter((item) => item.id !== example.id),
                    );
                  }}
                  aria-label={`移除示例 ${example.sourceName}`}
                >
                  <X className="size-2.5" />
                </button>
              </span>
            ))}
          </div>
        )}
        {examples.some(
          (example) => (example.structure?.contentControls?.length || 0) > 0,
        ) && (
          <details className="mt-2 rounded-xl border border-slate-200/80 bg-white/65 px-2.5 py-2 text-[9px] text-slate-600">
            <summary className="cursor-pointer font-medium text-slate-700">
              内容控件层级图谱
            </summary>
            <div className="mt-2 space-y-2">
              {examples
                .filter(
                  (example) =>
                    (example.structure?.contentControls?.length || 0) > 0,
                )
                .map((example) => (
                  <div key={`control-graph-${example.id}`}>
                    <p className="mb-1 truncate text-slate-400">
                      {example.sourceName}
                    </p>
                    {(example.structure?.contentControls || [])
                      .slice()
                      .sort(
                        (left, right) =>
                          (left.depth || 0) - (right.depth || 0) ||
                          left.index - right.index,
                      )
                      .slice(0, 40)
                      .map((control) => (
                        <div
                          key={`${example.id}:${control.partName}:${control.index}`}
                          className="flex min-w-0 items-start gap-1.5 rounded-lg px-1 py-0.5"
                          style={{
                            marginLeft: `${Math.min(control.depth || 0, 5) * 12}px`,
                          }}
                          title={`${control.path?.join(" → ") || control.tag || control.alias || "未命名"} · 子控件 ${
                            control.childIndexes?.length || 0
                          } · 后代 ${control.descendantCount || 0}`}
                        >
                          <span className="shrink-0 font-mono text-slate-400">
                            {(control.depth || 0) > 0 ? "└" : "◆"}
                          </span>
                          <span className="min-w-0 flex-1 truncate">
                            {control.path?.length
                              ? control.path.join(" → ")
                              : control.tag ||
                                control.alias ||
                                `控件${control.index + 1}`}
                            {control.ownText
                              ? ` · ${control.ownText.slice(0, 42)}`
                              : ""}
                          </span>
                          <span className="shrink-0 rounded-full bg-slate-100 px-1.5 py-0.5 text-[8px] text-slate-500">
                            {control.childIndexes?.length || 0} 子 /{" "}
                            {control.descendantCount || 0} 后代
                          </span>
                        </div>
                      ))}
                  </div>
                ))}
            </div>
          </details>
        )}

        <div className="mt-3 flex items-center gap-2">
          <button
            type="button"
            disabled={
              testing ||
              uploadingExamples > 0 ||
              !evidence ||
              !instruction.trim() ||
              !examples.some((example) => example.label === "positive") ||
              !examples.some((example) => example.label === "negative")
            }
            onClick={() => void runAnchorTest()}
            className="inline-flex h-9 items-center justify-center gap-2 rounded-full bg-sky-600 px-5 text-[11px] font-semibold text-white hover:bg-sky-700 disabled:cursor-not-allowed disabled:bg-slate-200 disabled:text-slate-500"
            data-testid="template-rule-run-test"
          >
            {testing || uploadingExamples > 0 ? (
              <Loader2 className="size-3.5 animate-spin" />
            ) : (
              <FlaskConical className="size-3.5" />
            )}
            {uploadingExamples > 0
              ? "正在解析示例"
              : testing
                ? "正在执行真实命中测试"
                : "测试命中与正反例"}
          </button>
          <span className="text-[9px] text-slate-400">
            一次测试同时验证结构范围、正例通过和错例命中
          </span>
        </div>
        {(aiProgress || aiTrace.length > 0) && (
          <div className="mt-2 rounded-xl border border-sky-100 bg-sky-50/60 px-3 py-2">
            <p className="text-[9px] leading-4 text-sky-700">
              {aiProgress || aiTrace.at(-1)}
            </p>
            {aiMeta && (
              <p className="mt-0.5 text-[8px] text-slate-400">
                {aiMeta.provider} · {aiMeta.model}
              </p>
            )}
          </div>
        )}

        {testResult && (
          <TestResultPanel
            result={testResult}
            selectedCandidates={selectedCandidates}
            confirmed={hitTestConfirmed}
            testing={testing}
            onToggle={(candidate) => {
              const key = candidateKey(candidate);
              setConfirmedHitTest(null);
              setSelectedCandidates((current) => {
                const next = new Set(current);
                if (next.has(key)) next.delete(key);
                else next.add(key);
                return next;
              });
            }}
            onLocate={(candidate) => {
              const located = locateSimilarWordRegion(candidate);
              if (!located) setError("当前区域无法定位，可能已被编辑或删除");
            }}
            onSelectStrong={() => {
              setConfirmedHitTest(null);
              setSelectedCandidates(
                new Set(
                  testResult.candidates
                    .filter(
                      (candidate) => candidate.confidence !== "review",
                    )
                    .map(candidateKey),
                ),
              );
            }}
            onConfirmAnchor={(exampleId, candidate) =>
              void confirmPreflightExampleAnchor(exampleId, candidate)
            }
          />
        )}
        {testResult && testResult.status !== "failed" && (
          <div
            className={`mt-2 flex items-center gap-2 rounded-xl border px-3 py-2 ${
              hitTestConfirmed
                ? "border-emerald-200 bg-emerald-50 text-emerald-700"
                : "border-sky-200 bg-sky-50/70 text-sky-700"
            }`}
            data-testid="template-rule-confirmation-state"
          >
            {hitTestConfirmed ? (
              <BadgeCheck className="size-3.5 shrink-0" />
            ) : (
              <ShieldCheck className="size-3.5 shrink-0" />
            )}
            <p className="min-w-0 flex-1 text-[9px] leading-4">
              {hitTestConfirmed
                ? `已确认 ${selectedCandidates.size} 个命中区域，下一步只会创建规则，不会再次改变测试结果。`
                : testResult.preflight.status === "passed"
                  ? "正例已全部通过、错例已全部命中。核对范围后即可确认。"
                  : `测试尚未通过：${testResult.preflight.message}`}
            </p>
          </div>
        )}
          </>
        ) : (
          <div data-testid="template-rule-create-step">
            <div className="flex items-start gap-3 rounded-2xl border border-emerald-200/80 bg-emerald-50/70 px-3 py-2.5 text-emerald-800">
              <span className="grid size-8 shrink-0 place-items-center rounded-xl bg-white/75">
                <BadgeCheck className="size-4" />
              </span>
              <div className="min-w-0 flex-1">
                <p className="text-[11px] font-semibold">
                  真实命中测试已通过并由你确认
                </p>
                <p className="mt-1 text-[9px] leading-4 text-emerald-700">
                  {selectedCandidates.size} 个区域 ·{" "}
                  {selectorScopeLabel(effectiveSelector?.scopeKind)} · 测试时间{" "}
                  {formatRuleTime(confirmedHitTest?.confirmedAt ?? null)}
                </p>
              </div>
              <button
                type="button"
                onClick={() => setCaptureStep("test")}
                className="inline-flex h-7 shrink-0 items-center gap-1 rounded-full bg-white/80 px-2.5 text-[9px] text-emerald-700 hover:bg-white"
              >
                <RotateCcw className="size-2.5" />
                返回测试
              </button>
            </div>

            <div className="mt-3 rounded-2xl border border-slate-200/80 bg-white/70 px-3 py-2.5">
              <p className="text-[9px] font-medium uppercase tracking-[0.12em] text-slate-400">
                本次检查要求
              </p>
              <p className="mt-1 text-[11px] leading-5 text-slate-700">
                {instruction}
              </p>
              {examples.length > 0 && (
                <div className="mt-2 flex flex-wrap gap-1.5">
                  {examples.map((example) => (
                    <span
                      key={example.id}
                      className={`inline-flex max-w-full items-center gap-1 rounded-full px-2 py-1 text-[8px] ${
                        example.label === "positive"
                          ? "bg-emerald-50 text-emerald-700"
                          : "bg-rose-50 text-rose-700"
                      }`}
                    >
                      {example.label === "positive" ? "正例" : "错例"} ·{" "}
                      <span className="max-w-[180px] truncate">
                        {example.sourceName}
                      </span>
                    </span>
                  ))}
                </div>
              )}
            </div>

            <div className="mt-3 flex flex-wrap items-center gap-2 rounded-2xl border border-emerald-100 bg-emerald-50/55 px-3 py-2.5">
              <span className="inline-flex items-center gap-1 rounded-full bg-white px-2 py-1 text-[9px] text-emerald-700">
                <BadgeCheck className="size-2.5" />
                测试条件已锁定
              </span>
              {aiProposal ? (
                <span className="inline-flex items-center gap-1 rounded-full bg-white px-2 py-1 text-[9px] text-sky-700">
                  <Sparkles className="size-2.5" />
                  DeepSeek · {Math.round(aiProposal.confidence * 100)}%
                </span>
              ) : (
                <span className="rounded-full bg-white px-2 py-1 text-[9px] text-slate-600">
                  Rust 确定性条件
                </span>
              )}
              <span
                className="max-w-full truncate rounded-full bg-white px-2 py-1 text-[9px] text-slate-600"
                title={preparedAssertions
                  ?.map(templateRuleAssertionLabel)
                  .join("；")}
              >
                {preparedAssertions?.map(templateRuleAssertionLabel).join(" · ")}
              </span>
            </div>
            <p className="mt-2 text-[9px] leading-4 text-slate-400">
              这些条件已在上一步对正例和错例真实执行。创建阶段只负责命名和持久化，
              不会重新生成、替换或绕过测试条件。
            </p>
          </div>
        )}
        {error && (
          <p className="mt-2 rounded-xl bg-amber-50 px-3 py-2 text-[10px] text-amber-700">
            {error}
          </p>
        )}
      </div>

      {captureStep === "test" ? (
        <footer className="border-t border-slate-200/70 bg-white/65 px-4 py-3">
          <div className="flex flex-wrap items-center gap-2">
            {hitTestConfirmed ? (
              <button
                type="button"
                onClick={enterCreateStep}
                className="inline-flex h-9 items-center gap-2 rounded-full bg-slate-900 px-4 text-[10px] font-semibold text-white hover:bg-slate-800"
                data-testid="template-rule-enter-create"
              >
                下一步：创建规则
                <ArrowRight className="size-3" />
              </button>
            ) : (
              <button
                type="button"
                disabled={
                  testing ||
                  !testResult ||
                  testResult.status === "failed" ||
                  testResult.preflight.status !== "passed" ||
                  !selectedCandidates.size
                }
                onClick={confirmHitTest}
                className="inline-flex h-9 items-center gap-2 rounded-full bg-slate-900 px-4 text-[10px] font-semibold text-white hover:bg-slate-800 disabled:cursor-not-allowed disabled:bg-slate-200 disabled:text-slate-500"
                data-testid="template-rule-confirm-test"
              >
                {!testResult ? (
                  <LockKeyhole className="size-3" />
                ) : (
                  <ShieldCheck className="size-3" />
                )}
                {!testResult
                  ? "创建规则尚未解锁"
                  : testResult.preflight.status !== "passed"
                    ? "真实命中未通过"
                    : "确认真实命中结果"}
              </button>
            )}
            <span className="min-w-0 flex-1 text-[9px] leading-4 text-slate-400">
              {hitTestConfirmed
                ? "测试结果和规则条件已冻结。下一步只命名并保存，不再重复测试。"
                : "一次测试必须同时满足：找到可绑定范围、全部正例通过、全部错例命中。"}
            </span>
          </div>
        </footer>
      ) : (
        <footer className="border-t border-slate-200/70 bg-white/65 px-4 py-3">
          <div className="flex flex-wrap items-end gap-2">
            <button
              type="button"
              onClick={() => setCaptureStep("test")}
              className="inline-flex h-9 items-center gap-1.5 rounded-full px-3 text-[10px] text-slate-500 hover:bg-slate-100 hover:text-slate-800"
            >
              <RotateCcw className="size-3" />
              返回测试
            </button>
            <label className="min-w-[170px] flex-1 text-[10px] text-slate-500">
              规则名称
              <input
                value={name}
                onChange={(event) => setName(event.target.value)}
                className="mt-1 h-8 w-full rounded-lg border border-slate-200 bg-white/80 px-2.5 text-[10px] text-slate-700 outline-none focus:border-sky-400"
                placeholder="给已命中的规则命名"
              />
            </label>
            <div className="pb-1 text-[10px] text-slate-500">
              范围
              <p className="mt-1 h-8 rounded-lg bg-slate-100 px-2.5 leading-8 text-slate-700">
                {
                  {
                    similar_regions: "已确认的相似区域",
                    single_region: "仅当前区域",
                    section: "当前节",
                    document: "整篇文档",
                  }[scope]
                }
              </p>
            </div>
            <button
              type="button"
              disabled={
                saving ||
                !hitTestConfirmed ||
                !testResult ||
                !selectedCandidates.size ||
                testResult.status === "failed" ||
                testResult.preflight.status !== "passed" ||
                !preparedAssertions?.length
              }
              onClick={() => void createTestedRule()}
              className="inline-flex h-9 items-center gap-1.5 rounded-full bg-slate-900 px-4 text-[10px] font-medium text-white hover:bg-slate-800 disabled:cursor-not-allowed disabled:bg-slate-200 disabled:text-slate-500"
              data-testid="template-rule-create-after-test"
            >
              {saving ? (
                <Loader2 className="size-3 animate-spin" />
              ) : (
                <BadgeCheck className="size-3" />
              )}
              按测试结果创建规则
            </button>
          </div>
          <p className="mt-2 text-[9px] leading-4 text-slate-400">
            创建时会把规则、示例和本次真实测试证据原子写入。规则保持关闭，
            你可以在规则库中检查后直接启用。
          </p>
        </footer>
      )}
      </section>
    </>
  );
}

function CandidateAnchorMap({
  anchors,
  selectedCandidates,
  onLocate,
}: {
  anchors: WordSimilarRegionAnchor[];
  selectedCandidates: Set<string>;
  onLocate: (region: WordSimilarRegion) => void;
}) {
  if (!anchors.length) return null;
  const viewportWidth =
    typeof window === "undefined" ? 1280 : window.innerWidth;
  const viewportHeight =
    typeof window === "undefined" ? 720 : window.innerHeight;
  return (
    <div className="pointer-events-none fixed inset-0 z-[99]">
      {anchors.slice(0, 40).map((anchor, index) => {
        const selected = selectedCandidates.has(candidateKey(anchor.region));
        const review = anchor.region.confidence === "review";
        return (
          <button
            key={`${candidateKey(anchor.region)}:${index}`}
            type="button"
            onClick={() => onLocate(anchor.region)}
            className={`pointer-events-auto absolute grid size-5 -translate-x-1/2 -translate-y-1/2 place-items-center rounded-full border text-[8px] font-semibold shadow-lg transition hover:scale-110 ${
              review
                ? "border-amber-300 bg-amber-100/95 text-amber-800"
                : selected
                  ? "border-sky-500 bg-sky-600 text-white"
                  : "border-slate-300 bg-white/95 text-slate-600"
            }`}
            style={{
              left: clamp(anchor.x, 10, viewportWidth - 10),
              top: clamp(anchor.y, 10, viewportHeight - 10),
            }}
            title={`${index + 1}. ${anchor.region.label}`}
            aria-label={`定位候选 ${index + 1} ${anchor.region.label}`}
            data-testid="template-rule-candidate-pin"
          >
            {index + 1}
          </button>
        );
      })}
    </div>
  );
}

function TestResultPanel({
  result,
  selectedCandidates,
  confirmed,
  testing,
  onToggle,
  onLocate,
  onSelectStrong,
  onConfirmAnchor,
}: {
  result: RuleAnchorTest;
  selectedCandidates: Set<string>;
  confirmed: boolean;
  testing: boolean;
  onToggle: (candidate: WordSimilarRegion) => void;
  onLocate: (candidate: WordSimilarRegion) => void;
  onSelectStrong: () => void;
  onConfirmAnchor: (
    exampleId: string,
    candidate: TemplateRuleStructureAnchor,
  ) => void;
}) {
  const tone =
    result.status === "passed"
      ? "border-emerald-200 bg-emerald-50/70 text-emerald-800"
      : result.status === "review"
        ? "border-amber-200 bg-amber-50/75 text-amber-800"
        : "border-rose-200 bg-rose-50/70 text-rose-800";
  return (
    <div
      className={`mt-3 rounded-2xl border p-3 ${tone}`}
      data-testid="template-rule-test-result"
    >
      <div className="flex items-start gap-2">
        {result.status === "failed" ? (
          <CircleAlert className="mt-0.5 size-4 shrink-0" />
        ) : confirmed ? (
          <ShieldCheck className="mt-0.5 size-4 shrink-0" />
        ) : (
          <FlaskConical className="mt-0.5 size-4 shrink-0" />
        )}
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-center gap-2">
            <p className="text-[11px] font-semibold">
              {result.preflight.status !== "passed" ||
              result.status === "failed"
                ? "真实命中测试未通过"
                : confirmed
                  ? `你已确认 ${selectedCandidates.size} 个命中区域`
                  : result.preflight.status === "passed"
                    ? "真实命中测试通过，等待你确认范围"
                    : "测试存在待确认项"}
            </p>
            <span className="rounded-full bg-white/70 px-2 py-0.5 text-[9px]">
              已选中 {selectedCandidates.size} · 强匹配 {result.strongCount} ·
              待确认 {result.reviewCount}
            </span>
            {result.cacheHit && (
              <span className="rounded-full bg-sky-100 px-2 py-0.5 text-[9px] text-sky-700">
                本地缓存命中
              </span>
            )}
          </div>
          <p className="mt-1 text-[10px] leading-4">{result.message}</p>
          <div className="mt-2 space-y-1.5 rounded-xl bg-white/60 p-2">
            <p className="text-[9px] font-medium text-slate-600">
              正反例实测
            </p>
            {result.preflight.results.slice(0, 12).map((exampleResult) => {
              const expected =
                exampleResult.label === "positive" ? "pass" : "hit";
              const passed = exampleResult.verdict === expected;
              return (
                <div
                  key={exampleResult.exampleId}
                  className="rounded-lg bg-white/80 px-2 py-1.5 text-[8px] text-slate-600"
                  data-testid="template-rule-preflight-result"
                >
                  <p
                    className="truncate"
                    title={`${exampleResult.matchedText}\n${exampleResult.evidence}`}
                  >
                    <span
                      className={`mr-1 inline-block size-1.5 rounded-full ${
                        passed ? "bg-emerald-500" : "bg-rose-500"
                      }`}
                    />
                    {exampleResult.exampleId} ·{" "}
                    {exampleResult.label === "positive" ? "正例" : "错例"} ·{" "}
                    {exampleResult.verdict === "pass"
                      ? "通过"
                      : exampleResult.verdict === "hit"
                        ? "命中问题"
                        : "不确定"}
                    {exampleResult.issue
                      ? ` · ${exampleResult.issue}`
                      : ` · ${exampleResult.evidence}`}
                  </p>
                  {exampleResult.structureLocation && (
                    <p className="mt-0.5 truncate text-slate-400">
                      {formatTemplateRuleStructureLocation(
                        exampleResult.structureLocation,
                      )}
                    </p>
                  )}
                  {exampleResult.structureLocation?.status === "ambiguous" &&
                    exampleResult.structureLocation.candidates?.length ? (
                      <div className="mt-1 flex flex-wrap gap-1">
                        {exampleResult.structureLocation.candidates
                          .slice(0, 8)
                          .map((candidate, index) => (
                            <button
                              key={`${candidate.scopeKind}:${candidate.textHash}:${index}`}
                              type="button"
                              disabled={testing}
                              onClick={() =>
                                onConfirmAnchor(
                                  exampleResult.exampleId,
                                  candidate,
                                )
                              }
                              className="rounded border border-amber-300 bg-white px-1.5 py-0.5 text-[8px] text-amber-800 hover:bg-amber-50 disabled:opacity-50"
                              title={candidate.text}
                              data-testid="template-rule-confirm-ambiguous-anchor"
                            >
                              确认 {candidate.label}
                            </button>
                          ))}
                      </div>
                    ) : null}
                </div>
              );
            })}
          </div>
        </div>
        {result.strongCount > 0 && (
          <button
            type="button"
            onClick={onSelectStrong}
            className="shrink-0 rounded-full bg-white/70 px-2 py-1 text-[9px] hover:bg-white"
          >
            全选强匹配
          </button>
        )}
      </div>
      {result.candidates.length > 0 && (
        <div className="mt-2 max-h-32 space-y-1 overflow-y-auto pr-1">
          {result.candidates.slice(0, 20).map((candidate) => {
            const key = candidateKey(candidate);
            return (
              <div
                key={key}
                className="flex items-center gap-2 rounded-xl bg-white/75 px-2 py-1.5 text-slate-700"
              >
                <input
                  type="checkbox"
                  checked={selectedCandidates.has(key)}
                  onChange={() => onToggle(candidate)}
                  aria-label={`确认候选 ${candidate.label}`}
                />
                <button
                  type="button"
                  onClick={() => onLocate(candidate)}
                  className="min-w-0 flex-1 truncate text-left text-[9px] hover:underline"
                >
                  {candidate.label}
                </button>
                <span
                  className={`shrink-0 rounded-full px-1.5 py-0.5 text-[8px] ${
                    candidate.confidence === "review"
                      ? "bg-amber-100 text-amber-700"
                      : "bg-emerald-100 text-emerald-700"
                  }`}
                >
                  {candidate.confidence === "exact"
                    ? "精确"
                    : candidate.confidence === "strong"
                      ? "强匹配"
                      : "待确认"}{" "}
                  {Math.round((candidate.score || 0) * 100)}%
                </span>
                <span
                  className="hidden max-w-[180px] truncate text-[8px] text-slate-400 lg:block"
                  title={candidate.reasons?.join("；")}
                >
                  {candidate.reasons?.join(" · ")}
                </span>
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
}

function assertionsFromInstruction(
  instruction: string,
  selector: TemplateRuleSelector,
  pageSettings?: WordSelectionEvidence["pageSettings"],
): TemplateRuleAssertion[] {
  const assertions: TemplateRuleAssertion[] = [];
  if (selector.scopeKind === "section" && pageSettings) {
    const pageSetup: Extract<
      TemplateRuleAssertion,
      { kind: "page_setup" }
    > = { kind: "page_setup" };
    if (pageSettings.widthCm !== null) pageSetup.widthCm = pageSettings.widthCm;
    if (pageSettings.heightCm !== null) pageSetup.heightCm = pageSettings.heightCm;
    if (
      pageSettings.orientation === "portrait" ||
      pageSettings.orientation === "landscape"
    ) {
      pageSetup.orientation = pageSettings.orientation;
    }
    if (pageSettings.columns !== null) pageSetup.columns = pageSettings.columns;
    if (pageSettings.marginTopCm !== null) {
      pageSetup.marginTopCm = pageSettings.marginTopCm;
    }
    if (pageSettings.marginBottomCm !== null) {
      pageSetup.marginBottomCm = pageSettings.marginBottomCm;
    }
    if (pageSettings.marginLeftCm !== null) {
      pageSetup.marginLeftCm = pageSettings.marginLeftCm;
    }
    if (pageSettings.marginRightCm !== null) {
      pageSetup.marginRightCm = pageSettings.marginRightCm;
    }
    if (pageSettings.headerDistanceCm !== null) {
      pageSetup.headerDistanceCm = pageSettings.headerDistanceCm;
    }
    if (pageSettings.footerDistanceCm !== null) {
      pageSetup.footerDistanceCm = pageSettings.footerDistanceCm;
    }
    assertions.push(pageSetup);
  }
  const tableText = [
    selector.textPattern,
    selector.textHash,
  ]
    .filter(Boolean)
    .join(" ");
  const searchable = `${instruction} ${tableText}`;
  if (/责任人|负责人/.test(searchable) && /完成时间|截止时间|期限/.test(searchable)) {
    assertions.push({ kind: "owner_deadline_required" });
  }
  const requiredColumns = Array.from(
    new Set(
      (selector.table?.columnHeaderPath || []).filter(
        (header) => header && instruction.includes(header),
      ),
    ),
  );
  if (requiredColumns.length) {
    assertions.push({ kind: "required_columns", columns: requiredColumns });
  }
  const maxChars = instruction.match(/(?:不超过|最多|少于)\s*(\d{1,6})\s*(?:字|个字符)/);
  if (maxChars) {
    assertions.push({
      kind: "max_chars",
      value: Math.max(1, Math.min(20_000, Number(maxChars[1]))),
    });
  }
  if (!assertions.length) {
    assertions.push({
      kind: "semantic",
      instruction: instruction.trim(),
    });
  }
  return assertions;
}

function normalizeProposalAssertions(
  values: Array<Record<string, unknown>>,
): TemplateRuleAssertion[] | null {
  if (!values.length || values.length > 8) return null;
  const assertions: TemplateRuleAssertion[] = [];
  for (const value of values) {
    const kind = value.kind;
    if (kind === "font") {
      const fontFamily =
        typeof value.fontFamily === "string" && value.fontFamily.trim()
          ? value.fontFamily.trim().slice(0, 80)
          : undefined;
      const sizePt =
        value.sizePt === undefined || value.sizePt === null
          ? undefined
          : Number(value.sizePt);
      const bold =
        value.bold === undefined || value.bold === null
          ? undefined
          : Boolean(value.bold);
      if (
        !fontFamily &&
        sizePt === undefined &&
        bold === undefined
      ) {
        return null;
      }
      if (
        sizePt !== undefined &&
        (!Number.isFinite(sizePt) || sizePt < 4 || sizePt > 200)
      ) {
        return null;
      }
      assertions.push({ kind, fontFamily, sizePt, bold });
      continue;
    }
    if (kind === "line_spacing") {
      const number = Number(value.value);
      if (!Number.isFinite(number) || number < 0.5 || number > 5) return null;
      assertions.push({ kind, value: number });
      continue;
    }
    if (kind === "max_chars") {
      const number = Number(value.value);
      if (!Number.isInteger(number) || number < 1 || number > 20_000) {
        return null;
      }
      assertions.push({ kind, value: number });
      continue;
    }
    if (kind === "required_columns") {
      const columns = Array.isArray(value.columns)
        ? value.columns
            .filter(
              (column): column is string =>
                typeof column === "string" && Boolean(column.trim()),
            )
            .map((column) => column.trim().slice(0, 80))
        : [];
      if (!columns.length || columns.length > 20) return null;
      assertions.push({ kind, columns: [...new Set(columns)] });
      continue;
    }
    if (kind === "owner_deadline_required") {
      assertions.push({ kind });
      continue;
    }
    if (kind === "semantic") {
      if (
        typeof value.instruction !== "string" ||
        !value.instruction.trim()
      ) {
        return null;
      }
      assertions.push({
        kind,
        instruction: value.instruction.trim().slice(0, 500),
      });
      continue;
    }
    return null;
  }
  return assertions;
}

function templateRuleAssertionLabel(assertion: Record<string, unknown>) {
  if (assertion.kind === "font") return "字体/字号";
  if (assertion.kind === "line_spacing") return "行距";
  if (assertion.kind === "page_setup") return "页面版式";
  if (assertion.kind === "max_chars") return "最大长度";
  if (assertion.kind === "required_columns") {
    return `必需列：${
      Array.isArray(assertion.columns)
        ? assertion.columns
            .filter((value): value is string => typeof value === "string")
            .join("、")
        : ""
    }`;
  }
  if (assertion.kind === "owner_deadline_required") {
    return "责任人与时限";
  }
  if (assertion.kind === "semantic") return "语义条件";
  return "未知条件";
}

function candidateKey(candidate: WordSimilarRegion) {
  return [
    candidate.kind,
    candidate.tableIndex ?? candidate.index,
    candidate.row ?? "",
    candidate.column ?? "",
    candidate.headerFooter?.sectionIndex ?? "",
    candidate.headerFooter?.referenceType ?? "",
    candidate.headerFooter?.kind ?? "",
    candidate.headerFooter?.partName ?? "",
  ].join(":");
}

function selectorScopeLabel(scope: TemplateRuleSelector["scopeKind"] | undefined) {
  if (!scope) return "未选择";
  return {
    paragraph: "段落",
    table: "整张表",
    table_row: "表格行",
    table_cell: "单元格",
    content_control: "内容控件",
    header_footer: "页眉页脚",
    section: "节",
    document: "文档",
  }[scope];
}

function tableModeAvailable(selector: TemplateRuleSelector | null) {
  return (
    selector?.scopeKind === "table" ||
    selector?.scopeKind === "table_row" ||
    selector?.scopeKind === "table_cell"
  );
}

function formatRuleTime(value: number | null) {
  if (!value) return "刚刚";
  return new Intl.DateTimeFormat("zh-CN", {
    hour: "2-digit",
    minute: "2-digit",
  }).format(new Date(value));
}

async function hashFile(file: File) {
  const digest = await crypto.subtle.digest(
    "SHA-256",
    await file.arrayBuffer(),
  );
  return Array.from(new Uint8Array(digest))
    .map((value) => value.toString(16).padStart(2, "0"))
    .join("");
}

function waitForPaint() {
  return new Promise<void>((resolve) => window.setTimeout(resolve, 16));
}

function clamp(value: number, minimum: number, maximum: number) {
  return Math.min(Math.max(value, minimum), Math.max(minimum, maximum));
}
