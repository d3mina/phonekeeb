// Practice game (game.html): drills letter RECALL, which is the thing
// that is actually hard about this keyboard.
//
// Why a drill and not more study cards. Every account of learning an
// 8pen-style keyboard says the same thing: drawing a loop is easy,
// knowing WHICH loop is not. A learner who can see the map is not
// practising the hard part. So this page shows the target letter, hides
// the map, and asks for the stroke. See learnability-research.md; the
// prior art is Palm's Graffiti game, which reportedly made people
// proficient in a couple of days, and 8pen's own practice game.
//
// Three things it does that the cards cannot:
// 1. Spaced repetition, frequency-weighted, so the letters that carry
//    most text become automatic first and q/z never waste a turn.
// 2. Ring progression. Ring 1 is 8 letters and covers most typing, so
//    the pool starts there and widens as boxes fill.
// 3. Teaches the QWERTY mnemonic explicitly (qwerty-map.js), instead
//    of leaving the learner to memorize 26 unrelated facts. This is
//    the one advantage urza-layout has, and nothing else surfaces it.
//
// It also records time-to-first-answer per letter. That is an
// empirical difficulty measure, and it can later be checked against
// the predicted difficulty in qwerty-map.js: if the letters with a
// large angular error are the slow ones, the mnemonic metric is
// validated on real hands.

import { GestureDecoder } from './gesture-decoder.js';
import { SECTORS, DIRECTIONS, slotOf, flowJoin } from './layout.js';
import { LAYOUTS, DEFAULT_LAYOUT, buildLayout, FREQUENCY } from './layouts.js';
import { SECTOR_COLORS } from './themes.js';
import { cardSvg, strokePoints, wordCardSvg, wordStrokeData, VIEW } from './wheel-svg.js';
import { QWERTY_ROWS, QWERTY_KEYS, qwertyAngle, slotAngle, fitDegrees } from './qwerty-map.js';

const $ = (id) => document.getElementById(id);
const canvas = $('pad');
const ctx = canvas.getContext('2d');

// Leitner boxes. The value is how many prompts must pass before the
// letter is due again. Box 0 is "just missed", box 5 is retired but
// still resurfaces so it cannot rot.
const DUE = [0, 2, 4, 9, 20, 45];
const MASTERED = 3; // box at which a letter stops counting as "learning"

const STORE = 'phonekeeb.game.v1';
const WORD_STORE = 'phonekeeb.game.words.v1';

// High-frequency English and Czech bigrams and short words (2-4 letters)
// for continuous Word flow drills. Czech diacritics fold to ASCII wheel
// strokes (for example "že" -> "ze") while keeping the real display form.
const WORD_DRILLS = [
  { display: 'is', lang: 'en', weight: 20 },
  { display: 'in', lang: 'en', weight: 22 },
  { display: 'on', lang: 'en', weight: 18 },
  { display: 'to', lang: 'en/cs', weight: 24 },
  { display: 'it', lang: 'en', weight: 19 },
  { display: 'se', lang: 'cs', weight: 22 },
  { display: 'na', lang: 'cs', weight: 21 },
  { display: 'že', lang: 'cs', weight: 20 },
  { display: 'si', lang: 'cs', weight: 17 },
  { display: 'ne', lang: 'cs', weight: 21 },
  { display: 'hi', lang: 'en', weight: 16 },
  { display: 'or', lang: 'en', weight: 16 },
  { display: 'he', lang: 'en', weight: 19 },
  { display: 'me', lang: 'en/cs', weight: 16 },
  { display: 'the', lang: 'en', weight: 25 },
  { display: 'and', lang: 'en', weight: 22 },
  { display: 'for', lang: 'en', weight: 19 },
  { display: 'you', lang: 'en', weight: 21 },
  { display: 'jak', lang: 'cs', weight: 18 },
  { display: 'tak', lang: 'cs', weight: 18 },
  { display: 'ale', lang: 'cs', weight: 17 },
  { display: 'pro', lang: 'cs', weight: 17 },
  { display: 'his', lang: 'en', weight: 16 },
  { display: 'end', lang: 'en', weight: 14 },
  { display: 'day', lang: 'en', weight: 15 },
  { display: 'her', lang: 'en', weight: 17 },
  { display: 'boy', lang: 'en', weight: 13 },
  { display: 'lot', lang: 'en', weight: 14 },
  { display: 'rok', lang: 'cs', weight: 13 },
  { display: 'this', lang: 'en', weight: 20 },
  { display: 'nebo', lang: 'cs', weight: 16 },
  { display: 'toto', lang: 'cs', weight: 14 },
  { display: 'auto', lang: 'cs', weight: 13 },
  { display: 'both', lang: 'en', weight: 13 },
  { display: 'hero', lang: 'en', weight: 12 },
];

const WORD_TIER_NAMES = {
  1: 'Tier 1: Figure-eight',
  2: 'Tier 2: Flow chains',
  3: 'Tier 3: Full word flow',
};

let mode = 'letters';  // 'letters' | 'words'
let layout = null;
let layoutId = DEFAULT_LAYOUT;
let state = null;      // { step, level, letters: {ch: {box, seen, right, wrong, times}} }
let wordState = null;  // { step, level, words: {stroke: {box, seen, right, wrong, times, unbroken}} }
let pool = [];         // letters currently drilled
let wordPool = [];     // scored words currently drilled
let current = null;    // { letter, slot }
let currentWord = null;// { display, stroke, lang, weight, slots, joins, eights, reversals, allEight, flowScore, tier }
// idle | asking | revealed | tracing | traced.
// tracing/traced are the after-a-miss practice step: the correct
// stroke is laid over the pad and the learner draws along it. Doing
// the motion is what builds the memory; watching it does not. It is
// deliberately unscored, so it can be repeated as often as wanted
// without inflating the boxes.
let phase = 'idle';
let askedAt = 0;
let usedHint = false;
let answered = null;   // what the decoder committed, for the verdict line
let ghost = null;      // single-letter stroke points in canvas coords
let wordGhost = null;  // multi-loop stroke data in canvas coords
let wordProgress = []; // committed letters so far in the active word attempt
let liftedBetween = false;
let traceIndex = 0;    // active loop index while tracing a multi-letter word

