// End-to-end check of ergonomic uppercase UX:
//   - Vertical swipe-up on suggestion chips (lower -> Title, Title -> ALL-CAPS)
//   - Swipe-up live preview and drag-back-down cancel
//   - West-sector tap one-shot shift at word start and case-cycle on currentWord
//   - Off-by-default "Auto-capitalize sentences" toggle (start, after ". ", after newline)
//
// Run:
//   python3 -m http.server 8082          (repo root, in another shell)
//   PORT=8082 node tests/uppercase-flow.mjs

import path from 'node:path';
import os from 'node:os';
import { createRequire } from 'node:module';

const pwDir = process.env.PW_DIR ?? path.join(os.homedir(), 'pw');
const { chromium } = createRequire(path.join(pwDir, 'package.json'))('playwright');

const BASE_URL = process.env.BASE_URL
  ?? process.env.URL
  ?? `http://127.0.0.1:${process.env.PORT ?? 8080}`;

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 420, height: 800 } });
await page.goto(BASE_URL);
await page.waitForSelector('body[data-ext-words="1"]', { timeout: 15000 });
await page.click('#settingsToggle');
await page.selectOption('#layoutMode', 'urza-layout');

async function getWheel() {
  const box = await page.locator('#stage').boundingBox();
  const [wx, wy] = (await page.locator('#stage').getAttribute('data-center')).split(',').map(Number);
  const cx = box.x + wx;
  const cy = box.y + wy;
  const R = Math.min(box.width, box.height) * 0.3;
  const tapR = Math.min(box.width, box.height) * 0.35;
  const pt = (deg, r = R) => [cx + r * Math.cos((deg * Math.PI) / 180), cy + r * Math.sin((deg * Math.PI) / 180)];
  return { cx, cy, R, tapR, pt };
}

async function strokesForWord(word) {
  return page.evaluate(async (w) => {
    const [{ buildLayout }, { slotOf }] = await Promise.all([
      import('./layouts.js'), import('./layout.js'),
    ]);
    const layout = buildLayout('urza-layout');
    const MID = { E: 0, S: 90, W: 180, N: 270 };
    return [...w].map((ch) => {
      const lower = ch.toLowerCase();
      const cap = ch !== lower;
      const slot = slotOf(layout, lower);
      const from = MID[slot.sector];
      const crossings = slot.crossings + (cap ? 4 : 0);
      const span = 45 + (crossings - 1) * 90 + 25;
      return { from, to: slot.direction === 'CW' ? from + span : from - span };
    });
  }, word);
}

async function drawWord(word) {
  const strokes = await strokesForWord(word);
  const { cx, cy, pt } = await getWheel();
  await page.mouse.move(cx, cy);
  await page.mouse.down();
  for (const { from, to } of strokes) {
    const step = from < to ? 8 : -8;
    await page.mouse.move(...pt(from), { steps: 3 });
    for (let a = from; step > 0 ? a <= to : a >= to; a += step) {
      await page.mouse.move(...pt(a));
    }
    await page.mouse.move(cx, cy, { steps: 4 });
  }
  await page.mouse.up();
}

async function tapSector(midDeg) {
  const { pt, tapR } = await getWheel();
  const [x, y] = pt(midDeg, tapR);
  await page.mouse.click(x, y);
}

async function tapCenter() {
  const { cx, cy } = await getWheel();
  await page.mouse.click(cx, cy);
}

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

async function outputText() {
  return page.locator('#output').textContent();
}

async function shiftState() {
  return page.locator('#stage').getAttribute('data-shift');
}

// 1. Default state: auto-cap off, shift disarmed, casual lowercase preserved.
check('auto-cap is off by default', !(await page.locator('#autoCap').isChecked()));
check('shift is disarmed by default', (await shiftState()) === '0');

