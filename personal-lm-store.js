// Local IndexedDB storage for user-imported personal StripedLM binaries
// (lm-en.personal.bin and lm-cs.personal.bin).
//
// Lives outside engine/ on purpose: engine/ stays 100% free of DOM,
// localStorage, and IndexedDB so tests/engine-boundary-unit.mjs and the
// Swift port remain pure.

const DB_NAME = 'phonekeeb.personalLm';
const DB_VERSION = 1;
const STORE_NAME = 'models';
const STAMP_KEY = 'phonekeeb.personalLmStamp';
export const MAX_LM_IMPORT_BYTES = 25 * 1024 * 1024;

function touchStamp() {
  try {
    localStorage.setItem(STAMP_KEY, String(Date.now()));
  } catch {}
}

export function readPersonalLmStamp() {
  try {
    return localStorage.getItem(STAMP_KEY) ?? '';
  } catch {
    return '';
  }
}

function openDb() {
  if (typeof indexedDB === 'undefined') {
    return Promise.reject(new Error('IndexedDB is unavailable in this browser'));
  }
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, DB_VERSION);
    req.onupgradeneeded = () => {
      const db = req.result;
      if (!db.objectStoreNames.contains(STORE_NAME)) {
        db.createObjectStore(STORE_NAME, { keyPath: 'lang' });
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error ?? new Error('Failed to open IndexedDB'));
  });
}

function toUint8Array(value) {
  if (value instanceof Uint8Array) return value;
  if (value instanceof ArrayBuffer) return new Uint8Array(value);
  if (ArrayBuffer.isView(value)) {
    return new Uint8Array(value.buffer, value.byteOffset, value.byteLength);
  }
  return null;
}

// Reconstruct the exact 0-based rank vocabulary order Predictor builds from
// WORDS (core) followed by WORDS_EXT (extension) so dictionary.html can verify
// vocabFnv checksums before saving a binary to IndexedDB.
export function buildLangVocab(coreWords, extWords, limit) {
  const out = [];
  const seen = new Set();
  for (const list of [coreWords, extWords]) {
    if (!list) continue;
    for (let i = 0; i < list.length && out.length < limit; i++) {
      const w = String(list[i][0]).toLowerCase();
      if (!seen.has(w)) {
        seen.add(w);
        out.push(w);
      }
    }
  }
  return out;
}

export async function getPersonalLmRecord(lang) {
  let db;
  try {
    db = await openDb();
    const raw = await new Promise((resolve, reject) => {
      const tx = db.transaction(STORE_NAME, 'readonly');
      const req = tx.objectStore(STORE_NAME).get(lang);
      req.onsuccess = () => resolve(req.result ?? null);
      req.onerror = () => reject(req.error);
    });
    if (!raw) return null;
    const bytes = raw.bytes instanceof Blob
      ? new Uint8Array(await raw.bytes.arrayBuffer())
      : toUint8Array(raw.bytes);
    if (!bytes || !bytes.byteLength) return null;
    return {
      lang: raw.lang,
      bytes,
      byteLength: raw.byteLength ?? bytes.byteLength,
      nWords: raw.nWords ?? 0,
      vocabFnv: raw.vocabFnv ?? 0,
      updatedAt: raw.updatedAt ?? 0,
    };
  } catch {
    return null;
  } finally {
    db?.close();
  }
}

export async function listPersonalLmMeta() {
  const [en, cs] = await Promise.all([
    getPersonalLmRecord('en'),
    getPersonalLmRecord('cs'),
  ]);
  const strip = (rec) => (rec
    ? {
      lang: rec.lang,
      byteLength: rec.byteLength,
      nWords: rec.nWords,
      vocabFnv: rec.vocabFnv,
      updatedAt: rec.updatedAt,
    }
    : null);
  return { en: strip(en), cs: strip(cs) };
}

// Parse and verify an uploaded MLM1 binary (raw or gzipped) against the
// target language's exact vocabulary checksum before persisting to IndexedDB.
export async function validateAndSavePersonalLm(
  lang,
  inputBytes,
  { coreWords, extWords, loadMiniLM, vocabChecksum },
) {
  if (lang !== 'en' && lang !== 'cs') {
    throw new Error(`Unsupported language "${lang}"`);
  }
  const bytes = toUint8Array(inputBytes);
  if (!bytes || bytes.byteLength === 0) {
    throw new Error('Model file is empty');
  }
  if (bytes.byteLength > MAX_LM_IMPORT_BYTES) {
    throw new Error(`Model exceeds ${MAX_LM_IMPORT_BYTES / (1024 * 1024)} MB limit`);
  }

  const lm = await loadMiniLM(bytes, { lang });
  const vocab = buildLangVocab(coreWords, extWords, lm.nWords);
  if (vocab.length < lm.nWords) {
    throw new Error(`Model expects ${lm.nWords} ${lang.toUpperCase()} words, dictionary holds ${vocab.length}`);
  }
  if (!lm.vocabFnv) {
    throw new Error('Model header is missing a vocabulary checksum');
  }
  const expectedFnv = vocabChecksum(vocab, lm.nWords);
  if (lm.vocabFnv !== expectedFnv) {
    throw new Error(
      `Vocabulary checksum mismatch for ${lang.toUpperCase()} (expected ${expectedFnv}, got ${lm.vocabFnv})`,
    );
  }
  lm.bindVocabulary(vocab);

  const record = {
    lang,
    bytes: new Uint8Array(bytes),
    byteLength: bytes.byteLength,
    nWords: lm.nWords,
    vocabFnv: lm.vocabFnv,
    updatedAt: Date.now(),
  };

  let db;
  try {
    db = await openDb();
    await new Promise((resolve, reject) => {
      const tx = db.transaction(STORE_NAME, 'readwrite');
      tx.objectStore(STORE_NAME).put(record);
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error ?? new Error('IndexedDB write failed'));
      tx.onabort = () => reject(tx.error ?? new Error('IndexedDB transaction aborted'));
    });
  } finally {
    db?.close();
  }

  touchStamp();
  return {
    lang,
    byteLength: record.byteLength,
    nWords: record.nWords,
    vocabFnv: record.vocabFnv,
    updatedAt: record.updatedAt,
  };
}

export async function deletePersonalLm(lang) {
  let db;
  try {
    db = await openDb();
    await new Promise((resolve, reject) => {
      const tx = db.transaction(STORE_NAME, 'readwrite');
      tx.objectStore(STORE_NAME).delete(lang);
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error ?? new Error('IndexedDB delete failed'));
    });
  } finally {
    db?.close();
  }
  touchStamp();
}

export async function clearPersonalLms() {
  let db;
  try {
    db = await openDb();
    await new Promise((resolve, reject) => {
      const tx = db.transaction(STORE_NAME, 'readwrite');
      tx.objectStore(STORE_NAME).clear();
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error ?? new Error('IndexedDB clear failed'));
    });
  } finally {
    db?.close();
  }
  touchStamp();
}