// --- persistence -----------------------------------------------------
// Progress is per layout: the muscle memory for one letter map says
// nothing about another, so switching layouts must not inherit boxes.
function load() {
  let all = {};
  try { all = JSON.parse(localStorage.getItem(STORE) || '{}'); } catch {}
  return all;
}
function save() {
  const all = load();
  all[layoutId] = state;
  try { localStorage.setItem(STORE, JSON.stringify(all)); } catch {}
}
function freshState() {
  return { step: 0, level: 1, letters: {} };
}
function entry(ch) {
  if (!state.letters[ch]) state.letters[ch] = { box: 0, seen: -999, right: 0, wrong: 0, times: [] };
  return state.letters[ch];
}

// Separate localStorage store for Word flow mode so single-letter
// progress in phonekeeb.game.v1 is never modified.
function loadWords() {
  let all = {};
  try { all = JSON.parse(localStorage.getItem(WORD_STORE) || '{}'); } catch {}
  return all;
}
function saveWords() {
  const all = loadWords();
  all[layoutId] = wordState;
  try { localStorage.setItem(WORD_STORE, JSON.stringify(all)); } catch {}
}
function freshWordState() {
  return { step: 0, level: 1, words: {} };
}
function wordEntry(key) {
  if (!wordState.words[key]) {
    wordState.words[key] = { box: 0, seen: -999, right: 0, wrong: 0, times: [], unbroken: 0 };
  }
  return wordState.words[key];
}

// --- the pool --------------------------------------------------------
// Letters typable on this layout, ordered by English frequency so the
// scheduler can prefer the ones that carry the most text.
function allLetters() {
  const out = [];
  for (const s of SECTORS) {
    for (const d of DIRECTIONS) {
      layout[s][d].forEach((ch, i) => {
        if (ch && /^\p{L}$/u.test(ch)) out.push({ letter: ch, sector: s, direction: d, crossings: i + 1 });
      });
    }
  }
  return out;
}
const freqWeight = (ch) => {
  const r = FREQUENCY.en.indexOf(ch);
  return r < 0 ? 1 : 26 - r; // 26 for 'e' down to 1 for 'z'
};

function rebuildPool() {
  pool = allLetters().filter((c) => c.crossings <= state.level);
  pool.sort((a, b) => freqWeight(b.letter) - freqWeight(a.letter));
}

// Unlock the next ring once every letter in the pool is out of the
// learning boxes. Widening earlier just floods the learner with
// letters they cannot yet place.
function maybeUnlock() {
  if (state.level >= 4) return false;
  if (!pool.length || !pool.every((c) => entry(c.letter).box >= MASTERED)) return false;
  state.level++;
  rebuildPool();
  return true;
}

// --- word flow pool --------------------------------------------------
// Fold Czech diacritics to ASCII base letters so "že" maps to "ze" on
// the wheel while keeping its real display spelling.
function foldWord(word) {
  return word.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase();
}

const JOIN_SCORE = {
  'through/counter': 30,
  'through/co': 16,
  'turn/counter': 12,
  'turn/co': 8,
  'reverse/counter': 2,
  'reverse/co': 0,
};

function joinLabel(join) {
  if (join.eight) return 'figure-eight';
  if (join.shape === 'through') return 'pass-through';
  if (join.shape === 'turn') return 'turn';
  return 'reverse';
}

// Score every word dynamically against the active layout via flowJoin().
// Tier 1 starts with 2-to-3-letter pure figure-eight words, Tier 2 adds
// 4-letter figure-eight chains and smooth turns, and Tier 3 unlocks the
// full pool including reversals.
function allScoredWords() {
  const out = [];
  for (const item of WORD_DRILLS) {
    const stroke = foldWord(item.display);
    const slots = [];
    let ok = true;
    for (const ch of stroke) {
      const slot = slotOf(layout, ch);
      if (!slot) { ok = false; break; }
      slots.push({ letter: ch, ...slot });
    }
    if (!ok || slots.length < 2) continue;
    const joins = [];
    for (let i = 0; i < slots.length - 1; i++) {
      joins.push(flowJoin(slots[i], slots[i + 1]));
    }
    const eights = joins.filter((j) => j.eight).length;
    const reversals = joins.filter((j) => j.shape === 'reverse').length;
    const allEight = joins.length > 0 && eights === joins.length;
    const avgJoin = joins.reduce((sum, j) => sum + (JOIN_SCORE[j.key] ?? 0), 0) / joins.length;
    const avgRing = slots.reduce((sum, s) => sum + s.crossings, 0) / slots.length;
    const flowScore = Math.round(avgJoin + (allEight ? 15 : 0) - (avgRing - 1) * 4);
    let tier = 3;
    if (allEight && stroke.length <= 3) tier = 1;
    else if (allEight || eights > 0 || reversals === 0) tier = 2;
    out.push({
      display: item.display,
      stroke,
      lang: item.lang,
      weight: item.weight,
      slots,
      joins,
      eights,
      reversals,
      allEight,
      flowScore,
      tier,
    });
  }
  out.sort((a, b) =>
    (a.tier - b.tier)
    || (b.flowScore - a.flowScore)
    || (a.stroke.length - b.stroke.length)
    || (b.weight - a.weight),
  );
  return out;
}

function rebuildWordPool() {
  const all = allScoredWords();
  wordPool = all.filter((w) => w.tier <= wordState.level);
  if (wordPool.length < 4) wordPool = all.slice(0, Math.min(6, all.length));
}

function maybeUnlockWord() {
  if (wordState.level >= 3) return false;
  if (!wordPool.length || !wordPool.every((w) => wordEntry(w.stroke).box >= MASTERED)) return false;
  wordState.level++;
  rebuildWordPool();
  return true;
}

function pickNextWord() {
  const scored = wordPool.map((w) => {
    const e = wordEntry(w.stroke);
    const weight = Math.max(1, w.weight + Math.max(0, w.flowScore) * 0.4);
    return { w, over: wordState.step - e.seen - DUE[e.box], weight };
  });
  const due = scored.filter((s) => s.over >= 0 && s.w.stroke !== currentWord?.stroke);
  const from = due.length ? due : scored.filter((s) => s.w.stroke !== currentWord?.stroke);
  if (!from.length) return wordPool[0];
  const total = from.reduce((t, s) => t + s.weight, 0);
  let r = Math.random() * total;
  for (const s of from) { r -= s.weight; if (r <= 0) return s.w; }
  return from[from.length - 1].w;
}

