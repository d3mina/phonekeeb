# JSONL Message Cleaner (.NET 11 File-Based App)

Single-file .NET 11 console app (Native AOT ready, zero external NuGet packages) that strips URLs, PII, secrets, code blocks, file paths, and invisible Unicode from the `"text"` field of exported `.jsonl` files **in place**, while preserving emojis (including multi-codepoint ZWJ & variation-selector emojis) and plain filenames like `main.js`.

## What gets cleaned

1. **Invisible Unicode**: zero-width spaces (`U+200B`), ZWNJ (`U+200C`), BOM (`U+FEFF`), soft hyphens (`U+00AD`), word joiners, BiDi marks, and stray ZWJ outside emoji sequences (emoji ZWJ/VS16 sequences like `👨‍👩‍👧‍👦` and `❤️` are preserved).
2. **Code blocks**: fenced ```` ```...``` ```` blocks; optional inline `` `code` `` with `--strip-inline-code` / `-c`.
3. **URLs & links**: Markdown `[label](url)` (keeps `label`), `https://`, `http://`, `ftp://`, `mailto:`, `www.`, and common-TLD bare domains (skips code extensions like `.js`, `.cs`, `.py`, `.sh`, `.md`, `.json`).
4. **Emails**: `name@domain.tld`.
5. **Secrets & high-entropy strings**: JWTs, API keys (`sk-`, `ghp_`, `github_pat_`, `AIza`, `AKIA`, `xox*`, `glpat-`, `hf_`, `npm_`, `pypi-`, `SG.`, etc.), UUIDs, 16+ char hex hashes, and 24+ char mixed-class high-entropy tokens.
6. **File paths**: Windows drive paths (`C:\...`), UNC paths (`\\server\share\...`), and multi-segment Unix paths (`/a/b`, `~/a/b`, `./a/b`, `src/engine/main.js`) while keeping plain filenames (`main.js`) and numeric dates (`12/05/2026`).
7. **Banking & network PII**: IBANs, Czech account numbers (`123456-1234567890/0100`, `1234567890/0100`), and IPv4 addresses (with optional `:port`).
8. **Phone numbers**: international (`+420 ...`, `00420 ...`) and 9-digit grouped (`777 123 456`, `777-123-456`).

## Build (Windows Native AOT)

```powershell
cd tools/personal-sources-exports/jsonl-cleaner
dotnet publish jsonl-clean.cs -r win-x64
```

## Usage

Preview changes first with `--dry-run` (no files touched):

```powershell
.\artifacts\jsonl-clean\jsonl-clean.exe "D:\path\to\exports" --dry-run
```

Clean a single file or all `*.jsonl` files in a folder **in place**:

```powershell
.\artifacts\jsonl-clean\jsonl-clean.exe "D:\path\to\exports"
.\artifacts\jsonl-clean\jsonl-clean.exe "D:\path\to\exports\signal_jan_chat1.jsonl"
```

### Flags

| Flag | Description |
| :--- | :--- |
| `-c`, `--strip-inline-code` | Also remove inline `` `code` `` spans (kept by default) |
| `--keep-empty` | Keep rows whose text becomes empty after cleaning (dropped by default) |
| `-r`, `--recursive` | Also process `*.jsonl` files in subdirectories |
| `-n`, `--dry-run` | Print stats and sample before/after diffs without modifying files |
