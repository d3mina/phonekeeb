// Standalone QWERTY playground over engine/index.js.
// Zero 8pen wheel UI or gesture dependencies: this host wires a regular
// <textarea> to the DOM-free prediction, neural LM, personalization, and
// session modules, using the same localStorage and IndexedDB keys as
// main.js and dictionary.html.

import {
  Predictor, PersonalModel, LearnTracker,
  parseTextContext, applyAcceptedSuggestion,
  addWordsChunked, attachNeuralModels, loadMiniLM,
} from './engine/index.js';
import { getPersonalLmRecord, readPersonalLmStamp } from './personal-lm-store.js';
import { WORDS as WORDS_EN } from './engine/data/words-en.js';
import { WORDS as WORDS_CS } from './engine/data/words-cs.js';
import { BIGRAMS as BIGRAMS_EN } from './engine/data/bigrams-en.js';
import { BIGRAMS as BIGRAMS_CS } from './engine/data/bigrams-cs.js';

const BUILD = new URL(import.meta.url).searchParams.get('v') ?? '?';
const ALLOWED_LIMITS = new Set([6, 9, 10, 12]);
const DEFAULT_LIMIT = 9;

// Same storage keys as main.js and dictionary.html so imported personal
// dictionaries, personal neural .bin models, and model toggles carry over.
const PERSONAL_KEY = 'phonekeeb.personal';
const LEARN_KEY = 'phonekeeb.learn';
const TRIGRAMS_KEY = 'phonekeeb.trigrams';
const NEURAL_KEY = 'phonekeeb.neuralLm';
const LM_STAMP_KEY = 'phonekeeb.personalLmStamp';
const SCORES_KEY = 'phonekeeb.qwerty.scores';
const LIMIT_KEY = 'phonekeeb.qwerty.limit';
const CONTROLS_OPEN_KEY = 'phonekeeb.qwerty.controlsOpen';

const editor = document.getElementById('editor');
const suggestionsEl = document.getElementById('suggestions');
const personalBadge = document.getElementById('personalBadge');
const lmBadge = document.getElementById('lmBadge');
const vocabBadge = document.getElementById('vocabBadge');
const settingsToggle = document.getElementById('settingsToggle');
const settingsPanel = document.getElementById('settingsPanel');
const chipLimitEl = document.getElementById('chipLimit');
const showScoresEl = document.getElementById('showScores');
const neuralLmEl = document.getElementById('neuralLm');
const trigramsEl = document.getElementById('trigrams');
const learnTypingEl = document.getElementById('learnTyping');
const copyButton = document.getElementById('copyText');
const clearButton = document.getElementById('clearText');
const langMeta = document.getElementById('langMeta');
const perfMeta = document.getElementById('perfMeta');
const infoPopover = document.getElementById('infoPopover');
const infoPopoverTitle = document.getElementById('infoPopoverTitle');
const infoPopoverBody = document.getElementById('infoPopoverBody');
const infoPopoverDetail = document.getElementById('infoPopoverDetail');

const predictor = new Predictor([
  { id: 'en', words: WORDS_EN, bigrams: BIGRAMS_EN },
  { id: 'cs', words: WORDS_CS, bigrams: BIGRAMS_CS },
]);

function readBool(key, fallback) {
  try {
    const raw = localStorage.getItem(key);
    if (raw === null) return fallback;
    return raw !== '0';
  } catch {
    return fallback;
  }
}

function writeBool(key, value) {
  try { localStorage.setItem(key, value ? '1' : '0'); } catch {}
}

function readLimit() {
  try {
    const n = Number(localStorage.getItem(LIMIT_KEY));
    if (ALLOWED_LIMITS.has(n)) return n;
  } catch {}
  return DEFAULT_LIMIT;
}

function loadPersonal() {
  let model;
  try {
    model = new PersonalModel(JSON.parse(localStorage.getItem(PERSONAL_KEY) ?? 'null'));
  } catch {
    model = new PersonalModel(null);
  }
  model.ageIfDue();
  return model;
}

let personal = loadPersonal();
predictor.setPersonal(personal);

function writePersonal(model = personal) {
  try { localStorage.setItem(PERSONAL_KEY, JSON.stringify(model)); } catch {}
}

