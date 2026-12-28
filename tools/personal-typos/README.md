# Standalone Personal Typo Filter (`tools/personal-typos/`)

This folder is completely self-contained. You can copy `tools/personal-typos/` anywhere outside the `phonekeeb` repository, drop your `.jsonl` chat exports directly next to `personal-typos.cs`, and run it with `.NET 11` (`dotnet`). It uses zero NuGet packages and zero external binaries.

## Folder Contents

- `personal-typos.cs`: Single-file `.NET 11` app (`analyze` and `apply`).
- `data/`: Bundled copy of the 6 `phonekeeb` English and Czech vocabulary and bigram tables (`words-{en,cs}.js`, `words-ext-{en,cs}.js`, `bigrams-{en,cs}.js`, 475,000 words total).

## Standalone Copy-and-Run Workflow

1. Copy this entire `personal-typos/` folder to a local private directory outside the repo.
2. Place your message export files (`chatgpt.jsonl`, `claude.jsonl`, `discord.jsonl`, `signal.jsonl`) directly inside that copied folder, next to `personal-typos.cs`.
3. Open a terminal in that folder and run `analyze` (with no file arguments needed):
   ```bash
   dotnet personal-typos.cs analyze
   ```
   By default, the tool discovers all `*.jsonl` files next to `personal-typos.cs` (skipping any generated `cleaned-*.jsonl` outputs) and writes `./personal-work/review-words.tsv`.
4. Open `./personal-work/review-words.tsv` and edit the `action` column (about 2 minutes):
   - Keep `KEEP` on slang, chat abbreviations (`jj`, `njn`), nicknames, custom terms, and intentional jokes (`smol`, `kafickoo`).
   - Keep `DROP` (or delete the line) on real typos (`teh`). Every dropped word inserts a segment break so adjacent words never form a false bigram.
   - Change `action` to `MAP:<target>` to replace occurrences with `<target>` (for example `MAP:kámo`, `MAP:the`, or `MAP:zebřičko`).
5. Run `apply` (again with no extra flags needed):
   ```bash
   dotnet personal-typos.cs apply
   ```
   This reads `./personal-work/review-words.tsv` and writes both `./personal-work/cleaned-messages.jsonl` and `./personal-work/approved-words.json`.

You can also pass explicit paths when running from anywhere else:
```bash
dotnet personal-typos.cs analyze --out-dir ./personal-work <files.jsonl...>
dotnet personal-typos.cs apply --review ./personal-work/review-words.tsv \
  --out ./personal-work/cleaned-messages.jsonl <files.jsonl...>
```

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
3. **Vocabulary and colloquial Czech**: Uses the bundled `data/words-*.js` and `data/bigrams-*.js` tables plus `CS_COLLOQ` colloquial Czech suffix rules, spoken Czech forms, hyphenated `-li` clitics (`chcete-li`, `půjde-li`), and unambiguous apostrophe-less English contractions (`dont` -> `don't`, `im` -> `i'm`).
4. **Czech diacritic restoration**:
   - Unambiguous stripped Czech (`uz` -> `už`, `neni` -> `není`, `nevim` -> `nevím`, `kdyz` -> `když`, `proc` -> `proč`, `kaficko` -> `kafíčko`) restores automatically when local sentence context is Czech.
   - Ambiguous ASCII Czech homographs (`ze`/`že`, `dal`/`dál`, `rad`/`rád`, `domu`/`domů`, `ji`/`jí`, `mam`/`mám`, `mel`/`měl`) disambiguate through segment-level Viterbi scoring over left and right Czech bigrams when the message is Czech without diacritics.
5. **Typo partitioning in `analyze`**:
   - Auto-drops rare OOV slips below `--min-count` (default `5`) or `--min-days` (default `3`), and low-count (`< --joke-count`, default `15`) 1-edit, adjacent-swap, or `QWERTY_KEYS` neighbor slips dominated `>= 20x` (`--auto-drop-ratio`) by a known word you typed often.
   - Writes recurring OOV words (`count >= 5` and `days >= 3`, including high-frequency `count >= 15` 1-edit neighbors) to `review-words.tsv`, sorting `KEEP` rows first and `DROP` (`LIKELY_TYPO:<target>(<targetCount>x,<editType>)` at `>= 15x`) rows second.

## Output Files (`./personal-work/`)

- `cleaned-messages.jsonl`: One JSON object per non-empty message (`ts`, `src`, `kind`, `weight`, `lang` as `"en" | "cs" | "mixed"`, and `segments` as `string[][]` with clean boundaries and zero false cross-gap bigrams).
- `approved-words.json`: Explicit `KEEP` custom words (plus custom OOV targets referenced by `MAP:<target>`) with counts, weighted counts, distinct UTC days, and per-source breakdown for `PersonalModel` pinning in Phase 2.

## Privacy Boundary

- Stdout prints aggregate numeric counts only. Sample snippets and OOV words are written exclusively to local `review-words.tsv` and output files, never to stdout.
