# Droneboard-Inspired Upgrade Campaign: Accomplishments and Open Directions (`b43` to `b52`)

Written 2026-12-30. This document records everything built, measured, and merged between `b43` (`4c664fc`) and `b52` (`ddb7a7d`) following the initial audit and `jooray/droneboard` (`v0.3.2`) study in `droneboard-research.md`.

---

## 1. Before vs After Summary (`b43` vs `b52`)

All prediction metrics below come from the public 400 MiB OpenSubtitles v2018 held-out evaluation split (`HOLDOUT_MOD = 100`, `tools/eval-prediction.mjs`), the public 16-case Prediction Game (`tools/eval-game.mjs`), and the synthetic noisy-stroke wheel harness (`tools/eval-gesture-channel.mjs`).

| Area | `b43` Baseline (`4c664fc`) | `b52` Shipped (`ddb7a7d`) | Delta / Outcome |
|---|---|---|---|
| **Static lexicon (`EN` / `CS`)** | `50,000` / `150,000` (`aspell`) | **`75,000` / `400,000`** (`Harper v3.3.0` + LibreOffice `hunspell cs_CZ 25.2` + `CS_COLLOQ` + `-li`) | `475,000` total forms; removed all 23 top-15k stripped ASCII CS leaks (`ted`, `ja`, `neni`, `uz`, `kdyz`) |
| **Held-out token coverage (`EN` / `CS`)** | `~97.5%` / `94.46%` (with tail leaks) | **`97.64%` / `94.86%`** (`OOV 2.36%` / `5.14%`) | Cleaner English tail (`100%` `15k+` sampled `B` rejection) + deeper Czech inflection reach |
| **All-token Keystroke Savings `KSS@6`** | `50.96%` EN / `40.25%` CS | **`57.28%` EN / `49.07%` CS** | **`+6.32pp` EN / `+8.82pp` CS** (`McNemar p < 1e-60`) |
| **Core `next-word` `hit@1 / hit@3`** | `21.1 / 36.9%` EN, `20.0 / 33.6%` CS | **`25.0 / 41.5%` EN, `25.1 / 39.1%` CS** | `+3.9 / +4.6pp` EN, `+5.1 / +5.5pp` CS |
| **Core `prefix-2` `hit@1 / hit@3`** | `64.2 / 77.3%` EN, `59.9 / 74.7%` CS | **`74.8 / 90.5%` EN, `70.7 / 87.6%` CS** | Surpasses 5.56 MB KenLM (`66.0 / 85.4%`) and 3.46 GB `Czech-GPT-2-XL` (`58.7 / 78.5%`) |
| **Prediction Game (`tools/eval-game.mjs`)** | `8 / 15` | **`10 / 15`** (`10 / 16` after adding Case 17) | Solves both Czech semantic cases locally (`#9 zaplavat` at rank 4, `#10 kuře` at rank 5) |
| **Typo & boundary repair** | Core-only 3k scan; no swaps; no splits | **Swaps + 60k SymSpell + 2-word split + continuous 8pen geometry channel** | Swaps `+39.5pp` EN / `+37.1pp` CS; ext typos `2.7% -> 40.8%`; 2-word splits `95.0%` EN / `87.1%` CS; 8pen crossing grazes `+19.1pp` EN / `+16.2pp` CS `hit@1` |
| **Per-keystroke latency (Chromium)** | `~0.4 ms` over `200k` words | **`0.19 ms` mean in-word key** (`3.27 ms` 1-word neural commit, prefetched on `pointerdown`) | Sub-millisecond across `475k` words + trigrams + 6-layer `StripedLM` |
| **Engine boundary & hosts** | Coupled root scripts | **Zero-DOM `engine/` + `engine/data/`** (`tests/engine-boundary-unit.mjs`) | Consumed by `index.html` (8pen), `dictionary.html`, `bench.html`, and `qwerty.html` (physical QWERTY) |
| **Offline personalization suite** | Live typing counts only | **Zero-cloud `.NET 11` pipeline + IndexedDB `.bin` import + HTML guide** | Exporters, PII scrubber, interactive `review-table.html` / `review-cards.html`, `PersonalModel` seeder, and L2-anchored `StripedLM` fine-tuner |