let suggestionLimit = readLimit();
let showScores = readBool(SCORES_KEY, true);
let learnEnabled = readBool(LEARN_KEY, true);
let trigramsEnabled = readBool(TRIGRAMS_KEY, true);
let neuralEnabled = readBool(NEURAL_KEY, true);
// Collapsed by default so the typing dock owns the screen; persists once opened.
let controlsOpen = readBool(CONTROLS_OPEN_KEY, false);

showScoresEl.checked = showScores;
learnTypingEl.checked = learnEnabled;
trigramsEl.checked = trigramsEnabled;
neuralLmEl.checked = neuralEnabled;

function applyLimitUi(n) {
  suggestionsEl.dataset.limit = String(n);
  for (const btn of chipLimitEl.querySelectorAll('button[data-limit]')) {
    btn.setAttribute('aria-pressed', String(Number(btn.dataset.limit) === n));
  }
}
applyLimitUi(suggestionLimit);

function applyControlsOpen(open) {
  settingsPanel.hidden = !open;
  settingsToggle.setAttribute('aria-expanded', String(open));
}
applyControlsOpen(controlsOpen);

const learnTracker = new LearnTracker(personal, {
  enabled: learnEnabled,
  saveEvery: 20,
  onDirty: () => renderPersonalStatus(),
  onSave: writePersonal,
});

// ------------------------------------------------------------ status UI

let extState = 'loading'; // 'loading' | 'ready' | 'failed'
let triState = trigramsEnabled ? 'loading' : 'off'; // 'off' | 'loading' | 'ready' | 'failed'
let lmState = neuralEnabled ? 'loading' : 'off'; // 'off' | 'loading' | 'ready' | 'failed'
let lmSource = 'stock'; // 'stock' | 'personal' | 'personal-en' | 'personal-cs'
let extError = '';
let triError = '';
let lmError = '';

function renderPersonalStatus() {
  const s = personal.stats();
  const hasPersonal = s.words > 0 || s.pinned > 0 || s.blocked > 0;
  document.body.dataset.personalWords = String(s.words);
  if (hasPersonal) {
    personalBadge.dataset.state = 'personal';
    personalBadge.textContent = `Personal: ${s.words.toLocaleString()}`;
  } else {
    personalBadge.dataset.state = 'stock';
    personalBadge.textContent = 'Personal: empty';
  }
  refreshActivePopover();
}

function renderLmStatus() {
  if (lmState === 'off') {
    lmBadge.dataset.state = 'off';
    lmBadge.textContent = 'LM: off';
  } else if (lmState === 'loading') {
    lmBadge.dataset.state = 'loading';
    lmBadge.textContent = 'LM: loading...';
  } else if (lmState === 'failed') {
    lmBadge.dataset.state = 'error';
    lmBadge.textContent = 'LM: failed';
  } else if (lmSource === 'personal') {
    lmBadge.dataset.state = 'personal';
    lmBadge.textContent = 'LM: personal';
  } else if (lmSource === 'personal-en') {
    lmBadge.dataset.state = 'personal';
    lmBadge.textContent = 'LM: EN personal';
  } else if (lmSource === 'personal-cs') {
    lmBadge.dataset.state = 'personal';
    lmBadge.textContent = 'LM: CS personal';
  } else {
    lmBadge.dataset.state = 'stock';
    lmBadge.textContent = 'LM: stock';
  }
  refreshActivePopover();
}

function renderVocabStatus() {
  const parts = [];
  if (extState === 'ready') parts.push('475k');
  else if (extState === 'failed') parts.push('6k (ext failed)');
  else parts.push('6k...');

  if (triState === 'ready') parts.push('3-gram');
  else if (triState === 'failed') parts.push('3-gram failed');
  else if (triState === 'loading') parts.push('3-gram...');
  else parts.push('2-gram');

  const hasError = extState === 'failed' || triState === 'failed';
  vocabBadge.dataset.state = hasError ? 'error' : (extState === 'ready' ? 'stock' : 'loading');
  vocabBadge.textContent = parts.join(' · ');
  refreshActivePopover();
}

// ------------------------------------------------- readable info popover

let activeInfoTrigger = null;
let pinnedInfoTrigger = null;
let popoverCloseTimer = 0;
let lastLangPct = { en: 50, cs: 50, prefix: '' };
let lastElapsedMs = 0;

