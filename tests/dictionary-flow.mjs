// End-to-end check of the learned-words page (dictionary.html): the
// three views, search, the typo queue, delete/undo, pin, and the one
// thing that matters most, that an edit made here actually changes what
// the keyboard suggests on the next page load.
//
// Run:
//   python3 -m http.server 8080          (repo root, in another shell)
//   node tests/dictionary-flow.mjs
//
// Playwright lives OUTSIDE the repo (~/pw); set PW_DIR to override.

import path from 'node:path';
import os from 'node:os';
import { readFileSync } from 'node:fs';
import { gunzipSync, gzipSync } from 'node:zlib';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const pwDir = process.env.PW_DIR ?? path.join(os.homedir(), 'pw');
const { chromium } = createRequire(path.join(pwDir, 'package.json'))('playwright');

const URL = process.env.URL ?? 'http://localhost:8080';

let failures = 0;
function check(name, ok, detail) {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : (detail ?? ''));
  if (!ok) failures++;
}

const browser = await chromium.launch();
// UTC in the page, and the seed dates below are built in UTC too. Node
// and Chromium do not always read the same timezone (this sandbox runs
// node at UTC+2 and Chromium at UTC), and the Today/Yesterday labels are
// computed from the page's local date. Without this pin the test fails
// for the hours where the two clocks name different days.
const page = await browser.newPage({ viewport: { width: 400, height: 820 }, timezoneId: 'UTC' });
const errors = [];
page.on('pageerror', (e) => errors.push(String(e)));

// A store built by hand rather than by gesture-typing: this test is
// about the page, and prediction-flow already covers the learning loop.
// "teh" is the typo, one neighbour swap away from "the". "kolodej" is a
// personal word no corpus knows.
const DAY = 86400000;
// Midday, not "now minus N hours": a day boundary must not fall
// between the stored UTC day number and the local date the page prints,
// or the Today/Yesterday labels below would depend on the wall clock.
// UTC midday, to match the timezone pinned on the page above.
const noon = new Date();
noon.setUTCHours(12, 0, 0, 0);
const today = noon.getTime();
const yesterday = today - DAY;
const day = (t) => Math.floor(t / DAY);

const store = {
  v: 2,
  day: day(today),
  uni: { ahoj: 9, kolodej: 4, teh: 2, svete: 3, jak: 5 },
  seen: {
    ahoj: day(today), kolodej: day(today), svete: day(today),
    jak: day(today), teh: day(yesterday),
  },
  bi: {
    '': { ahoj: 4 },
    ahoj: { svete: 3, jak: 2 },
    and: { teh: 2 },
  },
  tri: { 'ahoj jak': { se: 2 } },
  blocked: [],
  pinned: [],
  // Oldest first, the order learn() appends in. The page reverses it.
  log: [
    ['teh', 'and', yesterday],
    ['ahoj', '', today - 3 * 60000],
    ['jak', 'ahoj', today - 3 * 60000 + 1000],
    ['se', 'jak', today - 3 * 60000 + 2000],
  ],
};

await page.goto(URL + '/index.html');
await page.evaluate((s) => localStorage.setItem('phonekeeb.personal', JSON.stringify(s)), store);
await page.goto(URL + '/dictionary.html');

// --- 1. the header and the default view -----------------------------

check('the store loads', (await page.locator('#stats').textContent()).includes('5 words'),
  await page.locator('#stats').textContent());
check('Recent is the default view',
  await page.locator('#tabs .chip[aria-pressed="true"]').textContent() === 'Recent');
// Three words typed one after another render as one line, the fourth is
// a day older and stands alone.
check('the feed groups a run into one line', await page.locator('.run').count() === 2,
  String(await page.locator('.run').count()));
check('the feed reads like typed text',
  (await page.locator('.run').first().textContent()).includes('ahojjakse'),
  await page.locator('.run').first().textContent());
check('the feed names the days',
  (await page.locator('.day').allTextContents()).join(',') === 'Today,Yesterday',
  (await page.locator('.day').allTextContents()).join(','));
check('the typo is marked in the feed', await page.locator('.w.sus').count() === 1,
  String(await page.locator('.w.sus').count()));

// --- 2. words, sorting and the typo queue ---------------------------

