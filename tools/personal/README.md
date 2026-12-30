# Self-Contained Personalization Pipeline (`tools/personal/`)

This single folder holds every tool, HTML review UI, and stock language table needed to build your personal keyboard dictionary and fine-tuned neural language models offline with `.NET 11` (zero NuGet packages, zero Python or GPU requirements, zero cloud calls).

You can copy this entire `tools/personal/` directory anywhere outside the repository or sandbox, drop your exports into `input/`, run `dotnet personal.cs`, and collect the three final files from `output/`.

## Folder Layout

```text
personal/
  personal.cs          Unified end-to-end runner (`dotnet personal.cs`)
  guide.html           Self-contained offline HTML guide explaining every step
  review-cards.html    Rapid keyboard card triage for new words (KEEP / DROP / REPLACE)
  review-table.html    Dense spreadsheet table editor for new words (KEEP / DROP / REPLACE)
  input/               Put your Signal, Discord, Claude, ChatGPT, or .jsonl exports here
  work/                Intermediate cache + persistent word decisions (`work/decisions.tsv`)
  output/              Final outputs:
                         - personal-model.json
                         - lm-en.personal.bin
                         - lm-cs.personal.bin
                         - emoji-report.html
  data/                Bundled EN + CS dictionaries, n-grams, and base StripedLM .bin files
  signal-export.cs     Signal outgoing-message exporter
  discord-export.cs    DiscordChatExporter v2.48+ self-author exporter
  claude-export.cs     Claude takeout human-message exporter
  chatgpt-export.cs    ChatGPT takeout user-message exporter
  jsonl-clean.cs       URL, PII, secret, path, and code-block scrubber
  personal-emojis.cs   Signal/Discord emoji & context-trigger statistics inspector
  personal-typos.cs    Typo analyzer, Czech diacritic restorer, and incremental decision applier
  personal-build.cs    PersonalModel v2 and EN/CS StripedLM output-head fine-tuner
```

---

## Quick Start (Copy Outside Sandbox and Run)

