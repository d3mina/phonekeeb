// End-to-end check of the QWERTY playground (qwerty.html):
//   1. Stock model boot (core + ext + trigrams + stock MiniLM), zero wheel UI.
//   2. Fixed 100dvh layout, settings drawer closed by default, non-jumping chip grid,
//      configurable suggestion counts (6, 9, 10, 12) + Alt+0.
//   3. Czech diacritic restoration + Tab acceptance + Alt+1..9 acceptance + click.
//   4. Optional confidence scores toggle (predictWithScores) persisted in localStorage.
//   5. PersonalModel loading from phonekeeb.personal + LearnTracker settle/cancel.
//   6. Personal IndexedDB lm-{en,cs}.personal.bin loading, status badge, and
//      per-language stock fallback on stale vocabFnv.
//   7. Phone viewport (390x844) layout with zero horizontal overflow.
//
// Run:
//   python3 -m http.server 8080          (repo root, in another shell)
//   node tests/qwerty-flow.mjs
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

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const enShippedGz = readFileSync(path.join(rootDir, 'engine', 'data', 'lm-en.bin'));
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
  const id = rank + 1;
  raw.writeUInt16LE(f32ToF16Bits(boostBias), 64 + id * 2);
  return gzipSync(raw);
}

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1024, height: 760 } });
const errors = [];
page.on('pageerror', (e) => errors.push(String(e)));

// --- 1. Stock load, zero wheel UI, fixed viewport, closed settings -----

await page.goto(`${URL}/qwerty.html`);
await page.waitForFunction(() =>
  document.body.dataset.extWords === '1'
  && document.body.dataset.trigrams === '1'
  && document.body.dataset.neuralLm === '1', null, { timeout: 20000 });

check('page has no 8pen wheel canvas', (await page.locator('#stage').count()) === 0);
check('page links to dictionary.html',
  (await page.locator('a[href="dictionary.html"]').count()) >= 1);
check('initial stock status indicators render',
  (await page.locator('#personalBadge').textContent()) === 'Personal: empty'
  && (await page.locator('#lmBadge').textContent()) === 'LM: stock'
  && (await page.evaluate(() => document.body.dataset.neuralLmSource)) === 'stock'
  && (await page.locator('#vocabBadge').textContent()).includes('475k'),
  `${await page.locator('#personalBadge').textContent()} | ${await page.locator('#lmBadge').textContent()} | ${await page.locator('#vocabBadge').textContent()}`);

check('settings drawer starts collapsed by default',
  await page.locator('#settingsPanel').isHidden());

// Custom readable info popover opens on click/hover, stays inside viewport, closes on Escape.
await page.click('#lmBadge');
const popCheck = await page.evaluate(() => {
  const el = document.getElementById('infoPopover');
  const r = el.getBoundingClientRect();
  return {
    visible: !el.hidden,
    title: document.getElementById('infoPopoverTitle').textContent,
    body: document.getElementById('infoPopoverBody').textContent,
    detail: document.getElementById('infoPopoverDetail').textContent,
    inBounds: r.left >= 0 && r.right <= window.innerWidth && r.top >= 0 && r.bottom <= window.innerHeight,
  };
});
check('status badge opens readable info popover within viewport bounds',
  popCheck.visible
  && popCheck.title.includes('Neural language model')
  && popCheck.detail.includes('stock')
  && popCheck.inBounds,
  JSON.stringify(popCheck));
await page.keyboard.press('Escape');
check('Escape closes info popover', await page.locator('#infoPopover').isHidden());

