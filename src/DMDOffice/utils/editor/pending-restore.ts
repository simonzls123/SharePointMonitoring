import { openDB, type DBSchema, type IDBPDatabase } from "idb";

const DB_NAME = "dms-office-pending-restore";
const STORE_NAME = "restores";
const MAX_AGE_MS = 5 * 60 * 1000;

interface PendingRestoreDB extends DBSchema {
  restores: {
    key: string;
    value: {
      bytes: ArrayBuffer;
      fileType: string;
      fileName: string;
      createdAt: number;
    };
  };
}

export interface PendingRestore {
  bytes: Uint8Array;
  fileType: string;
  fileName: string;
}

let databasePromise: Promise<IDBPDatabase<PendingRestoreDB>> | null = null;

function database() {
  databasePromise ||= openDB<PendingRestoreDB>(DB_NAME, 1, {
    upgrade(db) {
      db.createObjectStore(STORE_NAME);
    },
  });
  return databasePromise;
}

export async function stagePendingRestore(
  bytes: Uint8Array,
  fileType: string,
  fileName: string,
) {
  const db = await database();
  await db.put(
    STORE_NAME,
    {
      bytes: bytes.slice().buffer as ArrayBuffer,
      fileType,
      fileName,
      createdAt: Date.now(),
    },
    window.location.href,
  );
}

export async function takePendingRestore(): Promise<PendingRestore | null> {
  if (typeof window === "undefined") return null;
  const db = await database();
  const key = window.location.href;
  const record = await db.get(STORE_NAME, key);
  if (!record) return null;
  await db.delete(STORE_NAME, key);
  if (Date.now() - record.createdAt > MAX_AGE_MS) return null;
  return {
    bytes: new Uint8Array(record.bytes),
    fileType: record.fileType,
    fileName: record.fileName,
  };
}
