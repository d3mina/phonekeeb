// Continuous 8pen wheel geometry channel scorer for Predictor({ typoScorer }).
// Pure, DOM-free, Swift-portable, and kept outside engine/ so engine/ stays
// input-method agnostic.
//
// Translates continuous stroke observations emitted by GestureDecoder
// (entryMarginDeg, adjEntrySector, commitMarginDeg, commitBias,
// excursionMinusDeg, excursionPlusDeg, radius, backtrack, gap) into
// per-position letter likelihood ratios relative to the decoded letter,
// then scores candidate prefixes against the rolling word buffer.

import { letterAt } from './layout.js';
import { defaultTypoScorer, withinOneEditPrefix, matchKey } from './engine/index.js';

export const DEFAULT_CHANNEL_CONFIG = Object.freeze({
  commitSigmaDeg: 13,
  entrySigmaDeg: 13,
  radiusRefMult: 2.0,
  radiusScaleMin: 0.85,
  radiusScaleMax: 1.75,
  backtrackSigmaGain: 0.35,
  sameCrossEntryScale: 0.45,
  dirFlipScale: 0.08,
  maxRatio: 0.95,
  minRatio: 1e-4,
  minWordMult: 1e-4,
  cleanGapThreshold: 0.72,
  cleanFallbackMult: 0.0015,
  noisyFallbackMult: 0.005,
  minTypoLen: 2,
});

