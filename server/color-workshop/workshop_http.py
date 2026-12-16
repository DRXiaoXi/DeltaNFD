"""Small private HTTP origin behind a TLS reverse proxy; never binds a public interface."""
import json
import re
import socket
import sqlite3
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qsl

from storage import ID, CommitmentUsed, Missing, QuotaFull, StoreError
from validation import InvalidContent, LIMITS, decode_title, validate

BASE = "/api/color-workshop/v1/"
COLLECTION = BASE + "presets"
CAPABILITIES = BASE + "capabilities"
RECEIPT = COLLECTION + "/owner-receipt"
WITHDRAW = re.compile(re.escape(COLLECTION) + r"/([a-f0-9]{32})/withdraw\Z")
HASH_HEADER = "X-Workshop-Withdraw-Hash"
KEY_HEADER = "X-Workshop-Withdraw-Key"
HEX32 = re.compile(r"[a-f0-9]{64}\Z")


class Issue(Exception):
    def __init__(self, status, message):
        self.status, self.message = status, message
        super().__init__(message)


class HeaderLimit(Exception):
    pass


class LimitedInput:
    """The standard parser limits individual lines; also cap cumulative pre-body input."""
    def __init__(self, stream):
        self.stream, self.remaining = stream, 16 * 1024

    def readline(self, size=-1):
        bound = min(self.remaining, 4096, size if size >= 0 else 4096)
        line = self.stream.readline(bound + 1)
        if len(line) > bound:
            raise HeaderLimit()
        self.remaining -= len(line)
        return line

    def read(self, n):
        return self.stream.read(n)

    def close(self):
        self.stream.close()


class Bucket:
    def __init__(self, rate):
        self.rate = self.capacity = rate
        self.tokens, self.last = float(rate), time.monotonic()
        self.lock = threading.Lock()

    def take(self):
        with self.lock:
            now = time.monotonic()
            self.tokens = min(self.capacity, self.tokens + (now - self.last) * self.rate / 60.0)
            self.last = now
            if self.tokens < 1.0:
                return False
            self.tokens -= 1.0
            return True


def _json(obj):
    return json.dumps(obj, ensure_ascii=False, allow_nan=False, separators=(",", ":")).encode("utf-8")


