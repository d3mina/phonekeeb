# Phone Keyboard & Web Playground (`phone/`)

Zero-build vanilla ES module PWA containing the 8pen gesture wheel keyboard (`index.html`), study cards (`cards.html`), recall drills (`game.html`), personal dictionary & `.bin` manager (`dictionary.html`), latency benchmark (`bench.html`), and physical-keyboard playground (`qwerty.html`), all powered by [`../engine/`](../engine/).

## Run Locally

```bash
python3 phone/serve.py 8080
```

Opens `http://localhost:8080` with `phone/` mounted at `/` and `../engine/` mounted at `/engine/`, matching the exact URL layout deployed to GitHub Pages (`https://urza.github.io/phonekeeb/`) by [`.github/workflows/pages.yml`](../.github/workflows/pages.yml).