// Abramowitz & Stegun 7.1.26 error function approximation (max error < 1.5e-7).
function erf(x) {
  const sign = x < 0 ? -1 : 1;
  const ax = Math.abs(x);
  const t = 1 / (1 + 0.3275911 * ax);
  const y = 1 - (((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t)
    * Math.exp(-ax * ax);
  return sign * y;
}

function normalCdf(z) {
  return 0.5 * (1 + erf(z * Math.SQRT1_2));
}

// Likelihood ratio P(crossed wrong side of boundary) / P(stayed on decoded side)
// for a Gaussian angular error with standard deviation sigmaDeg.
export function boundaryTailRatio(marginDeg, sigmaDeg) {
  if (sigmaDeg <= 0) return 0;
  const z = Math.max(0, marginDeg) / sigmaDeg;
  const pWrong = normalCdf(-z);
  const pRight = normalCdf(z);
  return pRight > 0 ? pWrong / pRight : 0;
}

function clamp(v, lo, hi) {
  return v < lo ? lo : v > hi ? hi : v;
}

// Compute per-letter channel likelihood ratios relative to the decoded letter
// (which has ratio 1.0) for one stroke observation from GestureDecoder.
export function strokeDistribution(obs, layout, options = {}) {
  if (!obs || !layout) return null;
  const cfg = options === DEFAULT_CHANNEL_CONFIG ? options : { ...DEFAULT_CHANNEL_CONFIG, ...options };
  const decoded = letterAt(layout, obs.sector, obs.direction, obs.crossings);
  const decodedKey = decoded ? matchKey(decoded) : '';
  const dist = new Map();
  if (decodedKey && decodedKey.length === 1) dist.set(decodedKey, 1);

  const addAlt = (sector, direction, crossings, ratio) => {
    if (crossings < 1 || crossings > 4) return;
    const ch = letterAt(layout, sector, direction, crossings);
    if (!ch) return;
    const key = matchKey(ch);
    if (!key || key.length !== 1 || key === decodedKey) return;
    const r = Math.min(cfg.maxRatio, ratio);
    if (r < cfg.minRatio) return;
    if (r > (dist.get(key) ?? 0)) dist.set(key, r);
  };

  const dz = obs.deadZoneRadius > 0 ? obs.deadZoneRadius : 40;
  const effRadius = obs.commitRadius > 0
    ? obs.commitRadius
    : (obs.maxRadius > 0 ? obs.maxRadius : dz * cfg.radiusRefMult);
  const radiusScale = clamp(
    (dz * cfg.radiusRefMult) / Math.max(dz, effRadius),
    cfg.radiusScaleMin,
    cfg.radiusScaleMax,
  );
  const backtrack = obs.backtrack > 0 ? obs.backtrack : 0;
  const sigmaCommit = cfg.commitSigmaDeg * radiusScale * (1 + cfg.backtrackSigmaGain * backtrack);
  const sigmaEntry = cfg.entrySigmaDeg * radiusScale;

  // E1: crossing count off by -1 or +1 along the same sector and direction.
  const exMinus = obs.excursionMinusDeg !== undefined
    ? obs.excursionMinusDeg
    : (obs.commitBias < 0 ? (obs.commitMarginDeg ?? 45) : 90 - (obs.commitMarginDeg ?? 45));
  const exPlus = obs.excursionPlusDeg !== undefined
    ? obs.excursionPlusDeg
    : (obs.commitBias > 0 ? (obs.commitMarginDeg ?? 45) : 90 - (obs.commitMarginDeg ?? 45));
  if (obs.crossings > 1) {
    addAlt(obs.sector, obs.direction, obs.crossings - 1, boundaryTailRatio(exMinus, sigmaCommit));
  }
  if (obs.crossings < 4) {
    addAlt(obs.sector, obs.direction, obs.crossings + 1, boundaryTailRatio(exPlus, sigmaCommit));
  }

  // E2: entry sector slip across the nearest diagonal arm.
  const entryRatio = boundaryTailRatio(obs.entryMarginDeg ?? 45, sigmaEntry);
  if (obs.adjEntrySector && entryRatio >= cfg.minRatio) {
    // Correlated slip: same landing sector, so crossing count shifts by -entryBias.
    const signed = obs.direction === 'CW' ? obs.crossings : -obs.crossings;
    const entryBias = obs.entryBias ?? 0;
    if (entryBias !== 0) {
      const altSigned = signed - entryBias;
      const altK = Math.abs(altSigned);
      if (altK >= 1 && altK <= 4) {
        const altDir = altSigned > 0 ? 'CW' : 'CCW';
        addAlt(obs.adjEntrySector, altDir, altK, entryRatio);
      }
    }
    // Rotated-hand slip: adjacent entry sector with the same crossing count.
    addAlt(obs.adjEntrySector, obs.direction, obs.crossings, entryRatio * cfg.sameCrossEntryScale);
  }

  // E3: backtrack wobble near the entry arm flips direction at crossing 1.
  if (backtrack > 0 && obs.crossings === 1) {
    const oppDir = obs.direction === 'CW' ? 'CCW' : 'CW';
    addAlt(obs.sector, oppDir, 1, cfg.dirFlipScale * Math.min(1, backtrack));
  }

  return dist;
}

// Rolling stroke-observation buffer aligned with the active currentWord prefix.
// main.js feeds letter commits via push(letter, commit.obs), deletes via pop(n)
// or syncWord(currentWord), and word resets / caret moves via reset() or
// syncWord(currentWord).
export class GestureWordBuffer {
  constructor() {
    this._chars = [];
    this._obs = [];
    this._version = 0;
  }

  get length() {
    return this._chars.length;
  }

  get prefix() {
    return this._chars.join('');
  }

  get observations() {
    return this._obs;
  }

  get version() {
    return this._version;
  }

  push(char, obs = null) {
    if (!char) return;
    const key = matchKey(char);
    if (!key) return;
    for (let i = 0; i < key.length; i++) {
      this._chars.push(key[i]);
      this._obs.push(i === 0 ? obs : null);
    }
    this._version++;
  }

  pop(n = 1) {
    const k = Math.min(Math.max(0, Math.floor(n)), this._chars.length);
    if (k === 0) return;
    this._chars.length -= k;
    this._obs.length -= k;
    this._version++;
  }

  reset() {
    if (this._chars.length === 0) return;
    this._chars.length = 0;
    this._obs.length = 0;
    this._version++;
  }

  clear() {
    this.reset();
  }

  // Reconcile the buffer with currentWord from parseTextContext(typedText, caret).
  // Truncates on backspace/delete and resets when caret moves or text diverges.
  syncWord(word) {
    const key = word ? matchKey(word) : '';
    if (!key) {
      this.reset();
      return;
    }
    const cur = this.prefix;
    if (cur === key) return;
    if (cur.startsWith(key)) {
      this._chars.length = key.length;
      this._obs.length = key.length;
      this._version++;
      return;
    }
    this.reset();
  }
}

// Build a typoScorer callback for new Predictor(sources, { typoScorer }).
export function createGestureTypoScorer(config = {}) {
  const {
    layout: staticLayout = null,
    getLayout = null,
    buffer = null,
    getObservations = null,
    fallbackScorer = defaultTypoScorer,
    ...rest
  } = config;
  const cfg = { ...DEFAULT_CHANNEL_CONFIG, ...rest };

  // Per-predict() cache so the ~6,000 candidate checks share one set of
  // position distributions with zero inner-loop allocations.
  let cachePrefix = null;
  let cacheLayout = null;
  let cacheVersion = -1;
  let cacheObsRef = null;
  let cacheObsLen = -1;
  let cacheDists = null;
  let cacheHasObs = false;
  let cacheFallbackMult = cfg.noisyFallbackMult;

  function resolveLayout() {
    return typeof getLayout === 'function' ? getLayout() : staticLayout;
  }

  function resolveObs() {
    if (buffer) return { obs: buffer.observations, version: buffer.version };
    if (typeof getObservations === 'function') {
      const obs = getObservations();
      return { obs, version: -1 };
    }
    return { obs: null, version: -1 };
  }

  function prepareCache(typedPrefix, layout, obs, version) {
    const sameKey = cachePrefix === typedPrefix
      && cacheLayout === layout
      && (version >= 0
        ? cacheVersion === version
        : (cacheObsRef === obs && cacheObsLen === obs.length));
    if (sameKey) return;

    cachePrefix = typedPrefix;
    cacheLayout = layout;
    cacheVersion = version;
    cacheObsRef = obs;
    cacheObsLen = obs.length;

    const n = typedPrefix.length;
    const dists = new Array(n);
    let hasObs = false;
    let minGap = 1;
    for (let i = 0; i < n; i++) {
      const o = obs[i];
      if (o) {
        hasObs = true;
        dists[i] = strokeDistribution(o, layout, cfg);
        const g = typeof o.gap === 'number' ? o.gap : 1;
        if (g < minGap) minGap = g;
      } else {
        dists[i] = null;
      }
    }
    cacheDists = dists;
    cacheHasObs = hasObs;
    if (minGap >= cfg.cleanGapThreshold) {
      cacheFallbackMult = cfg.cleanFallbackMult;
    } else {
      const uncertainty = 1 - Math.max(0, minGap) / Math.max(1e-6, cfg.cleanGapThreshold);
      cacheFallbackMult = cfg.cleanFallbackMult
        + uncertainty * (cfg.noisyFallbackMult - cfg.cleanFallbackMult);
    }
  }

  return function gestureTypoScorer(candidateKey, typedPrefix, candidateWord) {
    const n = typedPrefix.length;
    if (n < cfg.minTypoLen) return 0;

    const layout = resolveLayout();
    const { obs, version } = resolveObs();
    if (!layout || !obs || obs.length !== n) {
      return fallbackScorer(candidateKey, typedPrefix, candidateWord);
    }

    prepareCache(typedPrefix, layout, obs, version);
    if (!cacheHasObs) {
      return fallbackScorer(candidateKey, typedPrefix, candidateWord);
    }

    let best = 0;
    if (candidateKey.length >= n) {
      let geoMult = 1;
      let mismatches = 0;
      let geoOk = true;
      for (let i = 0; i < n; i++) {
        const cCh = candidateKey[i];
        if (cCh === typedPrefix[i]) continue;
        mismatches++;
        const dist = cacheDists[i];
        const r = dist ? dist.get(cCh) : undefined;
        if (r === undefined) {
          geoOk = false;
          break;
        }
        geoMult *= r;
        if (geoMult < cfg.minWordMult) {
          geoOk = false;
          break;
        }
      }
      if (geoOk && mismatches > 0) {
        best = Math.min(cfg.maxRatio, geoMult);
      }
    }

    if (best < cacheFallbackMult && withinOneEditPrefix(candidateKey, typedPrefix, true, 3)) {
      best = cacheFallbackMult;
    }

    return best;
  };
}
