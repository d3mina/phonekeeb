// Evaluation harness for the Continuous 8pen Wheel Geometry Scorer.
// Simulates clean, Gaussian-noisy, and targeted boundary-graze 8pen strokes
// through the real GestureDecoder over held-out EN + CS OpenSubtitles words,
// comparing flat defaultTypoScorer against createGestureTypoScorer.
//
// Usage:
//   node tools/eval-gesture-channel.mjs
//   node tools/eval-gesture-channel.mjs --langs en,cs --max 1500 --layout urza-layout
//   node tools/eval-gesture-channel.mjs --corpus /d/PROJECTS/gem/phonekeeb/tools/corpus
//   NO_LM=1 node tools/eval-gesture-channel.mjs

import { createReadStream, existsSync } from 'node:fs';
import { createInterface } from 'node:readline';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { GestureDecoder } from '../phone/gesture-decoder.js';
import { letterAt, slotOf } from '../phone/layout.js';
import { buildLayout, DEFAULT_LAYOUT } from '../phone/layouts.js';
import { Predictor, defaultTypoScorer, matchKey } from '../engine/index.js';
import { createGestureTypoScorer, GestureWordBuffer } from '../phone/gesture-channel.js';
import {
  WORDS as LISTS, WORDS_EXT as LISTS_EXT, BIGRAMS as BIGRAMS_MAP,
  TRIGRAMS as TRIGRAMS_MAP, attachNeuralModels,
} from './load-words.mjs';
import { mulberry32, mcnemarTest, fmtPp, fmtPct, fmtP } from './paired-stats.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const FALLBACK_CORPUS_DIR = '/d/PROJECTS/gem/phonekeeb/tools/corpus';
const HOLDOUT_SUFFIX = '419430400.txt.gz.holdout-100.txt';

