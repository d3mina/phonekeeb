# Personal Model and Neural LM Guide (`tools/personal-build/`)

This guide documents both the offline `.NET 11` builder (`personal-build.cs`) and the three personal prediction files it produces (`personal-model.json`, `lm-en.personal.bin`, and `lm-cs.personal.bin`). Keep a copy of this `README.md` next to your generated files as a reference for future updates (`personal-build.cs` also copies it into `./personal-work/` automatically).

## Generated Files

One local run reads `cleaned-messages.jsonl` and `approved-words.json` (produced by `tools/personal-typos/`) and writes three files into `./personal-work/`:

1. `personal-model.json`: Your personal n-gram dictionary and custom word store (`PersonalModel` v2).
2. `lm-en.personal.bin` and `lm-cs.personal.bin`: Your fine-tuned English and Czech `StripedLM` neural language model binaries (`MLM1` format, `0` extra runtime bytes).
3. A numeric-only chronological held-out benchmark report on stdout (and optional `--report-json`) evaluating your newest 10% English and newest 10% Czech messages separately.

---

## 1. What Is Inside `personal-model.json`

`personal-model.json` stores exact-count word and phrase statistics (`PersonalModel` v2 in `engine/prediction.js`). It contains 10 top-level JSON fields in this order:

1. `"v": 2`: Store schema version.
2. `"day"`: UTC day number since `1970-01-01` (for example `20817`). The live keyboard uses this timestamp to halve old counts once every 30 days (`ageIfDue()`) so unused habits fade over time.
3. `"weight"`: Validation-tuned blend ratio in `[0.05, 0.85]` (for example `0.45`, mixing `45%` personal probability with `55%` general static + neural probability; default is `0.30` when omitted).
4. `"uni"` (**Unigrams**, up to `18,000` words): `{ "word": count }`. How often you use each word, weighted by message recency (`540-day` half-life), source weight (`1.0` chat, `0.5` AI), and automatic Czech rebalancing (`--cs-share 0.40`). Integer counts are rescaled so `sum(uni)` targets `35,000`, leaving `15,000` tokens of live typing headroom below the `50,000`-token `DECAY_LIMIT`.
5. `"seen"` (**Last-seen day**): `{ "word": dayNumber }`. Halfway down the JSON file, the word list repeats with 5-digit integers around `19500..20900`. Those integers are not frequencies: each one is the UTC day index when you last typed that word, used by `dictionary.html` to display when a word was last seen.
6. `"bi"` (**Bigrams**, up to `45,000` pairs): `{ "prevWord": { "nextWord": count } }`. Two-word transitions accumulated strictly within contiguous message segments (never bridging across stripped URLs, code blocks, or dropped typos). This map also contains the special key `"\u0001"` (`SENT_START`), which records the words you use to open a new message.
7. `"tri"` (**Trigrams**, up to `45,000` pairs): `{ "word1 word2": { "word3": count } }`. Three-word phrase transitions.
8. `"blocked"`: `[]`. Words you explicitly ban on `dictionary.html` so the keyboard never suggests or re-learns them.
9. `"pinned"`: Your approved custom words from `approved-words.json` (preserving exact casing such as `iPhone`, `OpenAI`, or `OSN`). Pinned words hold a minimum count floor of `3` (`PIN_COUNT`) so 30-day and 50,000-token decay sweeps never delete them. Unpinned recurring out-of-vocabulary words hold an initial floor of `2` (`PERSONAL_MIN_COUNT`) so they enroll immediately as candidates.
10. `"log"`: `[]`. During live typing on the keyboard, this array keeps your last 500 committed words (`[word, prevWord, timestampMs]`) for the **Recent** view on `dictionary.html`. The offline builder writes an empty array `[]` so readable chat lines are not stored inside `personal-model.json`.

---

## 2. What Are `lm-en.personal.bin` and `lm-cs.personal.bin`

These files are compact, 8-bit quantized, word-level **6-layer causal Transformer** language models (`StripedLM` in `engine/mini-lm.js`):
- `lm-en.personal.bin`: `20,479` English words, `3.83M` parameters, `~3.5 MiB` gzipped `INT8`.
- `lm-cs.personal.bin`: `32,767` Czech words, `5.41M` parameters, `~5.0 MiB` gzipped `INT8`.

### How `StripedLM` compares to a chat LLM or GPT

