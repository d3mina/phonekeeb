# Learning from `jooray/droneboard` to Improve `phonekeeb`

**Research Phase Scope (2026-11-28, baseline `4c664fc` / `b43`)**: Zero code files in `phonekeeb` were modified during this initial audit. Section 1 records all 12 bugs and design flaws found in `phonekeeb` at `b43`. Section 2 benchmarks replacement spellcheck sources (`aspell`, LibreOffice `hunspell`, `Harper v3.3.0`, and Droneboard's dictionaries). Sections 3 to 5 extract concrete spellcheck, prediction, security, and iOS architecture lessons from Juraj Bednár's `jooray/droneboard` (`v0.3.2`, commit `af24d2d0`) and its GitHub issues. **Update (2026-12-30, `b52`)**: For the complete record of what shipped across PRs `#1` through `#12` and the open directions from `b52` onward, read `droneboard-campaign-report.md`.

## Executive Summary

`phonekeeb` and `droneboard` share rare constraints: both are privacy-first offline keyboards built for simultaneous **English + Czech** typing without a manual language switch, and both treat input as continuous 2D finger paths coupled to a language model.

Three high-leverage conclusions stand out from inspecting Droneboard's codebase, its 22 release notes (`0.1.7` to `0.3.2`), its 3 GitHub issues, and running head-to-head benchmarks on `phonekeeb`'s own datasets:

1. **Audit findings in `phonekeeb` (Section 1)**: Read-only inspection uncovered 12 concrete bugs, including a typo-cleanup false positive in `dictionary.js` that flags **42.9%** of valid Czech extension words as typos, **23** stripped ASCII Czech non-words leaked into the top 15,000 (`ted`, `ja`, `neni`, `nevim`, `proc`, `kdyz`) that steal diacritic-restoration chip slots, **102** silently dropped core bigram heads (`"we're"`, `"we'll"`, `'jí'`, `'dobře'`), chip taps overwriting deliberate capital loops so uppercase Czech diacritics (`Čau`, `Řekl`, `Škola`) are impossible to type, live `PersonalModel` pollution from backspaced slips and unaccented space-commits, missing `pointercancel` cleanup, and a trace-erasure bug in `game.js`.
2. **Spellcheck source replacement (Section 2)**: `aspell` is outdated in both languages. In Czech, switching to **LibreOffice `hunspell cs_CZ` (`25.2.3`)** queried in lowercase rejects **23/23 (100%)** of the stripped ASCII non-words in `phonekeeb`'s top 15,000 while natively accepting modern spoken Czech (`ahojky`, `furt`, `gratuluju`, `tancujou`) that `aspell cs` misses; adding an 11-rule colloquial suffix map (`-ej`, `-ýho`, `-ýmu`, `-ujou`, `-aj`) and `-li` clitics (`je-li`) covers `Obecná čeština` cleanly. In English, **Automattic `Harper v3.3.0`** (`dictionary.dict`, Apache-2.0) queried in exact-lowercase past rank 15,000 achieves **93.0% Good recall and 100.0% Bad rejection (99/99)** on `phonekeeb`'s `15k+` tail while letting all dictionary words stay lowercase by default to respect casual lowercase typing.
3. **Prediction and architecture transfers from Droneboard (Sections 3 to 5)**: Droneboard solves several open problems on `prediction-roadmap.md`: exact-plus-folded context lookup with `same_path = 0.3` contraction disambiguation (**+17.3 pp** accuracy on contractions), 3-pass `q_min` n-gram pruning across 50k to 395k words, sticky HMM language posteriors (`switch_p = 0.05`), SymSpell 1-delete hash indexing, settled-outcome learning gates, foldable character 3-to-5-gram embeddings for small word-level neural LMs (`StripedLM`), margin-adaptive score fusion, and an 8-byte-aligned zero-copy `mmap` binary dictionary (`DKPD` v2) that fits iOS's 40 to 60 MB extension RAM cap.

---

## 1. Catalog of Bugs and Flaws Found in `phonekeeb` (For Later Fix Phase)

All items below were verified against `phonekeeb` `HEAD` (`4c664fc`) without altering any project files.

### Bug 1: `dictionary.js` Typo Detector Falsely Flags 42.9% of Valid Czech Extension Words and Permanently Blocks Them
- **Location**: `dictionary.js:15-16`, `dictionary.js:97-124`, `dictionary.js:367-370`, `dictionary.html:187-192`.
- **What happens**: `dictionary.js` imports only `WORDS_EN` and `WORDS_CS` (top 3,000 core words per language) and never imports `words-ext-en.js` (47,000 words) or `words-ext-cs.js` (147,000 words). `typoCorrection(word)` flags any learned word absent from `CORE` (`6,000` words total) that sits within edit distance 1 of a higher-ranked `CORE` word.
- **Measured impact**: Tested on the first 5,000 valid Czech words in `words-ext-cs.js` (ranks 3,001 to 8,000), **2,143 words (42.9%)** are falsely flagged as typos of core inflections (`dalším -> další`, `umřela -> umřel`, `pracovala -> pracoval`, `důležitá -> důležité`, `baví -> bavit`, `pocity -> pocit`). Clicking `Delete all` calls `model.block(word)` (`line 369`), which adds every flagged word to `personal.blocked` and suppresses it across **all** static, extension, and personal tiers in `prediction.js:747`.
- **Later fix**: Load `words-ext-{en,cs}.js` into a membership `Set` in `dictionary.js` before running `typoCorrection()`, and make typo cleanup call `forget(word)` rather than `block(word)` unless the user explicitly blocks a static dictionary entry.

### Bug 2: Unaccented Czech Non-Words Leaked into Shipped `words-cs.js` and `words-ext-cs.js`
- **Location**: `tools/build-wordlists.py:319-323`, `words-cs.js`, `words-ext-cs.js`.
- **What happens**: `collect()` bypasses `in_dict()` unconditionally when `rank < TOP_N` (`3,000`) or `rank < WF_LOOSE_RANK` (`15,000`), and relies on `aspell -d cs` (which accepts `proc`, `me`, `te`, `ma`, `pust`, `vi`) at deeper ranks.
- **Measured impact**: Across the top 15,000 words in `words-cs.js` + `words-ext-cs.js`, **142** plain-ASCII words have a higher-ranked accented twin. LibreOffice `hunspell cs_CZ` identifies **23** of them as pure stripped non-words, including **6 inside the 3,000-word core tier**: `ted` (rank 773, vs `teď`), `me` (1,063, vs `mě`), `sam` (1,554, vs `sám`), `ja` (1,771, vs `já`), `at` (2,253, vs `ať`), and `neni` (2,576, vs `není`), plus `te`, `nevim`, `myslim`, `neco`, `muj`, `ma`, `musim`, `dobre`, `proc`, `prosim`, `nej`, `pani`, `pust`, `uz`, `pred`, `kdyz`, and `vi` in ranks 3,000 to 15,000. Across all 150,000 Czech words, hundreds more stripped forms (`svuj`, `nove`, `vic`) consume chip slots meant for accented completions.
- **Later fix**: Run the spellcheck filter across all ranks `0..N` (no unconditional bypass below 15,000) using `hunspell cs_CZ` + explicit colloquial rules (Section 2.4).

### Bug 3: 102 Core Bigram Heads (12 EN, 90 CS) and Trigram Contexts Dropped or Misrouted via Folded-Key Collision
- **Location**: `prediction.js:536-541`, `prediction.js:580-583`, `prediction.js:690-696`.
- **What happens**: `buildBigrams()` indexes bigram heads by folded `matchKey(prev)` with `if (!heads.has(k))`, discarding every lower-ranked surface head that folds to the same key. `setTrigrams()` does the same on `prev2 + ' ' + prev`. At query time, `predict()` also folds `ctx.prev` and `ctx.prev2` (`line 690`), throwing away apostrophes and Czech diacritics that are already known in `typedText`.
- **Measured impact**: Silently drops **12** core English bigram heads (`"we're"` shadowed by `were`, `"we'll"` by `well`, `'its'` by `it's`, `"he'll"` by `hell`, `'ill'` by `i'll`, `"you're"`/`your`, `'cant'`/`can't`, `'id'`/`i'd`, `'im'`/`i'm`, `"she's"`/`shes`, `"he's"`/`hes`, `"they're"`/`theyre`) and **90** core Czech bigram heads (`'jí'`/`ji`, `'té'`/`tě`, `'mé'`/`mě`, `'dobré'`/`dobře`, `'dal'`/`dál`, `'muže'`/`může`, `'domu'`/`domů`). Even after tapping the `"we'll"` or `"he'll"` chip, next-word predictions come from `"well"` or `"hell"`.
- **Later fix**: Index bigrams and trigrams by exact lowercase surface string, with a secondary folded-key map (`key -> [surface1, surface2, ...]`). When `prev` carries diacritics or an apostrophe (because the user tapped a chip like `"může"` or `"we'll"`), use exact surface lookup; when `prev` is plain ASCII (`"uz"`, `"ze"`, `"im"`, because the user pressed space without tapping a chip), fall back to the folded-key map and blend matching heads so context still works without chip taps.

### Bug 4: Tapping a Suggestion Chip Overwrites Deliberate Capital Loops (`Čau`, `Řekl`, `Škola` Are Impossible to Type)
- **Location**: `main.js:453-466`, `prediction.js:688`, `prediction.js:793-814`.
- **What happens**: Keeping dictionary words lowercase (`"i"`, `"i'm"`, `"petr"`, `"praha"`, `"čau"`, `"řekl"`) is desirable for casual lowercase typing where uppercase is opt-in via the 5-to-8-crossing capital loop (`features.md:47-51`). However, when the user *does* deliberately draw a capital loop (`"Cau"`, `"Rek"`, `"Skol"`), `prediction.js:688` lowercases `prefix` and returns lowercase `["čau", ...]` / `["řekl", ...]`, and `main.js:465` overwrites `currentWord` verbatim with lowercase `word`. Because the wheel has only ASCII letters and the strip is the sole way to produce Czech diacritics, **it is currently impossible on `phonekeeb` to type an uppercase Czech diacritic initial (`Č`, `Ř`, `Š`, `Ž`, `Ď`, `Ť`, `Ň`, `Á`, `É`, `Í`, `Ý`, `Ú`, `Ů`)**.
- **Later fix**: Keep dictionary entries lowercase so lowercase input (`"i'm"`, `"cau"`, `"praha"`) always yields lowercase chips, and transfer leading-capital or all-caps casing from `currentWord` onto suggested chips (`"Cau" -> "Čau"`, `"CAU" -> "ČAU"`).

### Bug 5: Backspaced Slips and Unaccented Space-Commits Pollute `PersonalModel`
- **Location**: `main.js:95-110`, `main.js:326-360`, `main.js:779-788`.
- **What happens**:
  1. `maybeLearnCommittedWord()` calls `personal.learn()` as soon as space, enter, or punctuation is committed (including accidental dip-spaces). Immediately deleting that word with East-sector tap backspace or East hold-glide (`updateGlide`) never rolls back the learned count; two corrected slips (`PERSONAL_MIN_COUNT = 2`, `prediction.js:74`) enroll a typo into live suggestions.
  2. Because the wheel types plain ASCII, if the user ever finishes a Czech word with space *without* tapping its accented chip (`"uz "`, `"ted "`, `"proc "`), `personal.learn()` records the unaccented ASCII string. With `PERSONAL_WEIGHT = 0.3`, committing `"uz "` or `"ted "` just twice boosts the unaccented string ahead of `"už"` and `"teď"` on the suggestion strip, defeating diacritic restoration.
- **Later fix**: (1) Defer `personal.learn()` by one word (commit word `N - 1` when word `N` settles, canceling on backspace into word `N - 1`). (2) Do not enroll an OOV plain-ASCII token into `PersonalModel` unigrams when it is merely the stripped `matchKey` of an existing accented Czech word (unless explicitly pinned in `dictionary.html`).

### Bug 6: Suggestion-Chip `click` Race Against Async Extension and Trigram Re-Renders
- **Location**: `main.js:453`, `main.js:883`, `main.js:903`.
- **What happens**: `suggestionsEl` handles chip selection on `'click'`. Meanwhile `loadExtWords()` and `loadTrigrams()` call `renderSuggestions()` -> `suggestionsEl.replaceChildren(...)` asynchronously on completion. If `replaceChildren()` fires between `pointerdown` and `pointerup` on a chip, the pressed `<button>` detaches from the DOM before `pointerup` and the browser drops the `'click'` event.
- **Later fix**: Defer background `renderSuggestions()` while a pointer is down inside `suggestionsEl`, or commit chip selection on `pointerup` using the element captured on `pointerdown`.

### Bug 7: Missing `pointercancel` Handlers Leave Gesture, Trail, and Hold-Glide State Stuck
- **Location**: `main.js:798-828`, `game.js:262-300`.
- **What happens**: Neither `main.js` nor `game.js` listens for `pointercancel` on `canvas`. On mobile Safari/Chrome, incoming notification banners, system edge-swipes, palm rejection, or multi-touch interruptions emit `pointercancel` instead of `pointerup` and release pointer capture.
- **Impact**: In `main.js`, `glide` stays non-null and `decoder` stays in `'gesture'` or `'center'` state with frozen trail ink and preview until the next press. In `game.js`, `trail` and `decoder` stay stuck mid-stroke on the practice pad.
- **Later fix**: Add a `pointercancel` handler on both canvases that resets `glide = null`, calls `decoder.reset()`, clears `trail`, and redraws; for an interrupted East hold-glide, restore `glide.deleted` so an OS interruption never deletes text.

### Bug 8: Practice Game `pointerup` Immediately Erases Completed Trace Ink
- **Location**: `game.js:260`, `game.js:281-300`, `game.js:347-358`.
- **What happens**: In `game.js`, returning to the center circle commits a letter during `pointermove` (`line 281`), which calls `gradeTrace(res.committed)` and sets `phase = 'traced'` (`line 353`). When the user then lifts their finger inside the center circle (`pointerup`, `line 288`), `decoder.pointerUp(x, y)` returns `res.committed = null` because the stroke already committed on center entry. Line 295 then checks `else if (drawable())`, which evaluates to `true` for `phase === 'traced'`, and executes `trail = []; drawPad();`, erasing the user's successful trace stroke on finger lift. In addition, if the finger wobbles out and back across the center rim before lifting, `pointermove` runs a second `gradeTrace` and overwrites `'traced'` with `'not quite, follow the highlighted path'`.
- **Later fix**: Release pointer capture or ignore further moves for that `pointerId` once `gradeTrace` transitions to `'traced'`, and preserve `trail` on the subsequent `pointerup`.

### Bug 9: `PersonalModel` JSON Import Lacks Bounds Validation and Allows `foldKey` Delimiter Injection
- **Location**: `dictionary.js:569-579`, `prediction.js:141-175`, `prediction.js:290-335`.
- **What happens**: `#importFile` and `#rawApply` enforce no file-size cap, entry-count cap, finite positive integer check on counts, or `MAX_WORD_LEN` (`24`) check (`MAX_WORD_LEN` is enforced in `learn()` but skipped in `new PersonalModel(data)`), and destructively overwrite the store instead of offering a merge option. Worse, `foldKey(key)` (`prediction.js:170-175`) uses `key.indexOf(' ')` to distinguish bigram keys from trigram keys (`prev2 + ' ' + prev`); an imported `bi` key containing a space or a `tri` key containing extra spaces or `SENT_START` (`\u0001`) corrupts `foldedBi` / `foldedTri` lookup tables.
- **Later fix**: Enforce file size (`<= 5 MB`), entry caps (`WORDS_CAP`, `CTX_CAP`), finite positive integer counts, `1..24` char word tokens matching `/^\p{L}+(?:['’-]\p{L}+)*$/u` (rejecting spaces and control chars inside individual tokens), and add additive count merging alongside replace.

### Bug 10: Service Worker Omits `words-ext-*.js` from Offline Precache While Shadowing `bench.html` Fetch Timing
- **Location**: `sw.js:19-58`, `sw.js:100-108`, `bench.js:160-164`.
- **What happens**: `main.js:847-848` states extension vocabularies are *"Not behind the data toggle: coverage is core behavior, not an extra"*, yet `sw.js` omits `words-ext-en.js` and `words-ext-cs.js` from `ASSETS`. After a fresh PWA install or background SW update (`activate` deletes prior `phonekeeb-b*` caches, `sw.js:75`), opening the app offline before `loadExtWords()` runs online drops vocabulary from 200,000 words to 6,000 words (`ext:Failed to fetch`). Conversely, `sw.js:31-33` says heavy imports are omitted from `ASSETS` so `bench.html` measures real network fetch time, but `sw.js:100-108` runtime-caches every `?v=${BUILD}` URL on first load (`index.html` already loads `words-ext-*.js?v=43`), so `bench.js` measures Service Worker cache reads anyway on normal or repeat runs.
- **Later fix**: Precache `words-ext-{en,cs}.js?v=${BUILD}` in `ASSETS` for true offline parity, and have `bench.js` bypass SW cache when timing cold network loads.

### Bug 11: Silent Trigram Load Failure vs Extension Load HUD
- **Location**: `main.js:878-903`.
- **What happens**: `loadExtWords()` surfaces failures in `#hud` (`ext:...`) after an earlier Safari call-stack crash went unnoticed (`lines 874-879`). `loadTrigrams()` (`line 899`), which imports 9.1 MB of JS (`trigrams-en.js` 5.1 MB + `trigrams-cs.js` 4.0 MB), uses a bare `catch { return; }` with no `dataset.trigrams = 'failed'` state and no HUD or Settings error notice.
- **Later fix**: Mirror `extError` (`tri:...` in `#hud` and `dataset.trigrams = 'failed'`), matching Droneboard's `PredictionHealth` banner (`PredictionHealth.kt`).

### Bug 12: Missing Adjacent Swap in `withinOneEditPrefix` and Stale `?v=` Bump Instructions
- **Location**: `prediction.js:461-483`, `prediction.js:665-672`, `index.html:25-26`, `sw.js:3`, `CLAUDE.md:167`.
- **What happens**:
  1. `withinOneEdit()` (`prediction.js:112`, used by `dictionary.js`) supports adjacent 2-character transpositions (`ab <-> ba`), whereas `withinOneEditPrefix()` (`prediction.js:461`, used by live typing) supports only substitution, deletion, and insertion. A transposed stroke pair (`teh`, `form`) costs 2 edits and fails prefix recovery. Moreover, fuzzy scan runs only over the 3,000 `core` words (`lang.words`), leaving all 194,000 extension words (`playlist`, `algoritmus`) with zero typo tolerance.
  2. All five HTML pages (`index.html`, `cards.html`, `game.html`, `dictionary.html`, `bench.html`) and `sw.js` are currently synchronized at `v=43`, but the prose instructions in `index.html:25`, `sw.js:3`, and `CLAUDE.md:167` name only `index.html`, `cards.html`, and `sw.js`, omitting `game.html`, `dictionary.html`, and `bench.html`.

---

## 2. Empirical Evaluation of Spellcheck Sources (`aspell` vs `hunspell` vs `Harper` vs Droneboard)

`vocabulary-depth-analysis.md:350-353` noted that `aspell cs` accepts unaccented `mam`, `novy`, `proc`, and `dobry`, leaving open whether a better spellcheck source exists. To settle this with data, we installed and benchmarked four spellcheck sources:

1. **GNU Aspell** (`0.60.8`, `aspell-en 2020.12.07` with 127,364 cased / 105,648 exact-lowercase forms; `aspell-cs 0.51.0` with 3,141,344 cased / 2,953,525 exact-lowercase forms) - `phonekeeb`'s current filter (`tools/build-wordlists.py`).
2. **LibreOffice Hunspell** (`1.7.2`, `hunspell-en-us 2020.12.07`; `hunspell-cs 1:25.2.3`, LibreOffice 25.2 Czech lexicon) - Droneboard's filter (`tools/dicts/build_dicts.py`).
3. **Automattic Harper** (`harper-cli v3.3.0`, `harper-core/dictionary.dict`, Apache-2.0, 138,413 cased / 114,354 exact-lowercase English forms; English-only, no Czech dictionary).
4. **Droneboard's shipped `.kpd` dictionaries** (`en.kpd`: 56,995 words / 58,228 variants; `cs.kpd`: 394,866 words / 396,942 variants) vs **`phonekeeb`'s shipped wordlists** (`50,000` EN, `150,000` CS).

### 2.1 English Benchmark on Hand-Labeled Vocabulary-Depth Samples (`425` Words)

Evaluated on all 425 hand-labeled English tokens (`207 G` Good, `115 M` Marginal, `103 B` Bad) from `vocabulary-depth-analysis.md`, and separately on the `15k+` tail (`250` tokens: `43 G`, `108 M`, `99 B`) where `build-wordlists.py` invokes `in_dict()`:

| English Source & Case Policy | All `G` Recall (`207`) | All `B` Rejected (`103`) | `15k+` `G` Recall (`43`) | `15k+` `B` Rejected (`99`) | `15k+` `G/(G+B)` | Key Differences |
|---|---|---|---|---|---|---|
| `Aspell EN` (case-folded, current PK) | `98.6%` (`204`) | `94.2%` (`97`) | `95.3%` (`41`) | `97.0%` (`96`) | `93.2%` | Misses `cryptographic`; leaks proper-noun `dodson`, `redding's`, `parrish's`, `jv` |
| `Aspell EN` (exact-lower only) | `92.3%` (`191`) | `99.0%` (`102`) | `93.0%` (`40`) | **`100.0%` (`99`)** | **`100.0%`** | Rejects capitalized-only surnames (`dodson`, `redding's`); misses `cryptographic` |
| `Hunspell en_US` (lower only) | `90.8%` (`188`) | `97.1%` (`100`) | `86.0%` (`37`) | `99.0%` (`98`) | `97.4%` | US-only: rejects UK `savour`, `civilisations`, `minimising` |
| `Hunspell en_US` (lower+Title, Droneboard) | `97.1%` (`201`) | `92.2%` (`95`) | `88.4%` (`38`) | `94.9%` (`94`) | `88.4%` | Title-case query lets `Dodson`, `Redding's`, `Bothnia`, `Syncom` pass |
| **`Harper v3.3.0` (case-folded)** | **`98.6%` (`204`)** | `94.2%` (`97`) | **`95.3%` (`41`)** | `97.0%` (`96`) | `93.2%` | Accepts `cryptographic`, `workloads`, `emojis`, `unfriend`, US+UK spellings |
| **`Harper v3.3.0` (exact-lower only)** | `92.8%` (`192`) | **`99.0%` (`102`)** | `93.0%` (`40`) | **`100.0%` (`99`)** | **`100.0%`** | Rejects all 99 `15k+` Bad words while keeping modern tech + US/UK common words |
| Droneboard shipped `en.kpd` (`57k`) | `97.1%` (`201`) | `97.1%` (`100`) | `86.0%` (`37`) | **`100.0%` (`99`)** | **`100.0%`** | High precision via corpus + blocklist, US-spelling biased |

**Why case-sensitivity is the missing lever in English**: `vocabulary-depth-analysis.md` showed that rare surnames and place names (`dodson`, `redding's`, `parrish's`) dominate the English tail because `build-wordlists.py` lowercases `aspell`'s dictionary before checking membership (`Dodson -> dodson`). Both `Harper v3.3.0` and `Aspell EN` store proper nouns capitalized (`Dodson`, `Cincinnati`, `Berkeley`, `Instagram`, `Elvis`). Requiring **exact-lowercase** match past rank 10,000 (or emitting capitalized-only entries with their canonical capital letter from `Harper` only in the top 10,000) eliminates `100%` of the sampled `15k+` `B` leaks (`99/99`). Between `Harper` and `Aspell`, `Harper` has cleaner modern vocabulary (`cryptographic`, `AArch64`, `1Password`, `emojis`), active maintenance, Apache-2.0 licensing, and built-in `get-correct-capitalization-of` metadata.

### 2.2 Czech Benchmark on Hand-Labeled Vocabulary-Depth Samples (`475` Words)

Evaluated on all 475 hand-labeled Czech tokens (`383 G`, `50 M`, `42 B`) and on the `15k+` tail (`300` tokens: `218 G`, `47 M`, `35 B`):

| Czech Source & Case Policy | All `G` Recall (`383`) | All `B` Rejected (`42`) | `15k+` `G` Recall (`218`) | `15k+` `B` Rejected (`35`) | `15k+` `G/(G+B)` | Key Differences |
|---|---|---|---|---|---|---|
| `Aspell CS` (case-folded, current PK) | `96.3%` (`369`) | `88.1%` (`37`) | `93.6%` (`204`) | `88.6%` (`31`) | `98.1%` | Misses `ahojky`, `furt`, `tancujou`, `gratuluju`, `psychopatie`; leaks `day`, `paris`, `italy`, `proc`, `me`, `te` |
| `Aspell CS` (exact-lower only) | `91.9%` (`352`) | `95.2%` (`40`) | `89.4%` (`195`) | `94.3%` (`33`) | `99.0%` | Rejects `day`, `paris`, `italy`; still misses modern/spoken CS and leaks `proc`, `me`, `te` |
| `Hunspell cs_CZ 25.2` (lower only) | `93.0%` (`356`) | **`95.2%` (`40`)** | `91.3%` (`199`) | **`94.3%` (`33`)** | **`99.0%`** | Accepts `ahojky`, `furt`, `tancujou`, `gratuluju`, `psychopatie`; rejects **23/23** top-15k stripped leaks |
| `Hunspell cs_CZ 25.2` (lower+Title, DB) | `97.1%` (`372`) | `81.0%` (`34`) | `95.9%` (`209`) | `85.7%` (`30`) | `97.7%` | Recovers capitalized names (`Petr`, `Brna`, `Češky`), but `Title` query leaks `Ted`, `Rekl`, `Paris`, `Day` |
| **`Hunspell cs_CZ 25.2` (lower) + `CS_COLLOQ`** | `93.5%` (`358`)* | **`95.2%` (`40`)** | `92.2%` (`201`)* | **`94.3%` (`33`)** | **`99.0%`** | Adds `novej`, `hromadnej`, `dobrýho`, `říkaj` (*reaches **97.9% G** when proper nouns keep uppercase!) |
| Droneboard shipped `cs.kpd` (`395k`) | `94.3%` (`361`) | `76.2%` (`32`) | `90.4%` (`197`) | `91.4%` (`32`) | `98.5%` | Includes `-li` clitics (`je-li`); leaks English `you`, `high`, `day`, `from` from web corpus |
| `phonekeeb` shipped `150k` CS | `84.1%` (`322`) | `92.9%` (`39`) | `72.0%` (`157`) | `97.1%` (`34`) | `99.4%` | Depth cut at 150k misses 28% of `15k+` valid Czech inflections (`dořešení`, `pravopisných`, `železnička`) |

*\*Note on the 15 missed `G` words under `lower only`*: `vocabulary-depth-analysis.md` sampled lowercased `wordfreq` tokens, so proper nouns (`petr`, `brna`, `slavia`, `aleš`, `labe`, `luboš`, `češky`, `štrasburku`, `albánie`, `oslo`, `litvínově`, `ekvádor`) were tested in lowercase. `Hunspell cs_CZ 25.2` accepts all of them when capitalized (`Petr`, `Brna`, `Češky`, `Litvínově`).

### 2.3 Resolving the Czech Unaccented-Word Mystery (`mam`, `novy`, `dobry`, `mel`, `porad`)

We ran `hunspell -d cs_CZ -m` (morphological stem analysis) on the unaccented Czech words flagged in `vocabulary-depth-analysis.md:350-353` and across all 142 plain-ASCII words in `phonekeeb`'s top 15,000 that have a more frequent accented twin:

1. **Pure stripped non-words (`23` in `phonekeeb` top 15,000)**:
   - `Hunspell cs_CZ 25.2` (lowercase) **rejects 23 out of 23 (100%)**: `ted`, `me`, `sam`, `ja`, `at`, `neni`, `te`, `nevim`, `myslim`, `neco`, `muj`, `ma`, `musim`, `dobre`, `proc`, `prosim`, `nej`, `pani`, `pust`, `uz`, `pred`, `kdyz`, `vi`.
   - `Aspell CS` **falsely accepts 6 of those 23**: `me`, `te`, `ma`, `proc`, `pust`, `vi`.
   - **Subtle bug caught in Droneboard's own `build_dicts.py`**: Because Droneboard checks `w.lower() in hun or w.capitalize() in hun` and then emits `w.lower()`, `hunspell cs_CZ` accepts `Ted` (given name *Ted*), `Rekl` (Czech surname *Rekl*), `Sam` (*Sam*), and `Te` (tellurium symbol), leaking lowercase `ted`, `rekl`, `sam`, `te` into `cs.kpd`! **Lesson for `phonekeeb`**: Only accept a capitalized-only Hunspell hit if the word is emitted with its capital letter (`Petr`, `Praha`), never as a back-door license to emit lowercase `ted` or `rekl`.
2. **Why both `Hunspell` and `Aspell` accept `novy`, `dobry`, `mel`, `porad`, and `mam`**:
   - `hunspell -d cs_CZ -m` reveals they are genuine, ultra-rare inflections of unrelated Czech lemmas:
     - `novy`: nominative/accusative plural of `nova` / `novum` (stellar nova, `st:nova fl:Z`), colliding with stripped `nový` ("new").
     - `dobry`: instrumental plural of neuter noun `dobro` ("with goods", `st:dobro fl:M`), colliding with stripped `dobrý` ("good").
     - `mel`: imperative singular of `mlít` ("grind!", `st:melu fl:B`) and genitive plural of `mela` ("brawls", `st:mela fl:Q`), colliding with stripped `měl` ("had").
     - `porad`: genitive plural of `porada` ("meetings", `st:porada fl:Q`), colliding with stripped `pořád` ("always").
     - `mam`: imperative singular of `mámit` ("delude!", `st:m`), colliding with stripped `mám` ("I have").
   - Meanwhile, common ASCII homographs like `byt` (`být`), `ze` (`že`), `dal` (`dál`), `rad` (`rád`), `cech` (`Čech`), `dum` (`dům`), `par` (`pár`), `ji` (`jí`), `ni` (`ní`), `mi` (`mí`), `si` (`sí`), `ti` (`tí`), and `vlast` (`vlást`) are real everyday words (`14/14` kept by `Hunspell cs_CZ`; note that `site` in `vocabulary-depth-analysis.md:348` is actually English, since Czech `síť` has plural `sítě` and `sito` has `sita`/`sit`).
   - **Clean filter rule**: A frequency-ratio rule alone breaks `ze` and `byt`, and a spellchecker alone keeps `novy` (`nova`) and `dobry` (`dobro`). Combining **both** solves it: keep every lowercase `hunspell cs_CZ` word, EXCEPT when an ASCII word has an accented twin at `>= 50x` subtitle frequency AND its raw OpenSubtitles count is dominated by unaccented-sentence lines (lines containing zero diacritics where `uz`, `kdyz`, `neni` co-occur). Computing unigram/bigram counts exclusively over **diacritic-bearing Czech lines** deflates `mam`, `mel`, `novy`, and `dobry` down to their true `mámit`/`mlít`/`nova`/`dobro` frequencies (`< 1 per million`) instead of their stripped-chat frequencies!

### 2.4 Recommended Spellcheck Pipeline for `phonekeeb`

1. **Czech (`tools/build-wordlists.py`)**:
   - Replace `aspell -d cs` with **LibreOffice `hunspell -d cs_CZ` (`25.2+`)**.
   - Remove the `rank < 15,000` spellcheck bypass so `ted`, `ja`, `neni`, `nevim`, `myslim`, `neco`, `muj`, `musim`, `dobre`, `proc`, `prosim`, `uz`, `kdyz` are rejected at build time and stop stealing chip slots from their accented forms.
   - **Keep all emitted surface forms lowercase** (matching casual lowercase typing; capitalization stays driven by the user's capital loop via Bug 4's fix): in ranks `0..15,000`, allow Title-case `hunspell cs_CZ` hits (`Petr -> petr`, `Praha -> praha`, `Brna -> brna`, `Češky -> češky`) **except** when a plain-ASCII token is Title-case-only and has an accented Czech word at `>= 20x` frequency (`Ted` vs `teď`, `Rekl` vs `řekl`, `Sam` vs `sám`). Past rank `15,000`, require **exact-lowercase** `hunspell cs_CZ` membership so obscure surnames stay out.
   - Add an explicit 11-rule `CS_COLLOQ` suffix check (`-ej -> -ý/-é`, `-ejch -> -ých`, `-ejma -> -ýma`, `-ýho -> -ého`, `-ýmu -> -ému`, `-ama -> -ami`, `-ema -> -emi`, `-ujou -> -ují`, `-aj -> -ají` validated against `hun_cs`) plus a small spoken allowlist (`kámo`, `abysme`, `airsoftové`) and `-li` clitic support (`je-li`, `chcete-li`, `bude-li`, `není-li` folded to `jeli`, `chceteli`).
   - Compute Czech subtitle ranking counts only on lines that contain Czech diacritics (or pass `hunspell` at `>= 90%` token rate) so stripped chat lines stop inflating `mam`, `mel`, `novy`, and `dobry`.
2. **English (`tools/build-wordlists.py`)**:
   - Replace case-folded `aspell -d en` with **Automattic `Harper` (`dictionary.dict` / `harper-cli words`)** (Apache-2.0).
   - **Keep all emitted words lowercase** (`"i"`, `"i'm"`, `"i'll"`, `"instagram"`, `"monday"`, `"english"`): allow Title-case Harper hits (`Instagram`, `Berkeley`, `Monday`) in lowercase within the top 10,000 ranks, and require **exact-lowercase** Harper membership past rank 10,000 (`100%` `B` rejection on `15k+` surnames like `dodson` and `redding's`). If auto-capitalizing `"I"` / `"I'm"` is ever wanted later, keep it as an off-by-default UI toggle rather than baking uppercase into `words-en.js`.

---

## 3. In-Keyboard Spellcheck and Typo Repair Lessons from Droneboard

Beyond build-time vocabulary filtering, Droneboard's runtime spellchecker (`AndroidWordLevelSpellCheckerSession.kt`, `Suggest.kt`, `personal_vocab.py`, `TypingSwipePolicy.kt`) offers five concrete upgrades for `phonekeeb`:

1. **SymSpell 1-Delete Hash Index Instead of 3,000-Word Linear Scan**:
   - `phonekeeb`'s fuzzy completion scans `3,000` core words per language with `withinOneEditPrefix()` (`prediction.js:665-672`), leaving all `194,000` extension words (`playlist`, `algoritmus`) without typo tolerance.
   - Droneboard (`tools/dicts/personal_vocab.py:124-136`) precomputes single-character deletions of dictionary keys into a lookup table; at query time, generating the `L` single-character deletes of the user's prefix finds 1-edit matches across `50k+` words in `O(L)` hash probes (`< 0.1 ms` in JS) instead of `O(|V|)` string comparisons.
2. **Add Adjacent Transposition (`ab <-> ba`) to `withinOneEditPrefix()`**:
   - Droneboard's spellchecker scores adjacent transpositions alongside substitutions, deletions, and insertions (`SpellCheckerTest.kt`: `"teh" -> "the"`). Adding the 4-line swap branch from `withinOneEdit()` (`prediction.js:112`) into `withinOneEditPrefix()` (`prediction.js:461`) fixes transposed 8pen loop pairs immediately.
3. **Missing-Space Two-Word Split (`"thecat" -> "the cat"`)**:
   - In continuous 8pen typing, if a thumb loop misses the center dead-zone circle slightly or skips a center tap, two words fuse (`"thecat"`, `"jakse"`). Droneboard (`AndroidWordLevelSpellCheckerSession.kt:211-229`) checks every split point `2..len-2` where both halves are high-frequency dictionary words (`wordfreq >= 10^-5`) and offers `"w1 w2"` as a repair chip when prefix matches dry up.
4. **Length-2 Prefix Negative Result (`corrfirst` from Droneboard)**:
   - Droneboard tested prefix fuzzy matching (`corrfirst`) at 2-letter prefixes in `LanguageModelSuggestions.kt` and documented the negative result: at length 2, edit-distance-1 matches almost every high-frequency word and displaces true completions. `phonekeeb` currently allows 1-edit typo candidates starting at length 2 (`if (p.length < 2 ...)` in `prediction.js:756`); raising that floor from `2` to `3` should be A/B tested on `eval-prediction.mjs`.
5. **Settled-Outcome Learning Gate and Sensitive-Field Guard (`TypingSwipePolicy.kt`)**:
   - Droneboard (`RELEASE_NOTES_0.2.8.md`, `TypingSwipePolicy.kt`) tracks each committed word until the *following* word settles (`accepted`, `replaced`, or `deleted`) and suppresses learning inside password, OTP, URL, email, and incognito fields. Adopting a 1-word commit buffer fixes Bug 5 cleanly and prepares `phonekeeb` for iOS `UITextDocumentProxy` (`isSecureTextEntry`, `.oneTimeCode`, `.URL`, `.emailAddress`).

---

## 4. Prediction Engine Lessons from Droneboard (`Predictor` + Mini-LM)

### 4.1 Five Non-Neural `Predictor` Upgrades

1. **Dual Exact-Surface + Folded-Key Context Lookup with `same_path = 0.3` Homograph Disambiguation**:
   - Fixes Bug 3 (`102` dropped bigram heads). Droneboard (`native/droneswipe/ranker.cpp`, `RELEASE_NOTES_0.3.2.md`) stores context n-grams per exact word ID (`well` vs `we'll`, `ji` vs `jí`), and when an unpunctuated/unaccented input path maps to multiple variants (`its` vs `it's`, `muze` vs `může`), blends `0.3` unigram prior with `0.7` bigram/trigram context probability (`same_path = 0.3`). On Droneboard's swipe benchmark, this lifted contraction accuracy by **+17.3 percentage points** (`38.2% -> 55.5%`).
2. **Three-Pass `q_min` Upper-Bound Bigram Pruning Past the 3,000-Word Core Tier**:
   - `phonekeeb` restricts bigrams and trigrams strictly to the top 3,000 words (`tools/build-ngrams.py`), so typing `"nový "` or `"poslat "` gives zero contextual boost to `algoritmus` (rank 5,400) or `email` (rank 3,100).
   - Droneboard (`tools/dicts/build_dicts.py:216-274`) builds bigrams over its entire `57k` EN / `395k` CS vocabulary (`295k` EN bigrams, `2.60M` CS bigrams) and keeps lookup `< 1 ms` by storing top `K = 64` successors per `prev` plus a **1-byte `q_min` upper bound** (`floor` of dropped entries). During prefix filtering, `Predictor` only checks the `<= 64` successors of `prev` that match `prefix`, avoiding any scan of the extension vocabulary.
3. **Unallocated-Mass (`rem`) + Continuation Smoothing (`tools/lm/kn.py`)**:
   - `phonekeeb` sets `gamma = 1 / (1 + total / (unique * 0.5))` (`prediction.js:542`), ignoring what fraction of `C(prev)` was pruned when truncating to 32 successors. Droneboard (`FORMAT.md`, `kn.py`) computes `rem = max(0.15 * C(prev), C(prev) - sum_kept)` and backs off to Kneser-Ney **continuation probabilities** (`N_+(w) / N_+`), preventing words like `York` (high raw count after `New`, low continuation diversity) from polluting unrelated contexts.
4. **Sticky HMM Language Posterior (`switch_p = 0.05`) + Session Continuity Tie-Breaker**:
   - `phonekeeb`'s `langPosterior()` (`prediction.js:615-645`) multiplies independent unigram likelihoods over the last 6 words with uniform `0.5 / 0.5` reset on empty context and no switch penalty, so bilingual cognates (`ten`, `to`, `no`, `a`, `on`, `data`, `super`) jitter the strip between EN and CS.
   - Droneboard (`RELEASE_NOTES_0.3.1.md`, `0.3.2`) uses a sticky 2-state HMM (`P(stay) = 0.95`, `P(switch) = 0.05` per word), remembers the last settled language across empty-field starts, and requires a margin before switching away from `previous_language` on ambiguous cognates.
5. **Never Cache Partial-Load Predictions (`lastAnswerTemporary`)**:
   - Droneboard `0.2.3` (`NeuralLanguageModel.kt:109`) marks predictions computed before lazy models finish loading as temporary so they never poison memoized caches once background loading completes.

### 4.2 Five Small Word-Level Neural LM Lessons (`StripedLM`, Droneboard `0.3.0` to `0.3.2`)

`served-model-research.md` found that a 27B subword LLM regressed `phonekeeb`'s top-3 keystroke savings (`54.7% -> 53.0%` EN, `45.3% -> 40.3%` CS), while `czech-lm-research.md` (`tools/train-mini-lm.py`) showed a custom word-level transformer beat n-grams by `+4.9 pp` top-3 (`+2.2%` KSS). Droneboard's `StripedLM` (`tools/lm/models.py`, `native/droneswipe/neural_lm.cpp`) explains why and supplies five directly reusable techniques for `train-mini-lm.py`:

1. **Word-Level Vocab (`30k` EN / `50k` CS) + Punctuation Tokens in Context**: Include `. , ! ? : ;` and `<num>` in the 64-token context window so sentence boundaries and clause structure inform predictions without BPE multi-token splitting bias.
2. **Zero-Runtime-Cost Morphological Subword Folding (`build_morph_table` in `models.py:55-102`)**: During training, each input token embedding is `W[id] + MorphBag(char 3..5-grams of '<' + word + '>')` (`n_buckets = 32,768`). Rare Czech inflections (`železničce`, `nejkrásnějšího`) share stem and case-ending representations immediately; at export (`export_NLM3`), `MorphBag` is summed into `W[id]` once, costing **0 extra bytes and 0 extra FLOPs** at runtime.
3. **`<unk>` OOV Probability Allocation (`neural_lm.hpp:58-79`)**: Any dictionary word outside the 50k neural vocabulary receives `log P(<unk> | ctx) + log P_dict(w) + 3.0`, allowing 150k+ Czech extension words to stay competitive without blowing up the output softmax matrix.
4. **Probability-Space Linear Mix (`0.7 P_neural + 0.3 P_ngram`) + RoPE Ring Cache + Finger-Down Prefetch**: Mix normalized probabilities linearly (`mix_eval.py`: beats log-linear geometric pooling by 8 to 12% perplexity), cache the 63 context tokens in a shift-invariant RoPE KV ring buffer, cache `fast_logsumexp` per context so scoring `K` prefix candidates takes `K` dot products (`~1 to 3 ms`), and compute the context step **while the finger is drawing the first letter stroke** so latency on return-to-center is near zero.
5. **Margin-Adaptive Fusion (`w = 0.2 + 0.2 * exp(-gap / 4)` in `ranker.hpp`)**: Scale language-model influence by gesture-decoder geometry margin (`gap` between nearest and second-nearest sector/ring crossings in `gesture-input-model.md`): trust geometry when the loop is clean in the middle of a ring, and double LM weight when a stroke grazes a diagonal arm or ring boundary.

---

## 5. Lessons from `jooray/droneboard/issues`, Evaluation, Personalization, and iOS Port

### 5.1 Lessons from All Three `jooray/droneboard` GitHub Issues

| Issue | Problem in Droneboard | Direct Lesson for `phonekeeb` (Web + Future iOS Swift Extension) |
|---|---|---|
| **#1** *(closed)*: Missing keyboard on lock screen after reboot | Model/config files lived in credential-encrypted storage, inaccessible before first unlock (Android Direct Boot), crashing/hiding the IME. | On iOS, mark static dictionary and layout bundles in the App Group container with `NSFileProtectionCompleteUntilFirstUserAuthentication` (not `NSFileProtectionComplete`), and fall back cleanly to read-only static core tables if personal storage is locked. |
| **#2** *(open)*: Clipboard quick-clip strips URL paths (`https://x.com/foo` -> `x.com`) | Regex extraction promoted bare domains ahead of the full copied URL in the suggestion bar. | Never rank a truncated regex substring ahead of the verbatim clipboard string, and never tokenize URLs, emails, or file paths into `PersonalModel` n-grams. |
| **#3** *(open)*: Security review of `.dict` import, `DKPD` v2 `mmap` bounds, and cloud backups | Unbounded `readBytes()` OOM risk on import; unvalidated `DKPD` v2 `uint32` offset tables allowing out-of-bounds reads on corrupted `.kpd` files; cleartext Android cloud backup of learned history. | (1) Fix Bug 9 in `dictionary.js` (cap import bytes, counts, word lengths, and delimiter chars). (2) Validate magic, section bounds, and monotonic offset arrays before `mmap` in Swift. (3) Set `NSURLIsExcludedFromBackupKey = true` on `PersonalModel` files on iOS. |

### 5.2 Paired Statistical Significance Harness (`paired_eval.py`)

Droneboard's `tools/swipe-replay/paired_eval.py` pairs every evaluation token across baseline and candidate configs and reports **McNemar's exact p-value** on top-1 wins/losses plus **1,000x paired bootstrap 95% confidence intervals** on keystroke-saving / top-3 deltas. Adding McNemar + paired bootstrap CIs (~35 lines of JS) to `tools/eval-prediction.mjs` and `tools/eval-game.mjs` will separate real `+0.3%` KSS gains from slice noise.

### 5.3 Notes Saved for the Later Personalization Phase (No User Texts Needed Now)

When `phonekeeb` enters its personal-text seeding phase later, Droneboard's `tools/personal-dict/personal_dict.py` and `website/agents/personal-dictionary.md` provide three proven rules to reuse:
1. **Strict self-authored filtering**: Parse Signal, WhatsApp, Telegram, or Apple Messages exports filtered strictly to `from_me == true` messages, stripping URLs, quotes, code blocks, and forwards.
2. **Unaccented-Czech anti-pollution guard (`personal_dict.py:180-220`)**: Users often typed old desktop/SMS messages without Czech diacritics (`uz jdu domu`, `nevim proc`). Before counting a message toward Czech n-grams, check whether its ASCII tokens collide with higher-frequency accented Czech dictionary words (`ted -> teď`, `neni -> není`); either skip unaccented Czech lines for unigram vocabulary admission or map unambiguous stripped tokens onto their accented lemmas for bigram context counts so old ASCII habits never pollute the keyboard's accented suggestions.
3. **Privacy boundary**: Keep personal exports and generated `.json` / `.kpd` overlays gitignored (`personal/`, `personal-ngrams.json`) and local-only.

### 5.4 Solving the iOS 40 to 60 MB Extension RAM Cap via Droneboard's `DKPD` v2 `mmap` Format

`ios-deployment-research.md` identifies iOS's **40 to 60 MB `Jetsam` RAM ceiling** on `UIInputViewController` keyboard extensions as the primary risk for the Swift port. Right now, `phonekeeb`'s `JSON.parse` tables (`words-ext-cs.js` 2.7 MB + `trigrams-en.js` 5.1 MB + `trigrams-cs.js` 4.0 MB) expand to **25 to 35 MB of mutable heap objects**, leaving almost no headroom on iOS.

Droneboard's `DKPD` v2 binary format (`native/droneswipe/FORMAT.md`, `kp_dictionary.cpp`) solves this completely:
- Packs **394,866 Czech words + 2,600,981 bigrams + trigrams** into one **14.9 MB** 8-byte-aligned binary file (`cs.kpd`) and **56,995 English words + 295,294 bigrams** into **3.1 MB** (`en.kpd`).
- Mapped read-only with `Data(contentsOf: url, options: .mappedIfSafe)` (`mmap(PROT_READ, MAP_PRIVATE)`), iOS treats all pages as **clean file-backed pages** (evictable at any time and **not charged against the keyboard extension's dirty-memory Jetsam limit**), dropping dictionary dirty RAM to **< 500 KB** while supporting instant `< 1 ms` startup and 400k-word Czech coverage.

---

## 6. Agreed Decisions and Multi-Session Roadmap

### Product Decisions Recorded (2026-11-28)
- **Web-first focus**: The Swift iOS port is not planned anytime soon. Optimize directly for user quality on the **web prototype**, including larger dictionary/n-gram payloads where fast indexing keeps phone latency low (park `DKPD` Swift `mmap` in Section 5.4 as distant-future reference).
- **Spellcheck split**: Use the asymmetric best-of-breed setup: **Automattic `Harper v3.3.0`** for English and **LibreOffice `hunspell cs_CZ` (`25.2+`) + `CS_COLLOQ` + `-li` clitics** for Czech.
- **Deeper Czech & English web vocabulary**: Push past the current 150k CS / 50k EN cuts (testing 250k to 400k CS and 75k to 100k EN) paired with 2-letter prefix indexing / frequency-ordered early exit and compact storage so 1-letter prefix latency stays `< 1 ms` on phones.
- **Casing UX**: Keep dictionary entries lowercase by default; fix prefix-case transfer on chip taps (`"Cau" -> "Čau"`, `"Im" -> "I'm"`) in the bug-fix pass, and keep *"how best to trigger uppercase ergonomically on the wheel or strip"* as an open design question for later.
- **Personalization**: Deferred to a later phase once personal text exports are available.

### Recommended Session-by-Session Plan

| Stage | Scope | Deliverable |
|---|---|---|
| **Session 1: Bug-Fix PR (No Model Churn)** | Fix Bugs 1 to 12 in code + regression tests (`dictionary.js` ext-aware typo check using `forget()`, chip prefix-case transfer for `Čau`/`I'm` + pinned casing, 1-word settled-outcome learning + unaccented-CS guard, async chip race, `pointercancel` in `main.js`/`game.js`, `game.js` trace-ink keep, import validation, `sw.js` `words-ext` precache, `tri:...` HUD error, `?v=` bump to 44). | Clean bug-fix PR with passing unit + Playwright flow tests and unchanged static baseline for fair benchmarking |
| **Session 2: Harness + Vocabulary & Depth Rebuild** | (1) Add paired McNemar + bootstrap 95% CIs (`paired_eval.py`) to `eval-prediction.mjs` / `eval-game.mjs` and hydrate OpenSubtitles eval slices. (2) Swap `build-wordlists.py` to `Harper` (EN) + `hunspell cs_CZ` + `CS_COLLOQ` + `-li` + diacritic-line ranking. (3) Add 2-char prefix / early-exit indexing + compact ext storage and sweep web payload depth (`150k -> 400k` CS, `50k -> 100k` EN) on KSS + `bench.html` latency. | Benchmarked wordlist & indexing PR with before/after KSS, hit@k, payload, and phone latency numbers |
| **Session 3: `Predictor` & Typo-Repair Experiments** | Controlled A/B ablations on: (1) exact + folded bigram/trigram lookup with `same_path` weight sweep, (2) sticky HMM language posterior (`switch_p`) + session language memory, (3) `q_min` pruned bigrams past 3,000 core words + Kneser-Ney continuation backoff, (4) swap in `withinOneEditPrefix()`, length-3 fuzzy floor, SymSpell 1-delete index across ext words, and 2-word missing-space split (`"jakse" -> "jak se"`). | Shipped `Predictor` upgrades PR keeping only statistically significant wins |
| **Session 4: Web Mini-LM (`StripedLM` Ideas)** | Upgrade `tools/train-mini-lm.py` with foldable char 3-to-5-gram embeddings (`build_morph_table`, zero runtime cost), `<unk>` OOV backoff to the deep CS tail, quantized browser inference (Worker / finger-down prefetch), and `0.7 P_neural + 0.3 P_ngram` linear mix. | Measured neural+n-gram browser prototype |
| **Later Phases** | (a) Personal text seeding (`personal_dict.py` self-authored + unaccented-CS mapper); (b) Uppercase UX exploration (e.g., chip swipe-up vs wheel gesture); (c) Margin-adaptive continuous gesture posterior (`gesture-input-model.md`); (d) Standalone prediction/autocorrect package + desktop browser extension. | Personalized overlay, UX refinements, & desktop extension |

### 6.3 Standalone Engine & Desktop Browser-Extension Direction

`prediction.js` (`Predictor` + `PersonalModel`) already has zero DOM or gesture-wheel dependencies, making it directly reusable as a standalone offline **English + Czech prediction, diacritic-restoration, and autocorrect engine** (for example, a Manifest V3 browser extension for `<textarea>`, `<input>`, and `contenteditable` fields on a normal computer):

1. **High-value desktop use case**: Stay on a single US QWERTY layout full-time on desktop, type fast unaccented Czech mixed with English (`"myslim ze uz pujdu domu"` or `"i'm"`), and get local, privacy-first Czech diacritic restoration (`"myslím že už půjdu domů"`), typo repair, and personalized inline completions without switching OS keyboard layouts or sending keystrokes to cloud servers.
2. **Desktop unlocks unconstrained model sizes**: A browser extension loads dictionaries and models once from local SSD into its background worker (`chrome.storage.local` / IndexedDB), removing network payload limits and allowing 400k+ Czech words, full trigrams, a 10 to 20 MB quantized `StripedLM` neural model, and one unified `PersonalModel` shared across all websites (guarded by Droneboard's password/OTP/sensitive-domain filter).
3. **Three low-cost design guardrails to follow in Sessions 1 to 4 so one core serves both**:
   - **Keep input-channel typo costs pluggable**: Separate language/personal prior `P(w | ctx)` from channel likelihood `P(typed | w)` so `phonekeeb` plugs in 8pen wheel geometry while a desktop extension plugs in QWERTY key adjacency (`qwerty-map.js:30-37`) + two-hand transpositions.
   - **Expose calibrated scores (`predictWithScores()`)**: Desktop typing lacks a thumb chip strip and relies on either Tab ghost-completions or high-confidence **on-Space auto-replacement** (with single-Backspace undo). Returning normalized candidate probabilities lets the host decide when `"dekuji "` auto-commits to `"děkuji "` vs when ambiguous ASCII homographs (`"ze"` vs `"že"`, `"dal"` vs `"dál"`, `"domu"` vs `"domů"`) require strong bigram/mini-LM context before replacing.
   - **Thin host DOM adapter**: Keep all DOM editing (`setRangeText` for `<textarea>`/`<input>` and `beforeinput`/`execCommand('insertText')` for ProseMirror/Slate/Lexical `contenteditable` editors like Slack, Discord, and Gmail) in a separate thin adapter outside the core package.