function infoContent(kind) {
  if (kind === 'personal') {
    const s = personal.stats();
    const wordLabel = s.words === 1 ? 'word' : 'words';
    return {
      title: 'Personal dictionary',
      body: 'Words and phrases learned on this device or imported in Learned words (stored in browser localStorage). Green means personal counts are actively boosting your suggestions.',
      detail: s.words > 0 || s.pinned > 0 || s.blocked > 0
        ? `${s.words.toLocaleString()} ${wordLabel} · ${s.pairs.toLocaleString()} pairs · ${s.triples.toLocaleString()} triples · ${s.pinned} pinned · ${s.blocked} blocked · weight ${predictor.personalWeight.toFixed(2)}`
        : 'Empty right now. Type with Learn enabled, or import a JSON store in Learned words.',
    };
  }
  if (kind === 'lm') {
    const enMode = lmSource === 'personal' || lmSource === 'personal-en' ? 'personal (.bin)' : 'stock';
    const csMode = lmSource === 'personal' || lmSource === 'personal-cs' ? 'personal (.bin)' : 'stock';
    const detail = lmState === 'off'
      ? 'Switched off in Settings. Using n-grams only.'
      : lmState === 'loading'
        ? 'Loading MiniLM weights...'
        : lmState === 'failed'
          ? `Load error: ${lmError || 'failed'}`
          : `EN: ${enMode} · CS: ${csMode}`;
    return {
      title: 'Neural language model (MiniLM)',
      body: 'Runs a small on-device transformer to rank next words and restore Czech diacritics. Green means your imported personal .bin file from IndexedDB is active instead of the default model.',
      detail,
    };
  }
  if (kind === 'vocab') {
    const vocabText = extState === 'ready'
      ? '475,000 words loaded (75k EN + 400k CS)'
      : extState === 'failed'
        ? `Extension load failed (${extError || 'offline'}), using 6,000 core words`
        : '6,000 core words active, loading 475,000 extended words...';
    const gramText = triState === 'ready'
      ? 'Trigrams active'
      : triState === 'off'
        ? 'Bigrams only (trigrams off)'
        : triState === 'failed'
          ? `Trigrams failed (${triError || 'offline'})`
          : 'Loading trigrams...';
    return {
      title: 'Static vocabulary and n-grams',
      body: 'The base offline English and Czech dictionaries plus word-pair (2-gram) and three-word (3-gram) phrase tables.',
      detail: `${vocabText} · ${gramText}`,
    };
  }
  if (kind === 'lang') {
    return {
      title: 'Live language mix (EN / CS)',
      body: 'The predictor estimates English and Czech probabilities from your recent words and blends both languages automatically with no manual switch.',
      detail: `EN ${lastLangPct.en}% · CS ${lastLangPct.cs}%`
        + (lastLangPct.prefix ? ` · active prefix "${lastLangPct.prefix}"` : ' · predicting next word'),
    };
  }
  return {
    title: 'Prediction latency and build',
    body: 'Shows how long the last suggestion lookup took on your CPU (in milliseconds) and the cached page build number.',
    detail: `Last query: ${lastElapsedMs.toFixed(2)} ms · Build: b${BUILD}`,
  };
}

function positionPopover(trigger) {
  const rect = trigger.getBoundingClientRect();
  const popRect = infoPopover.getBoundingClientRect();
  const margin = 12;
  const gap = 8;
  const left = Math.max(margin, Math.min(window.innerWidth - popRect.width - margin, rect.left));
  const openAbove = rect.top > window.innerHeight * 0.55;
  const top = openAbove
    ? Math.max(margin, rect.top - popRect.height - gap)
    : Math.min(window.innerHeight - popRect.height - margin, rect.bottom + gap);
  infoPopover.style.left = `${Math.round(left)}px`;
  infoPopover.style.top = `${Math.round(top)}px`;
}

function showPopover(trigger) {
  clearTimeout(popoverCloseTimer);
  if (activeInfoTrigger && activeInfoTrigger !== trigger) {
    activeInfoTrigger.setAttribute('aria-expanded', 'false');
  }
  activeInfoTrigger = trigger;
  trigger.setAttribute('aria-expanded', 'true');
  const data = infoContent(trigger.dataset.info);
  infoPopoverTitle.textContent = data.title;
  infoPopoverBody.textContent = data.body;
  infoPopoverDetail.textContent = data.detail;
  infoPopover.hidden = false;
  positionPopover(trigger);
}

