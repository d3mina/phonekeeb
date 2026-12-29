# Signal Chat Exporter (.NET 11 File-Based App)

Single-file .NET 11 console app (Native AOT ready, zero external NuGet packages) for browsing chats in a Signal JSONL export (`metadata.json` version `1` + `main.jsonl`) and exporting **only your own outgoing text messages** into compact JSONL:

```jsonl
{"ts":1731000000,"src":"signal","text":"uz jdu domu, koupim kure"}
```

## Run directly

```powershell
dotnet run signal-export.cs -- "C:\path\to\signal-export-folder"
```

Or specify a custom output directory:

```powershell
dotnet run signal-export.cs -- "C:\path\to\main.jsonl" -o "C:\path\to\out"
```

## Compile to Windows Native AOT executable

On Windows (with the .NET 11 SDK + Visual Studio "Desktop development with C++" workload installed for the AOT linker):

```powershell
dotnet publish signal-export.cs -r win-x64
```

Then run the native binary:

```powershell
.\artifacts\signal-export\signal-export.exe "C:\path\to\signal-export-folder"
```

## Interactive commands

- `1` or `1,3,5`: export selected chat(s) (separate files or combined when selecting multiple)
- `/text`: filter the chat list by contact/group name or phone number
- `all`: reset filter and show all chats again
- `q`: quit
