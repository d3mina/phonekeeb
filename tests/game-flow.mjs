// End-to-end check of the practice game (game.html): answer one prompt
// correctly, answer the next one wrong, and assert that the drill
// grades, reveals, schedules, and persists.
//
// Run:
//   python3 -m http.server 8080          (repo root, in another shell)
//   node tests/game-flow.mjs
//
// Playwright lives OUTSIDE the repo (~/pw) because this filesystem does
// not support the symlinks npm needs. Set PW_DIR to override.

import path from 'node:path';
import os from 'node:os';
import { createRequire } from 'node:module';

const pwDir = process.env.PW_DIR ?? path.join(os.homedir(), 'pw');
const { chromium } = createRequire(path.join(pwDir, 'package.json'))('playwright');

const URL = process.env.BASE_URL ?? process.env.URL ?? 'http://127.0.0.1:8080';

let failures = 0;
const check = (name, ok, detail) => {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail ?? '');
  if (!ok) failures++;
};

// The bug this guards: an answer that renders correctly in the DOM but
// below the fold looks exactly like a button that does nothing. Asking
// only "is the element there" missed it once already, so every answer
// path asserts the answer is actually on screen without scrolling.
async function checkVisible(name) {
  const m = await page.evaluate(() => {
    const r = document.getElementById('feedback').getBoundingClientRect();
    return { top: r.top, bottom: r.bottom, vh: window.innerHeight, scrollY: window.scrollY };
  });
  check(name, m.scrollY === 0 && m.top >= 0 && m.bottom <= m.vh,
    `feedback ${Math.round(m.top)}..${Math.round(m.bottom)} in viewport 0..${m.vh}, scrollY ${m.scrollY}`);
}

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 390, height: 680 } });
await page.goto(`${URL}/game.html`);
await page.selectOption('#layoutMode', 'urza-layout');

// The pad centers the wheel and publishes its geometry, so the test
// gestures around the real wheel instead of guessing.
const box = await page.locator('#pad').boundingBox();
const [wx, wy] = (await page.locator('#pad').getAttribute('data-center')).split(',').map(Number);
const arm = Number(await page.locator('#pad').getAttribute('data-arm'));
const cx = box.x + wx;
const cy = box.y + wy;
const R = arm * 0.66; // out past ring 4, safely inside the arm tip
const pt = (deg) => [cx + R * Math.cos((deg * Math.PI) / 180), cy + R * Math.sin((deg * Math.PI) / 180)];

// urza-layout slot geometry, mirroring tests/hello-flow.mjs: sector
// mids are N=270 E=0 S=90 W=180, and the target overshoots the last
// arm crossed by 25 degrees so the count is unambiguous.
const SECTOR_MID = { E: 0, S: 90, W: 180, N: 270 };
function strokeFor(sector, direction, crossings) {
  const from = SECTOR_MID[sector];
  const span = 45 + (crossings - 1) * 90 + 25;
  return { from, to: direction === 'CW' ? from + span : from - span };
}

async function draw({ from, to }) {
  await page.mouse.move(cx, cy);
  await page.mouse.down();
  const step = from < to ? 8 : -8;
  await page.mouse.move(...pt(from), { steps: 3 });
  for (let a = from; step > 0 ? a <= to : a >= to; a += step) await page.mouse.move(...pt(a));
  await page.mouse.move(cx, cy, { steps: 4 });
  await page.mouse.up();
}

// The prompt is whatever the scheduler picked; ask the page where that
// letter lives rather than hard-coding one, so the test survives a
// layout edit.
async function slotOfPrompt() {
  const letter = await page.locator('#prompt').textContent();
  const slot = await page.evaluate(async (ch) => {
    const [{ buildLayout }, { slotOf }] = await Promise.all([
      import('./layouts.js'), import('./layout.js'),
    ]);
    return slotOf(buildLayout('urza-layout'), ch);
  }, letter);
  return { letter, slot };
}

// --- 1. a correct answer -------------------------------------------
const first = await slotOfPrompt();
check('prompt is a ring-1 letter', first.slot.crossings === 1,
  `${first.letter} is ring ${first.slot?.crossings}`);
await draw(strokeFor(first.slot.sector, first.slot.direction, first.slot.crossings));

await page.waitForSelector('#feedback.ok, #feedback.bad');
check(`"${first.letter}" drawn correctly grades as right`,
  await page.locator('#feedback.ok').count() === 1,
  await page.locator('.verdict').textContent());
check('reveal card is shown', await page.locator('.reveal svg').count() === 1);
check('QWERTY hint is shown', await page.locator('svg.qhint').count() === 1);
check('Next button appears', await page.locator('#nextBtn').isVisible());
await checkVisible('the right-answer panel is on screen');
check('no trace offered after a right answer', await page.locator('#traceBtn').isHidden());

