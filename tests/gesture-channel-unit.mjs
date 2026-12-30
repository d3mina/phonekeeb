// Unit tests for GestureDecoder continuous stroke observations and
// gesture-channel.js continuous 8pen wheel geometry scorer.
// Plain Node, no browser. Run: node tests/gesture-channel-unit.mjs

import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { GestureDecoder, commitFor, angleToSector } from '../phone/gesture-decoder.js';
import { letterAt, slotOf } from '../phone/layout.js';
import { buildLayout } from '../phone/layouts.js';
import { Predictor, defaultTypoScorer } from '../engine/index.js';
import {
  GestureWordBuffer,
  strokeDistribution,
  createGestureTypoScorer,
  boundaryTailRatio,
  DEFAULT_CHANNEL_CONFIG,
} from '../phone/gesture-channel.js';

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const urza = buildLayout('urza-layout');
const orig = buildLayout('original-8pen');

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

const CENTER = { x: 200, y: 200 };
const DZ = 40;
const pt = (deg, r = 90) => [
  CENTER.x + r * Math.cos((deg * Math.PI) / 180),
  CENTER.y + r * Math.sin((deg * Math.PI) / 180),
];

function runArc(startDeg, endDeg, r = 90, { liftOutside = false } = {}) {
  const d = new GestureDecoder({ center: CENTER, deadZoneRadius: DZ });
  const steps = Math.max(8, Math.ceil(Math.abs(endDeg - startDeg) / 10));
  d.pointerDown(CENTER.x, CENTER.y);
  d.pointerMove(...pt(startDeg, r));
  for (let i = 1; i <= steps; i++) {
    const deg = startDeg + ((endDeg - startDeg) * i) / steps;
    d.pointerMove(...pt(deg, r));
  }
  if (liftOutside) {
    return d.pointerUp(...pt(endDeg, r)).committed;
  }
  const res = d.pointerMove(CENTER.x, CENTER.y);
  d.pointerUp(CENTER.x, CENTER.y);
  return res.committed;
}

