# Personal Sources Exporters and PII Cleaner (`tools/personal-sources-exports/`)

Self-contained `.NET 11` file-based apps (zero NuGet packages, Native AOT ready) that extract only your own self-authored messages from private chat archives into a unified `{"ts": ..., "src": ..., "text": ...}` JSONL format and scrub PII before Personalization Phase 1.5 (`tools/personal-typos/`).

## Pipeline Order

1. **Extract self-authored messages** (run offline outside the repository on your local exports):
   - `signal-exporter/signal-export.cs`: Interactive Signal backup (`metadata.json` + `main.jsonl`) outgoing-message exporter (`src: "signal"`).
   - `discord-exporter/discord-export.cs`: DiscordChatExporter v2.48.0 JSON self-author detector and exporter (`src: "discord"`).
   - `claude-exporter/claude-export.cs`: Claude takeout (`conversations.json`) `human` message exporter (`src: "claude"`).
   - `chatgpt-exporter/chatgpt-export.cs`: ChatGPT takeout (`conversations.json` / sharded `conversations-NNN.json`) active-branch `user` message exporter (`src: "gpt"`).
2. **Scrub PII, secrets, URLs, and code blocks in place**:
   - `jsonl-cleaner/jsonl-clean.cs`: Strips invisible Unicode, fenced code blocks, URLs, emails, JWTs/API keys/UUIDs/hashes, file paths, IBANs/bank accounts/IPv4s, and phone numbers while keeping emojis and natural prose.
3. **Filter typos, restore Czech diacritics, and review personal vocabulary**:
   - Feed the cleaned `.jsonl` files into `tools/personal-typos/` (`personal-typos.cs analyze`, `review-table.html` or `review-cards.html`, and `personal-typos.cs apply`).
