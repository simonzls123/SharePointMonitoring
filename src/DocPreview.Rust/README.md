# DocPreview Gateway

DocPreview is an independently deployable Windows document preview and editing
service. The runtime is a native Rust executable that serves the bundled Office
frontend, static assets, fast preview, document sessions and writeback API.
Node.js and Next.js are build-time dependencies only.

For a production-oriented standalone package, installation, configuration and
key rotation, see `deploy/README.md`.

## Build the frontend and gateway

From the repository root:

```powershell
.\src\DMDOffice\tools\build-dms.ps1
.\src\DocPreview.Rust\tools\build.ps1
```

## Run

```powershell
.\src\DocPreview.Rust\tools\build.ps1
$env:DOCPREVIEW_WEB_ROOT = (Resolve-Path .\src\DMDOffice\out).Path
$env:DOCPREVIEW_ASSETS_ROOT = (Resolve-Path .\src\DMDOffice\public).Path
$env:DOCPREVIEW_FAST_VIEW_ROOT = (Resolve-Path .\src\DocPreview\wwwroot).Path
.\src\DocPreview.Rust\target\release\docpreview-gateway.exe
```

Open <http://127.0.0.1:8090/demo/word>. Edits made from the OnlyOffice save
command are written by the Rust gateway and survive a page refresh.

`POST /api/sessions` returns both `viewerUrl` (`/s/{token}`) and
`fastViewerUrl` (`/fast/{token}`). The fast route serves the Canvas/OOXML
read-only viewer directly from Rust. It is intended for quick first-screen
preview; when a file exceeds the viewer's resource guard, the page offers an
explicit Office-compatible fallback to `/s/{token}`, which retains the AI tab
and full OnlyOffice rendering.

An optional `headers["X-Tenant"]` value is captured as the session tenant
(case-insensitive, default `default`). Tenant is persisted in SQLite and is part
of document-version keys, AI-turn document keys, model/result cache scopes and
audit records. Two tenants using the same caller, user, URL and file SHA-256
therefore cannot share version history or AI cache results.

For XLSX, `/fast/{token}` reads
`/api/sessions/{token}/fast-content`. Rust streams the worksheet XML into a
cached preview package containing at most the first 200 rows and 60 columns of
each sheet. This stays inside the OOXML viewer's resource guard instead of
raising it. The full download button always uses the original
`/api/sessions/{token}/content?dl=1`.

For DOCX, the fast package keeps only the first top-level body block and the
original final `w:sectPr`, while retaining styles, headers, relationships and
media already referenced by that block. This reduces a 97-page Word source to a
524 KB preview package without pretending that the preview contains the full
document. Read-only XLSX/DOCX sessions start this package preparation in a
background task when the session is created; the fast-content request shares
the same content gate and reuses the generated file.

## Configuration