// Verify fixed 100dvh layout: topbar at top, composer anchored at bottom, no page scroll.
const layoutCheck = await page.evaluate(() => {
  const topbar = document.querySelector('.topbar').getBoundingClientRect();
  const composer = document.querySelector('.composer').getBoundingClientRect();
  const sugg = document.getElementById('suggestions').getBoundingClientRect();
  const editor = document.getElementById('editor').getBoundingClientRect();
  return {
    topbarTop: topbar.top,
    suggTop: sugg.top,
    suggBottom: sugg.bottom,
    suggH: sugg.height,
    editorTop: editor.top,
    editorH: editor.height,
    composerBottom: composer.bottom,
    viewportH: window.innerHeight,
    scrollH: document.documentElement.scrollHeight,
  };
});
check('layout keeps topbar at top, composer at bottom, and zero vertical page overflow',
  layoutCheck.topbarTop >= 0
  && layoutCheck.suggBottom <= layoutCheck.editorTop + 1
  && layoutCheck.editorH <= 115
  && layoutCheck.composerBottom <= layoutCheck.viewportH
  && layoutCheck.composerBottom >= layoutCheck.viewportH - 24
  && layoutCheck.scrollH <= layoutCheck.viewportH + 1,
  JSON.stringify(layoutCheck));

// Open settings drawer and verify persistence.
await page.click('#settingsToggle');
check('Settings button opens settings drawer and persists state',
  await page.locator('#settingsPanel').isVisible()
  && (await page.evaluate(() => localStorage.getItem('phonekeeb.qwerty.controlsOpen'))) === '1');

// Default 9 chips, locked grid height even on 1-candidate rare prefix.
check('default suggestion limit renders 9 chips',
  (await page.locator('#suggestions button.chip').count()) === 9,
  String(await page.locator('#suggestions button.chip').count()));

await page.locator('#editor').click();
await page.keyboard.type('xyzqqq');
const rareSuggH = await page.evaluate(() => document.getElementById('suggestions').getBoundingClientRect().height);
check('suggestion grid height stays locked without jumping when candidate count drops',
  Math.abs(rareSuggH - layoutCheck.suggH) < 1,
  `full=${layoutCheck.suggH}, rare=${rareSuggH}`);
await page.click('#clearText');

// Configurable suggestion counts (10 + Alt+0, 12, 6, back to 9).
await page.click('#chipLimit button[data-limit="10"]');
const tenChips = await page.locator('#suggestions button.chip').evaluateAll((els) =>
  els.map((el) => ({ word: el.dataset.word, key: el.querySelector('.key')?.textContent ?? '' })));
check('selecting 10 suggestions renders 10 chips with key "0" on chip 10 and persists',
  tenChips.length === 10
  && tenChips[9]?.key === '0'
  && (await page.evaluate(() => localStorage.getItem('phonekeeb.qwerty.limit'))) === '10',
  JSON.stringify(tenChips));

await page.locator('#editor').click();
await page.keyboard.press('Alt+0');
const afterAlt0 = await page.evaluate(() => document.getElementById('editor').value);
check('Alt+0 accepts chip 10',
  afterAlt0 === `${tenChips[9].word} `,
  `got "${afterAlt0}", expected "${tenChips[9].word} "`);

await page.click('#chipLimit button[data-limit="12"]');
const twelveCount = await page.locator('#suggestions button.chip').count();
const key11 = await page.locator('#suggestions button.chip >> nth=10').locator('.key').count();
check('selecting 12 suggestions renders 12 chips without fake shortcut keycaps on 11..12',
  twelveCount === 12 && key11 === 0,
  `count=${twelveCount}, key11=${key11}`);

await page.click('#chipLimit button[data-limit="9"]');
await page.click('#clearText');

// --- 2. Diacritic restoration + Tab & Alt+2 acceptance + score toggle --

await page.locator('#editor').click();
await page.keyboard.type('dobry');
const chipsDobry = await page.locator('#suggestions button.chip').evaluateAll((els) =>
  els.map((el) => ({
    word: el.dataset.word,
    prob: el.querySelector('.prob')?.textContent ?? '',
  })));
check('typing "dobry" restores Czech diacritics on top chip with confidence score',
  chipsDobry[0]?.word === 'dobrý' && /%$/.test(chipsDobry[0]?.prob ?? ''),
  JSON.stringify(chipsDobry));

await page.keyboard.press('Tab');
const afterTab = await page.evaluate(() => ({
  value: document.getElementById('editor').value,
  focused: document.activeElement?.id,
}));
check('Tab accepts top chip with trailing space and keeps textarea focused',
  afterTab.value === 'dobrý ' && afterTab.focused === 'editor',
  JSON.stringify(afterTab));