class Origin(ThreadingHTTPServer):
    # Avoid SO_REUSEADDR on Windows (it can allow a second listener on the same port).
    allow_reuse_address = False
    request_queue_size = 16
    daemon_threads = False  # Close waits for started requests, capped by the absolute deadline.

    def __init__(self, store, options):
        self.store, self.options = store, options
        self.slots = threading.BoundedSemaphore(options.workers)
        self.requests = Bucket(options.requests_per_minute)
        self.uploads = Bucket(options.uploads_per_minute)
        self.owner_requests = Bucket(options.owner_requests_per_minute)
        super().__init__(("127.0.0.1", options.port), Handler)

    def server_bind(self):
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        # Base HTTPServer resolves its own name. This fixed origin needs no reverse DNS.
        socket.socket.bind(self.socket, self.server_address)
        self.server_address = self.socket.getsockname()
        self.server_name, self.server_port = self.server_address[:2]

    def _busy(self, connection, status, text):
        data = _json({"error": text})
        try:
            connection.settimeout(0.15)
            header = (f"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: application/json; charset=utf-8\r\n"
                      f"Content-Length: {len(data)}\r\nCache-Control: no-store\r\nRetry-After: 5\r\n\r\n")
            connection.sendall(header.encode("ascii") + data)
        except OSError:
            pass
        finally:
            self.shutdown_request(connection)

    def process_request(self, request, client_address):
        if not self.requests.take():
            self._busy(request, "429 Too Many Requests", "request rate exceeded")
        elif not self.slots.acquire(blocking=False):
            self._busy(request, "503 Service Unavailable", "instance busy")
        else:
            try:
                super().process_request(request, client_address)
            except BaseException:
                self.slots.release()
                raise

    def process_request_thread(self, request, client_address):
        def expire():
            try:
                request.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
        deadline = threading.Timer(self.options.deadline, expire)
        deadline.daemon = True
        try:
            request.settimeout(min(10, self.options.deadline))
            deadline.start()
            super().process_request_thread(request, client_address)
        finally:
            deadline.cancel()
            self.slots.release()

    def handle_error(self, request, client_address):
        # No request text, title, body, IP, machine name, cookies or headers in origin logs.
        print("workshop: request could not be completed", file=sys.stderr, flush=True)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def version_string(self):
        return "ColorWorkshop/1"

    def log_message(self, format, *args):
        pass

    def setup(self):
        super().setup()
        self.rfile = LimitedInput(self.rfile)

    def parse_request(self):
        ok = super().parse_request()
        self.close_connection = True  # One request per connection, including ignored/error bodies.
        return ok

    def handle(self):
        try:
            super().handle()
        except HeaderLimit:
            self.request_version, self.command, self.requestline = "HTTP/1.1", None, ""
            self.close_connection = True
            self.send_error(431)
        except (ConnectionError, TimeoutError):
            pass

    def handle_expect_100(self):
        return True  # Send 100 only after route, framing, title, declared length and rate checks.

    def reply(self, status, data, media="application/json; charset=utf-8", *, filename=None, commitment=None):
        self.close_connection = True
        self.send_response(status)
        self.send_header("Connection", "close")
        self.send_header("Content-Type", media)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Content-Security-Policy", "default-src 'none'")
        if status in (429, 503):
            self.send_header("Retry-After", "5")
        if commitment is not None:
            self.send_header(HASH_HEADER, commitment)  # Validated digest, only in the private 2xx receipt.
        if filename:
            self.send_header("Content-Disposition", f'attachment; filename="{filename}"')
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(data)

    def send_error(self, code, message=None, explain=None):
        # The base class's messages may contain arbitrary input. Never return it (or error HTML).
        self.reply(code, _json({"error": {404: "not found", 405: "method not allowed", 431: "headers too large",
                                         501: "unsupported method"}.get(code, "invalid request")}))

    def header_one(self, name, *, required=False):
        values = self.headers.get_all(name, [])
        if len(values) > 1 or (required and len(values) != 1):
            raise Issue(400, "missing or repeated header")
        return values[0] if values else None

    def route(self):
        url = self.requestline.split()[1]  # Before the base parser's // normalization.
        if self.request_version not in ("HTTP/1.0", "HTTP/1.1") or len(url) > 1024 or not url.startswith("/") or url.startswith("//"):
            raise Issue(400, "invalid request target")
        if any(not (32 < ord(c) < 127) or c in "#%\\" for c in url):
            raise Issue(400, "invalid request target")
        if len(self.headers) > 48 or self.headers.defects or any("\r" in v or "\n" in v for v in self.headers.values()):
            raise Issue(400, "invalid headers")
        if self.header_one("Host", required=True) not in ("127.0.0.1", f"127.0.0.1:{self.server.server_port}"):
            raise Issue(400, "invalid origin host")
        if self.header_one("Transfer-Encoding") is not None:
            raise Issue(400, "fixed Content-Length required")
        if self.header_one("Content-Encoding") not in (None, "identity"):
            raise Issue(415, "unsupported content encoding")
        path, _, query = url.partition("?")
        try:
            pairs = parse_qsl(query, keep_blank_values=True, strict_parsing=True, max_num_fields=3, encoding="ascii", errors="strict")
        except ValueError:
            raise Issue(400, "invalid query") from None
        args = dict(pairs)
        if len(args) != len(pairs):
            raise Issue(400, "duplicate query parameter")
        return path, args

    def do_GET(self):
        self.dispatch(False)

    def do_POST(self):
        self.dispatch(True)

    def dispatch(self, post):
        try:
            self.perform(post)
        except Issue as e:
            self.reply(e.status, _json({"error": e.message}))
        except Missing:
            self.reply(404, _json({"error": "not found"}))
        except CommitmentUsed:
            self.reply(409, _json({"error": "withdrawal commitment already in use"}))
        except QuotaFull:
            self.reply(507, _json({"error": "instance quota reached"}))
        except InvalidContent:
            self.reply(422, _json({"error": "content did not pass validation"}))
        except sqlite3.Error as e:
            # Extended error codes preserve the primary code in their low byte.
            code = (getattr(e, "sqlite_errorcode", 0) or 0) & 255
            if code in (5, 6) or "locked" in str(e).lower():
                self.reply(503, _json({"error": "instance busy"}))
            elif code == 13 or "database or disk is full" in str(e).lower():
                self.reply(507, _json({"error": "storage full"}))
            else:
                print("workshop: SQLite access failed", file=sys.stderr, flush=True)
                self.reply(500, _json({"error": "storage unavailable"}))
        except StoreError:
            print("workshop: stored data failed verification", file=sys.stderr, flush=True)
            self.reply(500, _json({"error": "storage unavailable"}))

    def perform(self, post):
        path, args = self.route()
        length = self.header_one("Content-Length")
        expect = self.header_one("Expect")
        if expect is not None and (not post or expect.lower() != "100-continue"):
            raise Issue(417, "unsupported expectation")
        store = self.server.store
        withdraw = WITHDRAW.fullmatch(path) if post else None
        if post and (withdraw or path == RECEIPT):
            if args or self.header_one(HASH_HEADER) is not None:
                raise Issue(400, "unexpected parameters")
            if length is None:
                raise Issue(411, "Content-Length required")
            if length != "0":
                raise Issue(400, "unexpected body")
            if expect:
                raise Issue(417, "unsupported expectation")
            if not self.server.owner_requests.take():
                raise Issue(429, "owner request rate exceeded")
            keys = self.headers.get_all(KEY_HEADER, [])
            if len(keys) != 1 or not HEX32.fullmatch(keys[0]):
                raise Missing("not found")
            key = bytes.fromhex(keys[0])
            if withdraw:
                self.reply(200, _json(store.withdraw(withdraw[1], key)))
            else:
                entry, commitment = store.owner_receipt(key)
                self.reply(200, _json(entry), commitment=commitment)
            return
        if self.header_one(KEY_HEADER) is not None:
            raise Issue(400, "unexpected private header")
        if not post and self.header_one(HASH_HEADER) is not None:
            raise Issue(400, "unexpected private header")
        if post:
            if path != COLLECTION:
                raise Issue(404, "not found")
            if args.keys() - {"kind", "owner"} or args.get("kind") not in LIMITS or ("owner" in args and args["owner"] != "1"):
                raise Issue(400, "invalid submission parameters")
            # owner=1 guarantees a v1 server rejects the request rather than silently taking an unowned upload.
            # Fail closed also if any reverse proxy strips the commitment header from a modern request.
            digest = self.header_one(HASH_HEADER, required="owner" in args)
            if digest is not None and not HEX32.fullmatch(digest):
                raise Issue(400, "invalid withdrawal commitment")
            if (self.header_one("Content-Type") or "").lower() != "application/octet-stream":
                raise Issue(415, "expected application/octet-stream")
            if length is None:
                raise Issue(411, "Content-Length required")
            if not re.fullmatch(r"[0-9]{1,10}", length) or int(length) == 0:
                raise Issue(400, "invalid content length")
            n, kind = int(length), args["kind"]
            if n > LIMITS[kind]:
                raise Issue(413, "file too large")
            try:
                title = decode_title(self.header_one("X-Workshop-Title", required=True))
            except InvalidContent:
                raise Issue(400, "invalid title") from None
            if not self.server.uploads.take():
                raise Issue(429, "upload rate exceeded")
            if expect:
                self.send_response_only(100)
                self.end_headers()
            raw = self.rfile.read(n)
            if len(raw) != n:
                raise Issue(400, "incomplete file")
            validate(kind, raw)
            options = self.server.options
            entry = store.add(kind, title, raw, publish=options.publish_immediately, max_entries=options.max_entries,
                              max_bytes=options.max_bytes, commitment=bytes.fromhex(digest) if digest is not None else None)
            self.reply(201 if options.publish_immediately else 202, _json(entry), commitment=digest)
        elif length not in (None, "0"):
            raise Issue(400, "unexpected body")
        elif path == CAPABILITIES:
            if args:
                raise Issue(400, "unexpected query")
            self.reply(200, _json({"ownerWithdrawal": 1, "ownerReceipt": 1}))
        elif path == COLLECTION:
            if args.keys() - {"kind", "offset", "limit"} or ("kind" in args and args["kind"] not in LIMITS):
                raise Issue(400, "invalid catalog query")
            def integer(key, default, low, high):
                v = args.get(key, str(default))
                if not re.fullmatch(r"[0-9]{1,7}", v) or not low <= int(v) <= high:
                    raise Issue(400, "invalid pagination")
                return int(v)
            page = store.listing("published", args.get("kind"), integer("offset", 0, 0, 1_000_000), integer("limit", 20, 1, 100))
            self.reply(200, _json(page))
        else:
            suffix = path[len(COLLECTION) + 1:].split("/") if path.startswith(COLLECTION + "/") else []
            if not suffix or not ID.fullmatch(suffix[0]) or suffix[1:] not in ([], ["content"]):
                raise Issue(404, "not found")
            if args:
                raise Issue(400, "unexpected query")
            binary = len(suffix) == 2
            entry, raw = store.fetch(suffix[0], published=True, content=binary)
            if binary:
                ext = "json" if entry["kind"] == "nvidia" else entry["kind"]
                self.reply(200, raw, "application/octet-stream", filename=entry["id"] + "." + ext)
            else:
                self.reply(200, _json(entry))