---

## 2. What Landed by Pull Request (`#1` to `#12`)

### PR #1: Audit Bug Fixes (`b44`, `676612e`)
Fixed all 12 bugs cataloged in Section 1 of `droneboard-research.md` without changing static language tables so subsequent experiments had a clean baseline:
- **Extension-aware typo detector (`dictionary.js`)**: Loaded `words-ext-{en,cs}.js` before running `typoCorrection()` (fixing a **42.9%** false-positive typo rate on valid Czech extension inflections) and changed bulk cleanup from `model.block(word)` to `model.forget(word)`.
- **Prefix-case preservation on chips (`main.js`, `prediction.js`)**: Kept dictionary entries lowercase by default while transferring deliberate capital-loop casing onto tapped chips (`"Cau" -> "Čau"`, `"Im" -> "I'm"`, `"CAU" -> "ČAU"`) and preserving explicit casing on pinned `PersonalModel` words (`"OSN"`, `"iPhone"`).
- **Settled-outcome learning & stripped-Czech guard**: Added a 1-word commit delay so immediately backspaced or East-glide-deleted slips never enroll into `PersonalModel`, and blocked OOV plain-ASCII tokens from enrolling when they merely duplicate the stripped `matchKey` of an accented Czech word.
- **Pointer, race, import, and PWA fixes**: Added `pointercancel` handlers in `main.js` (restoring `glide.deleted`) and `game.js`; stopped `game.js` `pointerup` from erasing completed trace ink; fixed the async suggestion-chip detachment race; added strict bounds and delimiter validation (`validatePersonalStore`) plus merge import on `dictionary.html`; precached `words-ext-*.js` in `sw.js`; surfaced `tri:...` load errors in `#hud`; and added `predictWithScores()`.