| Variable | Default | Purpose |
| --- | --- | --- |
| `DOCPREVIEW_BIND` | `127.0.0.1:8090` | Listen address |
| `DOCPREVIEW_API_KEYS` | `dev-key-change-me=archive` | Comma-separated `key=caller` pairs |
| `DOCPREVIEW_ALLOWED_HOSTS` | `localhost,127.0.0.1,::1` | Upstream host allowlist; supports `*.example.com` |
| `DOCPREVIEW_MAX_BYTES` | `314572800` | Maximum source/writeback size |
| `DOCPREVIEW_MAX_HOT_SESSIONS` | `256` | Maximum in-memory session metadata entries; evicted sessions reload from SQLite |
| `DOCPREVIEW_EDIT_ENABLED` | `true` | Enables writeback sessions |
| `DOCPREVIEW_WEB_ROOT` | `../DMDOffice/out` | Next static export |
| `DOCPREVIEW_ASSETS_ROOT` | `../DMDOffice/public` | Full OnlyOffice runtime assets |
| `DOCPREVIEW_FAST_VIEW_ROOT` | `../DocPreview/wwwroot` | Legacy Canvas/OOXML read-only viewer assets |
| `DOCPREVIEW_TEMP_ROOT` | OS temp directory | Materialized source/writeback files |
| `DOCPREVIEW_AUDIT_PATH` | `logs/audit` | JSON Lines audit directory |
| `DOCPREVIEW_SESSION_DB` | `<TEMP_ROOT>/sessions.sqlite3` | SQLite WAL session and version index |
| `DOCPREVIEW_SESSION_HEADER_KEY` | unset | Base64-encoded 32-byte AES-256 key for persisted upstream headers |
| `DOCPREVIEW_VERSION_TTL_SECONDS` | `2592000` | Version retention age; `0` disables age expiry |
| `DOCPREVIEW_VERSION_MAX_PER_DOCUMENT` | `20` | Maximum retained snapshots per stable document |
| `DOCPREVIEW_VERSION_MAX_BYTES` | `2147483648` | Global retained-version byte budget |
| `DOCPREVIEW_AI_ENABLED` | `true` | Enables the AI writing stream |
| `DOCPREVIEW_AI_PROVIDER` | `dsh` | `dsh` (DeepSeek Harness) or `ollama` |
| `DOCPREVIEW_AI_BASE_URL` | `http://127.0.0.1:11434` | Ollama-compatible endpoint |
| `DOCPREVIEW_AI_MODEL` | `deepseek-v4-flash` | Model label returned by the gateway |
| `DOCPREVIEW_AI_API_KEY` | unset | Optional Bearer token for a remote compatible endpoint |
| `DOCPREVIEW_AI_DSH_NODE` | `node` | Node executable used for DSH headless |
| `DOCPREVIEW_AI_DSH_ENTRY` | `%APPDATA%\npm\node_modules\@deepseek-ai\dsh\lib\bin.js` | DSH entry point |
| `DOCPREVIEW_AI_DSH_PROFILE` | `headless` | DSH profile |
| `DOCPREVIEW_AI_DSH_PATCH` | unset | Optional DSH configuration patch |
| `DOCPREVIEW_AI_DSH_ACTION_PATCH` | `config/dsh-office-actions.patch.yml` | Local MCP action-tool patch |
| `DOCPREVIEW_AI_DSH_TEXT_TRANSPORT` | `sdk` | Plain-text transport: persistent `sdk` or one-shot `headless` |
| `DOCPREVIEW_AI_DSH_SDK_PROFILE` | `sdk` | DSH profile used by the persistent SDK runtime |
| `DOCPREVIEW_AI_DSH_SDK_PROVIDER` | `deepseek-official` | Provider route selected during SDK initialization |
| `DOCPREVIEW_AI_DSH_SDK_MAX_TOKENS` | `8192` | Output-token cap for SDK model calls |
| `DOCPREVIEW_AI_DSH_SDK_MAX_SESSIONS` | `64` | Completed prompts before the SDK process is recycled |
| `DOCPREVIEW_AI_DSH_SDK_STREAM_PATCH` | `config/dsh-text-stream.patch.yml` | Patch that mounts the visible-text bridge |
| `DOCPREVIEW_AI_DSH_SDK_STREAM_PLUGIN` | `sdk/dms-llm-text-stream.mjs` | Plugin path exposed to the bridge patch |
| `DOCPREVIEW_AI_TIMEOUT_SECONDS` | `180` | Model stream timeout |
| `DOCPREVIEW_AI_MAX_CONCURRENT` | `2` | Maximum concurrent AI streams |

## AI writing stream

The editor calls:

```http
POST /api/sessions/{token}/ai/write/stream
Content-Type: application/json

{"topic":"年度技术规划","format":"report"}
```

Selection and cursor editing uses:

```http
POST /api/sessions/{token}/ai/transform/stream
Content-Type: application/json

{"action":"custom","text":"selected document content","instruction":"把这段改成三步执行清单"}
```

Supported actions are `polish`, `expand`, `compress`, `repair_format`,
`custom`, and `continue`. The persistent DSH SDK profile mounts
`sdk/dms-llm-text-stream.mjs`, which subscribes to the `llm/stream`
waterfall and forwards only visible `text-delta` chunks. Rust converts those
chunks into heading, paragraph, list, and table blocks as soon as a complete
Markdown boundary is available. Reasoning deltas and hidden chain-of-thought
are not included in the content stream. The gateway also emits stage progress
derived from observed activity.

Document-level Word review uses:

```http
POST /api/sessions/{token}/ai/document/stream
Content-Type: application/json

{"action":"template_format","title":"实施方案.docx","text":"[P0] ...","truncated":false,"rules":"标题层级 1-3；正文微软雅黑 10.5pt；单段最多 200 字"}
```

Supported document actions are `summary`, `review`, `qa`, `compare`, `issues`,
`terms`, `action_items`, `template_format`, `template_apply`, `template_fill`,
`table_edit`, `template_controls`, `transaction_edit`, and `template_rebuild`.
Results are not applied to the document until the user explicitly chooses to
insert or accept them. A `transaction_edit` task may mix revision, table, and
content-control tool calls under one bounded action session. `template_rebuild`
can use any one of those structures to fill an existing template, but may only
use `set_cell` for tables and cannot change rows, columns, sections, headers,
footers, images, or theme. The browser applies either action atomically and
restores the complete pre-transaction checkpoint on failure. For a DOCX source,
the browser sends a bounded `sourceFields` catalog containing stable
`S-P`/`S-T`/`S-C` references for headings, paragraphs, table cells, and content
controls. Every `template_rebuild` write must carry a real `sourceRef`; Rust
rejects missing or forged references before emitting action NDJSON. The source
DOCX SHA-256 is bound to the parsed-field cache, and submitted table/control
values are checked against the referenced field value. Only exact values and
explicit date/checkbox normalization rules pass.