1. **Copy this folder** to a private local directory outside any Git repository (for example `D:\personal\` or `~/personal/`).
2. **Drop your exports into `input/`** (either flat or organized in subfolders like `input/signal/`, `input/discord/`, `input/claude/`, `input/gpt/`):
   - **Signal**: Exported backup folder containing `metadata.json` and `main.jsonl` (`Settings -> Chats -> Export chat history`).
   - **Discord**: One or more `.json` files from DiscordChatExporter.
   - **Claude**: `conversations.json` (or the unzipped Claude data export folder).
   - **ChatGPT**: `conversations.json` or sharded `conversations-000.json` .. `conversations-NNN.json` (or the unzipped ChatGPT takeout folder).
   - **Pre-exported `.jsonl`**: Any `{"ts": ..., "src": ..., "text": ...}` `.jsonl` files.
   *(Raw files inside `input/` are strictly read-only and are never modified in place.)*
3. **Run the pipeline**:
   ```bash
   dotnet personal.cs
   ```
   - On your first Signal or Discord run, it asks once which Signal chats to include (`Enter` = all your outgoing messages) and confirms your Discord username/ID (`Enter` = auto-detected `[likely you]`), saving both choices in `work/config.json` for future runs.
   - It extracts only your own messages, scrubs URLs, emails, phone numbers, IBANs, API keys, hashes, file paths, and code blocks into `work/normalized/`, generates your interactive emoji statistics report at `output/emoji-report.html` (plus `work/emoji-summary.json`), and compares recurring unknown words against `work/decisions.tsv`.
4. **Review only NEW unknown words** (if any new words were found):
   - Open `guide.html` anytime for a visual walkthrough of every step, or open `review-cards.html` (rapid one-key card triage) or `review-table.html` (dense table editor), or edit `work/review-words.tsv` in a text editor.
   - Decide `KEEP`, `DROP`, or `REPLACE:<word>` (keys: `K`/`1` = KEEP, `D`/`2` = DROP, `Q` = quick REPLACE to hint, `R`/`M`/`3` = custom REPLACE, `Space` = accept & next), and press `Ctrl+S` to save `review-words.tsv` (either into `work/` or right next to `review-cards.html`).
5. **Finish the build**:
   ```bash
   dotnet personal.cs
   ```
   Your decisions are merged permanently into `work/decisions.tsv`, and all final outputs are ready in `output/`:
   - `output/personal-model.json`
   - `output/lm-en.personal.bin`
   - `output/lm-cs.personal.bin`
   - `output/emoji-report.html` (interactive offline emoji & `P(emoji | context)` explorer)

---

## Persistent Word Decisions (`work/decisions.tsv`)

- Every word you review (`KEEP`, `DROP`, or `REPLACE:<word>` / `MAP:<word>`) is saved in `work/decisions.tsv`.
- **Next time you add newer exports to `input/` and run `dotnet personal.cs`**, `work/decisions.tsv` loads automatically:
  - Previously decided words are applied immediately and **never asked again**.
  - Only genuinely **new** recurring unknown words appear in `review-cards.html` / `review-table.html`.
  - If there are `0` new unknown words, `dotnet personal.cs` skips the pause and builds fresh `output/` models in one pass.
- **Importing decisions from an earlier `review-words.tsv`**:
  If you already reviewed a `review-words.tsv` file in an earlier run, import all of those decisions once before running:
  ```bash
  dotnet personal.cs import-decisions /path/to/old-review-words.tsv
  ```
- **Inspecting or changing an old decision**:
  Open `work/decisions.tsv` directly in `review-table.html` (via **Open TSV**) or in any text editor, edit any row, save `work/decisions.tsv`, and run `dotnet personal.cs`.

---

## Loading `output/` Into `phonekeeb` and `qtype`

### Phone PWA & Web Playground (`phone/`)
1. Open `https://urza.github.io/phonekeeb/` (or `http://localhost:8080/`) -> **Settings** -> **Learned words** (`dictionary.html`), then tap the gear icon (`⚙`) at the top right.
2. Under **Your data**, tap **Import file** (or **Merge file** to combine with live device learning) and select `output/personal-model.json`.
3. Under **Personal neural LM**, tap **Import EN .bin** (`output/lm-en.personal.bin`) and **Import CS .bin** (`output/lm-cs.personal.bin`).

### Windows Desktop Assistant (`qtype/`)
Copy `personal-model.json`, `lm-en.personal.bin`, and `lm-cs.personal.bin` from `output/` into `qtype/dist/data/` (or `%LocalAppData%\qtype\`) and restart `qtype.exe`.

---

## Command Reference

```bash
dotnet personal.cs                         # Run full pipeline (input/ -> work/ -> output/)
dotnet personal.cs accept                  # Accept suggested defaults in pending review-words.tsv and build
dotnet personal.cs emojis [--open]         # Generate or refresh output/emoji-report.html only
dotnet personal.cs import-decisions <tsv>  # Merge an existing review-words.tsv into work/decisions.tsv
dotnet personal.cs status                  # Inspect detected inputs, remembered decisions, and outputs
dotnet personal.cs help                    # Show all CLI flags
```

Useful flags for `dotnet personal.cs`:
- `--discord-author <id|name>`: Specify your Discord user ID or username non-interactively (saved in `work/config.json`).
- `--signal-chats <all|1,3,5|-2>`: Select all outgoing Signal chats, specific chat numbers, or exclusions (saved in `work/config.json`).
- `--reconfigure`: Re-prompt for Discord author and Signal chat selection.
- `--accept-defaults`: Auto-accept suggested `KEEP`/`DROP` defaults without pausing for manual review.
- `--no-emojis`: Skip `output/emoji-report.html` generation during a full run.
- `--include-ai`: Include Claude and ChatGPT prompts in `output/emoji-report.html`.
- `--min-hits <n>`: Minimum trigger occurrences for the emoji context table (default: `3`).
- `--open`: Open `output/emoji-report.html` in your default browser after generating it.
- `--force`: Re-extract and re-clean `input/` even if input files have not changed.
- `-y`, `--yes`: Non-interactive mode (auto-selects all outgoing Signal chats and detected 1-on-1 DM Discord self-author).
- `--cs-share 0.40`, `--half-life-days 540`, `--target-tokens 35000`, `--steps 16`: Model weighting and `StripedLM` fine-tuning parameters.

### Updating Bundled Language Data After an `engine/data/` Upgrade

If `phonekeeb` updates its shipped `engine/data/*` vocabulary or base `lm-{en,cs}.bin` weights in a future release, refresh `data/` (either in place or into your external private copy) with:

```bash
dotnet tools/personal/personal-build.cs --bundle-data /path/to/your-private-personal-folder
```

## Privacy Boundary

All processing runs locally on your machine. Terminal stdout and `work/report.json` emit aggregate numeric counts and benchmark metrics only; personal words and message snippets are written strictly to local files inside `work/` and `output/`.