const nextChips = await page.locator('#suggestions button.chip').evaluateAll((els) =>
  els.map((el) => el.dataset.word));
check('next-word suggestions update after Tab', nextChips.length >= 2, JSON.stringify(nextChips));

await page.keyboard.press('Alt+2');
const afterAlt2 = await page.evaluate(() => document.getElementById('editor').value);
check('Alt+2 accepts second suggestion chip',
  afterAlt2 === `dobrý ${nextChips[1]} `,
  `got "${afterAlt2}", expected "dobrý ${nextChips[1]} "`);

// Toggle Scores off and back on.
await page.uncheck('#showScores');
check('unchecking Scores hides confidence labels and persists preference',
  (await page.locator('#suggestions .prob').count()) === 0
  && (await page.evaluate(() => localStorage.getItem('phonekeeb.qwerty.scores'))) === '0');
await page.check('#showScores');
check('re-checking Scores restores confidence labels',
  (await page.locator('#suggestions .prob').count()) > 0);

await page.click('#clearText');
await page.keyboard.type('jak se mas');
const chipsMas = await page.locator('#suggestions button.chip').evaluateAll((els) =>
  els.map((el) => el.dataset.word));
const langMetaText = await page.locator('#langMeta').textContent();
check('Czech context restores "mas" -> "máš" and shifts language posterior to CS',
  chipsMas[0] === 'máš' && /CS (?:[789]\d|100)%/.test(langMetaText),
  `${JSON.stringify(chipsMas)} | ${langMetaText}`);

// --- 3. LearnTracker: settle real words, drop backspaced slips ---------

await page.click('#clearText');
await page.evaluate(() => {
  window.dispatchEvent(new Event('pagehide'));
  localStorage.removeItem('phonekeeb.personal');
});
await page.reload();
await page.waitForFunction(() => document.body.dataset.extWords === '1');
await page.locator('#editor').click();
await page.keyboard.type('zyxwv ');
for (let i = 0; i < 6; i++) await page.keyboard.press('Backspace');
await page.keyboard.type('fooqux barqux ');
await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
const learnedStore = await page.evaluate(() => JSON.parse(localStorage.getItem('phonekeeb.personal') ?? 'null'));
check('LearnTracker settles typed words on pagehide and drops backspaced slips',
  learnedStore?.uni?.fooqux >= 1 && learnedStore?.uni?.barqux >= 1 && !learnedStore?.uni?.zyxwv,
  JSON.stringify(learnedStore?.uni));

// --- 4. PersonalModel from localStorage + Personal .bin from IndexedDB -

const personalStore = {
  v: 2,
  day: Math.floor(Date.now() / 86400000),
  uni: { kolodej: 8, bramborak: 5 },
  seen: { kolodej: Math.floor(Date.now() / 86400000), bramborak: Math.floor(Date.now() / 86400000) },
  bi: {},
  tri: {},
  blocked: [],
  pinned: [],
  log: [],
};
await page.evaluate((s) => localStorage.setItem('phonekeeb.personal', JSON.stringify(s)), personalStore);

const boostedEnGz = makeBoostedEnPersonalBin('umbrella', 14.0);
await page.goto(`${URL}/dictionary.html`);
await page.click('#dataToggle');
await page.locator('#importLmEn').setInputFiles({
  name: 'lm-en.personal.bin',
  mimeType: 'application/octet-stream',
  buffer: boostedEnGz,
});
await page.waitForFunction(() => document.querySelector('#lmStatus')?.textContent.includes('EN personal'));

await page.goto(`${URL}/qwerty.html`);
await page.waitForFunction(() =>
  document.body.dataset.extWords === '1'
  && document.body.dataset.neuralLm === '1', null, { timeout: 20000 });