const ASS_TAGS = /\{\\[^}]*\}/g;
const TAIL_JOIN = /\s+'(re|ll|ve|s|t|m|d|em)\b/g;
const JUNK = /[\d{}\\/_=+\[\]<>|#@&*^~%]/;
const EDGE_PUNCT = new Set('.,!?;:"()«»„“”…‘’\'\u2013\u2014-');
const CLAUSE_END = new Set('.!?…');
const VALID_TOKEN = {
  en: /^[a-z]+(?:'[a-z]+)*$/,
  cs: /^[a-záčďéěíňóřšťúůýž]+(?:-[a-záčďéěíňóřšťúůýž]+)*$/,
};
const SECTOR_MID_DEG = { E: 0, S: 90, W: 180, N: 270 };
const LIMIT = 6;
const RECENT = 8;

function parseArgs(argv) {
  const opts = {
    langs: ['en', 'cs'],
    maxWords: 1200,
    layoutId: DEFAULT_LAYOUT,
    corpusDir: null,
    seed: 42,
    sigmas: [0, 16, 22, 28],
    commitSigmaDeg: undefined,
    entrySigmaDeg: undefined,
    cleanFallbackMult: undefined,
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--langs' && argv[i + 1]) opts.langs = argv[++i].split(',').filter(Boolean);
    else if (a === '--max' && argv[i + 1]) opts.maxWords = Number(argv[++i]) || 1200;
    else if (a === '--layout' && argv[i + 1]) opts.layoutId = argv[++i];
    else if (a === '--corpus' && argv[i + 1]) opts.corpusDir = argv[++i];
    else if (a === '--seed' && argv[i + 1]) opts.seed = Number(argv[++i]) || 42;
    else if (a === '--sigmas' && argv[i + 1]) opts.sigmas = argv[++i].split(',').map(Number);
    else if (a === '--commit-sigma' && argv[i + 1]) opts.commitSigmaDeg = Number(argv[++i]);
    else if (a === '--entry-sigma' && argv[i + 1]) opts.entrySigmaDeg = Number(argv[++i]);
    else if (a === '--clean-fallback' && argv[i + 1]) opts.cleanFallbackMult = Number(argv[++i]);
  }
  return opts;
}

function resolveHoldoutFile(lang, explicitDir) {
  const name = `os-${lang}-${HOLDOUT_SUFFIX}`;
  const candidates = [
    explicitDir ? path.join(explicitDir, name) : null,
    path.join(here, 'corpus', name),
    path.join(FALLBACK_CORPUS_DIR, name),
  ].filter(Boolean);
  for (const p of candidates) {
    if (existsSync(p)) return p;
  }
  throw new Error(`Holdout corpus not found for ${lang}. Checked: ${candidates.join(', ')}`);
}

function stripEdges(token) {
  let a = 0;
  let b = token.length;
  while (a < b && EDGE_PUNCT.has(token[a])) a++;
  while (b > a && EDGE_PUNCT.has(token[b - 1])) b--;
  return { tok: token.slice(a, b), trail: token.slice(b) };
}

async function loadHoldoutTokens(file, lang, maxWords) {
  const all = [];
  const rl = createInterface({ input: createReadStream(file), crlfDelay: Infinity });
  for await (const raw of rl) {
    let line = raw.toLowerCase();
    if (line.includes('’')) line = line.replace(/’/g, "'");
    if (line.includes('{')) line = line.replace(ASS_TAGS, ' ');
    if (line.includes("'")) line = line.replace(TAIL_JOIN, "'$1");
    let prev = '';
    let prev2 = '';
    const seen = [];
    for (const wt of line.split(/\s+/)) {
      if (!wt) continue;
      if (JUNK.test(wt)) {
        prev = '';
        prev2 = '';
        continue;
      }
      const { tok, trail } = stripEdges(wt);
      const broke = [...trail].some((c) => CLAUSE_END.has(c));
      if (VALID_TOKEN[lang].test(tok)) {
        const key = matchKey(tok);
        if (key.length >= 3 && /^[a-z]+$/.test(key)) {
          all.push({
            target: tok,
            key,
            prev,
            prev2,
            recent: seen.slice(-RECENT),
          });
        }
        seen.push(tok);
        if (broke) { prev = ''; prev2 = ''; }
        else { prev2 = prev; prev = tok; }
      } else {
        prev = '';
        prev2 = '';
      }
    }
  }
  if (all.length <= maxWords) return all;
  const out = [];
  const step = all.length / maxWords;
  for (let i = 0; out.length < maxWords; i += step) {
    out.push(all[Math.floor(i)]);
  }
  return out;
}

// Box-Muller normal sample using mulberry32.
function randn(rng) {
  let u = 0;
  let v = 0;
  while (u <= 1e-12) u = rng();
  while (v <= 1e-12) v = rng();
  return Math.sqrt(-2 * Math.log(u)) * Math.cos(2 * Math.PI * v);
}

// Synthesize a single 8pen letter stroke and run it through the real
// GestureDecoder. Returns { char, obs, slip } or null if the stroke failed
// to commit a valid layout letter (e.g. cancelled to 0 crossings or hit null).
function simulateStroke(decoder, layout, targetChar, entryErrDeg, commitErrDeg, radius = 90) {
  const slot = slotOf(layout, targetChar);
  if (!slot) return null;
  const cx = decoder.center.x;
  const cy = decoder.center.y;
  const pt = (deg, r) => [
    cx + r * Math.cos((deg * Math.PI) / 180),
    cy + r * Math.sin((deg * Math.PI) / 180),
  ];

  const dirSign = slot.direction === 'CW' ? 1 : -1;
  const startDeg = SECTOR_MID_DEG[slot.sector] + entryErrDeg;
  const endDeg = SECTOR_MID_DEG[slot.sector] + dirSign * slot.crossings * 90 + commitErrDeg;
  const totalDelta = endDeg - startDeg;
  const steps = Math.max(8, Math.ceil(Math.abs(totalDelta) / 12));

  decoder.pointerDown(cx, cy);
  decoder.pointerMove(...pt(startDeg, radius));
  for (let s = 1; s <= steps; s++) {
    const deg = startDeg + (totalDelta * s) / steps;
    decoder.pointerMove(...pt(deg, radius));
  }
  const res = decoder.pointerMove(cx, cy);
  decoder.pointerUp(cx, cy);

  const c = res.committed;
  if (!c || c.type !== 'letter') return null;
  const decoded = letterAt(layout, c.sector, c.direction, c.crossings);
  if (!decoded) return null;
  const ch = matchKey(decoded);
  if (!ch || ch.length !== 1) return null;
  return { char: ch, obs: c.obs, slip: ch !== targetChar };
}

// Synthesize a noisy word prefix through GestureDecoder at Gaussian angular
// noise sigmaDeg (for both entry and commit angles). If a stroke cancels or
// hits an empty ring-4 slot, retry up to 3 times or fall back to clean stroke
// so evaluation measures substitution accuracy cleanly.
function simulateWordStrokes(decoder, layout, key, sigmaDeg, rng) {
  const chars = [];
  const obsList = [];
  let slipCount = 0;
  for (let i = 0; i < key.length; i++) {
    const ch = key[i];
    let stroke = null;
    if (sigmaDeg <= 0) {
      stroke = simulateStroke(decoder, layout, ch, 0, 0, 90);
    } else {
      for (let attempt = 0; attempt < 4 && !stroke; attempt++) {
        const entryErr = randn(rng) * sigmaDeg * 0.7;
        const commitErr = randn(rng) * sigmaDeg;
        const r = Math.max(52, 90 + randn(rng) * 14);
        stroke = simulateStroke(decoder, layout, ch, entryErr, commitErr, r);
      }
      if (!stroke) stroke = simulateStroke(decoder, layout, ch, 0, 0, 90);
    }
    chars.push(stroke.char);
    obsList.push(stroke.obs);
    if (stroke.slip) slipCount++;
  }
  return { typed: chars.join(''), obsList, slipCount };
}

// Synthesize a targeted boundary-graze slip at one chosen position in a prefix:
// either a +-1 crossing graze (commit lands 1..12 deg past an arm) or an
// adjacent-sector entry graze (entry lands 1..12 deg past a diagonal arm).
function simulateTargetedGraze(decoder, layout, key, slipIdx, mode, rng) {
  const chars = [];
  const obsList = [];
  let slipped = false;
  for (let i = 0; i < key.length; i++) {
    const ch = key[i];
    let stroke = null;
    if (i === slipIdx) {
      const slot = slotOf(layout, ch);
      const grazeDeg = 2 + rng() * 10; // 2..12 deg past the arm boundary
      if (mode === 'crossing' && slot) {
        // Pick a valid +-1 neighbor direction that has a non-null letter.
        const dirs = [];
        if (slot.crossings > 1 && letterAt(layout, slot.sector, slot.direction, slot.crossings - 1)) dirs.push(-1);
        if (slot.crossings < 4 && letterAt(layout, slot.sector, slot.direction, slot.crossings + 1)) dirs.push(1);
        if (dirs.length) {
          const shift = dirs[Math.floor(rng() * dirs.length)];
          const dirSign = slot.direction === 'CW' ? 1 : -1;
          const commitErr = dirSign * shift * (45 + grazeDeg);
          stroke = simulateStroke(decoder, layout, ch, randn(rng) * 4, commitErr, 85);
        }
      } else if (mode === 'entry' && slot) {
        const side = rng() < 0.5 ? -1 : 1;
        const entryErr = side * (45 + grazeDeg);
        stroke = simulateStroke(decoder, layout, ch, entryErr, randn(rng) * 4, 85);
      }
    }
    if (!stroke) stroke = simulateStroke(decoder, layout, ch, randn(rng) * 3, randn(rng) * 3, 90);
    if (!stroke) stroke = simulateStroke(decoder, layout, ch, 0, 0, 90);
    chars.push(stroke.char);
    obsList.push(stroke.obs);
    if (i === slipIdx && stroke.slip) slipped = true;
  }
  return { typed: chars.join(''), obsList, slipped };
}

function makePredictors(layout, channelOpts) {
  const sources = [
    { id: 'en', words: LISTS.en, bigrams: BIGRAMS_MAP.en, trigrams: TRIGRAMS_MAP.en },
    { id: 'cs', words: LISTS.cs, bigrams: BIGRAMS_MAP.cs, trigrams: TRIGRAMS_MAP.cs },
  ];
  const basePred = new Predictor(sources, { typoScorer: defaultTypoScorer });
  const buf = new GestureWordBuffer();
  const geoScorer = createGestureTypoScorer({ layout, buffer: buf, ...channelOpts });
  const geoPred = new Predictor(sources, { typoScorer: geoScorer });
  for (const pred of [basePred, geoPred]) {
    if (LISTS_EXT.en) pred.addWords('en', LISTS_EXT.en);
    if (LISTS_EXT.cs) pred.addWords('cs', LISTS_EXT.cs);
    attachNeuralModels(pred);
  }
  return { basePred, geoPred, buf };
}

function evalGaussianSweep(tokens, layout, basePred, geoPred, buf, sigmaDeg, seed) {
  const rng = mulberry32(seed);
  const decoder = new GestureDecoder({ center: { x: 200, y: 200 }, deadZoneRadius: 40 });

  let totalWords = 0;
  let slippedWords = 0;
  const baseHit1 = [];
  const geoHit1 = [];
  const baseHit3 = [];
  const geoHit3 = [];
  const baseHit6 = [];
  const geoHit6 = [];
  const slipBaseHit1 = [];
  const slipGeoHit1 = [];
  const slipBaseHit6 = [];
  const slipGeoHit6 = [];

  let totalChars = 0;
  let baseKeystrokes = 0;
  let geoKeystrokes = 0;

  for (const item of tokens) {
    const { typed, obsList, slipCount } = simulateWordStrokes(decoder, layout, item.key, sigmaDeg, rng);
    const ctx = { prev: item.prev, prev2: item.prev2, recent: item.recent };
    const target = item.target;
    const targetKey = item.key;
    const n = targetKey.length;
    totalWords++;
    if (slipCount > 0) slippedWords++;
    totalChars += n;

    // Prefix-3 (or full word if length 3) hit@1/3/6 evaluation.
    const pLen = Math.min(3, n);
    const pTyped = typed.slice(0, pLen);
    const baseList = basePred.predict(pTyped, LIMIT, ctx);
    buf.reset();
    for (let i = 0; i < pLen; i++) buf.push(pTyped[i], obsList[i]);
    const geoList = geoPred.predict(pTyped, LIMIT, ctx);

    const bIdx = baseList.indexOf(target);
    const gIdx = geoList.indexOf(target);
    baseHit1.push(bIdx === 0 ? 1 : 0);
    geoHit1.push(gIdx === 0 ? 1 : 0);
    baseHit3.push(bIdx >= 0 && bIdx < 3 ? 1 : 0);
    geoHit3.push(gIdx >= 0 && gIdx < 3 ? 1 : 0);
    baseHit6.push(bIdx >= 0 ? 1 : 0);
    geoHit6.push(gIdx >= 0 ? 1 : 0);

    if (pTyped !== targetKey.slice(0, pLen)) {
      slipBaseHit1.push(bIdx === 0 ? 1 : 0);
      slipGeoHit1.push(gIdx === 0 ? 1 : 0);
      slipBaseHit6.push(bIdx >= 0 ? 1 : 0);
      slipGeoHit6.push(gIdx >= 0 ? 1 : 0);
    }

    // Keystroke savings (KSS@6): minimum strokes k (from 2..n) where target
    // enters top-6 strip (counting +1 tap for accepting the chip; if never
    // found, full n strokes + penalty for unrecovered slip).
    let bKs = n + (typed !== targetKey ? 1 : 0);
    let gKs = n + (typed !== targetKey ? 1 : 0);
    buf.reset();
    for (let k = 1; k <= n; k++) {
      const pk = typed.slice(0, k);
      buf.push(pk[k - 1], obsList[k - 1]);
      if (k < 2) continue;
      if (bKs > k) {
        if (basePred.predict(pk, LIMIT, ctx).includes(target)) bKs = k;
      }
      if (gKs > k) {
        if (geoPred.predict(pk, LIMIT, ctx).includes(target)) gKs = k;
      }
      if (bKs <= k && gKs <= k) break;
    }
    baseKeystrokes += bKs;
    geoKeystrokes += gKs;
  }

  const mean = (arr) => (arr.length ? arr.reduce((a, b) => a + b, 0) / arr.length : 0);
  const baseKss = totalChars > 0 ? 1 - baseKeystrokes / totalChars : 0;
  const geoKss = totalChars > 0 ? 1 - geoKeystrokes / totalChars : 0;

  return {
    sigmaDeg,
    totalWords,
    slippedWords,
    slipPrefixes: slipBaseHit1.length,
    baseHit1: mean(baseHit1),
    geoHit1: mean(geoHit1),
    baseHit3: mean(baseHit3),
    geoHit3: mean(geoHit3),
    baseHit6: mean(baseHit6),
    geoHit6: mean(geoHit6),
    slipBaseHit1: mean(slipBaseHit1),
    slipGeoHit1: mean(slipGeoHit1),
    slipBaseHit6: mean(slipBaseHit6),
    slipGeoHit6: mean(slipGeoHit6),
    baseKss,
    geoKss,
    mcHit1: mcnemarTest(baseHit1, geoHit1),
    mcSlipHit1: mcnemarTest(slipBaseHit1, slipGeoHit1),
  };
}

function evalTargetedMode(tokens, layout, basePred, geoPred, buf, mode, seed) {
  const rng = mulberry32(seed);
  const decoder = new GestureDecoder({ center: { x: 200, y: 200 }, deadZoneRadius: 40 });
  const baseHit1 = [];
  const geoHit1 = [];
  const baseHit3 = [];
  const geoHit3 = [];
  const baseHit6 = [];
  const geoHit6 = [];

  for (const item of tokens) {
    const pLen = Math.min(3, item.key.length);
    const slipIdx = Math.floor(rng() * pLen);
    const { typed, obsList, slipped } = simulateTargetedGraze(
      decoder, layout, item.key.slice(0, pLen), slipIdx, mode, rng,
    );
    if (!slipped) continue;
    const ctx = { prev: item.prev, prev2: item.prev2, recent: item.recent };
    const bIdx = basePred.predict(typed, LIMIT, ctx).indexOf(item.target);
    buf.reset();
    for (let i = 0; i < pLen; i++) buf.push(typed[i], obsList[i]);
    const gIdx = geoPred.predict(typed, LIMIT, ctx).indexOf(item.target);
    baseHit1.push(bIdx === 0 ? 1 : 0);
    geoHit1.push(gIdx === 0 ? 1 : 0);
    baseHit3.push(bIdx >= 0 && bIdx < 3 ? 1 : 0);
    geoHit3.push(gIdx >= 0 && gIdx < 3 ? 1 : 0);
    baseHit6.push(bIdx >= 0 ? 1 : 0);
    geoHit6.push(gIdx >= 0 ? 1 : 0);
  }

  const mean = (arr) => (arr.length ? arr.reduce((a, b) => a + b, 0) / arr.length : 0);
  return {
    mode,
    n: baseHit1.length,
    baseHit1: mean(baseHit1),
    geoHit1: mean(geoHit1),
    baseHit3: mean(baseHit3),
    geoHit3: mean(geoHit3),
    baseHit6: mean(baseHit6),
    geoHit6: mean(geoHit6),
    mcHit1: mcnemarTest(baseHit1, geoHit1),
    mcHit6: mcnemarTest(baseHit6, geoHit6),
  };
}

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  const layout = buildLayout(opts.layoutId);
  const channelOpts = {};
  if (opts.commitSigmaDeg !== undefined) channelOpts.commitSigmaDeg = opts.commitSigmaDeg;
  if (opts.entrySigmaDeg !== undefined) channelOpts.entrySigmaDeg = opts.entrySigmaDeg;
  if (opts.cleanFallbackMult !== undefined) channelOpts.cleanFallbackMult = opts.cleanFallbackMult;

  const { basePred, geoPred, buf } = makePredictors(layout, channelOpts);

  console.log(`Gesture Channel Eval (layout=${opts.layoutId}, max=${opts.maxWords}/lang, NO_LM=${process.env.NO_LM === '1' ? '1' : '0'})`);
  console.log('');

  for (const lang of opts.langs) {
    const file = resolveHoldoutFile(lang, opts.corpusDir);
    const tokens = await loadHoldoutTokens(file, lang, opts.maxWords);
    console.log(`=== ${lang.toUpperCase()} (${tokens.length} held-out words from ${path.basename(file)}) ===`);
    console.log('Gaussian angular noise sweep (prefix-3 hit@1/3/6 + KSS@6):');
    console.log('  sigma  slips  hit@1 (base -> geo, delta)     hit@6 (base -> geo, delta)     KSS@6 (base -> geo, delta)     slip-hit@1 (base -> geo)');
    for (const sigma of opts.sigmas) {
      const r = evalGaussianSweep(tokens, layout, basePred, geoPred, buf, sigma, opts.seed + sigma * 17);
      const d1 = fmtPp(r.geoHit1 - r.baseHit1);
      const d6 = fmtPp(r.geoHit6 - r.baseHit6);
      const dk = fmtPp(r.geoKss - r.baseKss);
      const slipStr = r.slipPrefixes > 0
        ? `${fmtPct(r.slipBaseHit1)} -> ${fmtPct(r.slipGeoHit1)} (${fmtPp(r.slipGeoHit1 - r.slipBaseHit1)}, n=${r.slipPrefixes})`
        : 'n/a (clean)';
      console.log(
        `  ${String(sigma).padStart(4)}d  ${String(r.slipPrefixes).padStart(5)}  `
        + `${fmtPct(r.baseHit1)} -> ${fmtPct(r.geoHit1)} (${d1}, ${fmtP(r.mcHit1.p)})  `
        + `${fmtPct(r.baseHit6)} -> ${fmtPct(r.geoHit6)} (${d6})  `
        + `${fmtPct(r.baseKss)} -> ${fmtPct(r.geoKss)} (${dk})  `
        + slipStr,
      );
    }

    console.log('Targeted boundary-graze slips (2..12 deg past arm, prefix-3):');
    for (const mode of ['crossing', 'entry']) {
      const r = evalTargetedMode(tokens, layout, basePred, geoPred, buf, mode, opts.seed + (mode === 'crossing' ? 101 : 202));
      console.log(
        `  ${mode.padEnd(8)} (n=${String(r.n).padStart(4)}): `
        + `hit@1 ${fmtPct(r.baseHit1)} -> ${fmtPct(r.geoHit1)} (${fmtPp(r.geoHit1 - r.baseHit1)}, ${fmtP(r.mcHit1.p)})  `
        + `hit@3 ${fmtPct(r.baseHit3)} -> ${fmtPct(r.geoHit3)} (${fmtPp(r.geoHit3 - r.baseHit3)})  `
        + `hit@6 ${fmtPct(r.baseHit6)} -> ${fmtPct(r.geoHit6)} (${fmtPp(r.geoHit6 - r.baseHit6)}, ${fmtP(r.mcHit6.p)})`,
      );
    }
    console.log('');
  }
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