// --- scheduler -------------------------------------------------------
// Due-first, then frequency-weighted among the due. A letter that is
// not due yet can still be picked when nothing is due, so the drill
// never stalls.
function pickNext() {
  const scored = pool.map((c) => {
    const e = entry(c.letter);
    return { c, over: state.step - e.seen - DUE[e.box], w: freqWeight(c.letter) };
  });
  const due = scored.filter((s) => s.over >= 0 && s.c.letter !== current?.letter);
  const from = due.length ? due : scored.filter((s) => s.c.letter !== current?.letter);
  if (!from.length) return pool[0];
  // Weighted pick, so 'e' comes up far more than 'k' without ever
  // fully starving the rare letters.
  const total = from.reduce((t, s) => t + s.w, 0);
  let r = Math.random() * total;
  for (const s of from) { r -= s.w; if (r <= 0) return s.c; }
  return from[from.length - 1].c;
}

// --- the drawing pad -------------------------------------------------
let center = { x: 0, y: 0 };
let deadZoneRadius = 40;
let armLength = 0;
const decoder = new GestureDecoder({ center, deadZoneRadius });
let trail = [];

function resize() {
  const dpr = window.devicePixelRatio || 1;
  const rect = canvas.getBoundingClientRect();
  if (!rect.width) return;
  canvas.width = rect.width * dpr;
  canvas.height = rect.height * dpr;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  armLength = Math.min(rect.width, rect.height) * 0.44;
  // Centered, unlike the keyboard: this is a practice pad, not a
  // thumb-anchored keyboard, and both hands are welcome.
  center = { x: rect.width / 2, y: rect.height / 2 };
  deadZoneRadius = Math.max(24, armLength * 0.24);
  decoder.center = center;
  decoder.deadZoneRadius = deadZoneRadius;
  // Read by tests/game-flow.mjs, which must gesture around the real
  // wheel rather than assume the canvas middle.
  canvas.dataset.center = `${center.x},${center.y}`;
  canvas.dataset.arm = String(armLength);
  ghost = computeGhost();
  wordGhost = computeWordGhost();
  drawPad();
}

// The reveal card's stroke, mapped onto the live pad. Scaled about the
// wheel centre by (pad arm / card arm), so the path a learner traces is
// the same curve the card shows.
function computeGhost() {
  if (mode !== 'letters' || !current || !(phase === 'tracing' || phase === 'traced')) return null;
  const k = armLength / VIEW.ARM;
  const { sector, direction, crossings } = current.slot;
  return strokePoints(sector, direction, crossings)
    .map(([x, y]) => [center.x + (x - VIEW.C) * k, center.y + (y - VIEW.C) * k]);
}

function computeWordGhost() {
  if (mode !== 'words' || !currentWord || !(phase === 'tracing' || phase === 'traced')) return null;
  const k = armLength / VIEW.ARM;
  const mapPt = ([x, y]) => [center.x + (x - VIEW.C) * k, center.y + (y - VIEW.C) * k];
  return wordStrokeData(currentWord.slots).map((item) => ({
    ...item,
    pts: item.pts.map(mapPt),
    badge: mapPt(item.badge),
  }));
}

function css(name) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
}

