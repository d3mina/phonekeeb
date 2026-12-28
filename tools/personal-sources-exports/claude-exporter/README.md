# Claude Conversation Exporter (.NET 11 File-Based App)

Single-file .NET 11 console app (Native AOT ready, zero external NuGet packages) that reads a Claude `conversations.json` export and extracts **only your own (`human`) text messages** into compact JSONL:

```jsonl
{"ts":1731004200,"src":"claude","text":"can we split engine out of main.js?"}
```

It skips assistant replies, `injected_prompt_block` system injections, image/document/tool-only turns, and empty messages.

## Run directly

```powershell
cd tools/personal-sources-exports/claude-exporter
dotnet run claude-export.cs
```

Or pass an explicit input file/folder and output path:

```powershell
dotnet run claude-export.cs -- "D:\path\to\conversations.json" -o "D:\path\to\claude_messages.jsonl"
```

## Compile to Windows Native AOT executable

On Windows (with the .NET 11 SDK + Visual Studio "Desktop development with C++" workload installed for the AOT linker):

```powershell
cd tools/personal-sources-exports/claude-exporter
dotnet publish claude-export.cs -r win-x64
```

Then run the native binary:

```powershell
.\artifacts\claude-export\claude-export.exe "D:\path\to\conversations.json"
```

## Options

| Flag | Description |
| :--- | :--- |
| `-o`, `--out <path>` | Output `.jsonl` file or directory (default: `./claude_messages.jsonl`) |
| `--src <label>` | Override the `"src"` field value (default: `claude`) |
| `--unsorted` | Keep original export order instead of sorting ascending by timestamp |
| `-h`, `--help` | Show usage help |