const personalBadges = {
  dictText: await page.locator('#personalBadge').textContent(),
  dictState: await page.locator('#personalBadge').getAttribute('data-state'),
  lmText: await page.locator('#lmBadge').textContent(),
  lmState: await page.locator('#lmBadge').getAttribute('data-state'),
  lmSource: await page.evaluate(() => document.body.dataset.neuralLmSource),
};
check('qwerty.html automatically loads personal dictionary and EN IndexedDB .bin',
  personalBadges.dictText === 'Personal: 2'
  && personalBadges.dictState === 'personal'
  && personalBadges.lmText === 'LM: EN personal'
  && personalBadges.lmState === 'personal'
  && personalBadges.lmSource === 'personal-en',
  JSON.stringify(personalBadges));

await page.locator('#editor').click();
await page.keyboard.type('kolo');
const koloChips = await page.locator('#suggestions button.chip').evaluateAll((els) =>
  els.map((el) => el.dataset.word));
check('imported personal word "kolodej" surfaces in suggestions',
  koloChips.includes('kolodej'),
  JSON.stringify(koloChips));

await page.click('#clearText');
await page.keyboard.type('hello ');
const umbrellaChips = await page.locator('#suggestions button.chip').evaluateAll((els) =>
  els.map((el) => el.dataset.word));
check('personal EN .bin headBias boost surfaces "umbrella" in qwerty.html',
  umbrellaChips.includes('umbrella'),
  JSON.stringify(umbrellaChips));

await page.locator('#suggestions button.chip', { hasText: 'umbrella' }).click();
const afterClick = await page.evaluate(() => ({
  value: document.getElementById('editor').value,
  focused: document.activeElement?.id,
}));
check('clicking a suggestion chip inserts it and keeps textarea focused',
  afterClick.value === 'hello umbrella ' && afterClick.focused === 'editor',
  JSON.stringify(afterClick));

const staleFnvRaw = Buffer.from(gunzipSync(boostedEnGz));
staleFnvRaw.writeUInt32LE((staleFnvRaw.readUInt32LE(28) ^ 0xdeadbeef) >>> 0, 28);
const staleFnvGz = [...gzipSync(staleFnvRaw)];
await page.evaluate(async (badBytes) => {
  window.dispatchEvent(new Event('pagehide'));
  localStorage.removeItem('phonekeeb.personal');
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
}, staleFnvGz);

await page.goto(`${URL}/qwerty.html`);
await page.waitForFunction(() =>
  document.body.dataset.extWords === '1'
  && document.body.dataset.neuralLm === '1', null, { timeout: 20000 });
await page.locator('#editor').click();
await page.keyboard.type('hello ');
const fallbackState = await page.evaluate(() => ({
  source: document.body.dataset.neuralLmSource,
  badge: document.getElementById('lmBadge').textContent,
  chips: [...document.querySelectorAll('#suggestions button.chip')].map((b) => b.dataset.word),
}));
check('stale vocabFnv on EN IndexedDB .bin falls back to stock EN cleanly',
  fallbackState.source === 'stock'
  && fallbackState.badge === 'LM: stock'
  && !fallbackState.chips.includes('umbrella'),
  JSON.stringify(fallbackState));

// --- 5. Phone viewport check (390x844) ---------------------------------

await page.setViewportSize({ width: 390, height: 844 });
const mobileCheck = await page.evaluate(() => {
  const composer = document.querySelector('.composer').getBoundingClientRect();
  const editor = document.getElementById('editor').getBoundingClientRect();
  return {
    scrollW: document.documentElement.scrollWidth,
    clientW: document.documentElement.clientWidth,
    composerBottom: composer.bottom,
    editorH: editor.height,
    viewportH: window.innerHeight,
  };
});
check('phone viewport (390x844) has no horizontal overflow and anchors composer at bottom',
  mobileCheck.scrollW <= mobileCheck.clientW
  && mobileCheck.composerBottom <= mobileCheck.viewportH
  && mobileCheck.composerBottom >= mobileCheck.viewportH - 20
  && mobileCheck.editorH <= 95,
  JSON.stringify(mobileCheck));

check('no page errors anywhere', errors.length === 0, errors.join('; '));

console.log(failures ? `\n${failures} FAILED` : '\nall passed');
await browser.close();
process.exit(failures ? 1 : 0);
