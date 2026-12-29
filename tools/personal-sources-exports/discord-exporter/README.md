# Discord DM Exporter (.NET 11 File-Based App)

Single-file .NET 11 console app (Native AOT ready, zero external NuGet packages) that reads a **DiscordChatExporter v2.48.0** JSON export and extracts **only your own text messages** into compact JSONL:

```jsonl
{"ts":1731000000,"src":"discord","text":"uz jdu domu, koupim kure"}
```

## How it handles DiscordChatExporter v2.48.0 JSON

- **Self-author detection & picker**: DiscordChatExporter's JSON schema does not include an explicit `isMe` / self user ID flag. For 1-on-1 DMs (`channel.type == "DirectTextChat"`), Discord sets `channel.name` to the **other party's** display name, so when two human authors are present and one matches `channel.name`, the tool pre-selects the other author as `[likely you]` and lets you confirm with `Enter` (or pick any author from the table, with message counts and a sample message for each).
- **Only real text messages**: Keeps only `type == "Default"` and `type == "Reply"` messages with non-empty `content`. Automatically skips system notifications whose `content` DiscordChatExporter fills with synthetic text (`Call` → `"Started a call that lasted … minutes."`, `ChannelPinnedMessage` → `"Pinned a message."`, `RecipientAdd`/`RecipientRemove`, etc.), as well as attachment/sticker/embed/forward-only messages.
- **Timestamps & encoding**: Parses ISO-8601 `timestamp` offsets to Unix epoch seconds (`ts`), sorts chronologically ascending by default, and writes UTF-8 JSONL without escaping Czech diacritics or emojis.

## Run directly

```powershell
cd tools/personal-sources-exports/discord-exporter
dotnet run discord-export.cs -- "D:\path\to\Direct Messages - someone [123456].json"
```

Or specify your username/ID and output path non-interactively:

```powershell
dotnet run discord-export.cs -- "D:\path\to\export.json" --author myusername -o "D:\path\to\discord_messages.jsonl"
```

## Compile to Windows Native AOT executable

On Windows (with the .NET 11 SDK + Visual Studio "Desktop development with C++" workload installed for the AOT linker):

```powershell
cd tools/personal-sources-exports/discord-exporter
dotnet publish discord-export.cs -r win-x64
```

Then run the native binary:

```powershell
.\artifacts\discord-export\discord-export.exe "D:\path\to\export.json"
```

## Options

| Flag | Description |
| :--- | :--- |
| `-a`, `--author <name\|id>` | Select your Discord author by username, nickname, or user ID (skip interactive prompt) |
| `-o`, `--out <path>` | Output `.jsonl` file or directory (default: `./discord_<channel>.jsonl`) |
| `--src <label>` | Override the `"src"` field value (default: `discord`) |
| `--unsorted` | Keep original export order instead of sorting ascending by timestamp |
| `-h`, `--help` | Show usage help |
