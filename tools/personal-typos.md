# Personal Typo Filter and Czech Diacritic Restorer (`tools/personal-typos.cs`)

`tools/personal-typos.cs` is a single-file `.NET 11` app that cleans self-authored chat and AI prompt exports before Phase 2 personalization (`PersonalModel` seeding and `StripedLM` fine-tuning). It uses the `.NET 11` base class library with zero NuGet packages and zero external runtime binaries, reading `engine/data/*` directly from this repository.

## Quick Workflow

1. Run `analyze` on your local JSONL exports to build a compact review table:
   ```bash
   dotnet tools/personal-typos.cs analyze --out-dir ./personal-work \
     chatgpt.jsonl claude.jsonl discord.jsonl signal.jsonl
   ```
2. Open `./personal-work/review-words.tsv` and review the `action` column (about 2 minutes):
   - Keep `KEEP` on slang, chat abbreviations (`jj`, `njn`), nicknames, custom terms, and intentional jokes (`smol`, `kafickoo`).
   - Keep `DROP` (or delete the line) on real typos (`teh`). Every dropped word inserts a segment break so adjacent words never form a false bigram.
   - Change `action` to `MAP:<target>` to replace occurrences with `<target>` (for example `MAP:kámo`, `MAP:the`, or `MAP:zebřičko`).
3. Run `apply` with the edited `review-words.tsv` to emit the cleaned corpus and approved custom vocabulary:
   ```bash
   dotnet tools/personal-typos.cs apply \
     --review ./personal-work/review-words.tsv \
     --out ./personal-work/cleaned-messages.jsonl \
     chatgpt.jsonl claude.jsonl discord.jsonl signal.jsonl
   ```
   `apply` writes both `./personal-work/cleaned-messages.jsonl` and `./personal-work/approved-words.json`.

## Input JSONL Format

Each input line is a JSON object:

```json
{"ts": 1700000100, "src": "signal", "text": "myslim ze uz pujdu na kaficko"}
```

- `ts`: Unix seconds (integer, float, or numeric string), Unix milliseconds (or microseconds), or an ISO-8601 timestamp string.
- `src`: Source label such as `signal`, `discord`, `claude`, or `chatgpt`. When `src` is omitted, the tool infers it from the input filename.
- `text`: Raw self-authored message text.

`signal` and `discord` messages receive `kind: "chat"` (`weight: 1.0`). `claude` and `chatgpt` messages receive `kind: "ai"` (`weight: 0.5` by default, configurable via `--ai-weight`).

## Hygiene and Restoration Rules

1. **Self-correction repair (`*word` / `word*`)**: Within the same `src`, if a 1-to-2-word message starting or ending with `*` (such as `*awkward` or `oprava*`, excluding `*italic*` Markdown) arrives within `<= 45` seconds and sits within 1 to 2 edits of a token in the immediately preceding message, the tool repairs the preceding message and drops the `*correction` line.
2. **Code and technical token stripping**: Fenced code blocks (` ```...``` `), inline backtick spans (`` `...` ``), URLs, emails, file paths, CLI `--flags`, `camelCase`, `snake_case`, and digit or hex tokens are removed. Every removed span inserts a segment break.
3. **Vocabulary and colloquial Czech**: Loads `engine/data/words-{en,cs}.js`, `engine/data/words-ext-{en,cs}.js` (475,000 combined EN+CS words), and `engine/data/bigrams-{en,cs}.js`, plus `CS_COLLOQ` colloquial Czech suffix rules, spoken Czech forms, hyphenated `-li` clitics (`chcete-li`, `půjde-li`), and unambiguous apostrophe-less English contractions (`dont -> don't`, `im -> i'm`).
4. **Czech diacritic restoration**:
   - Unambiguous stripped Czech (`uz -> už`, `neni -> není`, `nevim -> nevím`, `kdyz -> když`, `proc -> proč`, `kaficko -> kafíčko`) restores automatically when local sentence context is Czech.
   - Ambiguous ASCII Czech homographs (`ze`/`že`, `dal`/`dál`, `rad`/`rád`, `domu`/`domů`, `ji`/`jí`, `mam`/`mám`, `mel`/`měl`) disambiguate through segment-level Viterbi scoring over left and right Czech bigrams when the message is Czech without diacritics.
5. **Typo partitioning in `analyze`**:
   - Auto-drops rare OOV slips below `--min-count` (default `5`) or `--min-days` (default `3`), and low-count (`< --joke-count`, default `15`) 1-edit, adjacent-swap, or `QWERTY_KEYS` neighbor slips dominated `>= 20x` (`--auto-drop-ratio`) by a known word you typed often.
   - Writes recurring OOV words (`count >= 5` and `days >= 3`, including high-frequency `count >= 15` 1-edit neighbors) to `review-words.tsv`, sorting `KEEP` rows first and `DROP` (`LIKELY_TYPO:<target>(<targetCount>x,<editType>)` at `>= 15x`) rows second.

## Output Schemas

### `cleaned-messages.jsonl`

One JSON object per non-empty message:

```json
{"ts":1700000100,"src":"signal","kind":"chat","weight":1,"lang":"cs","segments":[["myslím","že","už","půjdu"],["na","kafíčko"]]}
```

- `lang`: `"en"`, `"cs"`, or `"mixed"`.
- `segments`: Array of contiguous token arrays (`string[][]`). Words inside one inner array were genuinely adjacent in natural prose; stripped code spans, clause terminators, and dropped typos split into separate inner arrays so Phase 2 learns zero false cross-gap bigrams.

### `approved-words.json`

Explicit custom `KEEP` words (plus custom OOV targets referenced by `MAP:<target>`) with corpus counts, weighted counts, distinct UTC days, and per-source breakdown, ready to pin and seed directly into `PersonalModel`.

## Privacy Boundary

- Stdout prints aggregate numeric counts only. Sample snippets and OOV words are written exclusively to your local `review-words.tsv` and output files, never to stdout.
- `personal/` and `personal-work/` are listed in `.gitignore`. Keep personal exports and generated outputs outside git commits.
