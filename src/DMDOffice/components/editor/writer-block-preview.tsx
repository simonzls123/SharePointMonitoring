import type { WriterBlock } from "@/utils/editor/ai-writer";

export default function WriterBlockPreview({
  blocks,
}: {
  blocks: WriterBlock[];
}) {
  return (
    <div className="space-y-2 text-[10px] leading-5 text-slate-700">
      {blocks.map((block, index) => {
        if (
          block.kind === "title" ||
          block.kind === "subtitle" ||
          block.kind === "heading" ||
          block.kind === "paragraph"
        ) {
          return (
            <p
              key={index}
              className={
                block.kind === "title" || block.kind === "heading"
                  ? "font-semibold text-slate-900"
                  : ""
              }
            >
              {block.text}
            </p>
          );
        }
        if (block.kind === "bullets" || block.kind === "steps") {
          return (
            <ul key={index} className="ml-4 list-disc">
              {block.items.map((item, itemIndex) => (
                <li key={itemIndex}>{item}</li>
              ))}
            </ul>
          );
        }
        if (block.kind === "revision") {
          return (
            <div
              key={index}
              className="rounded-xl border border-slate-200 bg-slate-50 p-3"
            >
              <div className="flex items-center justify-between gap-2">
                <span className="font-mono text-[9px] text-slate-500">
                  {block.target}
                </span>
                <span className="rounded-full bg-amber-50 px-2 py-0.5 text-[9px] text-amber-700">
                  {block.severity}
                </span>
              </div>
              <p className="mt-2 rounded-lg bg-rose-50 px-2 py-1.5 text-rose-700 line-through">
                {block.original}
              </p>
              <p className="mt-1 rounded-lg bg-emerald-50 px-2 py-1.5 text-emerald-800">
                {block.replacement}
              </p>
              <p className="mt-1 text-[9px] text-slate-500">{block.reason}</p>
            </div>
          );
        }
        if (block.kind === "table_operation") {
          return (
            <p key={index} className="text-[9px] text-slate-500">
              表格 {block.table}：{block.reason}
            </p>
          );
        }
        if (block.kind === "content_control") {
          return (
            <p key={index} className="text-[9px] text-slate-500">
              控件 {block.control}：{block.reason}
            </p>
          );
        }
        return (
          <div key={index} className="overflow-x-auto">
            <table className="min-w-full border-collapse text-left text-[9px]">
              <thead>
                <tr>
                  {block.headers.map((header, headerIndex) => (
                    <th
                      key={headerIndex}
                      className="border border-slate-300 bg-slate-100 px-2 py-1.5 font-semibold text-slate-800"
                    >
                      {header}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {block.rows.map((row, rowIndex) => (
                  <tr key={rowIndex}>
                    {row.map((cell, cellIndex) => (
                      <td
                        key={cellIndex}
                        className="border border-slate-300 px-2 py-1.5 align-top"
                      >
                        {cell}
                      </td>
                    ))}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        );
      })}
    </div>
  );
}

export function writerBlocksToText(blocks: WriterBlock[]) {
  return blocks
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
        return block.items.map((item) => `- ${item}`).join("\n");
      }
      if (block.kind === "revision") {
        return [
          `${block.target} ${block.reason}`,
          `原文：${block.original}`,
          `建议：${block.replacement}`,
        ].join("\n");
      }
      if (block.kind === "table_operation") {
        return `表格 ${block.table}：${block.reason}`;
      }
      if (block.kind === "content_control") {
        return `控件 ${block.control}：${block.value}（${block.reason}）`;
      }
      return [
        block.headers.join("\t"),
        ...block.rows.map((row) => row.join("\t")),
      ].join("\n");
    })
    .join("\n\n");
}
