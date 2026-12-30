# Code Review: Personalization Phase 2 (`feat/personal-phase2`)

- **Date:** 2026-12-29
- **Branch:** `feat/personal-phase2`
- **Commit reviewed:** `04cdde4` (diff against `5523fa6`)

## Summary

All 11 unit test suites (`tests/*-unit.mjs`), `tools/eval-game.mjs`, `tools/bench-predict.mjs`, and three Playwright flows (`dictionary-flow.mjs`, `pwa-offline.mjs`, `prediction-flow.mjs`) pass. Cache-busting pins (`?v=49` across all five HTML pages and `BUILD = 49` in `sw.js`), `engine/` boundary purity, `.gitignore` privacy rules, and C#-to-Node numerical parity all hold.

Three high-priority defects and two medium issues need fixes before merging.

---

## High-Priority Findings

### 1. Integer-division stride drops up to 49% of the newest tokens during neural tuning and validation

Five methods in `tools/personal-build/personal-build.cs` compute `int stride = ds.NPos <= count ? 1 : Math.Max(1, ds.NPos / count)`:

- `PrecomputeBaseDots` (`tools/personal-build/personal-build.cs:5824`)
- `ComputeExpectedCountsSample` (`tools/personal-build/personal-build.cs:6204`)
- `AccumulatePositionsGradientParallel` (`tools/personal-build/personal-build.cs:6339`)
- `EvaluateDatasetNll` (`tools/personal-build/personal-build.cs:6614`)
- `EvaluateSubspace128Adapter` (`tools/personal-build/personal-build.cs:6689`)

Because `recs` sorts from oldest to newest, integer division truncates `stride` to `1` whenever `count < NPos < 2 * count` (for example, `NPos = 2500` with `maxCachedPos = 1536` or `NPos = 1900` with `batchTarget = 1024`). That samples only indices `0 .. count - 1` and excludes the entire newest, highest-recency-weight half of the corpus. Even for larger `NPos`, truncating `NPos / count` drops the newest tail.

**Fix:** Use floating-point striding (`double step = (double)nPos / count`), matching `BuildSplitDataset` (`tools/personal-build/personal-build.cs:5572`) and `BuildEvalItems` (`tools/personal-build/personal-build.cs:6937`).

### 2. Default 100% refit bypasses the validation regression guard (and empty validation slices tune on training data)

In `SweepAndFit` (`tools/personal-build/personal-build.cs:5710-5748`), `train90Template` falls back to `baseTemplate` when fine-tuning fails to beat `baseValNll`. However, in `RunBuildPipeline` (`tools/personal-build/personal-build.cs:703-721`), the default export path (without `--keep-holdout`) calls `FitFinal` unconditionally without checking `BestValNll < BaseValNll - 1e-6`.

Reproduction on a topic-shifted Czech corpus (`baseValNll == bestValNll == 4.6076`): `--keep-holdout` exported stock weights (`maxBiasDiff = 0`), while the default 100% run exported modified weights (`maxBiasDiff = 2.788`).

In addition, when a language has 2 or fewer messages, `valDs` is empty and line `5667` sets `evalDs = subTrainDs`. On a 2-message English probe, the tool tuned `tau` on its single training message, picked `tau = 2.0` with `bias+lnF`, and printed that training NLL as `val NLL`.

**Fix:** Record an `Improved` / `ShouldApply` flag on `NeuralTuneSummary` and return `baseTemplate` from `FitFinal` whenever it is false. Skip neural tuning when `valDs.AllTotalWeight <= 0`.

### 3. A stale personal `.bin` in `IndexedDB` with a mismatched `vocabFnv` kills both EN and CS neural LMs

In `main.js:1006-1051`, `loadOneNeuralModel` wraps only `loadMiniLM(saved.bytes, { lang })` in a stock fallback `try/catch`. `loadMiniLM` parses headers and weights, while `vocabFnv` verification runs later inside `attachNeuralModels` -> `predictor.setNeuralModel` -> `nm.bindVocabulary`.

If a future build updates `words-*.js` or `words-ext-*.js`, an older personal `.bin` in `IndexedDB` passes `loadOneNeuralModel` and throws inside `attachNeuralModels`. The outer `catch` clears both languages (`predictor.clearNeuralModels()`) and sets `dataset.neuralLm = 'failed'` instead of falling back to stock for the mismatched language.

**Fix:** Catch per-language bind failures when `res.personal` is true (or verify `vocabFnv` after `extReady`) and fall back to `./engine/data/lm-{lang}.bin` for that language.

---

## Medium-Priority Findings

### 4. Per-candidate object allocation and regex checks in `evalPersonalProb` slow settled next-word prediction

In `engine/prediction.js:573-595` and `engine/prediction.js:1693-1713`, `evalPersonalProb` allocates `{ prob, hasContext }` on every core and personal candidate (twice when cased), even when `guardPersUnigram` is false. When `guardPersUnigram` is true, it also runs `CS_DIAC_RE` and `EN_APOST_RE` on every personal word, even though static entries already carry exact `entryProbs` (`e.p`).