### PR #2: Spellcheck Upgrade, Columnar Indexing, and `75k` / `400k` Vocabularies (`b45`, `f147bd2`)
- **Paired significance harness (`tools/paired-stats.mjs`)**: Added McNemar exact/chi-square tests and 1,000x paired bootstrap 95% confidence intervals to `tools/eval-prediction.mjs` and `tools/eval-game.mjs` (inspired by Droneboard's `paired_eval.py`).
- **Best-of-breed spellcheck gates (`tools/build-wordlists.py`)**:
  - **English**: Switched from case-folded `aspell` to **Automattic `Harper v3.3.0`**, allowing Title-case entries in lowercase up to rank 10,000 and requiring exact-lowercase membership past rank 10,000 to block surname and OCR noise.
  - **Czech**: Switched from `aspell cs` to **LibreOffice `hunspell cs_CZ` (`25.2+`)** across all ranks `0..N` (removing the `< 15,000` bypass), augmented with 11 `CS_COLLOQ` colloquial suffix mappings (`-ej`, `-ýho`, `-ýmu`, `-ama`, `-ujou`, `-aj`), hyphenated `-li` clitics (`chcete-li`, `je-li`), and diacritic-line OpenSubtitles ranking counts so rare morphological homographs (`mam`, `mel`, `novy`, `dobry`) drop to their true corpus frequencies.
- **Columnar 1-to-4-letter extension buckets**: Scaled combined vocabulary to **75,000 EN + 400,000 CS words** (`+0.35pp` CS `KSS@6`, `95% CI [+0.19pp, +0.53pp]`) while keeping mean latency at `0.22 ms`.

### PR #3: Predictor Ranking, Wide Bigrams, SymSpell, and Missing-Space Split (`b46`, `2bc9507`)
Ran controlled one-by-one ablations across 14 targeted slices (`tools/eval-stage3.mjs`), lifting held-out `KSS@6` by `+1.07pp` EN (`50.96% -> 52.02%`) and `+1.44pp` CS (`40.60% -> 42.05%`):
- **Dual exact + folded n-gram lookup (`SAME_PATH = 0.4`)**: Stopped dropping the 102 core bigram heads (`"we're"`, `"we'll"`, `'jí'`, `'dobře'`, `'může'`) that collided under `matchKey`, using exact surface heads when diacritics or apostrophes are present and prior-blended folded heads on plain ASCII (`+7.3pp` EN / `+6.6pp` CS `KSS@6` right after colliding heads).
- **Wide pruned bigrams + unseen-mass normalization + `q_min` clamp**: Expanded bigrams beyond the 3,000-word core (`15k` EN / `25k` CS heads, `30k` EN / `50k` CS targets, cap `48`), normalized backoff `gamma` over unseen unigram mass, and clamped backed-off unigrams smoothly against each head's dropped-tail floor `q_min`.
- **Sticky 2-state HMM language posterior**: Added `LANG_SWITCH_P = 0.05`, `COGNATE_MARGIN = 1.2`, and prefix-length-scaled `LANG_FLOORS = [0.005, 0.005, 0.02, 0.05]`, cutting 1-letter English intrusion in settled Czech by **66%** (`2.05% -> 0.70%`).
- **Typo & split repair**: Added pluggable `options.typoScorer`, adjacent 2-letter swaps (`+39.5pp` EN / `+37.1pp` CS `hit@1`), `minExtraDelLen = 3` (blocking 2-to-1 deletes like `"am" -> "a"`), a 60k-word 4-to-3 SymSpell delete index (`2.7% -> 40.8%` EN `hit@1` on extension typos), and missing-space 2-word split repair (`"thecat" -> "the cat"`, `"jakse" -> "jak se"`, `95.0%` EN / `87.1%` CS `hit@1`).
- **Documented negative ablations (reverted)**: Kneser-Ney continuation backoff `P_cont` flattened unigrams (`~ P_uni^0.73`) and hurt mid-rank completions pushed into backoff by top-48 caps (`-0.5pp` `prefix-2`, Game `8/15 -> 7/15`); cross-message start-language bias hurt code-switched openers; blanket `minTypoLen = 3` wiped out `typo-2`.

### PR #4 & PR #5: Word-Level `StripedLM` Neural Models and Pure-JS Runtime (`b47`, `4b9f2c7`, `7b757d3`)
- Added Prediction Game Case 17 (`"Well this is akw" -> "awkward"`, PR #4).
- Trained two register-matched 6-layer word-level `StripedLM` models (`tools/train-mini-lm.py`, `lm-en.bin` `3.48 MiB` gz for `20,479` EN words; `lm-cs.bin` `4.98 MiB` gz for `32,767` CS words) on the zero-leakage 400 MiB OpenSubtitles split with punctuated 48-token windows, `RoPE` `GQA 4/2`, 4-tap causal `conv1d`, SwiGLU, log-unigram output bias, **zero-runtime-cost foldable `32k` character 3-to-5-gram `MorphBag`** (`-13.4%` Czech dev perplexity, `+0.80pp` `KSS@6`), and **calibrated `<unk>` tail allocation** (`-59.0%` full-stream perplexity vs `ignore_index = UNK`).
- Shipped zero-dependency `mini-lm.js` (`MLM1` INT8/INT4 reader with incremental KV/conv position cache and `pointerdown` context prefetch) behind the lazy `"Neural LM"` toggle, mixing linearly as `0.55 * P_neural + 0.45 * P_ngram` (beating log-linear pooling across every `alpha`). Lifted `KSS@6` by **`+5.25pp` EN (`57.28%`)** and **`+7.03pp` CS (`49.07%`)**, and raised the Prediction Game from `8/15` to **`10/15`**.

### PR #6: Standalone `engine/` Extraction (`b48`, `6bbc17f`)
- Moved `prediction.js`, `mini-lm.js`, and all language tables/binaries into `engine/` and `engine/data/` via `git mv`, and extracted universal cursor parsing (`parseTextContext`), suggestion replacement (`applyAcceptedSuggestion`), settled-outcome `LearnTracker`, `findTypoSuspects`, and chunked loaders into `engine/session.js` + `engine/index.js` (`engine/README.md`).
- Added `tests/engine-boundary-unit.mjs` enforcing zero `../` imports and zero DOM, storage, or 8pen symbols inside `engine/`.

### PR #7, PR #8, & PR #10: Zero-Cloud `.NET 11` Personalization Pipeline (`b49`, `c77db03`, `e96c4a4`, `54b9d7d`)
- **Exporters & PII cleaner (`tools/personal-sources-exports/`, PR #7)**: Zero-dependency `.NET 11` file-based apps extracting self-authored messages from Signal, Discord, Claude, and ChatGPT exports while scrubbing URLs, emails, fenced code, secrets, hashes, paths, IPs, and phone numbers.
- **Typo vs slang/joke filter (`tools/personal-typos/`, PR #7)**: Self-contained `.NET 11` `analyze`/`apply` pipeline with `*correction` self-repair, Czech Viterbi diacritic restoration, segment breaks at removed tokens (preventing false stitched bigrams), and two offline HTML triage editors (`review-table.html` and `review-cards.html`) for fast `KEEP` / `DROP` / `MAP:` review.
- **Offline model builder & neural fine-tuner (`tools/personal-build/`, PR #8)**: Pure `.NET 11` builder producing a cap-safe (`<= 35,000` scaled tokens, `< 50,000` `DECAY_LIMIT`), recency-weighted, EN/CS-balanced `personal-model.json` (with persisted optimal `weight`) plus L2-anchored `bias + lnF` personal `StripedLM` binaries (`lm-{en,cs}.personal.bin`, 0 extra runtime bytes) and a numeric-only chronological 90/10 held-out ablation report. Added local `IndexedDB` `.bin` import/reset on `dictionary.html` (`personal-lm-store.js`) and an end-to-end user walkthrough (`personalization-guide.html`, PR #10).

### PR #9: Standalone Desktop QWERTY Playground (`b51`, `3b672fe`)
- Added `qwerty.html` + `qwerty.js` over `./engine/index.js`, sharing `localStorage` `PersonalModel` and `IndexedDB` personal `MiniLM` weights with `dictionary.html` so physical-keyboard prediction, Czech diacritic restoration, confidence scores, and keyboard acceptance shortcuts (`Tab`, number keys) can be tested directly in a standard `<textarea>`.

### PR #11 *(Open Draft, Parked)*: Short-Prefix Dead-End Typo Polish (`feat/short-prefix-typo-polish`)
- Draft PR probing `extSymDel` and swapped 3-letter `extThree` buckets on dead-end 3-letter prefixes (`topExact.length === 0`) alongside edit-kind weighting (`swap` vs `extra-char delete`), addressing Prediction Game Case 17 (`"Well this is akw" -> "awkward"`) and similar 3-letter transpositions (`"cuo" -> "couch"`, `"zrp" -> "zprávu"`). Parked as draft for a later tuning decision.

### PR #12: Track B 8pen Wheel Upgrades (`b52`, `ddb7a7d`)
Built in parallel across three isolated workspaces and verified end-to-end:
- **Continuous 8pen wheel geometry channel (`gesture-decoder.js`, `gesture-channel.js`, `tools/eval-gesture-channel.mjs`)**: Emits continuous angular arm margins, radial/crossing excursion margins, backtrack flags, and stroke `gap` on every committed letter (`commit.obs`), feeding a Gaussian boundary-graze likelihood scorer (`createGestureTypoScorer`) into `Predictor({ typoScorer })` outside `engine/`. Lifted noisy-stroke `hit@1` by **`+19.10pp` EN / `+16.20pp` CS** on crossing grazes and **`+6.70pp` EN / `+4.00pp` CS** under `28 deg` Gaussian thumb noise (plus `+1.70pp` EN / `+1.20pp` CS even on clean strokes).
- **Ergonomic uppercase UX (`main.js`, `index.html`, `style.css`, `tests/uppercase-flow.mjs`)**: Added vertical upward swipe (`>= 18 px` with live preview and drag-back cancel) on any suggestion chip to commit `Title` or `ALL-CAPS` forms without 5-to-8-crossing wheel loops, wired stationary West-sector tap (`⇧`) as one-shot shift / post-hoc `lower -> Title -> UPPER` case cycle, and added an off-by-default `"Auto-capitalize sentences"` toggle in Settings.
- **Word-flow figure-eight drills (`game.html`, `game.js`, `wheel-svg.js`, `tests/game-flow.mjs`)**: Added a `Letters | Word flow` switch in `game.html` drilling high-`flowJoin()` 2-to-4-letter English and Czech words as continuous center-transit strokes without lifting the thumb, complete with multi-loop ghost trace overlays and separate per-layout Leitner persistence (`phonekeeb.game.words.v1`).

---

## 3. Open Directions From Here

With `engine/` decoupled from the 8pen wheel UI, future work splits cleanly into two independent tracks.

### Track A: Universal `engine/` and Desktop / Browser Hosts

1. **Manifest V3 Desktop Browser Extension MVP**:
   - Package `engine/index.js` and `engine/data/*` into a local-only Chrome/Firefox extension holding one shared `PersonalModel` and personal `MiniLM` store (`chrome.storage.local` + `IndexedDB`) across all tabs.
   - Build a thin host DOM adapter (`setRangeText` for `<textarea>`/`<input>`, and `beforeinput`/`insertText` dispatch for ProseMirror/Slate/Lexical `contenteditable` editors) with strict password, OTP, and sensitive-domain exclusion rules.
2. **Physical QWERTY Spatial Channel & Desktop Auto-Commit Policy**:
   - Implement a QWERTY `options.typoScorer` combining physical key adjacency (`qwerty-map.js`) with cross-hand roll transpositions.
   - Add code and technical-token immunity (`camelCase`, `snake_case`, `--flags`, paths, inline code editors) plus confidence-gated **on-Space Czech diacritic and typo restoration** (using `predictWithScores()` margins) paired with **1-Backspace instant undo**. Prototype in `qwerty.html` first, then share with the browser extension.
3. **Decide on Draft PR #11 (3-Letter Dead-End Typo Probe & Edit-Type Weights)**:
   - Rebase `feat/short-prefix-typo-polish` onto `b52` (`-> b53`) after real-world dogfooding in `qwerty.html` and `index.html` confirms whether dead-end 3-letter SymSpell + swap weighting feels net-positive in daily typing.
4. **Deeper Personal Neural Adaptation & Tail Czech Morphology**:
   - Test low-rank (`LoRA` rank 4 to 8) output/FFN adapters in `tools/personal-build/personal-build.cs` for users with larger Czech personal corpora so personal context transitions (not only `bias + lnF` vocabulary priors) adapt inside `StripedLM`.
   - Explore `prediction-roadmap.md` Direction 7 (lazy 3-letter-bucketed Czech morphological inflection tail for rare technical case forms like `predikčního` and `algoritmu`) and Direction 8 (optional off-by-default phrase-level second-opinion model, never on the per-keystroke path).

### Track B: `phonekeeb` 8pen Wheel UI and Native iOS Path

1. **Real-Thumb Dogfooding & Per-User Geometry Calibration**:
   - Live-test `b52` (`gesture-channel.js`, chip swipe-up uppercase, `W` shift tap, and personalized models) on phones, using committed correction history to tune `entrySigmaDeg`, `commitSigmaDeg`, and dead-zone radius to real thumb posture.
2. **Two-Word Next-Phrase Chips (`prediction-roadmap.md` Direction 6)**:
   - Because each 8pen letter loop costs more thumb travel than a QWERTY tap, high-confidence 2-word completions/next-word pairs (`"v pořádku"`, `"i don't"`, `"děkuji moc"`) offer disproportionate keystroke savings on the wheel strip.
3. **Combined EN+CS Layout Optimization (`layout-flow-analysis.md`, `learnability-research.md`)**:
   - Run a multi-objective layout search jointly optimizing combined EN+CS ring frequency, figure-eight `flowJoin()` score, and QWERTY directional mnemonic correlation (`fitDegrees`).
4. **Future Native iOS Keyboard Extension (`ios-deployment-research.md`)**:
   - If native iOS deployment returns to scope later, port `gesture-decoder.js`, `gesture-channel.js`, and `engine/` to Swift using Droneboard's 8-byte-aligned `DKPD` `mmap` binary table layout (`droneboard-research.md` Section 5.4) + `MLM1` `mmap` weights so the 475k lexicon and `StripedLM` stay under `< 2 MB` of dirty RAM inside iOS's 40 to 60 MB `Jetsam` ceiling, alongside `NSFileProtectionCompleteUntilFirstUserAuthentication` (Issue #1) and `NSURLIsExcludedFromBackupKey` (Issue #3).