// 1. Decoder geometry observations.
{
  const cleanCw = runArc(90, 180, 90); // S -> W (S, CW, 1)
  check('clean CW commit preserves core fields',
    cleanCw?.type === 'letter' && cleanCw.sector === 'S' && cleanCw.direction === 'CW'
      && cleanCw.crossings === 1 && cleanCw.capital === false,
    JSON.stringify(cleanCw));
  check('clean CW entryMarginDeg near 45',
    cleanCw.obs.entryMarginDeg >= 44 && cleanCw.obs.entryMarginDeg <= 45.1,
    `got ${cleanCw.obs.entryMarginDeg}`);
  check('clean CW commitMarginDeg near 45',
    cleanCw.obs.commitMarginDeg >= 44 && cleanCw.obs.commitMarginDeg <= 45.1,
    `got ${cleanCw.obs.commitMarginDeg}`);
  check('clean CW backtrack is 0 and gap >= 0.95',
    cleanCw.obs.backtrack === 0 && cleanCw.obs.gap >= 0.95,
    `bt=${cleanCw.obs.backtrack} gap=${cleanCw.obs.gap}`);

  const cleanCcw = runArc(270, 180, 90); // N -> W (N, CCW, 1)
  check('clean CCW commit has high gap',
    cleanCcw.sector === 'N' && cleanCcw.direction === 'CCW' && cleanCcw.crossings === 1
      && cleanCcw.obs.gap >= 0.95,
    JSON.stringify(cleanCcw.obs));

  // Entry graze near 45 deg arm (S side, 4 deg from E).
  const entryGrazeCcw = runArc(49, 180, 90);
  check('entry graze CCW arm reports ~4 deg margin and adjEntrySector E',
    entryGrazeCcw.sector === 'S' && entryGrazeCcw.obs.adjEntrySector === 'E'
      && entryGrazeCcw.obs.entryBias === -1
      && entryGrazeCcw.obs.entryMarginDeg >= 3.5 && entryGrazeCcw.obs.entryMarginDeg <= 4.5,
    JSON.stringify(entryGrazeCcw.obs));
  check('entry graze lowers gap below 0.3', entryGrazeCcw.obs.gap < 0.3, `gap=${entryGrazeCcw.obs.gap}`);

  // Entry graze near 135 deg arm (S side, 4 deg from W).
  const entryGrazeCw = runArc(131, 180, 90);
  check('entry graze CW arm reports ~4 deg margin and adjEntrySector W',
    entryGrazeCw.sector === 'S' && entryGrazeCw.obs.adjEntrySector === 'W'
      && entryGrazeCw.obs.entryBias === 1
      && entryGrazeCw.obs.entryMarginDeg >= 3.5 && entryGrazeCw.obs.entryMarginDeg <= 4.5,
    JSON.stringify(entryGrazeCw.obs));

  // Commit graze toward k - 1 (CW: 4 deg past 135 deg arm into W).
  const commitMinus = runArc(90, 139, 90);
  check('CW commit graze toward k-1 reports commitBias=-1 and small excursionMinusDeg',
    commitMinus.crossings === 1 && commitMinus.obs.commitBias === -1
      && commitMinus.obs.commitMarginDeg <= 5 && commitMinus.obs.excursionMinusDeg <= 5
      && commitMinus.obs.excursionPlusDeg >= 85,
    JSON.stringify(commitMinus.obs));

  // Commit graze toward k + 1 (CW: 4 deg before 225 deg arm).
  const commitPlus = runArc(90, 221, 90);
  check('CW commit graze toward k+1 reports commitBias=+1 and small excursionPlusDeg',
    commitPlus.crossings === 1 && commitPlus.obs.commitBias === 1
      && commitPlus.obs.commitMarginDeg <= 5 && commitPlus.obs.excursionPlusDeg <= 5
      && commitPlus.obs.excursionMinusDeg >= 85,
    JSON.stringify(commitPlus.obs));

  // Commit graze CCW toward k + 1 (N CCW 1 lands in W [135, 225); 139 is 4 deg from k+1 arm 135).
  const ccwCommitPlus = runArc(270, 139, 90);
  check('CCW commit graze toward k+1 reports commitBias=+1 and small excursionPlusDeg',
    ccwCommitPlus.direction === 'CCW' && ccwCommitPlus.crossings === 1
      && ccwCommitPlus.obs.commitBias === 1
      && ccwCommitPlus.obs.excursionPlusDeg <= 5 && ccwCommitPlus.obs.excursionMinusDeg >= 85,
    JSON.stringify(ccwCommitPlus.obs));

  // Backtrack tracking: cross 2 arms (S -> W -> N), then return to W and center.
  const dBt = new GestureDecoder({ center: CENTER, deadZoneRadius: DZ });
  dBt.pointerDown(CENTER.x, CENTER.y);
  for (let deg = 90; deg <= 270; deg += 10) dBt.pointerMove(...pt(deg, 90));
  for (let deg = 270; deg >= 180; deg -= 10) dBt.pointerMove(...pt(deg, 90));
  const btCommit = dBt.pointerMove(CENTER.x, CENTER.y).committed;
  check('backtrack stroke records backtrack=1 and reduces gap',
    btCommit.crossings === 1 && btCommit.obs.backtrack === 1 && btCommit.obs.gap <= 0.66,
    JSON.stringify(btCommit.obs));

  // Lifting outside center also attaches obs.
  const liftCommit = runArc(90, 180, 90, { liftOutside: true });
  check('pointerUp outside center attaches obs',
    liftCommit?.type === 'letter' && liftCommit.obs?.gap >= 0.95,
    JSON.stringify(liftCommit));

  // commitFor and angleToSector remain unchanged.
  const pureCommit = commitFor('S', 1);
  check('commitFor keeps exact legacy shape without obs',
    JSON.stringify(pureCommit) === JSON.stringify({
      type: 'letter', sector: 'S', direction: 'CW', crossings: 1, capital: false,
    }),
    JSON.stringify(pureCommit));
  check('angleToSector unchanged', angleToSector(90) === 'S' && angleToSector(0) === 'E');
}