Local benchmark with a 6,000-word `PersonalModel` on `predict('', 6, ...)`:

| Mode | Mean latency |
| --- | --- |
| No personal model | `0.348 ms` |
| Personal model, unsettled context | `0.612 ms` |
| Personal model, settled Czech context (`guardPersUnigram = true`) | `1.302 ms` |

**Fix:** Call `pers.prob()` directly when `!guardPersUnigram`. Avoid allocating an object per lookup in `probWithContext`, and check `CS_DIAC_RE` and `EN_APOST_RE` only when `uSum === 0` (OOV custom words).

### 5. `ExtractHiddenCorpus` buffers 100% of tokens before `--max-neural-tokens` and feeds post-gap fragments to `<bos>`

In `tools/personal-build/personal-build.cs:5355-5492`, `ExtractHiddenCorpus` runs scalar `MatVecInt8` forward passes and allocates a separate `new Half[128]` array for every non-BOS token across all messages. Both `enHiddenCorpus` and `csHiddenCorpus` stay live in memory until Step 7 (`tools/personal-build/personal-build.cs:581-721`). On a large multi-year export (2M to 5M tokens), this consumes roughly 600 MB to 1.5 GB and minutes of CPU before `BuildSplitDataset` discards everything past `MaxNeuralPositions` (`200000`).

Also, `FlushSubSegment` (`tools/personal-build/personal-build.cs:5380-5443`) adds `segIds[0]` to `bosTargets` for every segment (`sIdx >= 0`) and every sub-segment after an invalid token. In contrast, `PersonalModelBuilder` attaches `SENT_START` only to `sIdx == 0 && i == 0`. Words after stripped code, URLs, or dropped typos therefore train `[<bos>]` as message starts.

**Fix:** Bound or subsample messages/positions before running the backbone (or process EN and CS sequentially and release each corpus before loading the other). Add `bosTargets` only for `sIdx == 0` at the start of the first sub-segment.

---

## Low-Priority Findings and Nits

- **Tuned `selectedPersonalWeight` does not reach the live keyboard:** Step 5 sweeps `PERSONAL_WEIGHT` (`0.10 .. 0.45`) and Step 6 reports held-out ablation at `bestWeight`, while `personal-model.json` stores no weight and `main.js:64` always uses `0.30`. Either print the `0.30` baseline alongside `bestWeight` or persist the chosen weight in the UI.
- **Recurring OOV floor can drop from `2` to `1` during trimming:** `PersonalModelBuilder.Build` (`tools/personal-build/personal-build.cs:5020-5024`) assigns a floor of `PersonalMinCount` (`2`) to `isRecurringOov`, while the trim pass (`tools/personal-build/personal-build.cs:5038-5047`) uses `fl = pinnedSet.Contains(w) ? PinCount : 1`. Trimming can therefore reduce an unpinned recurring OOV word to `1`, preventing enrollment in `Predictor.syncPersonalEntries()`.
- **`--bench-heads` evaluates a different validation subset:** `EvaluateDatasetNll` (`tools/personal-build/personal-build.cs:6614`) caps validation at `1536` positions, while `EvaluateSubspace128Adapter` (`tools/personal-build/personal-build.cs:6809-6814`) evaluates all `evalDs.NPos` positions (up to `12000`). Their printed NLL values are not directly comparable when `evalDs.NPos > 1536`.
- **Documentation and cleanup:**
  - `tools/personal-build/README.md:47` shows `[--steps 40]`, while `tools/personal-build/personal-build.cs:52` defaults to `16`.
  - `tools/personal-build/personal-build.cs:6241-6245` contains an empty leftover loop in `ComputeExpectedCountsSample` (and that helper is unreachable because `OptimizeHead` always receives a non-null `warmBias`).
  - `personal-lm-store.js:187` exports `deletePersonalLm(lang)` with no caller.
  - `PersonalStore.ValidateStoreBytes` (`tools/personal-build/personal-build.cs:1500-1563`) omits the `log` validation check from JS `validatePersonalStore`.
  - On real iOS Safari, smoke-test `accept=".bin,.gz,application/octet-stream"` in `dictionary.html:169-171`, because the iOS Files picker sometimes grays out `.bin` files when `accept` restricts extensions.

---

## Verification Run

- `for f in tests/*-unit.mjs; do node "$f"; done`: all 11 suites passed (`engine-boundary`, `flow`, `layouts`, `mini-lm`, `paired-stats`, `personal-build`, `personal-typos`, `personal`, `prediction`, `preview`, `themes`).
- Playwright browser flows against local HTTP server: `tests/dictionary-flow.mjs`, `tests/pwa-offline.mjs`, and `tests/prediction-flow.mjs` all passed.
- `node tools/eval-game.mjs` (`10/16`, `KSS 44.5%`) and `node tools/bench-predict.mjs` (`0.81 ms` mean cached keystroke) ran cleanly.
- Targeted reproduction probes confirmed Findings 2 and 4 against `tools/personal-build/personal-build.cs` and `engine/prediction.js`.