function drawPad() {
  const rect = canvas.getBoundingClientRect();
  ctx.clearRect(0, 0, rect.width, rect.height);
  const line = css('--line');
  const muted = css('--muted');

  // Arms on the diagonals, matching gesture-decoder.js.
  ctx.strokeStyle = line;
  ctx.lineWidth = 1.5;
  for (const a of [45, 135, 225, 315]) {
    const r = (a * Math.PI) / 180;
    ctx.beginPath();
    ctx.moveTo(center.x + deadZoneRadius * Math.cos(r), center.y + deadZoneRadius * Math.sin(r));
    ctx.lineTo(center.x + armLength * Math.cos(r), center.y + armLength * Math.sin(r));
    ctx.stroke();
  }
  ctx.beginPath();
  ctx.arc(center.x, center.y, deadZoneRadius, 0, Math.PI * 2);
  ctx.stroke();

  // Deliberately NO letters on the pad while asking. Showing the map
  // would turn the drill back into copying, which is the part that is
  // already easy. The ghost below appears only AFTER a miss, when the
  // answer is known anyway and the point is the motion.
  if (ghost && ghost.length > 1) {
    ctx.strokeStyle = css('--accent');
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    // A path to follow, not a filled blob: a one-crossing loop is only
    // ~20px across on a phone, so a wide stroke swallows it whole.
    ctx.globalAlpha = 0.38;
    ctx.lineWidth = 8;
    ctx.beginPath();
    ctx.moveTo(ghost[0][0], ghost[0][1]);
    for (const [x, y] of ghost.slice(1)) ctx.lineTo(x, y);
    ctx.stroke();
    ctx.globalAlpha = 1;

    // Start dot and arrowhead. Direction is half of what a letter is,
    // so a path without them is only half the answer.
    ctx.fillStyle = css('--accent');
    ctx.beginPath();
    ctx.arc(ghost[0][0], ghost[0][1], 5, 0, Math.PI * 2);
    ctx.fill();

    const [ax, ay] = ghost[ghost.length - 3] ?? ghost[0];
    const [bx, by] = ghost[ghost.length - 1];
    const len = Math.hypot(bx - ax, by - ay) || 1;
    const ux = (bx - ax) / len;
    const uy = (by - ay) / len;
    ctx.beginPath();
    ctx.moveTo(bx + ux * 9, by + uy * 9);
    ctx.lineTo(bx - uy * 7, by + ux * 7);
    ctx.lineTo(bx + uy * 7, by - ux * 7);
    ctx.closePath();
    ctx.fill();
  }

  if (wordGhost && wordGhost.length) {
    const accent = css('--accent');
    const okColor = css('--ok');
    const panel = css('--panel');
    const activeIdx = phase === 'traced' ? wordGhost.length : traceIndex;

    // Subtle center-transit connectors between loops.
    for (let i = 1; i < wordGhost.length; i++) {
      const prev = wordGhost[i - 1].pts;
      const prevEnd = prev[prev.length - 1];
      const nextStart = wordGhost[i].pts[0];
      ctx.save();
      ctx.strokeStyle = wordGhost[i].join?.eight ? okColor : muted;
      ctx.globalAlpha = 0.45;
      ctx.lineWidth = 2;
      if (!wordGhost[i].join?.eight) ctx.setLineDash([4, 4]);
      ctx.beginPath();
      ctx.moveTo(prevEnd[0], prevEnd[1]);
      ctx.quadraticCurveTo(center.x, center.y, nextStart[0], nextStart[1]);
      ctx.stroke();
      ctx.restore();
    }

    // Draw each loop with distinct state coloring, arrowheads, and
    // numbered loop order cues.
    for (const item of wordGhost) {
      const pts = item.pts;
      const isDone = item.index < activeIdx;
      const isActive = item.index === activeIdx;
      const strokeColor = isDone ? okColor : accent;
      ctx.save();
      ctx.strokeStyle = strokeColor;
      ctx.lineCap = 'round';
      ctx.lineJoin = 'round';
      ctx.globalAlpha = isActive ? 0.52 : isDone ? 0.35 : 0.22;
      ctx.lineWidth = isActive ? 8 : 6;
      ctx.beginPath();
      ctx.moveTo(pts[0][0], pts[0][1]);
      for (const [x, y] of pts.slice(1)) ctx.lineTo(x, y);
      ctx.stroke();

      // Start dot on loop 1 and on the currently active loop.
      ctx.globalAlpha = isActive ? 1 : 0.7;
      ctx.fillStyle = strokeColor;
      if (item.index === 0 || isActive) {
        ctx.beginPath();
        ctx.arc(pts[0][0], pts[0][1], isActive ? 5 : 4, 0, Math.PI * 2);
        ctx.fill();
      }

      // Direction arrowhead at loop end.
      const [ax, ay] = pts[pts.length - 3] ?? pts[0];
      const [bx, by] = pts[pts.length - 1];
      const len = Math.hypot(bx - ax, by - ay) || 1;
      const ux = (bx - ax) / len;
      const uy = (by - ay) / len;
      const tipLen = isActive ? 9 : 7;
      const wing = isActive ? 6.5 : 5;
      ctx.beginPath();
      ctx.moveTo(bx + ux * tipLen, by + uy * tipLen);
      ctx.lineTo(bx - uy * wing, by + ux * wing);
      ctx.lineTo(bx + uy * wing, by - ux * wing);
      ctx.closePath();
      ctx.fill();

      // Numbered loop badge (1, 2, 3, ...) at loop apex.
      const [nx, ny] = item.badge;
      ctx.globalAlpha = 1;
      ctx.fillStyle = panel;
      ctx.strokeStyle = strokeColor;
      ctx.lineWidth = isActive ? 2 : 1.5;
      ctx.beginPath();
      ctx.arc(nx, ny, 9.5, 0, Math.PI * 2);
      ctx.fill();
      ctx.stroke();
      ctx.fillStyle = strokeColor;
      ctx.font = '700 11px system-ui, sans-serif';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillText(String(item.index + 1), nx, ny + 0.5);
      ctx.restore();
    }
  }

  if (trail.length > 1) {
    ctx.strokeStyle = css('--accent') || muted;
    ctx.lineWidth = 4;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    ctx.beginPath();
    ctx.moveTo(trail[0].x, trail[0].y);
    for (const p of trail.slice(1)) ctx.lineTo(p.x, p.y);
    ctx.stroke();
  }
}

const toLocal = (e) => {
  const rect = canvas.getBoundingClientRect();
  return { x: e.clientX - rect.left, y: e.clientY - rect.top };
};

// Asking and both trace phases accept a stroke; 'traced' stays open so
// the motion can be repeated as many times as the learner wants.
const drawable = () => phase === 'asking' || phase === 'tracing' || phase === 'traced';
let activePointerId = null;
// Once a stroke commits a letter on center return, ignore post-commit
// wobble and keep the drawn trace trail visible on finger lift; reset
// on the next pointerdown so 'traced' can still be repeated cleanly.
let strokeCommitted = false;

canvas.addEventListener('pointerdown', (e) => {
  if (!drawable()) return;
  activePointerId = e.pointerId;
  strokeCommitted = false;
  if (mode === 'words' && phase === 'traced') {
    phase = 'tracing';
    traceIndex = 0;
    renderWordPrompt();
    $('promptNote').textContent = 'trace the numbered loops in order';
  }
  canvas.setPointerCapture(e.pointerId);
  const { x, y } = toLocal(e);
  trail = [{ x, y }];
  decoder.pointerDown(x, y);
  drawPad();
  e.preventDefault();
});

canvas.addEventListener('pointermove', (e) => {
  if (!drawable() || strokeCommitted || !canvas.hasPointerCapture(e.pointerId)) return;
  const { x, y } = toLocal(e);
  trail.push({ x, y });
  const res = decoder.pointerMove(x, y);
  if (res.committed?.type === 'letter') {
    if (mode === 'letters') {
      // Returning to the center commits, exactly as on the keyboard. Grade
      // the first letter and stop there, so a wandering finger cannot rack
      // up extra answers or overwrite a finished 'traced' verdict.
      strokeCommitted = true;
      decoder.reset();
      if (phase === 'asking') grade(res.committed);
      else gradeTrace(res.committed);
    } else {
      handleWordLetterCommit(res.committed);
    }
  }
  drawPad();
  e.preventDefault();
});