// 2. Stroke distribution and radius scaling.
{
  // In urza-layout, N CCW = ['t', 'r', 'w', null].
  const cleanR = runArc(270, 90, 90); // N CCW 2 = 'r'
  const cleanDist = strokeDistribution(cleanR.obs, urza);
  check('clean stroke distribution has decoded=1 and negligible neighbors',
    cleanDist.get('r') === 1 && (cleanDist.get('t') ?? 0) < 0.005 && (cleanDist.get('w') ?? 0) < 0.005,
    JSON.stringify([...cleanDist.entries()]));

  // Graze N CCW 2 ('r') just past 135 deg arm (at 131 deg -> 4 deg from k-1='t').
  const grazeRtoT = runArc(270, 131, 90);
  check('grazed N CCW 2 decodes as r', letterAt(urza, grazeRtoT.sector, grazeRtoT.direction, grazeRtoT.crossings) === 'r');
  const grazeDist = strokeDistribution(grazeRtoT.obs, urza);
  check('+-1 crossing graze gives high likelihood ratio to grazed neighbor t (>0.4)',
    (grazeDist.get('t') ?? 0) > 0.4 && (grazeDist.get('w') ?? 0) < 0.005,
    JSON.stringify([...grazeDist.entries()]));

  // Adjacent-sector entry graze: intended 't' (N CCW 1: enter N, land W).
  // Suppose finger entered E just across the 315 deg arm (at 319 deg, 4 deg from N),
  // then swept CCW into W -> decoded (E, CCW, 2) = 'l' in urza-layout!
  // Correlated slip: adjEntrySector = 'N', entryBias = -1, signed = -2 -> altSigned = -2 - (-1) = -1 -> (N, CCW, 1) = 't'!
  const entrySlip = runArc(319, 180, 90);
  const decodedEntrySlip = letterAt(urza, entrySlip.sector, entrySlip.direction, entrySlip.crossings);
  check('entry graze across 315 deg arm decodes as E CCW 2 (l)',
    entrySlip.sector === 'E' && entrySlip.direction === 'CCW' && entrySlip.crossings === 2 && decodedEntrySlip === 'l',
    JSON.stringify({ sector: entrySlip.sector, dir: entrySlip.direction, k: entrySlip.crossings, ch: decodedEntrySlip }));
  const entryDist = strokeDistribution(entrySlip.obs, urza);
  check('adjacent-sector entry graze gives high ratio to correlated letter t (>0.4)',
    (entryDist.get('t') ?? 0) > 0.4,
    JSON.stringify([...entryDist.entries()]));

  // Tight radius increases uncertainty compared to wide radius at same 12 deg margin.
  const tightStroke = runArc(270, 123, 52); // 12 deg past 135 arm, tight radius 52 px
  const wideStroke = runArc(270, 123, 140); // 12 deg past 135 arm, wide radius 140 px
  const tightT = strokeDistribution(tightStroke.obs, urza).get('t') ?? 0;
  const wideT = strokeDistribution(wideStroke.obs, urza).get('t') ?? 0;
  check('tight radius yields higher alternative likelihood than wide radius',
    tightT > wideT * 1.2,
    `tight=${tightT.toFixed(4)} wide=${wideT.toFixed(4)}`);

  check('boundaryTailRatio is monotonic in margin',
    boundaryTailRatio(2, 10) > boundaryTailRatio(10, 10) && boundaryTailRatio(10, 10) > boundaryTailRatio(30, 10));
}