await page.click('#tabs .chip:has-text("Words")');
const rows = await page.locator('.row .label').allTextContents();
check('words sort by count', rows[0] === 'ahoj' && rows[1] === 'jak', rows.join(','));
check('every word is listed', rows.length === 5, rows.join(','));
check('the typo carries its correction',
  (await page.locator('.row:has-text("teh") .tag').textContent()).includes('the'),
  await page.locator('.row:has-text("teh") .tag').textContent());

await page.click('#filters .chip:has-text("Typos")');
const sus = await page.locator('.row .label').allTextContents();
check('the typo queue holds only the typo', sus.join(',') === 'teh', sus.join(','));
check('a personal word is not called a typo', !sus.includes('kolodej'));
await page.click('#filters .chip:has-text("All")');

// --- 3. search across the views -------------------------------------

await page.fill('#search', 'aho');
check('search filters the word list',
  (await page.locator('.row .label').allTextContents()).join(',') === 'ahoj',
  (await page.locator('.row .label').allTextContents()).join(','));
await page.fill('#search', 'zzz');
check('a search with no hits offers to add the word',
  await page.locator('.actions button:has-text("Add")').count() === 1);
await page.fill('#search', '');

// --- 4. one word expanded -------------------------------------------

await page.click('.row:has-text("ahoj") .rowhead');
const detail = await page.locator('.detail').first().textContent();
check('the detail shows the count', detail.includes('9 times'), detail);
check('the detail shows when it was last seen', detail.includes('Today'), detail);
check('the detail lists what follows the word',
  (await page.locator('.pairlist button').allTextContents()).some((t) => t.startsWith('svete')),
  (await page.locator('.pairlist button').allTextContents()).join(','));

// --- 5. delete, and undo --------------------------------------------

await page.click('.detail .actions button:has-text("Delete")');
check('the deleted word is gone',
  !(await page.locator('.row .label').allTextContents()).includes('ahoj'),
  (await page.locator('.row .label').allTextContents()).join(','));
check('a delete blocks the word, so it cannot be re-learned',
  (await page.locator('#stats').textContent()).includes('1 blocked'),
  await page.locator('#stats').textContent());
check('the undo toast appears', await page.locator('#toast:visible').count() === 1);
await page.click('#toastUndo');
check('undo restores the word',
  (await page.locator('.row .label').allTextContents()).includes('ahoj'),
  (await page.locator('.row .label').allTextContents()).join(','));
check('undo restores the block list too',
  !(await page.locator('#stats').textContent()).includes('blocked'),
  await page.locator('#stats').textContent());

// --- 6. phrases ------------------------------------------------------

await page.click('#tabs .chip:has-text("Phrases")');
const pairs = await page.locator('.row .label').allTextContents();
check('two-word phrases are listed', pairs.some((t) => t.includes('ahoj svete')), pairs.join(','));
check('the start token gets a readable name',
  pairs.some((t) => t.includes('start')), pairs.join(','));
await page.click('#filters .chip:has-text("3 words")');
const triples = await page.locator('.row .label').allTextContents();
check('three-word phrases are listed', triples.join(',') === 'ahoj jak se', triples.join(','));
await page.click('.row .rowhead');
await page.click('.detail .actions button:has-text("Delete phrase")');
check('a phrase deletes on its own',
  (await page.locator('#stats').textContent()).includes('0 triples'),
  await page.locator('#stats').textContent());

// --- 7. the edit reaches the keyboard --------------------------------
// The point of the whole page. Block a word here, then load the
// keyboard and confirm the suggestion strip has stopped offering it.

await page.click('#tabs .chip:has-text("Words")');
await page.fill('#search', 'kolodej');
await page.click('.row:has-text("kolodej") .rowhead');
await page.click('.detail .actions button:has-text("Delete")');
await page.waitForTimeout(400); // the write-behind debounce

await page.goto(URL + '/index.html');
const after = await page.evaluate(() => {
  const strip = [...document.querySelectorAll('#suggestions button')].map((b) => b.textContent);
  return { strip, stored: JSON.parse(localStorage.getItem('phonekeeb.personal')) };
});
check('the keyboard reloads the edited store', after.stored.blocked.includes('kolodej'),
  JSON.stringify(after.stored.blocked));
check('the keyboard still starts with suggestions', after.strip.length > 0, after.strip.join(','));