canvas.addEventListener('pointerup', (e) => {
  if (!canvas.hasPointerCapture(e.pointerId)) return;
  activePointerId = null;
  if (strokeCommitted) {
    strokeCommitted = false;
    decoder.reset();
    return;
  }
  const { x, y } = toLocal(e);
  const res = decoder.pointerUp(x, y);
  if (res.committed?.type === 'letter') {
    if (mode === 'letters') {
      if (phase === 'asking') grade(res.committed);
      else if (drawable()) gradeTrace(res.committed);
    } else {
      handleWordLetterCommit(res.committed);
      if (phase === 'asking' && wordProgress.length > 0 && wordProgress.length < currentWord.slots.length) {
        liftedBetween = true;
        trail = [];
        updateWordProgressNote();
      }
      drawPad();
    }
  } else if (drawable()) {
    if (mode === 'words' && phase === 'asking' && wordProgress.length > 0) {
      // Allow lifting and cleanly resuming mid-word.
      liftedBetween = true;
      trail = [];
      updateWordProgressNote();
      drawPad();
    } else if (mode === 'words' && phase === 'tracing' && traceIndex > 0) {
      trail = [];
      drawPad();
    } else {
      // A space or a stray tap is not an answer. Clear and wait.
      trail = [];
      drawPad();
    }
  }
});

canvas.addEventListener('pointercancel', (e) => {
  if (activePointerId === null || e.pointerId !== activePointerId) return;
  activePointerId = null;
  strokeCommitted = false;
  decoder.reset();
  trail = [];
  drawPad();
});

// Prevent the browser's own scroll/zoom gestures from eating the
// stroke. touch-action in the CSS covers most of it; this covers iOS.
canvas.addEventListener('touchmove', (e) => e.preventDefault(), { passive: false });

// --- grading ---------------------------------------------------------
// committed === null means the learner asked to be shown. That has to
// count as a miss: a letter you had to be told is not a letter you
// know, and letting it slide would inflate the boxes into meaningless.
function grade(committed) {
  const want = current.slot;
  const gotLetter = committed && (layout[committed.sector]?.[committed.direction]?.[committed.crossings - 1] ?? null);
  const exact = !!committed && !committed.capital
    && committed.sector === want.sector
    && committed.direction === want.direction
    && committed.crossings === want.crossings;

  const e = entry(current.letter);
  const ms = Date.now() - askedAt;

  if (exact && !usedHint) {
    e.box = Math.min(5, e.box + 1);
    e.right++;
    e.times.push(ms);
    if (e.times.length > 12) e.times.shift();
  } else if (exact) {
    // Right, but only after peeking. Hold the box: the letter is not
    // recalled yet, it was read.
    e.right++;
  } else {
    e.box = 0;
    e.wrong++;
  }
  e.seen = state.step;
  state.step++;

  answered = { committed, gotLetter, exact };
  phase = 'revealed';
  save();
  render();
}

// The trace step is unscored on purpose: the answer was already given
// away, so credit here would be meaningless, and the learner should be
// free to repeat the motion without consequence. It only says whether
// the stroke matched, so the practice is honest.
function gradeTrace(committed) {
  const want = current.slot;
  const ok = !committed.capital
    && committed.sector === want.sector
    && committed.direction === want.direction
    && committed.crossings === want.crossings;
  phase = ok ? 'traced' : 'tracing';
  $('promptNote').textContent = ok
    ? `that is the motion for ${current.letter} — again, or Next`
    : 'not quite, follow the highlighted path';
  if (!ok) { trail = []; drawPad(); }
}

function startTrace() {
  if (phase !== 'revealed') return;
  phase = 'tracing';
  trail = [];
  traceIndex = 0;
  decoder.reset();
  ghost = computeGhost();
  wordGhost = computeWordGhost();
  $('feedback').className = 'feedback idle';
  $('feedback').innerHTML = '';
  if (mode === 'words') {
    renderWordPrompt();
    $('promptNote').textContent = 'trace the numbered loops in order';
  } else {
    $('promptNote').textContent = 'trace the highlighted path';
  }
  $('traceBtn').hidden = true;
  drawPad();
}

// --- word flow grading -----------------------------------------------
function slotMatches(committed, want) {
  return !!committed && !committed.capital
    && committed.sector === want.sector
    && committed.direction === want.direction
    && committed.crossings === want.crossings;
}

function handleWordLetterCommit(committed) {
  if (!currentWord) return;
  const gotLetter = layout[committed.sector]?.[committed.direction]?.[committed.crossings - 1] ?? null;

  if (phase === 'asking') {
    const idx = wordProgress.length;
    const want = currentWord.slots[idx];
    if (slotMatches(committed, want)) {
      wordProgress.push({ committed, gotLetter, expected: want.letter, ok: true });
      renderWordPrompt();
      if (wordProgress.length >= currentWord.slots.length) {
        strokeCommitted = true;
        decoder.reset();
        gradeWordPass({ unbroken: !liftedBetween });
      } else {
        updateWordProgressNote();
      }
    } else {
      strokeCommitted = true;
      decoder.reset();
      gradeWordMiss(idx, committed, gotLetter);
    }
    return;
  }

  if (phase === 'tracing' || phase === 'traced') {
    const want = currentWord.slots[traceIndex];
    if (slotMatches(committed, want)) {
      traceIndex++;
      renderWordPrompt();
      if (traceIndex >= currentWord.slots.length) {
        phase = 'traced';
        strokeCommitted = true;
        decoder.reset();
        $('promptNote').textContent = `that is the flow for "${currentWord.display}", repeat or Next`;
      } else {
        const nextCh = currentWord.slots[traceIndex].letter;
        $('promptNote').textContent = `${traceIndex}/${currentWord.slots.length} traced, continue to ${traceIndex + 1} (${nextCh})`;
      }
    } else {
      traceIndex = 0;
      trail = [];
      renderWordPrompt();
      $('promptNote').textContent = `missed "${want.letter}", follow the numbered path from 1`;
    }
  }
}

function gradeWordPass({ unbroken }) {
  const e = wordEntry(currentWord.stroke);
  const ms = Date.now() - askedAt;
  if (!usedHint) {
    e.box = Math.min(5, e.box + 1);
    e.right++;
    e.times.push(ms);
    if (e.times.length > 12) e.times.shift();
    if (unbroken) e.unbroken = (e.unbroken ?? 0) + 1;
  } else {
    e.right++;
  }
  e.seen = wordState.step;
  wordState.step++;
  answered = { exact: true, unbroken, committed: true };
  phase = 'revealed';
  saveWords();
  render();
}

function gradeWordMiss(missIndex, committed, gotLetter) {
  const e = wordEntry(currentWord.stroke);
  e.box = 0;
  e.wrong++;
  e.seen = wordState.step;
  wordState.step++;
  answered = { exact: false, missIndex, committed, gotLetter };
  phase = 'revealed';
  saveWords();
  render();
}

