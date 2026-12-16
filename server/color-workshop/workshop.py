#!/usr/bin/env python3
"""Self-hosted color preset workshop; Python >= 3.10, standard library only."""
import argparse
import json
import os
from pathlib import Path
import signal
import sqlite3
import sys
import unicodedata

# Support official Windows embedded Python and -I without enabling site packages.
# Only the application's own trusted, absolute directory is added, never the CWD.
APP_ROOT = str(Path(__file__).resolve().parent)
if APP_ROOT not in sys.path:
    sys.path.insert(0, APP_ROOT)
from storage import ID, Store, StoreError
from validation import LIMITS
from workshop_http import BASE, Origin


def bounded(low, high):
    def parse(text):
        try:
            n = int(text, 10)
        except ValueError:
            raise argparse.ArgumentTypeError("expected an integer") from None
        if not low <= n <= high:
            raise argparse.ArgumentTypeError(f"expected {low}..{high}")
        return n
    return parse


def code(s):
    if not ID.fullmatch(s):
        raise argparse.ArgumentTypeError("share code must be 32 lowercase hex digits")
    return s


def emit(obj):
    # Console titles remain readable; escape Unicode formatting controls in operator output.
    # The public API and the stored name keep the original Unicode scalars.
    text = json.dumps(obj, ensure_ascii=False, separators=(",", ":"))
    print("".join(json.dumps(c)[1:-1] if unicodedata.category(c) == "Cf" else c for c in text), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data-dir", required=True, type=Path, help="private instance directory outside the web root")
    commands = parser.add_subparsers(dest="command", required=True)
    serve = commands.add_parser("serve", help="listen on IPv4 loopback only; use a TLS reverse proxy for remote access")
    serve.add_argument("--port", type=bounded(0, 65535), default=18742, help="default 18742; 0 picks an unused port for testing")
    serve.add_argument("--publish-immediately", action="store_true", help="personal instance: validate and publish submissions immediately")
    serve.add_argument("--max-entries", type=bounded(1, 100_000), default=4096)
    serve.add_argument("--max-bytes", type=bounded(1, 4 * 1024**3), default=256 * 1024**2)
    serve.add_argument("--workers", type=bounded(1, 32), default=8)
    serve.add_argument("--deadline", type=bounded(2, 60), default=30, help="hard connection lifetime in seconds")
    serve.add_argument("--requests-per-minute", type=bounded(1, 6000), default=240)
    serve.add_argument("--uploads-per-minute", type=bounded(1, 600), default=12)
    serve.add_argument("--owner-requests-per-minute", type=bounded(1, 6000), default=60, help="separate shared budget for receipt lookups and withdrawals")
    listing = commands.add_parser("list", help="list local moderation queue or published entries")
    listing.add_argument("--state", choices=("all", "published", "pending"), default="pending")
    listing.add_argument("--kind", choices=tuple(LIMITS))
    listing.add_argument("--offset", type=bounded(0, 1_000_000), default=0)
    listing.add_argument("--limit", type=bounded(1, 100), default=20)
    for action, help_text in (("review", "verify the original bytes, hash, structure and show metadata"),
                              ("publish", "verify before making an entry visible to everyone using this instance"),
                              ("unpublish", "withdraw public sharing; preserve the original in the pending queue"),
                              ("discard", "permanently discard an already-pending entry and free its quota"),
                              ("export", "save reviewed original bytes to a new local file")):
        cmd = commands.add_parser(action, help=help_text)
        cmd.add_argument("id", type=code)
        if action == "export":
            cmd.add_argument("destination", type=Path)
    commands.add_parser("verify", help="verify full SQLite integrity, metadata, hash and structure of every entry")
    commands.add_parser("backup", help="online verified snapshot to a new file (no overwrite)").add_argument("destination", type=Path)
    commands.add_parser("restore", help="restore a snapshot into a NEW data directory").add_argument("snapshot", type=Path)
    args = parser.parse_args()
    store = Store(args.data_dir)
    op = args.command
    if op == "serve":
        with Origin(store, args) as server:
            store.open_instance()
            def stop(_sig, _frame):
                raise KeyboardInterrupt
            signal.signal(signal.SIGTERM, stop)
            if hasattr(signal, "SIGBREAK"):
                signal.signal(signal.SIGBREAK, stop)
            emit({"baseUrl": f"http://127.0.0.1:{server.server_port}{BASE}", "pid": os.getpid(),
                  "newSubmissions": "published" if args.publish_immediately else "pending"})
            try:
                server.serve_forever(poll_interval=.25)
            except KeyboardInterrupt:
                pass
        return
    if op == "list":
        emit(store.listing(None if args.state == "all" else args.state, args.kind, args.offset, args.limit))
    elif op in ("review", "export"):
        entry, raw = store.fetch(args.id, published=False, content=True, structure=True)
        if op == "export":
            with args.destination.open("xb") as f:
                f.write(raw)
                f.flush()
                os.fsync(f.fileno())
        emit({"verified": True, "entry": entry})
    elif op in ("publish", "unpublish", "discard"):
        emit(store.moderate(op, args.id))
    elif op == "verify":
        emit(store.verify())
    elif op == "backup":
        emit(store.backup(args.destination))
    else:
        emit(store.restore(args.snapshot))


if __name__ == "__main__":
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="backslashreplace")
    if os.name == "posix":
        os.umask(0o077)
    try:
        main()
    except (OSError, sqlite3.Error, StoreError, ValueError) as error:
        print(f"workshop: {error}", file=sys.stderr)
        raise SystemExit(1)