function hidePopover() {
  clearTimeout(popoverCloseTimer);
  pinnedInfoTrigger = null;
  if (activeInfoTrigger) {
    activeInfoTrigger.setAttribute('aria-expanded', 'false');
    activeInfoTrigger = null;
  }
  infoPopover.hidden = true;
}

function scheduleHidePopover() {
  if (pinnedInfoTrigger) return;
  clearTimeout(popoverCloseTimer);
  popoverCloseTimer = setTimeout(hidePopover, 140);
}

function refreshActivePopover() {
  if (!activeInfoTrigger || infoPopover.hidden) return;
  showPopover(activeInfoTrigger);
}

for (const trigger of [personalBadge, lmBadge, vocabBadge, langMeta, perfMeta]) {
  trigger.addEventListener('pointerenter', (e) => {
    if (e.pointerType === 'mouse' && !pinnedInfoTrigger) showPopover(trigger);
  });
  trigger.addEventListener('pointerleave', (e) => {
    if (e.pointerType === 'mouse' && !pinnedInfoTrigger) scheduleHidePopover();
  });
  trigger.addEventListener('focus', () => {
    if (trigger.matches(':focus-visible') && !pinnedInfoTrigger) showPopover(trigger);
  });
  trigger.addEventListener('blur', () => {
    if (pinnedInfoTrigger !== trigger) scheduleHidePopover();
  });
  trigger.addEventListener('click', (e) => {
    e.stopPropagation();
    if (pinnedInfoTrigger === trigger && !infoPopover.hidden) {
      hidePopover();
    } else {
      pinnedInfoTrigger = trigger;
      showPopover(trigger);
    }
  });
}

infoPopover.addEventListener('pointerenter', (e) => {
  if (e.pointerType === 'mouse') clearTimeout(popoverCloseTimer);
});
infoPopover.addEventListener('pointerleave', (e) => {
  if (e.pointerType === 'mouse' && !pinnedInfoTrigger) scheduleHidePopover();
});
document.addEventListener('pointerdown', (e) => {
  if (infoPopover.hidden) return;
  if (infoPopover.contains(e.target) || activeInfoTrigger?.contains(e.target)) return;
  hidePopover();
});
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && !infoPopover.hidden) hidePopover();
});
window.addEventListener('resize', () => {
  if (activeInfoTrigger && !infoPopover.hidden) positionPopover(activeInfoTrigger);
});

// --------------------------------------------------- suggestions + input

let currentSuggestions = [];
let lastRenderText = null;
let lastRenderCaret = -1;
let lastRenderScores = showScores;
let lastRenderLimit = suggestionLimit;

// Same pointer guard as main.js: async table loads must not call
// replaceChildren() while a pointer is held on a suggestion chip.
let chipPointerId = null;
let chipPressSeq = 0;
let suggestionsDirty = false;

function formatProb(item) {
  if (item.verbatim) return 'raw';
  if (item.prob >= 0.005) return `${Math.round(item.prob * 100)}%`;
  if (item.prob > 0) return '<1%';
  return '';
}

function shortcutLabel(index) {
  if (index === 0) return '⇥';
  if (index >= 1 && index <= 8) return String(index + 1);
  if (index === 9) return '0';
  return '';
}

function chipTitle(item, index) {
  const key = index === 0
    ? 'Tab or Alt+1'
    : index <= 8
      ? `Alt+${index + 1}`
      : index === 9
        ? 'Alt+0'
        : 'Click to insert';
  if (item.verbatim) return `${key} · verbatim input`;
  const pct = `${(item.prob * 100).toFixed(1)}%`;
  const score = item.score > 0 ? item.score.toExponential(2) : '0';
  return `${key} · ${pct} (score ${score})${item.typo ? ' · typo repair' : ''}`;
}