// 2. Chip vertical swipe-up: "cau" -> swipe up on "čau" -> live preview "Čau" -> commits "Čau ".
await page.click('#clearText');
await page.click('#forgetTyping');
await drawWord('cau');
const cauChip = page.locator('#suggestions button[data-word="čau"]');
check('cau suggests lowercase čau', (await cauChip.count()) === 1);
const cauBox = await cauChip.boundingBox();
const cxChip = cauBox.x + cauBox.width / 2;
const cyChip = cauBox.y + cauBox.height / 2;

await page.mouse.move(cxChip, cyChip);
await page.mouse.down();
await page.mouse.move(cxChip, cyChip - 28, { steps: 5 });
const previewText = await cauChip.textContent();
const previewClass = await cauChip.evaluate((el) => el.classList.contains('swipe-cap'));
check('chip swipe-up previews capitalized Čau', previewText === 'Čau' && previewClass, `${previewText} class=${previewClass}`);
await page.mouse.up();
const afterSwipe = await outputText();
check('chip swipe-up commits Čau ', afterSwipe === 'Čau ', JSON.stringify(afterSwipe));

// 3. Chip swipe-up cancel: drag up >= 18 px, then drag back down < 18 px -> commits lowercase "čau ".
await page.click('#clearText');
await drawWord('cau');
const cauChip2 = page.locator('#suggestions button[data-word="čau"]');
const cauBox2 = await cauChip2.boundingBox();
const cx2 = cauBox2.x + cauBox2.width / 2;
const cy2 = cauBox2.y + cauBox2.height / 2;

await page.mouse.move(cx2, cy2);
await page.mouse.down();
await page.mouse.move(cx2, cy2 - 28, { steps: 5 });
const midPreview = await cauChip2.textContent();
await page.mouse.move(cx2, cy2 - 4, { steps: 5 });
const revertedText = await cauChip2.textContent();
const revertedClass = await cauChip2.evaluate((el) => el.classList.contains('swipe-cap'));
check('drag back down reverts chip preview', midPreview === 'Čau' && revertedText === 'čau' && !revertedClass,
  `mid=${midPreview} rev=${revertedText} class=${revertedClass}`);
await page.mouse.up();
const afterCancel = await outputText();
check('drag-back-down cancel commits lowercase čau ', afterCancel === 'čau ', JSON.stringify(afterCancel));

// 4. Title -> ALL-CAPS swipe-up: "Cau" offers "Čau", swiping up promotes to "ČAU ".
await page.click('#clearText');
await drawWord('Cau');
const titleChip = page.locator('#suggestions button[data-word="Čau"]');
check('Cau suggests Title-case Čau', (await titleChip.count()) === 1);
const titleBox = await titleChip.boundingBox();
const tx = titleBox.x + titleBox.width / 2;
const ty = titleBox.y + titleBox.height / 2;

await page.mouse.move(tx, ty);
await page.mouse.down();
await page.mouse.move(tx, ty - 28, { steps: 5 });
const allCapsPreview = await titleChip.textContent();
check('Title chip swipe-up previews ČAU', allCapsPreview === 'ČAU', JSON.stringify(allCapsPreview));
await page.mouse.up();
const afterAllCaps = await outputText();
check('Title chip swipe-up commits ČAU ', afterAllCaps === 'ČAU ', JSON.stringify(afterAllCaps));

// 5. West-sector tap: one-shot shift at word start (arm, disarm, arm + letter, arm + chip).
await page.click('#clearText');
await tapSector(180); // W
check('W tap arms one-shot shift at word start', (await shiftState()) === '1');
const armedChips = await page.locator('#suggestions button').allTextContents();
check('armed shift shows capitalized chips', armedChips.some((w) => /^[A-Z]/.test(w)), JSON.stringify(armedChips));

await tapSector(180); // W again disarms
check('second W tap disarms one-shot shift', (await shiftState()) === '0');
const disarmedChips = await page.locator('#suggestions button').allTextContents();
check('disarmed shift restores lowercase chips', disarmedChips.includes('you'), JSON.stringify(disarmedChips));

