#!/usr/bin/env python3
"""Local preview of the app UI, for machines where the Windows build cannot run.

The desktop app serves its UI from the in-process LoopbackHost (see
src/InStSanity/Services/WebHost/LoopbackHost.cs). This script reproduces that
contract with Python's standard library so the web layer can be looked at in any
browser:

    /                 the ported web layer  (Resources/Raw/wwwroot/index.html)
    /mockup.html      the earlier static mock-up of the native shell (preview/index.html)
    /concepts/        the black-hole loading-screen concept gallery
                      (preview/blackhole-loading-screens/index.html)
    /concepts/wild-concepts.html
                      the earlier canvas-only off-shoots from the same gallery
    /__health         the same diagnostic shape LoopbackHost returns
    /api/*            501 {"ok":false,...} exactly as LoopbackHost answers an
                      unimplemented route, so the UI takes its normal fallback paths

With `--stickers` it answers the sticker identity gallery on the same port as well:

    /                 the sticker identity gallery (preview/sticker-theme-identity/)
    /sticker-preview.html, /download[/<name>], ?download=1
                      the gallery as one self-contained file, saved as an attachment
    /contact-sheet.png, /stickers.js, /current.js
                      the gallery's own files
    /app/             the ported web layer, under a prefix
    /app/mockup.html, /app/concepts/[/wild-concepts.html], /app/__health, /app/api/*
                      the app routes above, under the same prefix
    /stickers/        the gallery again, under a prefix (any mode)

Both previews can be open on one port: with `--stickers` the gallery is at the root
and the app UI is under /app/; without the flag the app UI is at the root, exactly
as before, and the gallery is under /stickers/. Neither is the shipping desktop app:
that is the Windows build, and `server.py` is a separate legacy Python backend whose
routes this does not serve. The gallery is only proposed art on a branch of its own
— nothing in the app loads it.

It is a preview tool, not a port of the backend: no media is proxied, no post is
resolved, nothing is written to disk. Range requests are supported because the web
layer plays video/audio.

Usage:
    python tools/preview-server.py [--port 8080] [--host 0.0.0.0] [--stickers]
"""

from __future__ import annotations

import argparse
import json
import mimetypes
import os
import re
import sys
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, unquote, urlparse

REPO = Path(__file__).resolve().parent.parent
WEB_ROOT = REPO / "src" / "InStSanity" / "Resources" / "Raw" / "wwwroot"
MOCKUP = REPO / "preview" / "index.html"
CONCEPTS = REPO / "preview" / "blackhole-loading-screens" / "index.html"
CONCEPTS_WILD = REPO / "preview" / "blackhole-loading-screens" / "wild-concepts.html"
STICKERS = REPO / "preview" / "sticker-theme-identity"
STICKER_PAGE = STICKERS / "index.html"
STICKER_BUNDLE = STICKERS / "sticker-preview.html"

# Spelled out rather than left to the platform mime database: Chromium is strict about
# scripts and stylesheets, and mimetypes differs between Windows and Linux installs.
MIME_TYPES = {
    ".html": "text/html; charset=utf-8",
    ".js": "text/javascript; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".json": "application/json; charset=utf-8",
    ".txt": "text/plain; charset=utf-8",
    ".svg": "image/svg+xml",
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".gif": "image/gif",
    ".webp": "image/webp",
    ".mp4": "video/mp4",
    ".webm": "video/webm",
    ".mp3": "audio/mpeg",
    ".woff2": "font/woff2",
}

RANGE_PATTERN = re.compile(r"^bytes=(\d*)-(\d*)$")


def inside(root: Path, relative: str) -> Path | None:
    """`root/relative` when it stays inside `root`, else None."""
    try:
        candidate = (root / unquote(relative).lstrip("/")).resolve()
        candidate.relative_to(root.resolve())
    except (ValueError, OSError):
        return None
    return candidate


def content_type(path: Path) -> str:
    explicit = MIME_TYPES.get(path.suffix.lower())
    if explicit:
        return explicit
    guessed, _ = mimetypes.guess_type(path.name)
    return guessed or "application/octet-stream"


