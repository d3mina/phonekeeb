# Standalone Personal Model and Neural LM Builder (`tools/personal-build/`)

This tool builds personalized n-gram and neural language model files from the cleaned corpus produced by `tools/personal-typos/`. It runs as a single-file `.NET 11` app (`personal-build.cs`) with zero NuGet packages and zero external binaries.

## Outputs

One local run reads `cleaned-messages.jsonl` and `approved-words.json` and writes three files to `./personal-work/`:

1. `personal-model.json`: A cap-safe, recency-weighted, English-and-Czech-balanced `PersonalModel` v2 JSON file ready for one-click import on `dictionary.html`.
2. `lm-en.personal.bin` and `lm-cs.personal.bin`: L2-regularized `StripedLM` `MLM1` weight binaries fine-tuned on your personal register with zero extra runtime bytes.
3. A numeric-only chronological held-out benchmark table on stdout (newest 10% English and newest 10% Czech evaluated separately).

## Standalone Copy-and-Run Workflow

1. Bundle the ten `engine/data/*` tables (`words-*.js`, `words-ext-*.js`, `bigrams-*.js`, `trigrams-*.js`, `lm-*.bin`) into a private folder outside the repository:
   ```bash
   dotnet tools/personal-build/personal-build.cs --bundle-data /path/to/private-personal-build
   ```
   To populate `./data/` inside `tools/personal-build/` before copying the folder manually, omit the target path:
   ```bash
   dotnet tools/personal-build/personal-build.cs --bundle-data
   ```
2. Copy `cleaned-messages.jsonl` and `approved-words.json` (from `personal-typos.cs apply`) into that folder or into its `./personal-work/` subfolder.
3. Run the builder with no path flags:
   ```bash
   dotnet personal-build.cs
   ```
4. Open `dictionary.html` in the browser or installed PWA, tap the gear button, import `personal-model.json` (`Import file`), and import `lm-en.personal.bin` and `lm-cs.personal.bin` (`Import EN .bin` and `Import CS .bin`).

## Command-Line Options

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

## Modeling and Evaluation Rules

1. **Per-language chronological 90/10 split**: Messages sort chronologically by `ts`. English (`en`), Czech (`cs`), and code-switched (`mixed`) messages split separately into oldest 90% train and newest 10% held-out test (with an inner chronological 80/10 validation split inside the 90% train slice). High English volume never masks Czech metrics. After printing the strict 90/10 held-out benchmark, the tool refits the exported files on 100% of the messages unless `--keep-holdout` is set.
2. **Segment-safe `PersonalModel` v2 seeding**: Unigram, bigram, and trigram counts accumulate strictly inside contiguous `segments: string[][]` arrays, never across removed code, URLs, or dropped typos. `SENT_START` (`\u0001`) attaches only to the first token of the first segment of a message. Counts weight each message by `message.weight` (`1.0` for chat, `0.5` for AI prompts) multiplied by `exp(-ageDays * ln(2) / halfLifeDays)` (`540` days default).
3. **Bilingual mass balancing and cap safety**: When English dominates message volume (such as 9:1 EN-to-CS), Czech segment weights boost automatically toward `--cs-share 0.40` so Czech unigrams and message starts are not diluted. All valid words in `approved-words.json` enter `pinned` with explicit casing preserved (`iPhone`, `OpenAI`, `OSN`) and a count floor of `3`, while recurring unpinned OOV words keep a count floor of `2`. Counts prune to `<= 18,000` unigrams and `<= 45,000` bigram and trigram pairs, rescale to `--target-tokens 35000` (leaving `15,000` tokens of live typing headroom below `DECAY_LIMIT = 50000`), and store the validation-selected blend `weight` directly in `personal-model.json`.
4. **L2-anchored `StripedLM` output-head fine-tuning**: Multi-threaded `.NET 11` (`Parallel.For` and `System.Numerics.Vector<float>`) pre-schedules up to `--max-neural-tokens` chronologically strided positions per split before running the frozen 6-layer `StripedLM` backbone sequentially for English then Czech, deduplicating true message-start `[<bos>]` tokens. It sweeps L2 regularization (`tau`) across `HeadBias[V]` and `LnF[128]` anchored to the base OpenSubtitles weights, skips neural updates whenever validation loss does not improve, calibrates `<unk>` (`ID = 0`) for custom and extension-tail words, and exports gzipped `MLM1` v1 binaries verified by FNV-1a `vocabChecksum`.

## Privacy Boundary

Stdout and stderr print aggregate numeric metrics only. Zero personal words, dictionary keys, or message snippets are printed to the terminal or written to `--report-json`.