function updateWordProgressNote() {
  if (!currentWord) return;
  const done = wordProgress.length;
  const total = currentWord.slots.length;
  const nextCh = currentWord.slots[done]?.letter ?? '';
  const foldedCue = currentWord.display !== currentWord.stroke
    ? ` (strokes: ${currentWord.stroke})`
    : '';
  if (done === 0) {
    $('promptNote').textContent = usedHint
      ? `hint shown, draw "${currentWord.stroke}"${foldedCue}`
      : `flow all ${total} loops without lifting${foldedCue}`;
  } else if (liftedBetween) {
    $('promptNote').textContent = `${done}/${total} done, draw "${nextCh}" to finish`;
  } else {
    $('promptNote').textContent = `${done}/${total} done, keep flowing into "${nextCh}"`;
  }
}

function renderWordPrompt() {
  const el = $('prompt');
  if (!currentWord) return;
  el.className = 'word-prompt';
  const chars = [...currentWord.display];
  const activeIdx = phase === 'asking'
    ? wordProgress.length
    : (phase === 'tracing' || phase === 'traced')
      ? traceIndex
      : -1;
  const missIdx = phase === 'revealed' && answered && !answered.exact && answered.committed
    ? answered.missIndex
    : -1;
  el.innerHTML = chars.map((ch, i) => {
    let cls = 'wch todo';
    if (phase === 'revealed' && answered?.exact) cls = 'wch done';
    else if (i === missIdx) cls = 'wch bad';
    else if (i < activeIdx) cls = 'wch done';
    else if (i === activeIdx) cls = 'wch active';
    return `<span class="${cls}">${ch}</span>`;
  }).join('');
}

// --- rendering -------------------------------------------------------
const median = (xs) => {
  if (!xs.length) return null;
  const s = [...xs].sort((a, b) => a - b);
  return s[Math.floor(s.length / 2)];
};

// The mnemonic, drawn: a mini QWERTY with the target key lit, and a
// separate compass carrying both directions. The compass is kept OUT
// of the keyboard because rays drawn across the keys strike through
// them and read as crossing letters out rather than pointing.
//
// Solid ray = the letter's direction from the QWERTY centre. Dashed
// ray = the direction its stroke leaves the wheel centre. When the two
// nearly agree, the learner can guess the letter instead of recalling
// it, which is the whole advantage urza-layout has.
function qwertyHintSvg(letter, slot) {
  const qa = qwertyAngle(letter);
  if (qa === null) return '';
  const sa = slotAngle(slot.sector, slot.direction);
  const off = fitDegrees(letter, slot.sector, slot.direction);
  const KW = 16, KH = 19, COLP = 17.5, ROWP = 21;
  const kx0 = 4, ky0 = 12;
  const ccx = 216, ccy = 43, cr = 30; // compass
  let keys = '';
  for (const row of QWERTY_ROWS) {
    for (const ch of row) {
      const [gx, gy] = QWERTY_KEYS[ch];
      const x = kx0 + gx * COLP;
      const y = ky0 + gy * ROWP;
      const on = ch === letter;
      keys += `<rect class="key${on ? ' on' : ''}" x="${x.toFixed(1)}" y="${y}" width="${KW}" height="${KH}" rx="3" />` +
        `<text class="keyt${on ? ' on' : ''}" x="${(x + KW / 2).toFixed(1)}" y="${y + KH / 2}" dy=".35em">${ch}</text>`;
    }
  }
  const ray = (a, cls) => {
    const r = (a * Math.PI) / 180;
    return `<line class="${cls}" x1="${ccx}" y1="${ccy}" ` +
      `x2="${(ccx + (cr - 3) * Math.cos(r)).toFixed(1)}" y2="${(ccy + (cr - 3) * Math.sin(r)).toFixed(1)}" />`;
  };
  return `<svg viewBox="0 0 252 88" class="qhint" ` +
    `aria-label="${letter} on QWERTY, ${Math.round(off)} degrees from its wheel stroke direction">` +
    keys +
    `<circle class="qring" cx="${ccx}" cy="${ccy}" r="${cr}" />` +
    ray(qa, 'ray q') + ray(sa, 'ray s') +
    `<circle class="qc" cx="${ccx}" cy="${ccy}" r="2.5" />` +
    `</svg>` +
    `<p class="qcap"><b class="q">${letter}</b> sits ${dirWord(qa)} of the QWERTY centre. ` +
    `<b class="s">Its stroke</b> starts ${dirWord(sa)}. ` +
    (off <= 45
      ? `Same direction, ${Math.round(off)}° apart, so you can guess this one.`
      : `These disagree by ${Math.round(off)}°, so this one needs rote memory.`) +
    `</p>`;
}

function dirWord(angle) {
  const names = ['right', 'lower right', 'below', 'lower left', 'left', 'upper left', 'above', 'upper right'];
  return names[Math.round(((angle % 360) + 360) % 360 / 45) % 8];
}