// 3. GestureWordBuffer lifecycle.
{
  const buf = new GestureWordBuffer();
  const s1 = runArc(90, 180, 90); // 's'
  const s2 = runArc(270, 180, 90); // 't'
  const v0 = buf.version;
  buf.push('s', s1.obs);
  buf.push('T', s2.obs);
  check('buffer folds case and tracks length + version',
    buf.prefix === 'st' && buf.length === 2 && buf.version > v0 && buf.observations[1] === s2.obs);

  buf.syncWord('st');
  const vSame = buf.version;
  buf.syncWord('s'); // backspace truncated
  check('syncWord truncates on prefix delete',
    buf.prefix === 's' && buf.length === 1 && buf.version > vSame);

  buf.syncWord('other'); // caret moved into another word
  check('syncWord resets on unrelated word', buf.length === 0 && buf.prefix === '');

  buf.push('a', s1.obs);
  buf.push('b', s2.obs);
  buf.pop(1);
  check('pop removes trailing observation', buf.prefix === 'a' && buf.length === 1);
  buf.reset();
  check('reset empties buffer', buf.length === 0);
}

// 4. createGestureTypoScorer fallback, margin adaptivity, and 2-slip recovery.
{
  const buf = new GestureWordBuffer();
  let activeLayout = urza;
  const scorer = createGestureTypoScorer({ getLayout: () => activeLayout, buffer: buf });

  // Empty buffer -> exact fallback to defaultTypoScorer.
  check('empty buffer falls back to defaultTypoScorer',
    scorer('the', 'rhe', 'the') === defaultTypoScorer('the', 'rhe', 'the'));

  // Length mismatch -> exact fallback to defaultTypoScorer.
  buf.push('r', runArc(270, 131, 90).obs);
  check('length mismatch falls back to defaultTypoScorer',
    scorer('the', 'rhe', 'the') === defaultTypoScorer('the', 'rhe', 'the'));

  // All-null observations -> exact fallback to defaultTypoScorer.
  buf.reset();
  buf.push('r', null);
  buf.push('h', null);
  buf.push('e', null);
  check('all-null observations fall back to defaultTypoScorer',
    scorer('the', 'rhe', 'the') === defaultTypoScorer('the', 'rhe', 'the'));

  // Clean strokes give stricter non-geometric fallback than flat 0.005.
  buf.reset();
  const cleanS = runArc(90, 180, 90).obs; // urza 's'
  const cleanO = runArc(0, 90, 90).obs;   // urza 'o'
  buf.push('s', cleanS);
  buf.push('o', cleanO);
  const cleanUnrelated = scorer('to', 'so', 'to');
  check('clean strokes give lower non-geometric fallback than flat 0.005',
    cleanUnrelated === DEFAULT_CHANNEL_CONFIG.cleanFallbackMult && cleanUnrelated < 0.005,
    `got ${cleanUnrelated}`);

  // Dynamic layout switching via getLayout.
  activeLayout = orig;
  buf.reset();
  // In original-8pen, S CW = ['e', 'l', 'p', 'q']. Graze 'l' (S CW 2) toward k-1='e' (229 deg, 4 deg past 225 arm).
  const origGrazeLtoE = runArc(90, 229, 90).obs;
  const origCleanN = runArc(180, 0, 90).obs; // W CCW 2 = 'n'
  buf.push('l', origGrazeLtoE);
  buf.push('n', origCleanN);
  check('getLayout respects switched layout (original-8pen l->e graze)',
    scorer('en', 'ln', 'en') > 0.4,
    `got ${scorer('en', 'ln', 'en')}`);
  activeLayout = urza;

  // 2-slip geometric recovery in one prefix (both positions grazed boundaries).
  buf.reset();
  const g1 = runArc(270, 131, 90).obs; // 'r' grazed from 't' (N CCW 2->1)
  const g2 = runArc(0, 139, 90).obs;   // E CW 2 = 'h' grazed from 'o' (E CW 1)
  buf.push('r', g1);
  buf.push('h', g2);
  const twoSlipScore = scorer('to', 'rh', 'to');
  check('2-position boundary graze recovers multi-slip prefix where defaultTypoScorer returns 0',
    twoSlipScore > 0.15 && defaultTypoScorer('to', 'rh', 'to') === 0,
    `geo=${twoSlipScore} default=${defaultTypoScorer('to', 'rh', 'to')}`);
}