- **Same Transformer family at `1,000x` to `100,000x` smaller scale**: Like modern GPT and Llama models, `StripedLM` uses 6 causal layers with grouped-query self-attention (`RoPE` rotary embeddings, 4 query heads, 2 key/value heads, hidden dimension `128`), `SwiGLU` feed-forward networks (`384` intermediate width), and `RMSNorm`. Each layer adds a `4-token` causal depthwise `conv1d` branch ("striped" hybrid) for local word-order sharpness, and word embeddings fold in a `32,768`-bucket character 3-to-5-gram morphology table (`MorphBag`) so the network recognizes Czech inflections.
- **Built only for fast next-word scoring, not chat**: It has no world knowledge, reasoning, or instruction-following behavior. Its sole task is reading up to the last **48 words and punctuation marks** (`<bos>`, `<num>`, `.`, `,`, `?`, `!`) and scoring the probability of the next word in **~3 milliseconds** in plain browser JavaScript on a phone CPU (zero WebGPU or WebAssembly required).
- **Whole-word vocabulary instead of BPE subwords**: Chat LLMs split words into subword tokens, which makes scoring 400,000 dictionary completions on every keystroke slow. `StripedLM` predicts whole words directly (plus a calibrated `<unk>` bucket at `ID = 0` that distributes remaining probability mass across the `75,000` EN and `400,000` CS extension dictionary tails). The Transformer runs once when you commit a word; while you type letters of the next word, each keystroke is an `O(1)` `Float32Array` lookup (`< 0.02 ms`).
- **Why it pairs with `personal-model.json`**: N-grams (`uni`, `bi`, `tri`) memorize your exact custom words and 2-to-3-word phrases, but cannot see past two previous words. `StripedLM` tracks sentence topic and Czech grammatical case or gender agreement up to 48 tokens back.
- **Base training vs personal fine-tuning**:
  1. **Base `.bin` (`engine/data/lm-{en,cs}.bin`)**: Trained from scratch on conversational OpenSubtitles slices so the 6 internal layers learn general English and Czech grammar and word geometry.
  2. **Personal `.personal.bin` (`personal-build.cs`)**: Freezes the 6 internal Transformer layers and `INT8` embeddings (preventing catastrophic forgetting of general words), runs your training messages through that frozen backbone, and fine-tunes the **final output head** (`headBias[V]`, `lnF[128]`, and `<unk>` tail calibration) with an L2 penalty (`tau`) anchored to the base weights. Validation-loss regression guards ensure stock weights are kept unchanged if validation loss does not improve.

---

## 3. How to Load the Files Into the Keyboard

All three files stay strictly local in your browser (`localStorage` for `personal-model.json`, `IndexedDB` database `phonekeeb.personalLm` for the two `.bin` files) and are never uploaded to any server.

1. Open the keyboard app (`https://urza.github.io/phonekeeb/` or `http://localhost:8080/`), tap the gear button (**Settings**) at the top right, and tap **Learned words** (this opens `dictionary.html`).
2. On the **Learned** page, tap the gear button (`⚙`) at the top right to open **Your data**.
3. Load `personal-model.json`:
   - Tap **Import file** to replace the browser's current personal dictionary, OR tap **Merge file** to add onto words already learned or pinned on that device.
4. Under **Personal neural LM**:
   - Tap **Import EN .bin** and select `lm-en.personal.bin`.
   - Tap **Import CS .bin** and select `lm-cs.personal.bin`.
5. Confirm the header stats line ends with `lm:personal` and the status line reads `EN personal (...) · CS personal (...)`, then tap the back arrow (`←`) to return to the keyboard.

To revert to the shipped neural models at any time, tap **Reset neural .bin** in the same panel.

---

## 4. How to Update in the Future (After Months or a Year of Typing)

### A. Day-to-day learning and moving to a new phone (no rebuild needed)

While you type on the keyboard, `PersonalModel` continues learning new words, bigrams, and trigrams automatically:
- Every 30 days, counts halve once so old habits fade (`pinned` words stay protected at count `>= 3`).
- If live typing pushes total tokens past `50,000`, counts halve automatically to stay bounded.

To back up your live phone edits or move everything to a new phone or browser without re-running the offline pipeline:
1. On your current phone, open **Settings -> Learned words** (`dictionary.html`), tap `⚙`, and tap **Download** to save your live `personal-words-YYYY-MM-DD.json`.
2. On the new device, open `dictionary.html` -> `⚙`, tap **Import file** with that downloaded `.json`, and import your saved `lm-en.personal.bin` and `lm-cs.personal.bin`.

### B. Annual or periodic full rebuild from newer chat exports

When you have months or a year of new Signal, Discord, Claude, or ChatGPT messages and want to refresh both `personal-model.json` and the neural `.personal.bin` weights:

1. **Save your phone's manual pins and blocks first**:
   - Open `dictionary.html` -> `⚙` on your phone and tap **Download** to save `phone-backup.json`. This file preserves any custom words you manually pinned or typos you blocked on the phone over the year.