class PreviewHandler(BaseHTTPRequestHandler):
    server_version = "InStSanityPreview/1.0"
    protocol_version = "HTTP/1.1"

    # Set by main() from --stickers. False keeps the app UI at the root.
    stickers_at_root = False

    # ── routing ────────────────────────────────────────────────────────────────
    def do_HEAD(self) -> None:  # noqa: N802 - http.server naming
        self.handle_request(send_body=False)

    def do_GET(self) -> None:  # noqa: N802
        self.handle_request(send_body=True)

    def handle_request(self, send_body: bool) -> None:
        parsed = urlparse(self.path)
        route = parsed.path

        # /app/... always reaches the app UI, so both previews share one port
        # whichever of them owns the root.
        if route == "/app":
            self.send_redirect("/app/")
            return
        if route == "/app/":
            self.serve_app("/", send_body)
            return
        if route.startswith("/app/"):
            self.serve_app(route[len("/app"):], send_body)
            return

        if route == "/stickers":
            self.send_redirect("/stickers/")
            return
        if route == "/stickers/":
            self.serve_stickers("/", False, send_body, prefix="/stickers")
            return
        if route.startswith("/stickers/"):
            self.serve_stickers(route[len("/stickers"):], "download" in parse_qs(parsed.query), send_body, prefix="/stickers")
            return

        if self.stickers_at_root:
            self.serve_stickers(route, "download" in parse_qs(parsed.query), send_body, prefix="")
        else:
            self.serve_app(route, send_body)

    # ── the app UI ────────────────────────────────────────────────────────────
    def serve_app(self, route: str, send_body: bool) -> None:
        if route == "/__health":
            self.send_json(
                {
                    "ok": True,
                    "mode": "preview",
                    "webRoot": str(WEB_ROOT),
                    "webRootExists": (WEB_ROOT / "index.html").is_file(),
                    "mockup": MOCKUP.is_file(),
                    "concepts": CONCEPTS.is_file(),
                    "conceptsWild": CONCEPTS_WILD.is_file(),
                    "stickers": STICKER_PAGE.is_file(),
                    "stickersAtRoot": self.stickers_at_root,
                    "endpoints": ["/api/image", "/api/download-photo"],
                },
                send_body=send_body,
            )
            return

        if route.startswith("/api/"):
            # Mirrors LoopbackHost: unimplemented routes answer 501 in this shape.
            self.send_json(
                {"ok": False, "error": "not_implemented", "route": route},
                status=HTTPStatus.NOT_IMPLEMENTED,
                send_body=send_body,
            )
            return

        if route in ("/", "/index.html"):
            self.send_file(WEB_ROOT / "index.html", send_body=send_body)
            return

        if route in ("/mockup.html", "/mockup"):
            self.send_file(MOCKUP, send_body=send_body)
            return

        # The gallery uses relative links to its own pages, so /concepts must keep
        # its trailing slash or the wild-concepts link would resolve to the repo root.
        if route == "/concepts":
            self.send_redirect("/concepts/")
            return

        if route in ("/concepts/", "/concepts/index.html"):
            self.send_file(CONCEPTS, send_body=send_body)
            return

        if route in ("/concepts/wild-concepts.html", "/concepts/wild-concepts"):
            self.send_file(CONCEPTS_WILD, send_body=send_body)
            return

        # Anything else is looked up next to the web app, with traversal protection.
        candidate = inside(WEB_ROOT, route)
        if candidate is None:
            self.send_error(HTTPStatus.FORBIDDEN, "Forbidden")
            return

        self.send_file(candidate, send_body=send_body)

    # ── the sticker identity gallery ──────────────────────────────────────────
    def serve_stickers(self, route: str, wants_download: bool, send_body: bool, prefix: str) -> None:
        # /download, /download/<anything> and ?download=1 all save the single-file
        # build as an attachment — the same three ways serve.py offers.
        if route.rstrip("/").endswith("/download") or route.startswith("/download/") or wants_download:
            self.send_attachment(STICKER_BUNDLE, "In-st-Sanity-sticker-preview.html", send_body)
            return

        if route in ("/", "/index.html"):
            if not prefix:
                self.send_file(STICKER_PAGE, send_body=send_body)
                return
            # The page asks for its scripts and its download link relative to itself,
            # so served under /stickers/ it needs a base or they would resolve at the root.
            page = STICKER_PAGE.read_bytes().replace(
                b"<head>",
                b'<head>\n<base href="/stickers/">',
                1,
            )
            self.send_page(page, send_body)
            return

        if route in ("/__health", "/health"):
            self.send_json(
                {
                    "ok": True,
                    "mode": "preview",
                    "root": "sticker-identity-gallery",
                    "stickers": STICKER_PAGE.is_file(),
                    "bundle": STICKER_BUNDLE.is_file(),
                    "app": (WEB_ROOT / "index.html").is_file(),
                    "endpoints": ["/", "/sticker-preview.html", "/download", "/app/"],
                },
                send_body=send_body,
            )
            return

        candidate = inside(STICKERS, route)
        if candidate is None:
            self.send_error(HTTPStatus.FORBIDDEN, "Forbidden")
            return

        self.send_file(candidate, send_body=send_body)

    # ── small helpers ─────────────────────────────────────────────────────────
    def send_redirect(self, location: str) -> None:
        self.send_response(HTTPStatus.MOVED_PERMANENTLY)
        self.send_header("Location", location)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def send_page(self, page: bytes, send_body: bool) -> None:
        self.send_response(HTTPStatus.OK)
        self.send_header("Content-Type", content_type(STICKER_PAGE))
        self.send_header("Content-Length", str(len(page)))
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()
        if send_body:
            self.wfile.write(page)

    def send_attachment(self, path: Path, filename: str, send_body: bool) -> None:
        if not path.is_file():
            self.send_json(
                {"ok": False, "error": "not_found", "path": str(path)},
                status=HTTPStatus.NOT_FOUND,
                send_body=send_body,
            )
            return

        payload = path.read_bytes()
        self.send_response(HTTPStatus.OK)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Disposition", f'attachment; filename="{filename}"')
        self.send_header("Content-Length", str(len(payload)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        if send_body:
            self.wfile.write(payload)

    # ── responses ──────────────────────────────────────────────────────────────
    def send_json(self, payload: dict, status: HTTPStatus = HTTPStatus.OK, send_body: bool = True) -> None:
        body = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        if send_body:
            self.wfile.write(body)

    def send_file(self, path: Path, send_body: bool = True) -> None:
        if not path.is_file():
            self.send_json(
                {"ok": False, "error": "not_found", "path": str(path)},
                status=HTTPStatus.NOT_FOUND,
                send_body=send_body,
            )
            return

        try:
            payload = path.read_bytes()
        except OSError as error:
            self.send_json(
                {"ok": False, "error": f"read_failed: {error}"},
                status=HTTPStatus.INTERNAL_SERVER_ERROR,
                send_body=send_body,
            )
            return

        status, body, headers = HTTPStatus.OK, payload, {}
        requested_range = self.headers.get("Range", "")
        parsed = RANGE_PATTERN.match(requested_range.strip())

        if parsed and payload:
            start_text, end_text = parsed.groups()
            total = len(payload)

            if start_text:
                start = int(start_text)
                end = int(end_text) if end_text else total - 1
            else:
                # Suffix range: the last N bytes.
                suffix = int(end_text or 0)
                start = max(0, total - suffix)
                end = total - 1

            if 0 <= start <= end < total:
                status = HTTPStatus.PARTIAL_CONTENT
                body = payload[start : end + 1]
                headers["Content-Range"] = f"bytes {start}-{end}/{total}"

        self.send_response(status)
        self.send_header("Content-Type", content_type(path))
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Accept-Ranges", "bytes")
        self.send_header(
            "Cache-Control",
            "no-cache" if path.name == "index.html" else "public, max-age=3600",
        )
        for name, value in headers.items():
            self.send_header(name, value)
        self.end_headers()

        if send_body:
            self.wfile.write(body)

    def log_message(self, fmt: str, *args) -> None:
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--port", type=int, default=None)
    parser.add_argument("--host", default="0.0.0.0", help="0.0.0.0 so the preview proxy can reach it")
    parser.add_argument(
        "--stickers",
        action="store_true",
        help="serve the sticker identity gallery at / and the app UI under /app/ (default port 4173)",
    )
    options = parser.parse_args()

    if options.port is None:
        options.port = 4173 if options.stickers else 8080

    if options.stickers:
        if not STICKER_PAGE.is_file():
            print(f"! sticker gallery not found at {STICKER_PAGE}", file=sys.stderr)
            return 1
    elif not (WEB_ROOT / "index.html").is_file():
        print(f"! web layer not found at {WEB_ROOT / 'index.html'}", file=sys.stderr)
        return 1

    PreviewHandler.stickers_at_root = options.stickers
    server = ThreadingHTTPServer((options.host, options.port), PreviewHandler)
    server.daemon_threads = True

    web_layer = f"web layer : {WEB_ROOT / 'index.html'}"
    web_layer += f" ({(WEB_ROOT / 'index.html').stat().st_size:,} bytes)" if (WEB_ROOT / "index.html").is_file() else " (MISSING)"
    print(web_layer)
    print(f"mock-up   : {MOCKUP} ({'present' if MOCKUP.is_file() else 'MISSING'})")
    if options.stickers:
        print(f"gallery   : {STICKER_PAGE} ({STICKER_BUNDLE.stat().st_size:,} byte single file)")
        print(f"listening : http://{options.host}:{options.port}/  (sticker gallery here, app UI at /app/)")
    else:
        print(f"listening : http://{options.host}:{options.port}/  (app UI here, mock-up at /mockup.html, sticker gallery at /stickers/)")
    print(f"pid       : {os.getpid()}")

    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nstopping")
    finally:
        server.server_close()

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