function renderSuggestions(force = false) {
  suggestionsDirty = false;
  const text = editor.value;
  const caret = editor.selectionStart ?? text.length;
  if (
    !force
    && text === lastRenderText
    && caret === lastRenderCaret
    && showScores === lastRenderScores
    && suggestionLimit === lastRenderLimit
  ) {
    return;
  }
  lastRenderText = text;
  lastRenderCaret = caret;
  lastRenderScores = showScores;
  lastRenderLimit = suggestionLimit;

  const textCtx = parseTextContext(text, caret);
  const t0 = performance.now();
  const items = predictor.predictWithScores(textCtx.prefix, suggestionLimit, textCtx);
  const elapsedMs = performance.now() - t0;
  currentSuggestions = items;

  const prior = predictor.langPosterior(textCtx.recent, { prefixLen: textCtx.prefix.length });
  const enPct = Math.round((prior.en ?? 0.5) * 100);
  const csPct = 100 - enPct;
  lastLangPct = { en: enPct, cs: csPct, prefix: textCtx.prefix };
  lastElapsedMs = elapsedMs;
  langMeta.textContent = `EN ${enPct}% · CS ${csPct}%`
    + (textCtx.prefix ? ` · "${textCtx.prefix}"` : '');
  perfMeta.textContent = `${elapsedMs.toFixed(2)} ms · b${BUILD}`;
  refreshActivePopover();

  if (!items.length) {
    const empty = document.createElement('span');
    empty.className = 'suggestions-empty';
    empty.textContent = 'No suggestions';
    suggestionsEl.replaceChildren(empty);
    return;
  }

  suggestionsEl.replaceChildren(...items.map((item, idx) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'chip'
      + (idx === 0 ? ' top' : '')
      + (item.verbatim ? ' verbatim' : '')
      + (item.typo ? ' typo' : '');
    b.dataset.index = String(idx);
    b.dataset.word = item.word;
    b.title = chipTitle(item, idx);

    const keyText = shortcutLabel(idx);
    if (keyText) {
      const kbd = document.createElement('span');
      kbd.className = 'key';
      kbd.setAttribute('aria-hidden', 'true');
      kbd.textContent = keyText;
      b.append(kbd);
    }

    const wordSpan = document.createElement('span');
    wordSpan.className = 'word';
    wordSpan.textContent = item.word;
    b.append(wordSpan);

    if (showScores) {
      const probText = formatProb(item);
      if (probText) {
        const probSpan = document.createElement('span');
        probSpan.className = 'prob';
        probSpan.textContent = probText;
        b.append(probSpan);
      }
    }
    return b;
  }));
}

function renderSuggestionsIfIdle(force = false) {
  if (chipPointerId !== null) {
    suggestionsDirty = true;
    return;
  }
  renderSuggestions(force);
}

// Diff prevText -> nextText so LearnTracker sees exact insertions, deletes,
// and replacements from a native <textarea> (including Backspace, Delete,
// paste, and Ctrl+Z), dropping pending slips when edited.
let prevText = editor.value;
let isComposing = false;

function syncLearnFromDiff(nextText, caret) {
  if (nextText === prevText) return;
  const oldLen = prevText.length;
  const newLen = nextText.length;
  const minLen = Math.min(oldLen, newLen);

  let start = 0;
  while (start < minLen && prevText.charCodeAt(start) === nextText.charCodeAt(start)) {
    start++;
  }
  let end = 0;
  const maxEnd = minLen - start;
  while (end < maxEnd && prevText.charCodeAt(oldLen - 1 - end) === nextText.charCodeAt(newLen - 1 - end)) {
    end++;
  }

  const delLen = oldLen - end - start;
  const insLen = newLen - end - start;
  if (delLen === 0 && insLen > 0) {
    learnTracker.onInsert(start, insLen);
  } else if (delLen > 0 && insLen === 0) {
    learnTracker.onDeleteBefore(start + delLen, delLen);
  } else if (delLen > 0 && insLen > 0) {
    learnTracker.onReplace(start);
  }

  prevText = nextText;
  // Normal single-keystroke separators (space, punctuation, newline, or ". ")
  // have length 1..2; large pastes do not commit trailing partial text.
  if (insLen > 0 && insLen <= 2) {
    learnTracker.commitFromText(nextText, caret);
  }
}