await tapSector(180); // arm
await drawWord('h');
check('armed shift uppercases next letter and disarms',
  (await outputText()) === 'H' && (await shiftState()) === '0',
  `${JSON.stringify(await outputText())} shift=${await shiftState()}`);

await drawWord('i');
await tapCenter(); // "Hi "
await tapSector(180); // arm after space
check('W tap arms shift after space', (await shiftState()) === '1');
const firstChip = page.locator('#suggestions button').first();
const firstChipText = await firstChip.textContent();
await firstChip.click();
const afterShiftChip = await outputText();
check('armed shift capitalizes tapped chip and disarms',
  afterShiftChip === `Hi ${firstChipText} ` && /^[A-Z]/.test(firstChipText) && (await shiftState()) === '0',
  `out=${JSON.stringify(afterShiftChip)} chip=${JSON.stringify(firstChipText)} shift=${await shiftState()}`);

// 6. West-sector tap case-cycle on currentWord: lower -> Title -> UPPER -> lower.
await page.click('#clearText');
await drawWord('cau');
check('setup currentWord cau', (await outputText()) === 'cau', JSON.stringify(await outputText()));

await tapSector(180);
const step1 = await outputText();
const step1Chips = await page.locator('#suggestions button').allTextContents();
check('W tap 1 cycles cau -> Cau', step1 === 'Cau' && step1Chips.includes('Čau'), `${step1} ${JSON.stringify(step1Chips)}`);

await tapSector(180);
const step2 = await outputText();
const step2Chips = await page.locator('#suggestions button').allTextContents();
check('W tap 2 cycles Cau -> CAU', step2 === 'CAU' && step2Chips.includes('ČAU'), `${step2} ${JSON.stringify(step2Chips)}`);

await tapSector(180);
const step3 = await outputText();
const step3Chips = await page.locator('#suggestions button').allTextContents();
check('W tap 3 cycles CAU -> cau', step3 === 'cau' && step3Chips.includes('čau'), `${step3} ${JSON.stringify(step3Chips)}`);

// 7. Auto-capitalize sentences toggle (off by default, on capitalizes start, after ". ", after newline).
await page.click('#clearText');
await drawWord('h');
check('auto-cap off leaves start lowercase', (await outputText()) === 'h', JSON.stringify(await outputText()));

await page.click('#clearText');
await page.check('#autoCap');
check('enabling auto-cap persists in localStorage',
  (await page.evaluate(() => localStorage.getItem('phonekeeb.autoCap'))) === '1');
check('auto-cap arms shift at empty start', (await shiftState()) === '1');

await drawWord('hi');
check('auto-cap capitalizes first letter only', (await outputText()) === 'Hi', JSON.stringify(await outputText()));

// Double-tap center produces ". " and arms auto-cap.
await tapCenter();
await tapCenter();
check('auto-cap arms shift after period + space',
  (await outputText()) === 'Hi. ' && (await shiftState()) === '1',
  `${JSON.stringify(await outputText())} shift=${await shiftState()}`);

await drawWord('t');
check('auto-cap capitalizes letter after ". "',
  (await outputText()) === 'Hi. T' && (await shiftState()) === '0',
  `${JSON.stringify(await outputText())} shift=${await shiftState()}`);

await tapSector(90); // S = enter newline
check('auto-cap arms shift after newline',
  (await outputText()) === 'Hi. T\n' && (await shiftState()) === '1',
  `${JSON.stringify(await outputText())} shift=${await shiftState()}`);

await drawWord('a');
check('auto-cap capitalizes letter after newline',
  (await outputText()) === 'Hi. T\nA' && (await shiftState()) === '0',
  `${JSON.stringify(await outputText())} shift=${await shiftState()}`);

await page.uncheck('#autoCap');
await page.click('#clearText');
await drawWord('h');
check('disabling auto-cap returns to lowercase start', (await outputText()) === 'h', JSON.stringify(await outputText()));

await browser.close();
process.exit(failures ? 1 : 0);