function render() {
  if (mode === 'words') {
    renderWords();
    return;
  }

  $('prompt').className = '';
  const learning = pool.filter((c) => entry(c.letter).box < MASTERED).length;
  $('level').textContent = `Ring ${state.level}`;
  $('poolCount').textContent = `${pool.length - learning}/${pool.length} solid`;
  $('step').textContent = `${state.step} drawn`;

  const box = $('feedback');
  if (phase === 'asking') {
    $('prompt').textContent = current.letter;
    $('promptNote').textContent = usedHint ? 'shown, draw it anyway' : 'draw this letter';
    box.className = 'feedback idle';
    box.innerHTML = '';
    $('hintBtn').disabled = false;
    $('showBtn').disabled = false;
    $('nextBtn').hidden = true;
    $('traceBtn').hidden = true;
  } else if (phase === 'revealed') {
    const { committed, gotLetter, exact } = answered;
    $('promptNote').textContent = '';
    box.className = `feedback ${exact ? 'ok' : committed ? 'bad' : 'hint'}`;
    const e = entry(current.letter);
    const med = median(e.times);
    let verdict;
    if (!committed) verdict = `Shown. <b>${current.letter}</b> goes back to the start of the pile.`;
    else if (exact && usedHint) verdict = `Right, after the hint. <b>${current.letter}</b> stays in the pile.`;
    else if (exact) verdict = `Right. <b>${current.letter}</b> is now box ${e.box} of 5.`;
    else if (committed.capital) verdict = `That was a capital <b>${gotLetter ?? '?'}</b>: one full loop too many.`;
    else if (gotLetter) verdict = `That typed <b>${gotLetter}</b>, not <b>${current.letter}</b>.`;
    else verdict = `That landed on an empty slot.`;
    box.innerHTML =
      `<p class="verdict">${verdict}</p>` +
      `<div class="reveal">${cardSvg({ letter: current.letter, ...current.slot })}</div>` +
      `<p class="spec">${current.slot.sector} · ${current.slot.direction} · ` +
      `${current.slot.crossings} ${current.slot.crossings === 1 ? 'line' : 'lines'}` +
      (med !== null ? ` · your median ${(med / 1000).toFixed(1)}s` : '') + `</p>` +
      qwertyHintSvg(current.letter, current.slot);
    $('hintBtn').disabled = true;
    $('showBtn').disabled = true;
    $('nextBtn').hidden = false;
    // Offered only after a miss. A learner who drew it right has
    // already made the motion, so tracing would just be busywork.
    $('traceBtn').hidden = exact;
    $('nextBtn').focus({ preventScroll: true });
  }
  renderStats();
}

function joinTagsHtml(word) {
  return `<div class="join-tags">` + word.joins.map((j, i) => {
    const pair = `${word.slots[i].letter}${word.slots[i + 1].letter}`;
    return `<span class="join-tag${j.eight ? ' eight' : ''}">${pair}: ${joinLabel(j)}</span>`;
  }).join('') + `</div>`;
}

function wordHintHtml(word) {
  const activeIdx = Math.min(wordProgress.length, word.slots.length - 1);
  const activeSlot = word.slots[activeIdx];
  const steps = word.slots.map((s, i) =>
    `<li><b>${i + 1}. ${s.letter}</b>: ${s.sector} ${s.direction}, ${s.crossings} ${s.crossings === 1 ? 'line' : 'lines'}</li>`,
  ).join('');
  return `<p class="verdict">Flow guide for <b>${word.display}</b>` +
    (word.display !== word.stroke ? ` (strokes: <b>${word.stroke}</b>)` : '') + `</p>` +
    joinTagsHtml(word) +
    `<ul class="word-steps">${steps}</ul>` +
    qwertyHintSvg(activeSlot.letter, activeSlot) +
    `<button type="button" class="hint-close" id="closeHintBtn">Back to pad</button>`;
}

function renderWords() {
  const learning = wordPool.filter((w) => wordEntry(w.stroke).box < MASTERED).length;
  $('level').textContent = WORD_TIER_NAMES[wordState.level] ?? `Tier ${wordState.level}`;
  $('poolCount').textContent = `${wordPool.length - learning}/${wordPool.length} solid`;
  $('step').textContent = `${wordState.step} drawn`;

  renderWordPrompt();
  const box = $('feedback');
  if (phase === 'asking') {
    updateWordProgressNote();
    box.className = 'feedback idle';
    box.innerHTML = '';
    $('hintBtn').disabled = false;
    $('showBtn').disabled = false;
    $('nextBtn').hidden = true;
    $('traceBtn').hidden = true;
  } else if (phase === 'revealed') {
    const { exact, unbroken, missIndex, committed, gotLetter } = answered;
    $('promptNote').textContent = '';
    box.className = `feedback ${exact ? 'ok' : committed ? 'bad' : 'hint'}`;
    const e = wordEntry(currentWord.stroke);
    const med = median(e.times);
    let verdict;
    if (!committed) {
      verdict = `Shown. <b>${currentWord.display}</b> goes back to box 0.`;
    } else if (exact && usedHint) {
      verdict = `Completed <b>${currentWord.display}</b> after the hint. Box holds at ${e.box}.`;
    } else if (exact && unbroken && currentWord.allEight) {
      verdict = `Unbroken figure-eight flow for <b>${currentWord.display}</b>! Now box ${e.box} of 5.`;
    } else if (exact && unbroken) {
      verdict = `Unbroken flow for <b>${currentWord.display}</b>! Now box ${e.box} of 5.`;
    } else if (exact) {
      verdict = `Right (with a lift). <b>${currentWord.display}</b> is now box ${e.box} of 5.`;
    } else {
      const expected = currentWord.slots[missIndex]?.letter ?? '?';
      if (committed.capital) {
        verdict = `Letter ${missIndex + 1} of <b>${currentWord.display}</b>: capital <b>${gotLetter ?? '?'}</b>, expected <b>${expected}</b>.`;
      } else if (gotLetter) {
        verdict = `Letter ${missIndex + 1} of <b>${currentWord.display}</b>: drew <b>${gotLetter}</b>, expected <b>${expected}</b>.`;
      } else {
        verdict = `Letter ${missIndex + 1} of <b>${currentWord.display}</b> landed on an empty slot, expected <b>${expected}</b>.`;
      }
    }
    const strokeNote = currentWord.display !== currentWord.stroke
      ? `strokes: ${currentWord.stroke} · `
      : '';
    box.innerHTML =
      `<p class="verdict">${verdict}</p>` +
      `<div class="reveal">${wordCardSvg(currentWord.slots, { display: currentWord.display })}</div>` +
      joinTagsHtml(currentWord) +
      `<p class="spec">${strokeNote}${currentWord.eights}/${currentWord.joins.length} figure-eight` +
      (med !== null ? ` · median ${(med / 1000).toFixed(1)}s` : '') + `</p>`;
    $('hintBtn').disabled = true;
    $('showBtn').disabled = true;
    $('nextBtn').hidden = false;
    $('traceBtn').hidden = exact;
    $('nextBtn').focus({ preventScroll: true });
  }
  renderWordStats();
}