function acceptSuggestion(index) {
  const item = currentSuggestions[index];
  if (!item) return false;
  chipPointerId = null;
  suggestionsDirty = false;

  const text = editor.value;
  const caret = editor.selectionStart ?? text.length;
  const accepted = applyAcceptedSuggestion(text, caret, item.word);
  learnTracker.onReplace(accepted.replaceStart);

  const scrollTop = editor.scrollTop;
  editor.value = accepted.text;
  editor.focus();
  editor.setSelectionRange(accepted.caret, accepted.caret);
  editor.scrollTop = scrollTop;

  prevText = accepted.text;
  learnTracker.commitFromText(accepted.text, accepted.caret, accepted.spanWords);
  renderSuggestions(true);
  return true;
}

function shortcutIndex(e) {
  if (e.isComposing || isComposing) return -1;
  if (e.key === 'Tab' && !e.shiftKey && !e.altKey && !e.ctrlKey && !e.metaKey) {
    return 0;
  }
  // Use e.code (Digit1..Digit9, Digit0) first so Czech QWERTY layouts work
  // even when the number row emits accented characters instead of digits.
  // Exclude AltGraph so AltGr punctuation on European keyboards stays intact.
  if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey && !e.getModifierState?.('AltGraph')) {
    const m = /^Digit([0-9])$/.exec(e.code);
    if (m) {
      const d = Number(m[1]);
      return d === 0 ? 9 : d - 1;
    }
    if (e.key >= '1' && e.key <= '9') return Number(e.key) - 1;
    if (e.key === '0') return 9;
  }
  return -1;
}

editor.addEventListener('compositionstart', () => {
  isComposing = true;
});

editor.addEventListener('compositionend', () => {
  isComposing = false;
  syncLearnFromDiff(editor.value, editor.selectionStart ?? editor.value.length);
  renderSuggestions(true);
});

editor.addEventListener('keydown', (e) => {
  const idx = shortcutIndex(e);
  if (idx < 0 || idx >= currentSuggestions.length) return;
  // Do not swallow Tab over a multi-character selection; Shift+Tab still exits.
  if (e.key === 'Tab' && editor.selectionStart !== editor.selectionEnd) return;
  e.preventDefault();
  acceptSuggestion(idx);
});

editor.addEventListener('input', () => {
  if (!isComposing) {
    syncLearnFromDiff(editor.value, editor.selectionStart ?? editor.value.length);
  }
  renderSuggestions();
});

// Caret moves via arrow keys or mouse clicks do not fire input.
editor.addEventListener('keyup', () => renderSuggestions());
editor.addEventListener('mouseup', () => renderSuggestions());
document.addEventListener('selectionchange', () => {
  if (document.activeElement === editor) renderSuggestions();
});

// Keep textarea focus intact when clicking a suggestion chip.
suggestionsEl.addEventListener('mousedown', (e) => {
  if (e.target.closest?.('button[data-index]')) e.preventDefault();
});

suggestionsEl.addEventListener('pointerdown', (e) => {
  if (e.button !== 0) return;
  if (e.target.closest?.('button[data-index]')) {
    chipPointerId = e.pointerId;
    chipPressSeq++;
  }
});

window.addEventListener('pointerup', (e) => {
  if (e.pointerId !== chipPointerId) return;
  const seq = chipPressSeq;
  setTimeout(() => {
    if (chipPointerId !== null && chipPressSeq === seq) {
      chipPointerId = null;
      if (suggestionsDirty) renderSuggestions(true);
    }
  }, 0);
});

window.addEventListener('pointercancel', (e) => {
  if (e.pointerId !== chipPointerId) return;
  chipPointerId = null;
  if (suggestionsDirty) renderSuggestions(true);
});

window.addEventListener('blur', () => {
  if (chipPointerId === null) return;
  chipPointerId = null;
  if (suggestionsDirty) renderSuggestions(true);
});

suggestionsEl.addEventListener('click', (e) => {
  const btn = e.target.closest?.('button[data-index]');
  if (!btn) return;
  acceptSuggestion(Number(btn.dataset.index));
});

// -------------------------------------------------- lazy tables + MiniLM

let extReady = null;
let lmGen = 0;
let loadedLmStamp = '';

async function loadExtWords() {
  if (document.body.dataset.extWords === '1') return;
  extState = 'loading';
  renderVocabStatus();
  try {
    const [en, cs] = await Promise.all([
      import('./engine/data/words-ext-en.js'),
      import('./engine/data/words-ext-cs.js'),
    ]);
    await addWordsChunked(predictor, [['en', en.WORDS_EXT], ['cs', cs.WORDS_EXT]]);
  } catch (e) {
    extState = 'failed';
    extError = e?.message ? String(e.message).slice(0, 60) : 'failed';
    document.body.dataset.extWords = 'failed';
    renderVocabStatus();
    return;
  }
  extError = '';
  extState = 'ready';
  document.body.dataset.extWords = '1';
  renderVocabStatus();
  renderSuggestionsIfIdle(true);
}