// --- 2. a wrong answer ----------------------------------------------
await page.click('#nextBtn');
// Wait on the button, not on #feedback.idle: an empty feedback box has
// zero height, which Playwright reports as hidden forever.
await page.waitForSelector('#nextBtn', { state: 'hidden' });
const second = await slotOfPrompt();
check('scheduler does not repeat the same letter', second.letter !== first.letter,
  `got ${second.letter} twice`);

// Same sector, opposite rotation: a real letter, reliably not the
// prompt, so the miss path is exercised rather than an empty slot.
const wrongDir = second.slot.direction === 'CW' ? 'CCW' : 'CW';
await draw(strokeFor(second.slot.sector, wrongDir, 1));
await page.waitForSelector('#feedback.ok, #feedback.bad');
check(`"${second.letter}" drawn wrong grades as wrong`,
  await page.locator('#feedback.bad').count() === 1,
  await page.locator('.verdict').textContent());
await checkVisible('the wrong-answer panel is on screen');

// --- 3. tracing after a miss -----------------------------------------
// The point of the trace step is motor practice, so it must accept the
// stroke and must NOT score it: credit for a stroke whose answer was
// just given away would make the boxes meaningless.
check('trace is offered after a miss', await page.locator('#traceBtn').isVisible());
await page.click('#traceBtn');
await page.waitForSelector('#feedback.idle', { state: 'attached' });
check('tracing clears the answer panel off the pad',
  (await page.locator('#feedback').getAttribute('class')).includes('idle'));
check('tracing prompts for the path',
  (await page.locator('#promptNote').textContent()).includes('trace'),
  await page.locator('#promptNote').textContent());

const beforeTrace = await page.evaluate(() =>
  JSON.parse(localStorage.getItem('phonekeeb.game.v1'))['urza-layout']);

// Bug 7: pointercancel mid-trace clears trail and resets decoder cleanly.
await page.mouse.move(cx, cy);
await page.mouse.down();
await page.mouse.move(...pt(SECTOR_MID[second.slot.sector]), { steps: 3 });
await page.evaluate(() => {
  document.getElementById('pad').dispatchEvent(
    new PointerEvent('pointercancel', { bubbles: true, pointerId: 1 }),
  );
});
await page.mouse.up();
check('pointercancel mid-trace leaves prompt in tracing mode',
  (await page.locator('#promptNote').textContent()).includes('trace'),
  await page.locator('#promptNote').textContent());

// Snapshot pad pixels before drawing (ghost-only baseline) so we can
// verify Bug 8: pointerup must NOT erase the completed trace trail, and
// post-commit finger wobble before lift must NOT overwrite 'traced'.
const ghostOnlyData = await page.evaluate(() => document.getElementById('pad').toDataURL());

const traceSpec = strokeFor(second.slot.sector, second.slot.direction, second.slot.crossings);
await page.mouse.move(cx, cy);
await page.mouse.down();
const tStep = traceSpec.from < traceSpec.to ? 8 : -8;
await page.mouse.move(...pt(traceSpec.from), { steps: 3 });
for (let a = traceSpec.from; tStep > 0 ? a <= traceSpec.to : a >= traceSpec.to; a += tStep) {
  await page.mouse.move(...pt(a));
}
await page.mouse.move(cx, cy, { steps: 4 }); // commits 'traced' on center entry
// Post-commit wobble across an arm and back BEFORE finger lift:
const wobbleSpec = strokeFor(second.slot.sector, wrongDir, 1);
await page.mouse.move(...pt(wobbleSpec.from), { steps: 2 });
await page.mouse.move(...pt(wobbleSpec.to), { steps: 4 });
await page.mouse.move(cx, cy, { steps: 2 });
await page.mouse.up();

check('a correct trace survives post-commit wobble before lift',
  (await page.locator('#promptNote').textContent()).includes('that is the motion'),
  await page.locator('#promptNote').textContent());

const afterLiftData = await page.evaluate(() => document.getElementById('pad').toDataURL());
check('completed trace trail stays drawn on the pad after pointerup',
  afterLiftData !== ghostOnlyData);

const afterTrace = await page.evaluate(() =>
  JSON.parse(localStorage.getItem('phonekeeb.game.v1'))['urza-layout']);
check('tracing does not score', JSON.stringify(beforeTrace) === JSON.stringify(afterTrace),
  `${JSON.stringify(beforeTrace.letters[second.letter])} -> ${JSON.stringify(afterTrace.letters[second.letter])}`);