function renderWordStats() {
  const rows = wordPool.map((w) => {
    const e = wordEntry(w.stroke);
    const med = median(e.times);
    const cls = e.right + e.wrong === 0 ? 'bnew' : `b${e.box}`;
    const badge = w.allEight ? '8' : `${w.eights}/${w.joins.length}`;
    return `<li class="${cls}" title="${w.display} (${w.stroke}): box ${e.box}, ${e.right} right, ${e.wrong} wrong, ${w.eights}/${w.joins.length} figure-eight">` +
      `<b>${w.display}</b><span>${med === null ? badge : (med / 1000).toFixed(1) + 's'}</span></li>`;
  }).join('');
  $('stats').innerHTML = rows;
}

function renderStats() {
  const rows = allLetters()
    .filter((c) => c.crossings <= state.level)
    .sort((a, b) => freqWeight(b.letter) - freqWeight(a.letter))
    .map((c) => {
      const e = entry(c.letter);
      const med = median(e.times);
      // A letter never attempted is "new", not "failed". Box 0 means
      // both, so untouched letters need their own class or the strip
      // opens as a wall of red on a fresh install.
      const cls = e.right + e.wrong === 0 ? 'bnew' : `b${e.box}`;
      return `<li class="${cls}" title="box ${e.box}, ${e.right} right, ${e.wrong} wrong">` +
        `<b>${c.letter}</b><span>${med === null ? '–' : (med / 1000).toFixed(1) + 's'}</span></li>`;
    }).join('');
  $('stats').innerHTML = rows;
}

// --- turn control ----------------------------------------------------
function ask() {
  if (mode === 'words') {
    askWord();
    return;
  }
  current = pickNext();
  if (!current) return;
  current = { letter: current.letter, slot: { sector: current.sector, direction: current.direction, crossings: current.crossings } };
  usedHint = false;
  answered = null;
  askedAt = Date.now();
  phase = 'asking';
  trail = [];
  ghost = null;
  wordGhost = null;
  decoder.reset();
  drawPad();
  render();
}

function askWord() {
  currentWord = pickNextWord();
  if (!currentWord) return;
  usedHint = false;
  answered = null;
  wordProgress = [];
  liftedBetween = false;
  traceIndex = 0;
  askedAt = Date.now();
  phase = 'asking';
  trail = [];
  ghost = null;
  wordGhost = null;
  decoder.reset();
  drawPad();
  render();
}

function next() {
  if (mode === 'words') {
    const unlocked = maybeUnlockWord();
    askWord();
    if (unlocked) {
      $('promptNote').textContent = `${WORD_TIER_NAMES[wordState.level] ?? 'Next tier'} unlocked`;
    }
    return;
  }
  const unlocked = maybeUnlock();
  ask();
  if (unlocked) {
    $('promptNote').textContent = `Ring ${state.level} unlocked`;
  }
}

$('nextBtn').addEventListener('click', next);
$('hintBtn').addEventListener('click', () => {
  if (phase !== 'asking') return;
  usedHint = true;
  const box = $('feedback');
  box.className = 'feedback hint';
  if (mode === 'words') {
    box.innerHTML = wordHintHtml(currentWord);
    $('closeHintBtn')?.addEventListener('click', () => {
      box.className = 'feedback idle';
      box.innerHTML = '';
      updateWordProgressNote();
    });
  } else {
    box.innerHTML = qwertyHintSvg(current.letter, current.slot);
    $('promptNote').textContent = 'shown, draw it anyway';
  }
  $('hintBtn').disabled = true;
});
$('traceBtn').addEventListener('click', startTrace);
$('showBtn').addEventListener('click', () => {
  if (phase !== 'asking') return;
  if (mode === 'words') gradeWordMiss(wordProgress.length, null, null);
  else grade(null);
});
$('resetBtn').addEventListener('click', () => {
  if (mode === 'words') {
    if (!confirm('Clear word flow progress for this layout?')) return;
    wordState = freshWordState();
    rebuildWordPool();
    saveWords();
    askWord();
    return;
  }
  if (!confirm('Clear all progress for this layout?')) return;
  state = freshState();
  rebuildPool();
  save();
  ask();
});

function setMode(nextMode) {
  if (nextMode !== 'letters' && nextMode !== 'words') return;
  if (mode === nextMode) return;
  mode = nextMode;
  $('modeLetters').setAttribute('aria-pressed', String(mode === 'letters'));
  $('modeWords').setAttribute('aria-pressed', String(mode === 'words'));
  $('hintText').textContent = mode === 'words'
    ? 'Keep your finger down as you pass through the center circle to chain loops into a word. Smooth figure-eight joins unlock first for the active layout, widening to turns, reversals, and longer words as boxes fill.'
    : 'The pad is deliberately blank. Knowing which loop to draw is the hard part of this keyboard, and a visible map practises the easy part instead. Miss one and it comes back soon; get it right and it waits longer. Ring 1 is eight letters and covers most typing, so the next ring unlocks only once these are solid.';
  ask();
}
$('modeLetters').addEventListener('click', () => setMode('letters'));
$('modeWords').addEventListener('click', () => setMode('words'));

// --- boot ------------------------------------------------------------
const layoutEl = $('layoutMode');
for (const [id, def] of Object.entries(LAYOUTS)) layoutEl.add(new Option(def.label, id));

// Start from the keyboard page's saved choice, like cards.js, so the
// drill matches what the user actually types on. Read-only: changing it
// here must not reconfigure the keyboard.
let saved = null;
try { saved = localStorage.getItem('phonekeeb.layout'); } catch {}
layoutEl.value = saved && LAYOUTS[saved] ? saved : DEFAULT_LAYOUT;

function selectLayout() {
  layoutId = layoutEl.value;
  layout = buildLayout(layoutId);
  state = load()[layoutId] ?? freshState();
  wordState = loadWords()[layoutId] ?? freshWordState();
  rebuildPool();
  rebuildWordPool();
  ask();
}
layoutEl.addEventListener('change', selectLayout);

// Sector hues generated from themes.js, as on the cards page, so the
// reveal card can never drift from the main canvas colors.
const hueCss = (scheme) => SECTORS.map((s) => `.hue-${s} { color: ${SECTOR_COLORS[scheme][s]}; }`).join('\n');
const style = document.createElement('style');
style.textContent = `${hueCss('light')}\n@media (prefers-color-scheme: dark) {\n${hueCss('dark')}\n}`;
document.head.appendChild(style);

window.addEventListener('resize', resize);
selectLayout();
resize();
