const TEXT_DELTA_PREFIX = "DMS_TEXT_DELTA\t";

export const name = "dms-llm-text-stream";
export const inject = ["llm"];

/**
 * Forward only provider-visible text deltas to the Rust gateway.
 *
 * The SDK session log intentionally settles an assistant message at the end of
 * a turn. Subscribing to the LLM waterfall lets the editor show real generated
 * text while it is being produced without exposing reasoning deltas.
 */
export function apply(ctx) {
  ctx.on("llm/stream", (options, next) => {
    const sessionId =
      options?.sessionId === undefined ? "" : String(options.sessionId);

    return (async function* streamWithTextDeltas() {
      for await (const chunk of next()) {
        if (
          sessionId &&
          chunk?.type === "text-delta" &&
          typeof chunk.text === "string" &&
          chunk.text.length > 0
        ) {
          process.stderr.write(
            `${TEXT_DELTA_PREFIX}${JSON.stringify({
              sessionId,
              text: chunk.text,
              index: Number.isSafeInteger(chunk.index) ? chunk.index : null,
            })}\n`,
          );
        }
        yield chunk;
      }
    })();
  });
}
