# ChatGPT Conversation Exporter (.NET 11 File-Based App)

Single-file .NET 11 console app (Native AOT ready, zero external NuGet packages) that reads a ChatGPT data takeout (`conversations.json` or sharded `conversations-000.json` to `conversations-NNN.json`) and extracts **only your own (`user`) messages** into compact JSONL:

```jsonl
{"ts":1731004200,"src":"gpt","text":"can we split engine out of main.js?"}
```

## How it handles ChatGPT exports

- **Sharded exports (`conversations-000.json` to `conversations-008.json`)**: Pass the takeout folder (or individual files / glob pattern) and all `conversations.json` and `conversations-*.json` files are discovered in numeric order, parsed one file at a time, and deduplicated by message ID. Non-conversation files in the takeout folder (`user.json`, `message_feedback.json`, etc.) are automatically ignored.
- **Active branch traversal**: Walks each conversation's `mapping` tree backward from `current_node` to the root so abandoned edited drafts aren't interleaved (pass `--all-branches` to include edited/abandoned branches as well).
- **Only your real messages**: Keeps only `author.role == "user"` text from `text`, `multimodal_text`, and voice `audio_transcription` parts. Automatically skips assistant/system/tool replies, hidden system injections (`is_visually_hidden_from_conversation`, `is_user_system_message`, `user_editable_context` custom instructions), and image/file-only turns.
- **Timestamps & encoding**: Parses floating-point Unix `create_time` (falling back to `update_time` / conversation timestamp), preserves sub-second order when sorting chronologically ascending, and writes UTF-8 JSONL without escaping Czech diacritics or emojis.

## Run directly

Point it at your extracted ChatGPT takeout folder:

```powershell
cd tools/personal-sources-exports/chatgpt-exporter
dotnet run chatgpt-export.cs -- "D:\path\to\chatgpt-takeout"
```

Or specify individual files and an explicit output path:

```powershell
dotnet run chatgpt-export.cs -- "D:\path\to\conversations-000.json" "D:\path\to\conversations-001.json" -o "D:\path\to\chatgpt_messages.jsonl"
```

## Compile to Windows Native AOT executable

On Windows (with the .NET 11 SDK + Visual Studio "Desktop development with C++" workload installed for the AOT linker):

```powershell
cd tools/personal-sources-exports/chatgpt-exporter
dotnet publish chatgpt-export.cs -r win-x64
```

Then run the native binary:

```powershell
.\artifacts\chatgpt-export\chatgpt-export.exe "D:\path\to\chatgpt-takeout"
```

## Options

| Flag | Description |
| :--- | :--- |
| `-o`, `--out <path>` | Output `.jsonl` file or directory (default: `./chatgpt_messages.jsonl`) |
| `--src <label>` | Override the `"src"` field value (default: `gpt`) |
| `--all-branches` | Include user messages from edited/abandoned branches instead of active `current_node` branch only |
| `--skip-voice` | Exclude voice-mode `audio_transcription` messages |
| `--unsorted` | Keep original export order instead of sorting ascending by timestamp |
| `-h`, `--help` | Show usage help |