async function loadTrigrams() {
  if (!trigramsEnabled || document.body.dataset.trigrams === '1') return;
  triState = 'loading';
  triError = '';
  renderVocabStatus();
  try {
    const [en, cs] = await Promise.all([
      import('./engine/data/trigrams-en.js'),
      import('./engine/data/trigrams-cs.js'),
    ]);
    if (!trigramsEnabled) return;
    predictor.setTrigrams('en', en.TRIGRAMS);
    predictor.setTrigrams('cs', cs.TRIGRAMS);
  } catch (e) {
    triState = 'failed';
    triError = e?.message ? String(e.message).slice(0, 60) : 'failed';
    document.body.dataset.trigrams = 'failed';
    renderVocabStatus();
    return;
  }
  triState = 'ready';
  document.body.dataset.trigrams = '1';
  renderVocabStatus();
  renderSuggestionsIfIdle(true);
}

async function loadStockNeuralModel(lang) {
  const lm = await loadMiniLM(`./engine/data/lm-${lang}.bin?v=${BUILD}`, { lang });
  return { lm, personal: false };
}

async function loadOneNeuralModel(lang) {
  const saved = await getPersonalLmRecord(lang);
  if (saved?.bytes) {
    try {
      const lm = await loadMiniLM(saved.bytes, { lang });
      return { lm, personal: true };
    } catch {
      // Unreadable IndexedDB blob: fall back cleanly to the shipped stock binary.
    }
  }
  return loadStockNeuralModel(lang);
}

async function attachOneNeuralModel(lang, res, isCancelled) {
  if (isCancelled()) return null;
  if (res.personal) {
    try {
      const ok = await attachNeuralModels(predictor, [[lang, res.lm]], { isCancelled });
      return ok ? res : null;
    } catch {
      // Stale IndexedDB personal .bin (for example vocabFnv mismatch after a
      // vocabulary update): fall back to stock for this language alone.
      if (isCancelled()) return null;
      const stockRes = await loadStockNeuralModel(lang);
      const ok = await attachNeuralModels(predictor, [[lang, stockRes.lm]], { isCancelled });
      return ok ? stockRes : null;
    }
  }
  const ok = await attachNeuralModels(predictor, [[lang, res.lm]], { isCancelled });
  return ok ? res : null;
}

async function loadNeuralModels({ force = false } = {}) {
  if (!neuralEnabled || (!force && document.body.dataset.neuralLm === '1')) return;
  const myGen = ++lmGen;
  const stampAtStart = readPersonalLmStamp();
  const isCancelled = () => !neuralEnabled || myGen !== lmGen;
  lmState = 'loading';
  lmError = '';
  renderLmStatus();
  try {
    const [enLoaded, csLoaded] = await Promise.all([
      loadOneNeuralModel('en'),
      loadOneNeuralModel('cs'),
    ]);
    await extReady;
    if (isCancelled()) return;
    const enRes = await attachOneNeuralModel('en', enLoaded, isCancelled);
    if (!enRes) return;
    const csRes = await attachOneNeuralModel('cs', csLoaded, isCancelled);
    if (!csRes) return;
    loadedLmStamp = stampAtStart;
    lmSource = enRes.personal && csRes.personal
      ? 'personal'
      : enRes.personal
        ? 'personal-en'
        : csRes.personal
          ? 'personal-cs'
          : 'stock';
    document.body.dataset.neuralLmSource = lmSource;
  } catch (e) {
    if (!neuralEnabled || myGen !== lmGen) return;
    predictor.clearNeuralModels();
    delete document.body.dataset.neuralLmSource;
    document.body.dataset.neuralLm = 'failed';
    lmState = 'failed';
    lmError = e?.message ? String(e.message).slice(0, 60) : 'failed';
    renderLmStatus();
    return;
  }
  lmState = 'ready';
  document.body.dataset.neuralLm = '1';
  renderLmStatus();
  predictor.prefetchContext(parseTextContext(editor.value, editor.selectionStart ?? editor.value.length));
  renderSuggestionsIfIdle(true);
}

