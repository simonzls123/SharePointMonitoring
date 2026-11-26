"use client";

import { openDB, type DBSchema, type IDBPDatabase } from "idb";

type TemplateRuleAiCacheKind = "proposal" | "evaluation";

interface TemplateRuleAiCacheEntry {
  id: string;
  kind: TemplateRuleAiCacheKind;
  modelIdentity: string;
  createdAt: number;
  accessedAt: number;
  bytes: number;
  payload: unknown;
}

interface TemplateRuleAiCacheDB extends DBSchema {
  entries: {
    key: string;
    value: TemplateRuleAiCacheEntry;
    indexes: { "by-accessed": number; "by-created": number };
  };
}

const DB_NAME = "dms-template-rule-ai-cache";
const DB_VERSION = 1;
const CACHE_TTL_MS = 7 * 24 * 60 * 60 * 1_000;
const CACHE_MAX_ENTRIES = 64;
const CACHE_MAX_BYTES = 8 * 1024 * 1024;
const CACHE_MAX_ENTRY_BYTES = 2 * 1024 * 1024;

let databasePromise: Promise<IDBPDatabase<TemplateRuleAiCacheDB>> | null = null;

function getDatabase() {
  if (!databasePromise) {
    databasePromise = openDB<TemplateRuleAiCacheDB>(DB_NAME, DB_VERSION, {
      upgrade(db) {
        const entries = db.createObjectStore("entries", { keyPath: "id" });
        entries.createIndex("by-accessed", "accessedAt");
        entries.createIndex("by-created", "createdAt");
      },
    });
  }
  return databasePromise;
}

export async function createTemplateRuleAiCacheKey(input: unknown) {
  const bytes = new TextEncoder().encode(stableSerialize(input));
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return Array.from(new Uint8Array(digest))
    .map((value) => value.toString(16).padStart(2, "0"))
    .join("");
}

export async function readTemplateRuleAiCache<T>({
  key,
  kind,
  modelIdentity,
}: {
  key: string;
  kind: TemplateRuleAiCacheKind;
  modelIdentity: string;
}): Promise<T | null> {
  try {
    const db = await getDatabase();
    const entry = await db.get("entries", key);
    const now = Date.now();
    if (
      !entry ||
      entry.kind !== kind ||
      entry.modelIdentity !== modelIdentity ||
      now - entry.createdAt > CACHE_TTL_MS
    ) {
      if (entry) await db.delete("entries", key);
      return null;
    }
    await db.put("entries", { ...entry, accessedAt: now });
    return entry.payload as T;
  } catch {
    return null;
  }
}

export async function writeTemplateRuleAiCache({
  key,
  kind,
  modelIdentity,
  payload,
}: {
  key: string;
  kind: TemplateRuleAiCacheKind;
  modelIdentity: string;
  payload: unknown;
}) {
  try {
    const serialized = JSON.stringify(payload);
    const bytes = new TextEncoder().encode(serialized).byteLength;
    if (!bytes || bytes > CACHE_MAX_ENTRY_BYTES) return false;
    const db = await getDatabase();
    const now = Date.now();
    await db.put("entries", {
      id: key,
      kind,
      modelIdentity,
      createdAt: now,
      accessedAt: now,
      bytes,
      payload,
    } satisfies TemplateRuleAiCacheEntry);
    await pruneCache(db, now);
    return true;
  } catch {
    return false;
  }
}

async function pruneCache(
  db: IDBPDatabase<TemplateRuleAiCacheDB>,
  now: number,
) {
  const transaction = db.transaction("entries", "readwrite");
  const store = transaction.objectStore("entries");
  const entries = (await store.getAll()).sort(
    (left, right) => right.accessedAt - left.accessedAt,
  );
  let bytes = 0;
  let kept = 0;
  for (const entry of entries) {
    const expired = now - entry.createdAt > CACHE_TTL_MS;
    const overLimit =
      kept >= CACHE_MAX_ENTRIES ||
      bytes + entry.bytes > CACHE_MAX_BYTES;
    if (expired || overLimit) {
      await store.delete(entry.id);
      continue;
    }
    kept += 1;
    bytes += entry.bytes;
  }
  await transaction.done;
}

function stableSerialize(value: unknown): string {
  if (value === undefined) return "null";
  if (value === null || typeof value !== "object") {
    return JSON.stringify(value) || "null";
  }
  if (Array.isArray(value)) {
    return `[${value.map((item) => stableSerialize(item)).join(",")}]`;
  }
  const record = value as Record<string, unknown>;
  return `{${Object.keys(record)
    .sort()
    .map((key) => `${JSON.stringify(key)}:${stableSerialize(record[key])}`)
    .join(",")}}`;
}