The shipped DSH `headless` profile accepts its prompt only as command-line
arguments; it has no stdin or prompt-file mode. Windows rejects an oversized
argument with `os error 206`. Rust therefore enforces a 24,000-character
complete-prompt budget before spawning DSH:

- Long `qa` and `fact_check` work is mapped in chunks of roughly 10,000
  characters, with at most 32 chunks and eight concurrent calls.
- A long `qa` request first applies stratified retrieval across the entire
  document. If the selected evidence plus prompt fits the 12,000-character
  model-context budget, Rust answers directly; otherwise it falls back to the
  full Map/Reduce path. Sampling always retains the document head and tail and
  spreads headings/candidates across every range instead of filling the budget
  with early paragraphs.
- Failed map chunks receive one low-concurrency retry; unresolved ranges are
  explicitly reported in the final result.
- Evidence reduction uses recursive batches of at most 14,000 content
  characters, so the final reduce cannot exceed the Windows command-line limit.
- Long summaries use roughly 8,000-character source chunks and recursive
  reduction. Intermediate chapter summaries remain internal evidence; only the
  final global summary is emitted as the user-visible result.

Protocol output is separated by task type:

- `summary`, `qa`, `compare`, `fact_check`, `issues`, `terms`,
  `action_items`, and `template_format` return ordinary model Markdown. The
  gateway converts it into display blocks.
- `review`, `template_apply`, `template_fill`, `table_edit`,
  `template_controls`, `transaction_edit`, and `template_rebuild` use local MCP
  tools. The model submits tool arguments;
  Rust validates them and is the only component that serializes action NDJSON.
- Topic writing and cursor/selection editing also return ordinary Markdown.

For the SDK plain-text path, a real model delta is not held until
`assistant/message` settlement. The local DSH bridge writes authenticated,
session-scoped text-delta frames over the child stderr pipe; Rust routes them to
the matching prompt and emits normalized content blocks. This is an internal
bridge only: browser clients still consume one stable NDJSON schema and never
receive DSH reasoning events.

The user-visible final Map/Reduce synthesis uses the same incremental path.
Before retrying a failed synthesis, Rust emits `reset_result` so the browser
clears partial blocks. If two full-evidence attempts fail, a third attempt uses
a balanced compression that reserves space for every Map part and explicitly
states that per-part shortening is not a missing part.

The local stdio MCP server starts with:

```powershell
docpreview-gateway.exe --mcp-document-tools
```

It publishes `propose_paragraph_revision`, `propose_table_operation`, and
`propose_content_control` with closed JSON Schemas. Tool callbacks go to the
short-lived loopback endpoint:

```http
POST /api/ai/actions/{randomToken}/propose
Authorization: Bearer {randomToken}
```

Rust revalidates the document snapshot, paragraph anchor, table dimensions,
row/column bounds, content-control anchor/tag/type/options, text limits,
severity, allowed action kind, action-count limit, and idempotency hash before
emitting a canonical browser event. The idempotency key is committed only after
the event has been delivered to the active browser stream.

For version comparison, upload a DOCX body to:

```http
POST /api/sessions/{token}/ai/extract/docx
Content-Type: application/vnd.openxmlformats-officedocument.wordprocessingml.document
```

The gateway extracts text from `word/document.xml` and returns it as JSON.
The general Office extractor also reads cached chart series values from
`charts/chart*.xml` and SmartArt node text from `diagrams/data*.xml`. For a
server-backed editing session, the browser appends these graph facts to
document-level AI context before calling the model.

DOCX extraction also reads real `word/footnotes.xml` entries and preserves
`[脚注引用 N]` markers at their body positions. DOCX, XLSX, and PPTX packages
expose embedded OLE and media file metadata (path, type, and size). Binary
content inside those objects is intentionally not parsed. At most 40 embedded
objects are serialized into model context, and any omitted count is disclosed.
The browser maps footnote reference lines back to live Word P anchors so the
existing citation jump remains available.

Server-backed edit sessions automatically retain document snapshots. List them
with `GET /api/sessions/{token}/versions` and load a retained source with
`GET /api/sessions/{token}/versions/{versionId}/content`. SQLite WAL stores
metadata and SHA-256 identities only; document bytes remain in content-addressed
temporary files. A stable document key uses caller, user, filename, and the
business URL, so a gateway restart can rediscover previous snapshots without the
old editor token.

Version cleanup applies the configured TTL, per-document count and global byte
budget with least-recently-used eviction. The newest snapshot for each document
and every source file referenced by a live session are protected. Shared
content-addressed files are removed only after no version row references them.