// --------------------------------------------------- toolbar + lifecycle

settingsToggle.addEventListener('click', () => {
  controlsOpen = !controlsOpen;
  applyControlsOpen(controlsOpen);
  writeBool(CONTROLS_OPEN_KEY, controlsOpen);
});

chipLimitEl.addEventListener('click', (e) => {
  const btn = e.target.closest?.('button[data-limit]');
  if (!btn) return;
  const n = Number(btn.dataset.limit);
  if (!ALLOWED_LIMITS.has(n) || n === suggestionLimit) return;
  suggestionLimit = n;
  applyLimitUi(n);
  try { localStorage.setItem(LIMIT_KEY, String(n)); } catch {}
  renderSuggestions(true);
});

showScoresEl.addEventListener('change', () => {
  showScores = showScoresEl.checked;
  writeBool(SCORES_KEY, showScores);
  renderSuggestions(true);
});

learnTypingEl.addEventListener('change', () => {
  learnEnabled = learnTypingEl.checked;
  learnTracker.setEnabled(learnEnabled);
  writeBool(LEARN_KEY, learnEnabled);
});

trigramsEl.addEventListener('change', () => {
  trigramsEnabled = trigramsEl.checked;
  writeBool(TRIGRAMS_KEY, trigramsEnabled);
  if (trigramsEnabled) {
    loadTrigrams();
  } else {
    predictor.clearTrigrams();
    triError = '';
    triState = 'off';
    delete document.body.dataset.trigrams;
    renderVocabStatus();
    renderSuggestions(true);
  }
});

neuralLmEl.addEventListener('change', () => {
  neuralEnabled = neuralLmEl.checked;
  writeBool(NEURAL_KEY, neuralEnabled);
  if (neuralEnabled) {
    loadNeuralModels();
  } else {
    ++lmGen;
    predictor.clearNeuralModels();
    lmError = '';
    lmState = 'off';
    delete document.body.dataset.neuralLm;
    delete document.body.dataset.neuralLmSource;
    renderLmStatus();
    renderSuggestions(true);
  }
});

let copyResetTimer = 0;
copyButton.addEventListener('click', async () => {
  const hasSel = editor.selectionStart !== editor.selectionEnd;
  const text = hasSel
    ? editor.value.slice(editor.selectionStart, editor.selectionEnd)
    : editor.value;
  if (!text) return;
  try {
    await navigator.clipboard.writeText(text);
  } catch {
    return;
  }
  copyButton.textContent = 'Copied';
  clearTimeout(copyResetTimer);
  copyResetTimer = setTimeout(() => { copyButton.textContent = 'Copy'; }, 900);
});

clearButton.addEventListener('click', () => {
  learnTracker.flush();
  editor.value = '';
  prevText = '';
  editor.focus();
  renderSuggestions(true);
});

function reloadPersonalStore() {
  personal = loadPersonal();
  predictor.setPersonal(personal);
  learnTracker.setModel(personal);
  renderPersonalStatus();
  renderSuggestions(true);
}

window.addEventListener('pagehide', () => {
  learnTracker.flush();
  learnTracker.save();
});

document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'hidden') {
    learnTracker.flush();
    learnTracker.save();
  }
});

// Pick up dictionary.html edits on bfcache restore in the same tab.
window.addEventListener('pageshow', (e) => {
  if (!e.persisted) return;
  reloadPersonalStore();
  if (neuralEnabled && readPersonalLmStamp() !== loadedLmStamp) {
    loadNeuralModels({ force: true });
  }
});

// Pick up dictionary.html imports live when dictionary.html is open in
// another desktop browser tab.
window.addEventListener('storage', (e) => {
  if (e.key === null || e.key === PERSONAL_KEY) {
    reloadPersonalStore();
  }
  if ((e.key === null || e.key === LM_STAMP_KEY) && neuralEnabled) {
    loadNeuralModels({ force: true });
  }
});

// ------------------------------------------------------------------ boot

renderPersonalStatus();
renderLmStatus();
renderVocabStatus();
renderSuggestions(true);
editor.focus();

loadTrigrams();
extReady = loadExtWords();
loadNeuralModels();