// 5. Integration with new Predictor(..., { typoScorer }).
{
  const words = [
    ['the', 10000],
    ['there', 3000],
    ['rhetoric', 200],
    ['rheumatism', 50],
    ['she', 4000],
    ['some', 5000],
    ['home', 4500],
    ['come', 4200],
    ['time', 6000],
    ['line', 2500],
    ['live', 2400],
  ];
  const sources = [{ id: 'en', words, bigrams: {} }];
  const buf = new GestureWordBuffer();
  const geoScorer = createGestureTypoScorer({ layout: urza, buffer: buf });
  const basePred = new Predictor(sources, { typoScorer: defaultTypoScorer });
  const geoPred = new Predictor(sources, { typoScorer: geoScorer });

  // Case A: 't' grazed into 'r' (N CCW 2, 3 deg past arm) -> typed "rhe".
  // Base Predictor has exact match "rhetoric" (score ~200/sum) vs "the" (0.005 * 10000/sum = 50/sum),
  // so flat defaultTypoScorer ranks "rhetoric" #1 instead of "the"!
  // Geo Predictor gives "the" mult > 0.5 -> 5000/sum >> 200/sum -> ranks "the" #1!
  buf.reset();
  const grazeTtoR = runArc(270, 132, 90); // 3 deg past 135 arm -> 'r', grazed from 't'
  const cleanH = runArc(0, 180, 90);      // E CW 2 = 'h'
  const cleanE = runArc(180, 270, 90);    // W CW 1 = 'e'
  buf.push('r', grazeTtoR.obs);
  buf.push('h', cleanH.obs);
  buf.push('e', cleanE.obs);
  const baseTop = basePred.predict('rhe', 5);
  const geoTop = geoPred.predict('rhe', 5);
  check('Predictor + geoScorer recovers boundary-grazed "the" at #1 over exact "rhetoric"',
    baseTop[0] === 'rhetoric' && geoTop[0] === 'the',
    `base=${JSON.stringify(baseTop)} geo=${JSON.stringify(geoTop)}`);

  // Case B: Clean "rhe" stroke (no boundary graze) keeps exact "rhetoric" #1!
  buf.reset();
  const cleanR = runArc(270, 90, 90); // clean center of S for N CCW 2 = 'r'
  buf.push('r', cleanR.obs);
  buf.push('h', cleanH.obs);
  buf.push('e', cleanE.obs);
  const cleanGeoTop = geoPred.predict('rhe', 5);
  check('Predictor + geoScorer keeps exact "rhetoric" #1 on clean strokes',
    cleanGeoTop[0] === 'rhetoric',
    `cleanGeo=${JSON.stringify(cleanGeoTop)}`);

  // Case C: Adjacent-sector entry graze: intended "time", 't' (N CCW 1) grazed across 315 arm
  // into E -> decoded 'l' (E CCW 2) -> typed "lim".
  // Exact "line"/"live" do not match "lim", while "time" is 1 entry-slip away.
  buf.reset();
  const entrySlipTtoL = runArc(318, 180, 90); // 3 deg past 315 arm -> 'l', correlated adj 't'
  const cleanI = runArc(0, -90, 90);          // E CCW 1 = 'i'
  const cleanM = runArc(90, -90, 90);         // S CCW 2 = 'm'
  buf.push('l', entrySlipTtoL.obs);
  buf.push('i', cleanI.obs);
  buf.push('m', cleanM.obs);
  const entryGeoTop = geoPred.predict('lim', 5);
  check('Predictor + geoScorer recovers adjacent-sector entry slip "lim" -> "time" at #1',
    entryGeoTop[0] === 'time',
    `entryGeo=${JSON.stringify(entryGeoTop)}`);
}

// 6. Purity guard: zero DOM globals in gesture-decoder.js and gesture-channel.js.
for (const file of ['gesture-decoder.js', 'gesture-channel.js']) {
  const src = readFileSync(path.join(rootDir, 'phone', file), 'utf8')
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/^\s*\/\/.*$/gm, '');
  const bad = src.match(/\b(?:window|document|localStorage|HTMLElement|canvas|navigator)\b/g);
  check(`${file} is pure and DOM-free`, !bad, bad ? bad.join(', ') : '');
}

process.exit(failures ? 1 : 0);