// The regression this guards: index.html holds its own model in memory
// and writes it back on hide. If it did not re-read the store, that
// write would silently undo every edit made on the dictionary page.
const survives = await page.evaluate(() => {
  window.dispatchEvent(new Event('pagehide'));
  return JSON.parse(localStorage.getItem('phonekeeb.personal'));
});
check('the keyboard does not clobber the edit when it saves',
  survives.blocked.includes('kolodej') && !('kolodej' in survives.uni),
  JSON.stringify(survives.blocked));

// --- 8. Bug 1, Bug 4, Bug 9: ext-aware typos, forget, cased pins, validation & merge ---

const store2 = {
  v: 2,
  day: day(today),
  uni: { dalším: 2, pracovala: 1, playlist: 2, teh: 2, thsi: 1 },
  seen: {
    dalším: day(today), pracovala: day(today), playlist: day(today),
    teh: day(today), thsi: day(today),
  },
  bi: {},
  tri: {},
  blocked: [],
  pinned: [],
  log: [],
};
await page.evaluate((s) => localStorage.setItem('phonekeeb.personal', JSON.stringify(s)), store2);
await page.goto(URL + '/dictionary.html');
await page.click('#tabs .chip:has-text("Words")');
await page.click('#filters .chip:has-text("Typos")');
const sus2 = await page.locator('.row .label').allTextContents();
check('valid EN/CS extension words are never flagged as typos',
  sus2.slice().sort().join(',') === 'teh,thsi', sus2.join(','));

await page.click('.actions.bulk button:has-text("Delete all 2")');
const statsAfterBulk = await page.locator('#stats').textContent();
check('bulk typo cleanup forgets words without blocking them',
  statsAfterBulk.includes('3 words') && !statsAfterBulk.includes('blocked'),
  statsAfterBulk);

await page.click('#filters .chip:has-text("All")');
await page.fill('#search', 'iPhone');
await page.click('.actions button:has-text("Add \\"iPhone\\"")');
await page.fill('#search', '');
const wordsAfterPin = await page.locator('.row .label').allTextContents();
check('adding a cased word preserves its exact uppercase',
  wordsAfterPin.includes('iPhone') && !wordsAfterPin.includes('iphone'),
  wordsAfterPin.join(','));

await page.click('#dataToggle');
await page.click('#dataPanel details summary');
await page.fill('#raw', '{"v":2,"bi":{"bad space":{"ok":1}}}');
await page.click('#rawApply');
check('raw store apply rejects space-injected bigram keys',
  (await page.locator('#rawMsg').textContent()).startsWith('Invalid store:'),
  await page.locator('#rawMsg').textContent());

await page.fill('#raw', JSON.stringify({ v: 2, uni: { playlist: 3, noveslovo: 2 } }));
await page.click('#rawMerge');
check('raw store merge succeeds',
  (await page.locator('#rawMsg').textContent()) === 'Merged.',
  await page.locator('#rawMsg').textContent());
await page.waitForTimeout(400);
const mergedStore = await page.evaluate(() => JSON.parse(localStorage.getItem('phonekeeb.personal')));
check('merge sums counts and preserves existing pinned words',
  mergedStore.uni.playlist === 5
    && mergedStore.uni.noveslovo === 2
    && mergedStore.uni['dalším'] === 2
    && mergedStore.pinned.includes('iPhone'),
  JSON.stringify(mergedStore));

// --- 9. IndexedDB personal StripedLM .bin import, validation, load & reset ---

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const enShippedGz = readFileSync(path.join(rootDir, 'engine', 'data', 'lm-en.bin'));
const csShippedGz = readFileSync(path.join(rootDir, 'engine', 'data', 'lm-cs.bin'));
const { WORDS: WORDS_EN } = await import('../engine/data/words-en.js');
const { WORDS_EXT: WORDS_EXT_EN } = await import('../engine/data/words-ext-en.js');

function f32ToF16Bits(val) {
  const buf = new ArrayBuffer(4);
  const f32 = new Float32Array(buf);
  const u32 = new Uint32Array(buf);
  f32[0] = val;
  const x = u32[0];
  const sign = (x >>> 16) & 0x8000;
  let exp = ((x >>> 23) & 0xff) - 127 + 15;
  const mant = (x >>> 13) & 0x03ff;
  if (exp <= 0) return sign;
  if (exp >= 31) return sign | 0x7c00;
  return sign | (exp << 10) | mant;
}