Upstream authentication headers are encrypted with AES-256-GCM before
`headers_json` is written. The stored value is
`enc:v1:<base64(nonce+ciphertext)>`; no key means the headers are intentionally
not persisted. A missing, wrong or replaced key makes an encrypted session fail
closed instead of restoring partial credentials. Generate a key with a
cryptographically secure random source and inject the Base64 value through the
deployment secret store, for example:

```powershell
$bytes = [byte[]]::new(32)
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($bytes)
$rng.Dispose()
[Convert]::ToBase64String($bytes)
```

This format uses one key and has no key identifier or automatic re-encryption.
Rotate it during a planned window after the maximum session TTL, or add a
key-ring format before zero-downtime rotation is required. Persisted document
versions are unaffected by a session-header key rotation.

Browser-local workspace files request a short-lived random AI token from
`POST /api/ai/local/session`. The endpoint and subsequent AI calls require a
loopback peer plus loopback `Host`/`Origin` values. Local sessions do not grant
access to server-side document files.

Before a browser-local DOCX is written back to its File System Access handle,
the client sends the original and editor-produced bytes to
`POST /api/docx/preserve`. `X-Base-Bytes` identifies the split point in the
request body. Rust restores row-level content controls and control properties
that OnlyOffice's serializer may flatten, then returns the repaired DOCX and
diagnostic headers. The repaired bytes, rather than the raw serializer output,
are written to the user's local file. This endpoint also requires loopback
peer, `Host`, and `Origin` checks.

The gateway validates the edit session, proxies the model, and returns one JSON
event per line:

```json
{"type":"meta","provider":"dsh","model":"deepseek-v4-flash","fallback":false}
{"type":"progress","source":"deepseek","stage":"planning","message":"正在规划章节层级和表格结构"}
{"type":"trace","source":"deepseek","message":"dsh: reasoning:"}
{"type":"block","block":{"kind":"heading","text":"执行摘要"}}
{"type":"block","block":{"kind":"paragraph","text":"..."}}
{"type":"review","source":"deepseek","status":"passed","summary":"结构、表格和内容可执行性自检通过","checks":["结构完整","表格一致","内容具体","格式可执行"]}
{"type":"done","blocks":8}
```

The browser applies heading levels, body typography, lists, and tables through
the OnlyOffice editor. The Rust gateway validates the model's self-review
event, rejects empty blocks, and requires every table row to match its header
count. Model credentials stay on the gateway. DSH stderr trace lines are
forwarded unchanged to the editor's collapsible details drawer. If the model is
unavailable, the current UI can fall back to a clearly labelled local generator
while keeping the same streaming interface.

AI-inserted Word tables set native `cantSplit` on every row and `tblHeader` on
the first row, with matching HTML page-break hints during paste. The same rule is
reapplied after native row/column edits so newly inserted rows do not regress.

The archive center can keep using its existing `ArchiveDocPreviewClient`
protocol:

```http
POST /api/sessions
X-Api-Key: ...
Content-Type: application/json

{"name":"a.docx","readUrl":"http://...","writeUrl":"http://...","user":"alice","mode":"edit"}
```

The response contains `viewerUrl`, `editorUrl` and `token`. The editor loads
the source from the same origin through `/api/sessions/{token}/content`; the
browser never receives upstream credentials.

The DMS page keeps its own UI and editor manager. For the bundled OnlyOffice
7.4 runtime, the document is handed to the editor through the local
`asc_openDocument` command after X2T conversion. This avoids the older mock
socket bootstrap while keeping the upstream DMS page code and interaction
model.

To point the archive center at this gateway, use the normal
`ArchiveDocPreviewClient` settings:

```json
{
  "DocPreview": {
    "Enabled": true,
    "BaseUrl": "http://127.0.0.1:8090",
    "ApiKey": "replace-with-DOCPREVIEW_API_KEYS-value",
    "PublicBaseUrl": "http://archive-center.internal:5000",
    "EditEnabled": true
  }
}
```

The gateway's `DOCPREVIEW_ALLOWED_HOSTS` must include the host used by
`PublicBaseUrl`; the business URL host and port are taken from that setting.

## Performance choices

- Rust/Tokio/hyper serve static assets and file streams; no Node process is in
  the runtime path.
- `x2t.wasm` is served through its precompressed `.gz` companion because the
  uncompressed runtime is roughly 55 MiB.
- Immutable Next assets and x2t files receive one-year cache headers.
- A source file is fetched once per session, hashed while streaming, and
  materialized to disk rather than retained in memory.
- Single and suffix HTTP byte ranges are supported.
- Writeback is streamed to a staged file, hashed, then streamed to the business
  write URL with `X-Base-Sha256`.

## Licensing

The DMS frontend is AGPL-3.0. See
`../DMDOffice/THIRD_PARTY_NOTICES.md`. The bundled OnlyOffice/EuroOffice
runtime keeps the notices from the npm package; `onlyoffice-web-local` itself
is MIT-licensed.