2. **Export and scrub your new messages (`tools/personal-sources-exports/`)**:
   - Run the `.NET 11` exporters (`signal-export.cs`, `discord-export.cs`, `claude-export.cs`, `chatgpt-export.cs`) on your new exports and run `jsonl-clean.cs` to scrub PII, secrets, URLs, and code blocks.
   - Keep your older cleaned `.jsonl` files alongside the new ones: `personal-build.cs` weights every message by `exp(-ageDays * ln(2) / 540)`, so your newest year automatically receives top weight (`1.0x .. 0.63x`) while multi-year-old habits fade smoothly without abrupt cutoffs.
3. **Update typo filtering and approved words (`tools/personal-typos/`)**:
   - Place all `*.jsonl` files into your private `personal-typos` folder and run `dotnet personal-typos.cs analyze`.
   - Carry over your previous `KEEP`, `DROP`, and `MAP:` decisions from your saved `review-words.tsv` (or review only newly recurring OOV words in `review-table.html` / `review-cards.html`), save `review-words.tsv`, and run `dotnet personal-typos.cs apply` to emit fresh `cleaned-messages.jsonl` and `approved-words.json`.
4. **Rebuild the three personal files (`tools/personal-build/`)**:
   - Copy the updated `cleaned-messages.jsonl` and `approved-words.json` into your private `personal-build` folder (next to `personal-build.cs`) and run:
     ```bash
     dotnet personal-build.cs
     ```
5. **Load the refreshed files onto your phone**:
   - Open `dictionary.html` -> `⚙`.
   - To preserve manual pins, blocks, and recent phone typing from `phone-backup.json`: tap **Import file** and pick the new `personal-model.json`, then tap **Merge file** and pick `phone-backup.json` (or simply tap **Merge file** with the new `personal-model.json` directly on top of your live store). `PersonalModel.merge()` keeps all blocked and pinned rules intact, sums counts, adopts the newly tuned `weight`, and halves counts if total tokens exceed `50,000`.
   - Tap **Import EN .bin** (`lm-en.personal.bin`) and **Import CS .bin** (`lm-cs.personal.bin`) to overwrite the previous neural binaries in `IndexedDB`.

### C. Updating if `phonekeeb` upgrades its shipped base vocabulary

Each `.personal.bin` header stores an `FNV-1a` checksum (`vocabChecksum`) of the base `engine/data/words-*.js` vocabulary it was fine-tuned against:
- If a future `phonekeeb` release updates `engine/data/words-*.js` or `engine/data/lm-{en,cs}.bin`, the keyboard will **never break**: `main.js` catches the checksum mismatch per language and falls back cleanly to the new stock `lm-{en,cs}.bin` while keeping `personal-model.json` active.
- To rebuild matching `.personal.bin` files (no chat re-export needed):
  1. In the updated `phonekeeb` repository, refresh the bundled tables:
     ```bash
     dotnet tools/personal-build/personal-build.cs --bundle-data /path/to/your-private-personal-build
     ```
  2. In `/path/to/your-private-personal-build`, re-run `dotnet personal-build.cs` against your existing `cleaned-messages.jsonl` and `approved-words.json`.
  3. Re-import the new `lm-en.personal.bin` and `lm-cs.personal.bin` on `dictionary.html`.

---

## 5. Standalone Setup and Command-Line Reference

### Create or refresh a self-contained folder outside the repository

From the `phonekeeb` repository root:

```bash
dotnet tools/personal-build/personal-build.cs --bundle-data /path/to/private-personal-build
```

(Omitting the target path populates `./tools/personal-build/data/` in place so you can copy the `tools/personal-build/` folder manually.)

Drop `cleaned-messages.jsonl` and `approved-words.json` next to `personal-build.cs` in that folder and run:

```bash
dotnet personal-build.cs
```

### Command-line options

```bash
dotnet tools/personal-build/personal-build.cs \
  [--messages ./personal-work/cleaned-messages.jsonl] \
  [--approved ./personal-work/approved-words.json] \
  [--data-dir ./engine/data] \
  [--out-dir ./personal-work] \
  [--report-json ./personal-work/report.json] \
  [--half-life-days 540] \
  [--cs-share 0.40 | --cs-boost <factor>] \
  [--target-tokens 35000] \
  [--max-words 18000] \
  [--max-bigrams 45000] \
  [--max-trigrams 45000] \
  [--max-eval-tokens 5000] \
  [--max-neural-tokens 200000] \
  [--steps 16] \
  [--bench-heads] \
  [--keep-holdout]
```

Use `dotnet personal-build.cs help` to print CLI options (note: `--help` invokes `dotnet run`'s own help).

## Privacy Boundary

Stdout, stderr, and `--report-json` emit aggregate numeric metrics only. Zero personal words, dictionary keys, or message snippets are printed to the terminal.
