# Personal Emoji and Context Inspector (`tools/personal-emojis/`)

Self-contained single-file `.NET 11` app (zero NuGet packages, zero external runtime binaries) that inspects your Signal and Discord messages to show which emojis you use, where they sit inside messages, and which preceding words or two-word phrases trigger them.

## Quick Start

### Option A: Drop next to your exported `.jsonl` files

Copy `personal-emojis.cs` into the private folder where your `signal*.jsonl` and `discord*.jsonl` files live (from `tools/personal-sources-exports/`, **before** `personal-typos` strips emojis) and run:

```bash
dotnet personal-emojis.cs --open
```

With no path arguments, the tool discovers `*.jsonl` files in the current folder (or next to `personal-emojis.cs`), prints a terminal summary, writes `./emoji-report.html`, and opens it in your browser when `--open` is passed.

### Option B: Pass explicit files or folders from anywhere

```bash
dotnet tools/personal-emojis/personal-emojis.cs \
  D:\private\exports\signal.jsonl \
  D:\private\exports\discord.jsonl \
  --out D:\private\exports\emoji-report.html \
  --open
```

Supported input formats:
- Exported or PII-cleaned `.jsonl` files (`{"ts": ..., "src": "signal"|"discord", "text": "..."}`) from `signal-export.cs`, `discord-export.cs`, and `jsonl-clean.cs`.
- Raw Signal backup `main.jsonl` (or a Signal backup folder containing `metadata.json` and `main.jsonl`).
- Raw DiscordChatExporter `.json` files (auto-detects your author in 1-on-1 DMs, or accepts `--author <username|id>`).

> **Note:** Do not pass `cleaned-messages.jsonl` from `personal-typos`. That file is already word-only (`segments` array) with all emojis removed.

## What It Measures

1. **Placement breakdown (by collapsed emoji burst)**:
   - **Standalone**: emoji-only reaction messages (`👍`, `😂😂`).
   - **End of message (word + space)**: trailing emojis separated by a space (`díky moc 🙏`).
   - **End of message (glued)**: trailing emojis attached directly to a word without a space (`haha😂`, `díky🙏`), splitting the word and emoji cleanly so neither token is lost.
   - **After sentence punctuation (`.!?`)**: emojis following `.`, `!`, `?`, or `…` (`Díky! 🙏`, `Super! 🔥`).
   - **Mid-sentence**: emojis with words both before and after (`to je fakt 🔥 dneska`).
   - **Message opener**: emojis placed before the first word (`👀 koukni na to`).
2. **True trigger rates `P(emoji | context)`**:
   - Counts total occurrences of every word and two-word phrase across all loaded messages (including messages without emojis), folding diacritics and case with the same `matchKey` logic as `engine/prediction.js` (`diky` + `díky` -> `díky`).
   - Computes `Hits / ContextTotal` so high-precision triggers (`dobrou noc` -> `😴` at `35%`, `díky` -> `🙏` at `28%`) stand apart from coincidental neighbors of frequent words (`to`, `je`, `the`).
   - Collapses contiguous repeats (`😂😂😂`) into one burst so a single repeated reaction counts as one context trigger while still reporting repeat frequency and total glyph count.
3. **Extras**:
   - Multi-emoji combos (`😴❤️`, `🙏❤️`).
   - Discord custom server `:shortcodes:` (`:kekw:`, `<:pepehands:123>`) and classic ASCII emoticons (`:)`, `:D`, `;)`, `<3`) in separate tables so they do not pollute Unicode emoji counts.

## Interactive HTML Explorer (`emoji-report.html`)

Single self-contained offline HTML file (`file://` ready, zero external requests):
- **Source tabs**: Switch live between `All Sources`, `Signal`, and `Discord`.
- **By Emoji view**: Click any emoji row to inspect its placement breakdown, 1-word and 2-word triggers with `P(emoji | ctx)`, following words, companion emoji combos, and sample contexts.
- **Context -> Emoji Triggers view**: Filter by `1-Word`, `2-Word Phrases`, or `Msg Start`, adjust minimum hit floor (`>= 3`, `>= 5`, `>= 10`), and sort by predictive score, trigger probability `P(emoji | ctx)`, or raw hits.
- **Copy Summary Markdown (No Snippets)**: Copies an aggregate Markdown table of counts, placement shares, top emojis, and top trigger rates without raw chat sentences.

## CLI Options

```text
dotnet personal-emojis.cs [<file-or-folder> ...] [options]
dotnet personal-emojis.cs help

  --out <path.html>         Output interactive HTML report (default: ./emoji-report.html)
  --summary-json <path>     Also write aggregate snippet-free JSON summary
  --author <name|id>        Your Discord username/nickname/ID (only for raw Discord .json)
  --min-hits <n>            Minimum trigger occurrences for Context -> Emoji table (default: 3)
  --top <n>                 Rows to show in terminal tables (default: 25)
  --snippets                Also print sample message snippets to terminal stdout
  --include-ai              Include claude/chatgpt messages (skipped by default)
  --recursive               Scan subdirectories when a folder is given
  --open                    Open emoji-report.html in your default browser when done
  help                      Show this help (note: --help invokes dotnet's own help)
```