// Build a synthetic personalized lm-en.personal.bin by boosting core word
// "umbrella" (+14.0 headBias) inside a real MLM1 binary with intact vocabFnv.
function makeBoostedEnPersonalBin(targetWord, boostBias = 14.0) {
  const raw = Buffer.from(gunzipSync(enShippedGz));
  const seen = new Set();
  const vocab = [];
  for (const list of [WORDS_EN, WORDS_EXT_EN]) {
    for (let i = 0; i < list.length && vocab.length < 20479; i++) {
      const w = list[i][0].toLowerCase();
      if (!seen.has(w)) { seen.add(w); vocab.push(w); }
    }
  }
  const rank = vocab.indexOf(targetWord);
  if (rank < 0) throw new Error(`Target word "${targetWord}" not found in EN neural vocab`);
  const id = rank + 1; // id 0 is <unk>, 1..nWords are rank+1
  const biasOffset = 64 + id * 2;
  raw.writeUInt16LE(f32ToF16Bits(boostBias), biasOffset);
  return gzipSync(raw);
}

check('initial neural LM status on dictionary.html is stock',
  (await page.locator('#lmStatus').textContent()) === 'EN stock · CS stock'
    && !(await page.locator('#stats').textContent()).includes('lm:personal')
    && (await page.locator('#importLmEn').getAttribute('accept')) === null
    && (await page.locator('#importLmCs').getAttribute('accept')) === null,
  await page.locator('#lmStatus').textContent());

// 9a. Invalid magic bytes rejected cleanly.
await page.locator('#importLmEn').setInputFiles({
  name: 'corrupt.bin',
  mimeType: 'application/octet-stream',
  buffer: Buffer.from('NOT_AN_MLM1_MODEL_HEADER_1234567890'),
});
await page.waitForTimeout(150);
check('corrupt .bin is rejected with Invalid EN neural LM toast',
  (await page.locator('#toastMsg').textContent()).startsWith('Invalid EN neural LM:')
    && (await page.locator('#lmStatus').textContent()) === 'EN stock · CS stock',
  await page.locator('#toastMsg').textContent());

// 9b. Wrong-language MLM1 binary (CS uploaded to EN slot) fails vocabChecksum verification.
await page.locator('#importLmEn').setInputFiles({
  name: 'lm-cs.bin',
  mimeType: 'application/octet-stream',
  buffer: csShippedGz,
});
await page.waitForTimeout(300);
check('mismatched vocabulary checksum (CS .bin in EN slot) is rejected before saving',
  (await page.locator('#toastMsg').textContent()).includes('Vocabulary checksum mismatch for EN')
    && (await page.locator('#lmStatus').textContent()) === 'EN stock · CS stock',
  await page.locator('#toastMsg').textContent());

// 9c. Valid lm-en.personal.bin and lm-cs.personal.bin save to IndexedDB and show lm:personal.
const boostedEnGz = makeBoostedEnPersonalBin('umbrella', 14.0);
await page.locator('#importLmEn').setInputFiles({
  name: 'lm-en.personal.bin',
  mimeType: 'application/octet-stream',
  buffer: boostedEnGz,
});
await page.waitForFunction(() => document.querySelector('#lmStatus')?.textContent.includes('EN personal'));
check('single-language EN import updates stats to lm:personal(en)',
  (await page.locator('#stats').textContent()).includes('lm:personal(en)'),
  await page.locator('#stats').textContent());

await page.locator('#importLmCs').setInputFiles({
  name: 'lm-cs.personal.bin',
  mimeType: 'application/octet-stream',
  buffer: csShippedGz,
});
await page.waitForFunction(() => document.querySelector('#lmStatus')?.textContent.includes('CS personal'));
check('importing both EN and CS .bin shows lm:personal in stats and MiB sizes in panel',
  (await page.locator('#stats').textContent()).includes('lm:personal')
    && !(await page.locator('#stats').textContent()).includes('lm:personal(')
    && (await page.locator('#lmStatus').textContent()).includes('EN personal')
    && (await page.locator('#lmStatus').textContent()).includes('CS personal'),
  `${await page.locator('#stats').textContent()} | ${await page.locator('#lmStatus').textContent()}`);

