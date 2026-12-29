// Synthetic unit test suite for tools/personal-typos/personal-typos.cs (Phase 1.5).
// Generates temporary EN+CS JSONL fixtures in os.tmpdir(), exercises both
// explicit-path and standalone copied-folder zero-argument modes, and verifies:
//   1. Flexible ts formats (Unix sec int/float, Unix ms, ISO-8601) + src inference
//   2. Discord/Signal *correction repair within <= 45s (and guards > 45s, cross-src, *markdown*)
//   3. Inline/fenced code and technical token stripping (camelCase, snake_case, --flags, hex/digits)
//   4. Unambiguous stripped-Czech restoration ("uz" -> "už", "kaficko" -> "kafíčko", CS_COLLOQ, -li)
//   5. Ambiguous Czech homograph disambiguation ("ze"/"že", "dal"/"dál", "rad"/"rád", "domu"/"domů", "ji"/"jí", "mam"/"mám", "mel"/"měl")
//   6. KEEP jokes/slang ("smol", "kafickoo", "jj", "njn") vs auto-dropped slips ("thw", "flurp") vs DROP habitual typos ("teh")
//   7. MAP:<target> overrides, zero-false-bigram segment splitting, stdout privacy, and PersonalModel enrollment
//   8. Standalone copied-folder execution outside the repo with default local *.jsonl discovery.
//
// Run: node tests/personal-typos-unit.mjs

import { spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { PersonalModel, isValidWord } from '../engine/index.js';

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const bundleDir = path.join(rootDir, 'tools', 'personal-typos');
const toolPath = path.join(bundleDir, 'personal-typos.cs');

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

function resolveDotnet() {
  if (process.env.DOTNET_BIN && existsSync(process.env.DOTNET_BIN)) {
    return process.env.DOTNET_BIN;
  }
  const probe = spawnSync('which', ['dotnet'], { encoding: 'utf8' });
  if (probe.status === 0 && probe.stdout.trim()) {
    return probe.stdout.trim();
  }
  const homeDotnet = path.join(os.homedir(), '.dotnet', 'dotnet');
  if (existsSync(homeDotnet)) return homeDotnet;
  throw new Error('dotnet CLI not found on PATH or ~/.dotnet/dotnet');
}

const dotnetBin = resolveDotnet();
const tmpDir = mkdtempSync(path.join(os.tmpdir(), 'pk-personal-typos-test-'));

function adjacentBigrams(segments) {
  const pairs = [];
  for (const seg of segments) {
    for (let i = 0; i + 1 < seg.length; i++) {
      pairs.push(`${seg[i]} ${seg[i + 1]}`);
    }
  }
  return pairs;
}

try {
  const DAY = 86400;
  const BASE_TS = 1735689600; // 2025-01-01T00:00:00Z

  const signalLines = [];
  const discordLines = [];
  const claudeLines = [];
  const chatgptLines = [];

  // 1. Seed realistic frequent known words ("the" >= 300x, "kafíčko" ~ 10x) so
  //    dominance ratios (>= 20x auto-drop on low-count "thw", >= 15x DROP hint
  //    on high-count "teh", and < 15x KEEP on "kafickoo") exercise true math.
  for (let d = 0; d < 6; d++) {
    const dayTs = BASE_TS + d * DAY + 3600;
    for (let k = 0; k < 10; k++) {
      discordLines.push({
        ts: dayTs + k * 60,
        src: 'discord',
        text: 'the cat and the dog saw the bird on the roof near the tree',
      });
    }
    // Note: signal-export.jsonl omits "src" on purpose to test filename inference.
    signalLines.push({
      ts: dayTs + 900,
      text: 'dame si dobre kaficko a pak pujdeme spolu ven',
    });
  }

  // 2. Recurring KEEP slang, chat abbreviations, inside jokes, and custom words:
  //    - "jj" (10x across 5 days) -> KEEP (CHAT_ABBREV)
  //    - "njn" (7x across 4 days) -> KEEP (CHAT_ABBREV)
  //    - "smol" (8x across 4 days, despite words-ext-cs holding "smol":7) -> KEEP
  //    - "kafickoo" (16x across 5 days, count >= 15 joke variant) -> KEEP
  //    - "kamoo" (6x across 3 days, will be edited to MAP:kámo) -> KEEP initially
  //    - "zebricko" (6x across 3 days, will be edited to MAP:zebřičko) -> KEEP initially
  //    - "deleteme" (6x across 3 days, line will be deleted in TSV to test line-deletion DROP)
  for (let i = 0; i < 10; i++) {
    const ts = BASE_TS + (i % 5) * DAY + 7200 + i * 10;
    signalLines.push({ ts, text: 'jj to zni super' });
  }
  for (let i = 0; i < 7; i++) {
    const ts = BASE_TS + (i % 4) * DAY + 8000 + i * 10;
    discordLines.push({ ts, src: 'discord', text: 'njn s tim nic neudelas' });
  }
  for (let i = 0; i < 8; i++) {
    const ts = BASE_TS + (i % 4) * DAY + 9000 + i * 10;
    discordLines.push({ ts, src: 'discord', text: 'look at that smol puppy sleeping' });
  }
  for (let i = 0; i < 16; i++) {
    const ts = BASE_TS + (i % 5) * DAY + 10000 + i * 10;
    signalLines.push({ ts, text: 'dame odpoledne kafickoo u nas' });
  }
  for (let i = 0; i < 6; i++) {
    const ts = BASE_TS + (i % 3) * DAY + 11000 + i * 10;
    signalLines.push({ ts, text: 'jasne kamoo zitra plati' });
    signalLines.push({ ts: ts + 5, text: 'ahoj zebricko jak se mas' });
    discordLines.push({ ts: ts + 9, src: 'discord', text: 'please check deleteme right away' });
  }

  // 3. Habitual high-frequency typo "teh" (16x across 5 days):
  //    count >= 15 rescues it from auto-drop into review-words.tsv, while
  //    "the" (>= 300x) dominates it >= 15x so it lands in the DROP block as
  //    LIKELY_TYPO:the(<N>x,swap). Also include a second typo "tehh" (6x across
  //    3 days) that we will override with MAP:the.
  for (let i = 0; i < 16; i++) {
    const ts = BASE_TS + (i % 5) * DAY + 14000 + i * 10;
    discordLines.push({ ts, src: 'discord', text: 'we fixed teh broken button yesterday' });
  }
  for (let i = 0; i < 6; i++) {
    const ts = BASE_TS + (i % 3) * DAY + 15000 + i * 10;
    // "the" is ~300x -> 300/6 = 50x >= 20x! To keep "tehh" in review-words.tsv
    // for testing MAP:the, make "tehh" appear 16 times (>= --joke-count 15).
  }
  for (let i = 0; i < 16; i++) {
    const ts = BASE_TS + (i % 4) * DAY + 15500 + i * 10;
    discordLines.push({ ts, src: 'discord', text: 'bring tehh warm jacket tonight' });
  }

  // 4. Auto-dropped OOV cases:
  //    a) Rare OOV below --min-count / --min-days ("flurp", 2x on 2 days)
  //    b) Low-count QWERTY-neighbor slip ("thw", 6x across 4 days, < 15 and
  //       dominated >= 20x by "the" at 300+ occurrences!)
  discordLines.push({ ts: BASE_TS + 16000, src: 'discord', text: 'random flurp test word' });
  discordLines.push({ ts: BASE_TS + DAY + 16000, src: 'discord', text: 'another flurp appears here' });
  for (let i = 0; i < 6; i++) {
    const ts = BASE_TS + (i % 4) * DAY + 17000 + i * 10;
    discordLines.push({ ts, src: 'discord', text: 'open thw kitchen window now' });
  }

  // 5. Self-correction (*word and word*) scenarios:
  const corrBase = BASE_TS + 6 * DAY + 1000;
  // Valid *awkward within 12s (float timestamp):
  discordLines.push({ ts: corrBase + 0.25, src: 'discord', text: 'that meeting felt really awkard today' });
  discordLines.push({ ts: corrBase + 12.75, src: 'discord', text: '*awkward' });
  // Valid oprava* within 25s:
  signalLines.push({ ts: corrBase + 100, text: 'poslal jsem ti oprva hned rano' });
  signalLines.push({ ts: corrBase + 125, text: 'oprava*' });
  // Valid 2-word *correction within 8s ("alot" -> "*a lot"):
  discordLines.push({ ts: corrBase + 150, src: 'discord', text: 'we learned alot today' });
  discordLines.push({ ts: corrBase + 158, src: 'discord', text: '*a lot' });
  // Cross-source guard: signal typo followed 4s later by discord *correction -> must NOT merge:
  signalLines.push({ ts: corrBase + 175, text: 'i made a mstake earlier' });
  discordLines.push({ ts: corrBase + 179, src: 'discord', text: '*mistake' });
  // Outside 45s window (65s later) -> must NOT merge:
  discordLines.push({ ts: corrBase + 200, src: 'discord', text: 'we saw a strnge light outside' });
  discordLines.push({ ts: corrBase + 265, src: 'discord', text: '*strange' });
  // Markdown *italics* within 5s -> must NOT be treated as *correction:
  discordLines.push({ ts: corrBase + 300, src: 'discord', text: 'that movie was *really* **great**' });
  discordLines.push({ ts: corrBase + 305, src: 'discord', text: '*great*' });

  // 6. Stripped-Czech restoration, ambiguous homographs, CS_COLLOQ, -li clitics,
  //    English homograph protection, and mixed EN+CS code-switching:
  const probeBase = BASE_TS + 7 * DAY;
  // 6a. Unambiguous stripped CS + -li + CS_COLLOQ:
  signalLines.push({
    ts: probeBase + 10,
    text: 'nevim proc to neni hotove kdyz uz jdu na kaficko pujde-li to s zelenyho hrnku',
  });
  // 6b. Homographs: "ze" -> "že" and "domu" -> "domů":
  signalLines.push({
    ts: probeBase + 20,
    text: 'myslim ze uz pujdu domu',
  });
  // 6c. Homographs: preposition "ze" stays "ze" and genitive "domu" stays "domu":
  signalLines.push({
    ts: probeBase + 30,
    text: 'sel ze skoly rovnou do domu',
  });
  // 6d. Homographs: verb "dal" stays "dal" vs adverb "dal" -> "dál":
  signalLines.push({
    ts: probeBase + 40,
    text: 'dal mi to vcera. pujdeme jeste o kousek dal',
  });
  // 6e. Homographs: "rad" -> "rád", "mam" -> "mám", "mel" -> "měl", "ji" vs "jí":
  signalLines.push({
    ts: probeBase + 50,
    text: 'jsem moc rad ze uz mam cas a on mel pravdu. videl jsem ji vcera a rekl ji pravdu',
  });
  // 6f. Already-accented Czech message: keep deliberate ASCII "ze" and "domu":
  signalLines.push({
    ts: probeBase + 60,
    text: 'Myslím, že šel ze školy rovnou do domu.',
  });
  // 6g. English homograph protection ("me", "plan", "ted", plus "dont"/"im"):
  discordLines.push({
    ts: probeBase + 70,
    src: 'discord',
    text: 'im sure ted dont want to let me change the plan',
  });
  // 6h. Mixed EN+CS code-switching:
  discordLines.push({
    ts: probeBase + 80,
    src: 'discord',
    text: 'ten novy build uz funguje skvele, let me check the server logs tomorrow',
  });

  // 7. Inline code, CLI flags, camelCase, snake_case, digits/hex, and AI sources
  //    with Unix milliseconds and ISO-8601 timestamps:
  claudeLines.push({
    ts: (probeBase + 90) * 1000 + 450, // Unix milliseconds
    src: 'claude',
    text: 'check `user_id` and run --dry-run on parseTextContext or snake_case plus sha256 deadbeef01 tomorrow',
  });
  chatgptLines.push({
    ts: '2025-01-08T12:30:00Z', // ISO-8601 string
    src: 'chatgpt',
    text: 'please explain how ```const x = 1;``` interacts with myCustomHook in practice',
  });

  const signalPath = path.join(tmpDir, 'signal-export.jsonl');
  const discordPath = path.join(tmpDir, 'discord.jsonl');
  const claudePath = path.join(tmpDir, 'claude.jsonl');
  const chatgptPath = path.join(tmpDir, 'chatgpt.jsonl');
  const workDir = path.join(tmpDir, 'personal-work');

  const writeJsonl = (filePath, rows) => {
    writeFileSync(filePath, rows.map((r) => JSON.stringify(r)).join('\n') + '\n', 'utf8');
  };
  writeJsonl(signalPath, signalLines);
  writeJsonl(discordPath, discordLines);
  writeJsonl(claudePath, claudeLines);
  writeJsonl(chatgptPath, chatgptLines);

  // --- Run subcommand 1: analyze ---
  const analyzeRes = spawnSync(
    dotnetBin,
    [
      toolPath,
      'analyze',
      '--repo', rootDir,
      '--out-dir', workDir,
      signalPath,
      discordPath,
      claudePath,
      chatgptPath,
    ],
    { encoding: 'utf8', cwd: tmpDir },
  );

  check('analyze exits with code 0', analyzeRes.status === 0, analyzeRes.stderr || analyzeRes.stdout);

  const analyzeOut = analyzeRes.stdout;
  check(
    'analyze stdout reports all 4 sources including filename-inferred signal',
    analyzeOut.includes('source signal:') &&
      analyzeOut.includes('source discord:') &&
      analyzeOut.includes('source claude:') &&
      analyzeOut.includes('source chatgpt:'),
    analyzeOut,
  );
  check(
    'analyze stdout reports 3 applied *corrections (1-word and 2-word)',
    analyzeOut.includes('Self-corrections (*word / word*) applied: 3'),
    analyzeOut,
  );

  // Privacy check: zero OOV words or snippets may appear in analyze stdout.
  const privateProbes = ['smol', 'kafickoo', 'zebricko', 'kamoo', 'deleteme', 'teh', 'flurp', 'puppy'];
  const leakedAnalyze = privateProbes.filter((w) => analyzeOut.toLowerCase().includes(w));
  check('analyze stdout leaks zero personal OOV words or snippets', leakedAnalyze.length === 0, leakedAnalyze.join(', '));

  const reviewPath = path.join(workDir, 'review-words.tsv');
  check('analyze writes review-words.tsv', existsSync(reviewPath));

  const reviewRaw = readFileSync(reviewPath, 'utf8');
  check(
    'review-words.tsv documents KEEP, DROP, and MAP:<target>',
    reviewRaw.includes('KEEP') && reviewRaw.includes('DROP') && reviewRaw.includes('MAP:<target>'),
  );

  const reviewDataLines = reviewRaw
    .split('\n')
    .filter((l) => l.trim() && !l.trim().startsWith('#'));
  check(
    'review-words.tsv header has exact 7 required columns',
    reviewDataLines[0] === 'action\tword\tcount\tdays\tsources\thint\tsample',
    reviewDataLines[0],
  );

  const rowsByWord = new Map();
  const rowOrder = [];
  for (let i = 1; i < reviewDataLines.length; i++) {
    const cols = reviewDataLines[i].split('\t');
    check(`review row ${i} has 7 TSV columns`, cols.length === 7, reviewDataLines[i]);
    const [action, word, count, days, sources, hint, sample] = cols;
    rowsByWord.set(word, { action, word, count: Number(count), days: Number(days), sources, hint, sample, order: i });
    rowOrder.push({ action, word });
  }

  check('rare OOV "flurp" (< min-count/days) is auto-dropped from review-words.tsv', !rowsByWord.has('flurp'));
  check('dominated low-count QWERTY slip "thw" (>= 20x by "the") is auto-dropped', !rowsByWord.has('thw'), JSON.stringify(rowsByWord.get('thw')));
  check('repaired *correction typos "awkard" and "oprva" do not pollute review-words.tsv', !rowsByWord.has('awkard') && !rowsByWord.has('oprva'));

  for (const keepWord of ['jj', 'njn', 'smol', 'kafickoo', 'kamoo', 'zebricko']) {
    const row = rowsByWord.get(keepWord);
    check(`"${keepWord}" is pre-filled as KEEP in review-words.tsv`, row?.action === 'KEEP', JSON.stringify(row));
  }
  check('"jj" and "njn" carry CHAT_ABBREV hint', rowsByWord.get('jj')?.hint.includes('CHAT_ABBREV') && rowsByWord.get('njn')?.hint.includes('CHAT_ABBREV'));

  const tehRow = rowsByWord.get('teh');
  check(
    'high-count habitual typo "teh" (count >= 15) is rescued into DROP block with LIKELY_TYPO:the(...,swap)',
    tehRow?.action === 'DROP' && /^LIKELY_TYPO:the\(\d+x,swap\)$/.test(tehRow.hint),
    JSON.stringify(tehRow),
  );

  // Verify KEEP block comes strictly before DROP block.
  const firstDropIdx = rowOrder.findIndex((r) => r.action === 'DROP');
  const lastKeepIdx = rowOrder.map((r) => r.action).lastIndexOf('KEEP');
  check(
    'all KEEP rows are sorted before all DROP rows in review-words.tsv',
    firstDropIdx > lastKeepIdx && lastKeepIdx >= 0,
    JSON.stringify(rowOrder),
  );

  // --- Simulate 2-minute human edit of review-words.tsv ---
  // - Delete the "deleteme" line completely (must act like DROP + segment break)
  // - Change "kamoo" -> MAP:kámo
  // - Change "zebricko" -> MAP:zebřičko (custom OOV target!)
  // - Change "tehh" -> MAP:the
  // - Leave "jj", "njn", "smol", "kafickoo" as KEEP and "teh" as DROP
  const editedLines = reviewRaw
    .split('\n')
    .filter((line) => !line.includes('\tdeleteme\t'))
    .map((line) => {
      if (line.includes('\tkamoo\t')) return line.replace(/^(?:KEEP|DROP)\t/, 'MAP:kámo\t');
      if (line.includes('\tzebricko\t')) return line.replace(/^(?:KEEP|DROP)\t/, 'MAP:zebřičko\t');
      if (line.includes('\ttehh\t')) return line.replace(/^(?:KEEP|DROP)\t/, 'MAP:the\t');
      return line;
    });
  writeFileSync(reviewPath, editedLines.join('\n'), 'utf8');

  // --- Run subcommand 2: apply ---
  const cleanedPath = path.join(workDir, 'cleaned-messages.jsonl');
  const applyRes = spawnSync(
    dotnetBin,
    [
      toolPath,
      'apply',
      '--repo', rootDir,
      '--review', reviewPath,
      '--out', cleanedPath,
      signalPath,
      discordPath,
      claudePath,
      chatgptPath,
    ],
    { encoding: 'utf8', cwd: tmpDir },
  );

  check('apply exits with code 0', applyRes.status === 0, applyRes.stderr || applyRes.stdout);
  const leakedApply = privateProbes.filter((w) => applyRes.stdout.toLowerCase().includes(w));
  check('apply stdout leaks zero personal OOV words or snippets', leakedApply.length === 0, leakedApply.join(', '));

  const approvedPath = path.join(workDir, 'approved-words.json');
  check('apply writes cleaned-messages.jsonl and approved-words.json', existsSync(cleanedPath) && existsSync(approvedPath));

  const cleanedMsgs = readFileSync(cleanedPath, 'utf8')
    .trim()
    .split('\n')
    .map((line) => JSON.parse(line));

  const findByTs = (tsSec) => cleanedMsgs.find((m) => Math.abs(m.ts - tsSec) < 0.01);

  // Check *correction repairs & dropped *correction lines:
  const repairedAwkward = findByTs(corrBase + 0.25);
  check(
    '*awkward repairs "awkard" -> "awkward" in preceding Discord message',
    JSON.stringify(repairedAwkward?.segments) === JSON.stringify([['that', 'meeting', 'felt', 'really', 'awkward', 'today']]),
    JSON.stringify(repairedAwkward),
  );
  check('*awkward correction line itself was dropped', !findByTs(corrBase + 12.75));

  const repairedOprava = findByTs(corrBase + 100);
  check(
    'oprava* repairs "oprva" -> "oprava" (plus stripped "rano" -> "ráno") in Signal message',
    JSON.stringify(repairedOprava?.segments) === JSON.stringify([['poslal', 'jsem', 'ti', 'oprava', 'hned', 'ráno']]),
    JSON.stringify(repairedOprava),
  );
  check('oprava* correction line itself was dropped', !findByTs(corrBase + 125));

  const repairedTwoWord = findByTs(corrBase + 150);
  check(
    '2-word *a lot repairs fused "alot" -> "a", "lot" within 8s',
    JSON.stringify(repairedTwoWord?.segments) === JSON.stringify([['we', 'learned', 'a', 'lot', 'today']]),
    JSON.stringify(repairedTwoWord),
  );
  check('2-word *a lot correction line itself was dropped', !findByTs(corrBase + 158));

  const crossSrcSignal = findByTs(corrBase + 175);
  check(
    'cross-source *mistake (discord after signal) does not merge across sources',
    JSON.stringify(crossSrcSignal?.segments) === JSON.stringify([['i', 'made', 'a'], ['earlier']]) &&
      Boolean(findByTs(corrBase + 179)),
    JSON.stringify(crossSrcSignal),
  );

  // Outside 45s window: "*strange" was NOT applied to "strnge", so OOV "strnge" was dropped with a segment break!
  const unmergedLate = findByTs(corrBase + 200);
  check(
    '> 45s *correction does not merge, and remaining rare slip splits segment cleanly',
    JSON.stringify(unmergedLate?.segments) === JSON.stringify([['we', 'saw', 'a'], ['light', 'outside']]),
    JSON.stringify(unmergedLate),
  );
  // Markdown *really* **great** and *great* kept as normal words without segment breaks:
  const inlineMdMsg = findByTs(corrBase + 300);
  const markdownMsg = findByTs(corrBase + 305);
  check(
    'Markdown *italics* and **bold** strip outer asterisks without dropping words or breaking bigrams',
    JSON.stringify(inlineMdMsg?.segments) === JSON.stringify([['that', 'movie', 'was', 'really', 'great']]) &&
      JSON.stringify(markdownMsg?.segments) === JSON.stringify([['great']]),
    JSON.stringify({ inlineMdMsg, markdownMsg }),
  );

  // Check unambiguous stripped-Czech + -li clitic + CS_COLLOQ restoration:
  const msg6a = findByTs(probeBase + 10);
  check(
    'unambiguous stripped CS, -li clitic, and CS_COLLOQ restore diacritics',
    msg6a?.lang === 'cs' &&
      JSON.stringify(msg6a.segments) ===
        JSON.stringify([['nevím', 'proč', 'to', 'není', 'hotové', 'když', 'už', 'jdu', 'na', 'kafíčko', 'půjde-li', 'to', 's', 'zelenýho', 'hrnku']]),
    JSON.stringify(msg6a),
  );

  // Check ambiguous Czech homographs:
  const msg6b = findByTs(probeBase + 20);
  check(
    'homographs "ze" -> "že" and "domu" -> "domů" restore in unaccented CS context',
    JSON.stringify(msg6b?.segments) === JSON.stringify([['myslím', 'že', 'už', 'půjdu', 'domů']]),
    JSON.stringify(msg6b),
  );

  const msg6c = findByTs(probeBase + 30);
  check(
    'homographs "ze" (preposition) and "domu" (genitive) stay unaccented when bigrams favor them',
    JSON.stringify(msg6c?.segments) === JSON.stringify([['šel', 'ze', 'školy', 'rovnou', 'do', 'domu']]),
    JSON.stringify(msg6c),
  );

  const msg6d = findByTs(probeBase + 40);
  check(
    'homograph "dal" stays verb "dal" in clause 1 and restores to adverb "dál" in clause 2',
    JSON.stringify(msg6d?.segments) === JSON.stringify([['dal', 'mi', 'to', 'včera'], ['půjdeme', 'ještě', 'o', 'kousek', 'dál']]),
    JSON.stringify(msg6d),
  );

  const msg6e = findByTs(probeBase + 50);
  check(
    'homographs "rad"->"rád", "mam"->"mám", "mel"->"měl", and "ji" vs "jí" disambiguate accurately',
    JSON.stringify(msg6e?.segments) ===
      JSON.stringify([
        ['jsem', 'moc', 'rád', 'že', 'už', 'mám', 'čas', 'a', 'on', 'měl', 'pravdu'],
        ['viděl', 'jsem', 'ji', 'včera', 'a', 'řekl', 'jí', 'pravdu'],
      ]),
    JSON.stringify(msg6e),
  );

  const msg6f = findByTs(probeBase + 60);
  check(
    'already-accented Czech message preserves deliberate ASCII "ze" and "domu"',
    JSON.stringify(msg6f?.segments) === JSON.stringify([['myslím', 'že', 'šel', 'ze', 'školy', 'rovnou', 'do', 'domu']]),
    JSON.stringify(msg6f),
  );

  // Check English homograph protection + contraction restoration:
  const msg6g = findByTs(probeBase + 70);
  check(
    'English message keeps "ted", "me", "plan" in English and restores "im"->"i\'m", "dont"->"don\'t"',
    msg6g?.lang === 'en' &&
      JSON.stringify(msg6g.segments) === JSON.stringify([["i'm", 'sure', 'ted', "don't", 'want', 'to', 'let', 'me', 'change', 'the', 'plan']]),
    JSON.stringify(msg6g),
  );

  // Check mixed EN+CS message detection & clause-local restoration:
  const msg6h = findByTs(probeBase + 80);
  check(
    'code-switched EN+CS message tags lang="mixed", restoring CS clause while preserving EN clause',
    msg6h?.lang === 'mixed' &&
      JSON.stringify(msg6h.segments) ===
        JSON.stringify([['ten', 'nový', 'build', 'už', 'funguje', 'skvěle', 'let', 'me', 'check', 'the', 'server', 'logs', 'tomorrow']]),
    JSON.stringify(msg6h),
  );

  // Check inline code, CLI flags, camelCase, snake_case, hex/digits stripping + zero false bigrams + ms/ISO timestamps + AI weight:
  const claudeMsg = cleanedMsgs.find((m) => m.src === 'claude');
  check(
    'Claude message parses Unix ms timestamp, tags kind="ai" weight=0.5, and splits around stripped code/tech tokens',
    claudeMsg &&
      Math.abs(claudeMsg.ts - (probeBase + 90.45)) < 0.01 &&
      claudeMsg.kind === 'ai' &&
      claudeMsg.weight === 0.5 &&
      JSON.stringify(claudeMsg.segments) ===
        JSON.stringify([['check'], ['and', 'run'], ['on'], ['or'], ['plus'], ['tomorrow']]),
    JSON.stringify(claudeMsg),
  );
  const claudeBigrams = adjacentBigrams(claudeMsg?.segments ?? []);
  check(
    'stripped technical tokens create zero false cross-gap bigrams',
    claudeBigrams.length === 1 && claudeBigrams[0] === 'and run',
    JSON.stringify(claudeBigrams),
  );

  const chatgptMsg = cleanedMsgs.find((m) => m.src === 'chatgpt');
  check(
    'ChatGPT message parses ISO-8601 timestamp and strips fenced code block + camelCase with span breaks',
    chatgptMsg &&
      chatgptMsg.ts === Date.parse('2025-01-08T12:30:00Z') / 1000 &&
      chatgptMsg.kind === 'ai' &&
      JSON.stringify(chatgptMsg.segments) ===
        JSON.stringify([['please', 'explain', 'how'], ['interacts', 'with'], ['in', 'practice']]),
    JSON.stringify(chatgptMsg),
  );

  // Check DROP ("teh"), deleted TSV line ("deleteme"), auto-dropped QWERTY slip ("thw"), and MAP: overrides:
  const droppedTehMsg = cleanedMsgs.find((m) => JSON.stringify(m.segments).includes('"broken"'));
  check(
    'DROP typo "teh" splits segment into [["we","fixed"],["broken","button","yesterday"]] (zero "fixed broken" bigram)',
    JSON.stringify(droppedTehMsg?.segments) === JSON.stringify([['we', 'fixed'], ['broken', 'button', 'yesterday']]),
    JSON.stringify(droppedTehMsg),
  );

  const deletedLineMsg = cleanedMsgs.find((m) => JSON.stringify(m.segments).includes('"right"') && JSON.stringify(m.segments).includes('"away"'));
  check(
    'deleting a row from review-words.tsv ("deleteme") drops the word and splits the segment',
    JSON.stringify(deletedLineMsg?.segments) === JSON.stringify([['please', 'check'], ['right', 'away']]),
    JSON.stringify(deletedLineMsg),
  );

  const autoDroppedThwMsg = cleanedMsgs.find((m) => JSON.stringify(m.segments).includes('"kitchen"'));
  check(
    'auto-dropped QWERTY slip "thw" splits segment with zero false "open kitchen" bigram',
    JSON.stringify(autoDroppedThwMsg?.segments) === JSON.stringify([['open'], ['kitchen', 'window', 'now']]),
    JSON.stringify(autoDroppedThwMsg),
  );

  const mappedTheMsg = cleanedMsgs.find((m) => JSON.stringify(m.segments).includes('"jacket"'));
  check(
    'MAP:the replaces "tehh" inline without splitting the segment',
    JSON.stringify(mappedTheMsg?.segments) === JSON.stringify([['bring', 'the', 'warm', 'jacket', 'tonight']]),
    JSON.stringify(mappedTheMsg),
  );

  const mappedKamoMsg = cleanedMsgs.find((m) => JSON.stringify(m.segments).includes('"platí"'));
  check(
    'MAP:kámo replaces "kamoo" and preserves segment restoration ("zítra", "platí")',
    JSON.stringify(mappedKamoMsg?.segments) === JSON.stringify([['jasně', 'kámo', 'zítra', 'platí']]),
    JSON.stringify(mappedKamoMsg),
  );

  const mappedZebrickoMsg = cleanedMsgs.find((m) => JSON.stringify(m.segments).includes('"zebřičko"'));
  check(
    'MAP:zebřičko replaces "zebricko" with custom accented nickname and restores surrounding Czech ("jak se máš")',
    JSON.stringify(mappedZebrickoMsg?.segments) === JSON.stringify([['ahoj', 'zebřičko', 'jak', 'se', 'máš']]),
    JSON.stringify(mappedZebrickoMsg),
  );

  // Check approved-words.json and live PersonalModel integration:
  const approved = JSON.parse(readFileSync(approvedPath, 'utf8'));
  check(
    'approved-words.json enrolls KEEP words ("jj", "njn", "smol", "kafickoo") and custom MAP target ("zebřičko")',
    approved.counts?.jj === 10 &&
      approved.counts?.njn === 7 &&
      approved.counts?.smol === 8 &&
      approved.counts?.kafickoo === 16 &&
      approved.counts?.['zebřičko'] === 6,
    JSON.stringify(approved.counts),
  );
  check(
    'approved-words.json excludes dropped typos and static dictionary MAP targets ("teh", "thw", "the", "kámo")',
    !('teh' in approved.counts) &&
      !('thw' in approved.counts) &&
      !('deleteme' in approved.counts) &&
      !('the' in approved.counts) &&
      !('kámo' in approved.counts),
    JSON.stringify(approved.counts),
  );

  const pm = new PersonalModel(null);
  let allApprovedValid = true;
  for (const [w, count] of Object.entries(approved.counts)) {
    if (!isValidWord(w)) allApprovedValid = false;
    pm.pin(w);
    pm.setCount(w, count);
  }
  for (const msg of cleanedMsgs) {
    for (const seg of msg.segments) {
      for (let i = 0; i < seg.length; i++) {
        pm.learn(seg[i], {
          prev: i >= 1 ? seg[i - 1] : null,
          prev2: i >= 2 ? seg[i - 2] : null,
          atStart: i === 0,
        });
      }
    }
  }
  check(
    'approved-words.json and cleaned-messages.jsonl enroll cleanly into PersonalModel with zero cross-gap bigrams',
    allApprovedValid &&
      pm.pinned.has('smol') &&
      pm.pinned.has('kafickoo') &&
      pm.pinned.has('zebřičko') &&
      !pm.uni.has('teh') &&
      !pm.bi.get('fixed')?.has('broken'),
  );

  // --- Standalone copied-folder test (outside phonekeeb repo, zero flags/args) ---
  const copiedDir = path.join(tmpDir, 'outside-copy', 'personal-typos');
  cpSync(bundleDir, copiedDir, { recursive: true });
  const copiedTool = path.join(copiedDir, 'personal-typos.cs');

  check(
    'copied standalone folder contains personal-typos.cs, HTML viewers, and all 6 bundled data/*.js files',
    existsSync(copiedTool) &&
      existsSync(path.join(copiedDir, 'review-table.html')) &&
      existsSync(path.join(copiedDir, 'review-cards.html')) &&
      existsSync(path.join(copiedDir, 'data', 'words-en.js')) &&
      existsSync(path.join(copiedDir, 'data', 'words-ext-en.js')) &&
      existsSync(path.join(copiedDir, 'data', 'words-cs.js')) &&
      existsSync(path.join(copiedDir, 'data', 'words-ext-cs.js')) &&
      existsSync(path.join(copiedDir, 'data', 'bigrams-en.js')) &&
      existsSync(path.join(copiedDir, 'data', 'bigrams-cs.js')),
  );

  // Drop *.jsonl files directly next to personal-typos.cs, plus a decoy
  // cleaned-messages.jsonl that auto-discovery must ignore.
  const copySignalRows = [];
  for (let i = 0; i < 6; i++) {
    copySignalRows.push({
      ts: BASE_TS + (i % 3) * DAY + 500 + i,
      text: 'jj myslim ze uz pujdu domu na kaficko',
    });
  }
  writeJsonl(path.join(copiedDir, 'signal.jsonl'), copySignalRows);
  writeJsonl(path.join(copiedDir, 'discord.jsonl'), [
    { ts: BASE_TS + 900, text: 'we felt awkard yesterday' },
    { ts: BASE_TS + 905, text: '*awkward' },
  ]);
  writeJsonl(path.join(copiedDir, 'gpt.jsonl'), [
    { ts: BASE_TS + 950, src: 'gpt', text: 'explain how the compiler optimizes loops' },
  ]);
  writeJsonl(path.join(copiedDir, 'cleaned-messages.jsonl'), [
    { ts: BASE_TS + 999, src: 'decoy', text: 'decoyword should never be ingested' },
  ]);

  const standaloneAnalyze = spawnSync(
    dotnetBin,
    ['personal-typos.cs', 'analyze'],
    { encoding: 'utf8', cwd: copiedDir },
  );
  check(
    'standalone zero-arg "dotnet personal-typos.cs analyze" succeeds outside repo',
    standaloneAnalyze.status === 0 &&
      standaloneAnalyze.stdout.includes('Input files: 3 (auto-discovered next to script)') &&
      standaloneAnalyze.stdout.includes('source gpt: 1 messages (ai, weight=0.5)'),
    standaloneAnalyze.stderr || standaloneAnalyze.stdout,
  );

  const standaloneReview = path.join(copiedDir, 'personal-work', 'review-words.tsv');
  const standalonePreloadJs = path.join(copiedDir, 'personal-work', 'review-words.data.js');
  check(
    'standalone analyze writes personal-work/review-words.tsv and file:// preload review-words.data.js',
    existsSync(standaloneReview) &&
      existsSync(standalonePreloadJs) &&
      readFileSync(standalonePreloadJs, 'utf8').startsWith('window.__REVIEW_TSV__ = "'),
  );

  const standaloneApply = spawnSync(
    dotnetBin,
    ['personal-typos.cs', 'apply'],
    { encoding: 'utf8', cwd: copiedDir },
  );
  check(
    'standalone zero-arg "dotnet personal-typos.cs apply" succeeds outside repo',
    standaloneApply.status === 0 &&
      standaloneApply.stdout.includes('Input files: 3 (auto-discovered next to script)'),
    standaloneApply.stderr || standaloneApply.stdout,
  );

  const standaloneCleaned = readFileSync(path.join(copiedDir, 'personal-work', 'cleaned-messages.jsonl'), 'utf8')
    .trim()
    .split('\n')
    .map((l) => JSON.parse(l));
  const standaloneApproved = JSON.parse(readFileSync(path.join(copiedDir, 'personal-work', 'approved-words.json'), 'utf8'));

  const standaloneDiscord = standaloneCleaned.find((m) => m.src === 'discord');
  const standaloneSignal = standaloneCleaned.find((m) => m.src === 'signal');
  const standaloneGpt = standaloneCleaned.find((m) => m.src === 'gpt');

  check(
    'standalone apply restores Czech diacritics, repairs *awkward, tags src="gpt" as ai (0.5), enrolls "jj", and skips decoy cleaned-messages.jsonl',
    standaloneCleaned.length === 8 &&
      !standaloneCleaned.some((m) => m.src === 'decoy') &&
      standaloneGpt?.kind === 'ai' &&
      standaloneGpt?.weight === 0.5 &&
      JSON.stringify(standaloneDiscord?.segments) ===
        JSON.stringify([['we', 'felt', 'awkward', 'yesterday']]) &&
      JSON.stringify(standaloneSignal?.segments) ===
        JSON.stringify([['jj', 'myslím', 'že', 'už', 'půjdu', 'domů', 'na', 'kafíčko']]) &&
      standaloneApproved.counts?.jj === 6,
    JSON.stringify({ discord: standaloneDiscord, signal: standaloneSignal, gpt: standaloneGpt, approved: standaloneApproved.counts }),
  );
} finally {
  rmSync(tmpDir, { recursive: true, force: true });
}

process.exit(failures ? 1 : 0);
