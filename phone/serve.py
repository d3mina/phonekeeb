#!/usr/bin/env python3
"""Local dev server for the phone PWA matching the GitHub Pages root layout.

Serves `phone/` at `/`, `engine/` at `/engine/`, and `docs/` at `/docs/` (plus
research `.html` twins at `/`) so all root-relative URLs, import maps, and the
`sw.js` service worker behave identically to https://urza.github.io/phonekeeb/.

Usage:
    python3 phone/serve.py [port]
"""

from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import sys
import urllib.parse

PHONE_DIR = Path(__file__).resolve().parent
REPO_DIR = PHONE_DIR.parent
ENGINE_DIR = REPO_DIR / "engine"
DOCS_DIR = REPO_DIR / "docs"


class PhoneSiteHandler(SimpleHTTPRequestHandler):
    def translate_path(self, path: str) -> str:
        clean = urllib.parse.urlsplit(path).path
        clean = urllib.parse.unquote(clean)
        parts = [p for p in clean.split("/") if p and p not in (".", "..")]

        if parts and parts[0] == "engine":
            return str(ENGINE_DIR.joinpath(*parts[1:]))
        if parts and parts[0] == "docs":
            return str(DOCS_DIR.joinpath(*parts[1:]))

        candidate = PHONE_DIR.joinpath(*parts)
        if candidate.exists() or len(parts) != 1:
            return str(candidate)

        # Fallback for root-level research HTML twins (e.g. /czech-lm-research.html).
        doc_fallback = DOCS_DIR / parts[0]
        if doc_fallback.exists():
            return str(doc_fallback)
        return str(candidate)


def main() -> None:
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 8080
    server = ThreadingHTTPServer(("0.0.0.0", port), PhoneSiteHandler)
    print(f"Serving phone/ + engine/ on http://localhost:{port} (Ctrl+C to stop)")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