// 9d. index.html loads saved personal .bin blobs from IndexedDB and surfaces boosted "umbrella".
await page.goto(URL + '/index.html');
await page.waitForFunction(() => document.body.dataset.neuralLm === '1' && document.body.dataset.extWords === '1');
const personalKbState = await page.evaluate(() => ({
  source: document.body.dataset.neuralLmSource,
  chipsBefore: [...document.querySelectorAll('#suggestions button')].map((b) => b.textContent),
}));
check('index.html attaches IndexedDB personal .bin models (neuralLmSource=personal)',
  personalKbState.source === 'personal',
  JSON.stringify(personalKbState));

// Tap rank-1 chip to enter a non-empty English context so MiniLM runs active forward pass.
await page.click('#suggestions button >> nth=0');
const chipsWithPersonalLm = await page.evaluate(() =>
  [...document.querySelectorAll('#suggestions button')].map((b) => b.textContent));
check('personal EN .bin headBias boost changes live keyboard suggestions ("umbrella" surfaces)',
  chipsWithPersonalLm.includes('umbrella'),
  JSON.stringify(chipsWithPersonalLm));

// 9d-bis. A stale personal EN .bin in IndexedDB whose vocabFnv no longer matches
// static vocabulary falls back to stock EN without killing valid personal CS.
const staleFnvEnRaw = Buffer.from(gunzipSync(boostedEnGz));
staleFnvEnRaw.writeUInt32LE((staleFnvEnRaw.readUInt32LE(28) ^ 0xdeadbeef) >>> 0, 28);
const staleFnvEnGz = [...gzipSync(staleFnvEnRaw)];
await page.evaluate(async (badBytes) => {
  await new Promise((resolve, reject) => {
    const req = indexedDB.open('phonekeeb.personalLm', 1);
    req.onsuccess = () => {
      const db = req.result;
      const tx = db.transaction('models', 'readwrite');
      tx.objectStore('models').put({
        lang: 'en',
        bytes: new Uint8Array(badBytes),
        byteLength: badBytes.length,
        nWords: 20479,
        vocabFnv: 0,
        updatedAt: Date.now(),
      });
      tx.oncomplete = () => { db.close(); resolve(); };
      tx.onerror = () => { db.close(); reject(tx.error); };
    };
    req.onerror = () => reject(req.error);
  });
}, staleFnvEnGz);

await page.goto(URL + '/index.html');
await page.waitForFunction(() => document.body.dataset.neuralLm === '1' && document.body.dataset.extWords === '1');
await page.click('#suggestions button >> nth=0');
const fallbackKbState = await page.evaluate(() => ({
  neuralLm: document.body.dataset.neuralLm,
  source: document.body.dataset.neuralLmSource,
  chips: [...document.querySelectorAll('#suggestions button')].map((b) => b.textContent),
}));
check('stale vocabFnv on personal EN .bin falls back to stock EN while keeping personal CS active',
  fallbackKbState.neuralLm === '1'
    && fallbackKbState.source === 'personal-cs'
    && !fallbackKbState.chips.includes('umbrella'),
  JSON.stringify(fallbackKbState));

// 9e. Reset neural .bin on dictionary.html clears IndexedDB and restores stock models on index.html.
await page.goto(URL + '/dictionary.html');
await page.click('#dataToggle');
await page.click('#resetLm');
await page.waitForFunction(() => document.querySelector('#lmStatus')?.textContent === 'EN stock · CS stock');
check('Reset neural .bin clears lm:personal status on dictionary.html',
  !(await page.locator('#stats').textContent()).includes('lm:personal'),
  await page.locator('#stats').textContent());

await page.goto(URL + '/index.html');
await page.waitForFunction(() => document.body.dataset.neuralLm === '1' && document.body.dataset.extWords === '1');
await page.click('#suggestions button >> nth=0');
const stockKbState = await page.evaluate(() => ({
  source: document.body.dataset.neuralLmSource,
  chips: [...document.querySelectorAll('#suggestions button')].map((b) => b.textContent),
}));
check('after reset, index.html falls back to stock lm-{en,cs}.bin without boosted personal word',
  stockKbState.source === 'stock' && !stockKbState.chips.includes('umbrella'),
  JSON.stringify(stockKbState));

check('no page errors anywhere', errors.length === 0, errors.join('; '));

console.log(failures ? `\n${failures} FAILED` : '\nall passed');
await browser.close();
process.exit(failures ? 1 : 0);