// --- 4. giving up ----------------------------------------------------
// Its own grading branch (a null commit), and the one that keeps the
// boxes honest, so it is worth locking.
await page.click('#nextBtn');
await page.waitForSelector('#nextBtn', { state: 'hidden' });
const third = await slotOfPrompt();
await page.click('#showBtn');
await page.waitForSelector('.reveal svg');
check('"Show me" reveals the stroke', await page.locator('.reveal svg').count() === 1);
check('"Show me" is not scored as right', await page.locator('#feedback.ok').count() === 0,
  await page.locator('.verdict').textContent());
await checkVisible('the "Show me" panel is on screen');

// --- 5. progress is counted and persisted ---------------------------
check('three answers counted', (await page.locator('#step').textContent()).startsWith('3 '),
  await page.locator('#step').textContent());

const stored = await page.evaluate(() => JSON.parse(localStorage.getItem('phonekeeb.game.v1') || '{}'));
const saved = stored['urza-layout'];
check('progress persisted under the layout id', !!saved && saved.step === 3, JSON.stringify(stored).slice(0, 120));
const repeatedFirstOnThird = third.letter === first.letter;
check('right answer moved a box up',
  saved?.letters?.[first.letter]?.box === (repeatedFirstOnThird ? 0 : 1),
  JSON.stringify(saved?.letters?.[first.letter]));
check('wrong answer reset a box', saved?.letters?.[second.letter]?.box === 0,
  JSON.stringify(saved?.letters?.[second.letter]));
check('a recall time was recorded', (saved?.letters?.[first.letter]?.times ?? []).length === 1);
check('"Show me" recorded no time',
  (saved?.letters?.[third.letter]?.times ?? []).length === (repeatedFirstOnThird ? 1 : 0),
  JSON.stringify(saved?.letters?.[third.letter]));

// --- 6. progress survives a reload ----------------------------------
await page.reload();
await page.selectOption('#layoutMode', 'urza-layout');
check('progress reloads', (await page.locator('#step').textContent()).startsWith('3 '),
  await page.locator('#step').textContent());

// --- 7. the pad teaches nothing away --------------------------------
// The whole point of the drill is that the map is hidden. If a letter
// ever gets painted on the pad, the exercise is worthless.
const padHasText = await page.evaluate(() => {
  const c = document.getElementById('pad');
  return typeof c.getContext('2d').fillText === 'function' && c.dataset.showsLetters === 'true';
});
check('pad does not show the letter map', !padHasText);

// --- 8. Word flow mode: switch, continuous pass, miss + trace, isolation ---
const lettersStoreBefore = await page.evaluate(() => localStorage.getItem('phonekeeb.game.v1'));

await page.click('#modeWords');
await page.waitForSelector('#prompt.word-prompt');
check('Word flow mode activates',
  await page.locator('#modeWords').getAttribute('aria-pressed') === 'true'
  && await page.locator('#modeLetters').getAttribute('aria-pressed') === 'false');
check('Word flow starts on Tier 1',
  (await page.locator('#level').textContent()).includes('Tier 1'),
  await page.locator('#level').textContent());

async function slotsOfWordPrompt(layoutName = 'urza-layout') {
  const display = (await page.locator('#prompt').textContent()).trim();
  const data = await page.evaluate(async ({ word, id }) => {
    const [{ buildLayout }, { slotOf, flowJoin }] = await Promise.all([
      import('./layouts.js'), import('./layout.js'),
    ]);
    const layout = buildLayout(id);
    const stroke = word.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase();
    const slots = [...stroke].map((ch) => ({ letter: ch, ...slotOf(layout, ch) }));
    const allEight = slots.length > 1 && slots.slice(0, -1).every((s, i) => flowJoin(s, slots[i + 1]).eight);
    return { display: word, stroke, slots, allEight };
  }, { word: display, id: layoutName });
  return data;
}

// Draw an entire multi-letter word in one continuous gesture without
// lifting the finger between letters.
async function drawContinuousWord(slots, onAfterLetter) {
  await page.mouse.move(cx, cy);
  await page.mouse.down();
  for (let i = 0; i < slots.length; i++) {
    const { from, to } = strokeFor(slots[i].sector, slots[i].direction, slots[i].crossings);
    const step = from < to ? 8 : -8;
    await page.mouse.move(...pt(from), { steps: 3 });
    for (let a = from; step > 0 ? a <= to : a >= to; a += step) await page.mouse.move(...pt(a));
    await page.mouse.move(cx, cy, { steps: 4 });
    if (onAfterLetter) await onAfterLetter(i);
  }
  await page.mouse.up();
}

const firstWord = await slotsOfWordPrompt('urza-layout');
check('first Word flow prompt is a pure figure-eight word on urza',
  firstWord.allEight && firstWord.slots.length >= 2,
  `${firstWord.display} (${firstWord.stroke})`);

