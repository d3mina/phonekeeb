# phonekeeb & qtype

Bilingual English + Czech typing, typo-repair, and neural next-word prediction project split into three cleanly separated parts: a shared prediction engine (`engine/`), an 8pen radial-wheel phone keyboard PWA (`phone/`), and a universal Windows desktop typing assistant (`qtype/`).

<img height="480" alt="phonekeeb wheel prototype" src="https://github.com/user-attachments/assets/98781fd3-2e32-4a27-91d5-5f90ef663a11" />

## Repository Layout

- **[`engine/`](engine/README.md)** - Standalone, zero-DOM English + Czech prediction, diacritic-restoration, personalization, and 6-layer `StripedLM` neural language-model engine, plus the shared [`engine/data/`](engine/data) tables (`75k` EN + `400k` CS words, wide bigrams, trigrams, and quantized `lm-{en,cs}.bin` weights).
- **[`phone/`](phone/README.md)** - Zero-build vanilla ES module PWA for the 8pen gesture wheel phone keyboard (`index.html`), study cards (`cards.html`), recall & word-flow drills (`game.html`), personal dictionary & `.bin` manager (`dictionary.html`), latency benchmark (`bench.html`), and browser QWERTY playground (`qwerty.html`). Deployed to `https://urza.github.io/phonekeeb/` at the root URL via [`.github/workflows/pages.yml`](.github/workflows/pages.yml) so installed phone PWAs continue working unchanged.
- **[`qtype/`](qtype/README.md)** - Native Windows `.NET 11` universal desktop typing assistant (`qtype.exe`) that tracks the text cursor across desktop apps via Windows UI Automation + Win32, catches typos, restores Czech diacritics, and offers live suggestions in four switchable overlay styles (*Caret Pill*, *Bottom Dock*, *Quiet Whisper*, and *Popup List*) with a built-in Settings & Playground window and per-app exclusions.
- **[`tools/`](tools/)** - Offline corpus builders, benchmarks, and the self-contained zero-cloud `.NET 11` personalization pipeline ([`tools/personal/`](tools/personal/README.md) with offline [`guide.html`](tools/personal/guide.html): drop Signal, Discord, Claude, and ChatGPT exports into `input/`, run `dotnet personal.cs`, review only new unknown words once with persistent `work/decisions.tsv`, and collect `personal-model.json`, `lm-{en,cs}.personal.bin`, and `emoji-report.html` from `output/`).
- **[`docs/`](docs/)** - Living feature spec ([`docs/features.md`](docs/features.md)), design handoff ([`docs/gesture-keyboard-handoff.md`](docs/gesture-keyboard-handoff.md)), prediction roadmap ([`docs/prediction-roadmap.md`](docs/prediction-roadmap.md)), and benchmark reports.
- **[`tests/`](tests/)** - Node unit tests and Playwright end-to-end browser tests.

## Quick Start

### 1. Phone PWA & Web Playground (`phone/`)

```bash
python3 phone/serve.py 8080
```

Open `http://localhost:8080` (or `http://localhost:8080/qwerty.html` for physical-keyboard testing). `phone/serve.py` mounts `phone/` at `/` and `engine/` at `/engine/`, matching the GitHub Pages layout.

### 2. Windows Desktop Assistant (`qtype/`)

```bash
bash qtype/build.sh
```

Produces `qtype/dist/qtype.exe` (`~340 KB`, requires `.NET 11` Windows Desktop Runtime `x64`) alongside `qtype/dist/data/` (`~16 MB` compressed stock tables from `engine/data/`). Optional personal `personal-model.json` and `lm-{en,cs}.personal.bin` files can be dropped directly into `qtype/dist/data/`.

### 3. GitHub Pages Setup Note

[`.github/workflows/pages.yml`](.github/workflows/pages.yml) stages `phone/` and `engine/` at the site root so `https://urza.github.io/phonekeeb/` keeps every existing URL (`index.html`, `sw.js`, `engine/*`). Make sure **Settings -> Pages -> Build and deployment -> Source** on GitHub is set to **GitHub Actions**.