let midProgressSeen = false;
await drawContinuousWord(firstWord.slots, async (i) => {
  if (i === 0 && firstWord.slots.length > 1) {
    const doneCount = await page.locator('#prompt .wch.done').count();
    const activeCount = await page.locator('#prompt .wch.active').count();
    midProgressSeen = doneCount === 1 && activeCount === 1;
  }
});
check('live prompt highlights completed and active letters mid-stroke', midProgressSeen);

await page.waitForSelector('#feedback.ok, #feedback.bad');
check(`continuous "${firstWord.display}" grades as right`,
  await page.locator('#feedback.ok').count() === 1,
  await page.locator('.verdict').textContent());
check('unbroken flow is celebrated in verdict',
  (await page.locator('.verdict').textContent()).includes('Unbroken'),
  await page.locator('.verdict').textContent());
check('multi-loop reveal SVG renders one numbered badge per letter',
  await page.locator('.reveal svg .word-badge').count() === firstWord.slots.length);
await checkVisible('word flow right-answer panel is on screen');

// Miss -> Trace it multi-loop ghost path overlay.
await page.click('#nextBtn');
await page.waitForSelector('#nextBtn', { state: 'hidden' });
const secondWord = await slotsOfWordPrompt('urza-layout');
check('Word flow scheduler does not repeat the same word immediately',
  secondWord.stroke !== firstWord.stroke,
  `got ${secondWord.display} twice`);

const blankPadData = await page.evaluate(() => document.getElementById('pad').toDataURL());
const wrongWordDir = secondWord.slots[0].direction === 'CW' ? 'CCW' : 'CW';
await draw(strokeFor(secondWord.slots[0].sector, wrongWordDir, 1));
await page.waitForSelector('#feedback.bad');
check(`wrong first letter on "${secondWord.display}" grades as wrong`,
  await page.locator('#feedback.bad').count() === 1,
  await page.locator('.verdict').textContent());
check('Trace it is offered after a Word flow miss', await page.locator('#traceBtn').isVisible());

await page.click('#traceBtn');
await page.waitForSelector('#feedback.idle', { state: 'attached' });
const wordGhostData = await page.evaluate(() => document.getElementById('pad').toDataURL());
check('multi-loop ghost overlay draws onto the pad', wordGhostData !== blankPadData);

const wordsBeforeTrace = await page.evaluate(() => localStorage.getItem('phonekeeb.game.words.v1'));
await drawContinuousWord(secondWord.slots);
check('continuous multi-loop trace completes cleanly',
  (await page.locator('#promptNote').textContent()).includes('that is the flow'),
  await page.locator('#promptNote').textContent());
const wordsAfterTrace = await page.evaluate(() => localStorage.getItem('phonekeeb.game.words.v1'));
check('Word flow tracing does not score', wordsBeforeTrace === wordsAfterTrace);

// Layout isolation & persistence under phonekeeb.game.words.v1 without
// mutating phonekeeb.game.v1.
const wordStore = await page.evaluate(() => JSON.parse(localStorage.getItem('phonekeeb.game.words.v1') || '{}'));
check('Word flow persists under phonekeeb.game.words.v1 for active layout',
  wordStore['urza-layout']?.step === 2,
  JSON.stringify(wordStore).slice(0, 140));

await page.selectOption('#layoutMode', 'original-8pen');
check('switching layout isolates Word flow progress',
  (await page.locator('#step').textContent()).startsWith('0 '),
  await page.locator('#step').textContent());
const origWord = await slotsOfWordPrompt('original-8pen');
check('original-8pen Word flow Tier 1 picks its own figure-eight word',
  origWord.allEight,
  `${origWord.display} on original-8pen`);

await page.selectOption('#layoutMode', 'urza-layout');
check('switching back restores urza Word flow progress',
  (await page.locator('#step').textContent()).startsWith('2 '),
  await page.locator('#step').textContent());

const lettersStoreAfter = await page.evaluate(() => localStorage.getItem('phonekeeb.game.v1'));
check('Word flow never mutates phonekeeb.game.v1', lettersStoreBefore === lettersStoreAfter);

await page.click('#modeLetters');
check('switching back to Letters mode restores single-letter progress',
  (await page.locator('#step').textContent()).startsWith('3 ')
  && await page.locator('#modeLetters').getAttribute('aria-pressed') === 'true',
  await page.locator('#step').textContent());

await page.screenshot({ path: process.env.SHOT ?? '/tmp/game-flow.png', fullPage: true });
await browser.close();
console.log(failures ? `\n${failures} FAILED` : '\nall passed');
process.exit(failures ? 1 : 0);
