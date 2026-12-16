"""Single-instance durable storage. Public clients never choose a filesystem path."""
from contextlib import closing, contextmanager
from datetime import datetime, timezone
import hashlib
import os
from pathlib import Path
import re
import secrets
import sqlite3
import tempfile

from validation import LIMITS, InvalidContent, plain_name, validate

DB_FILE = "workshop.sqlite3"
APP_ID = 0x44435731  # DCW1; never adopt a foreign SQLite file.
ID = re.compile(r"[a-f0-9]{32}\Z")
FIELDS = "id,title,kind,sha256,size,createdUtc,state"
# Version 2 adds only this table; no legacy row ever receives a commitment during migration.
OWNER_SCHEMA = ("CREATE TABLE owner_receipts (id TEXT PRIMARY KEY NOT NULL REFERENCES presets(id) ON DELETE CASCADE, "
                "commitment BLOB NOT NULL UNIQUE CHECK(typeof(commitment)='blob' AND length(commitment)=32)) WITHOUT ROWID")
SCHEMA = (
    "CREATE TABLE presets (seq INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, title TEXT NOT NULL, "
    "kind TEXT NOT NULL CHECK(kind IN ('icc','icm','nvidia')), sha256 TEXT NOT NULL, "
    "size INTEGER NOT NULL CHECK(size BETWEEN 1 AND 4194304 AND (kind!='nvidia' OR size<=16384)), "
    "createdUtc TEXT NOT NULL, state TEXT NOT NULL CHECK(state IN ('pending','published')), "
    "content BLOB NOT NULL CHECK(typeof(content)='blob' AND length(content)=size))",
    "CREATE INDEX public_order ON presets(state,seq DESC)",
    "CREATE INDEX public_kind_order ON presets(state,kind,seq DESC)",
    "CREATE INDEX quota_size ON presets(size)",
)


class StoreError(Exception):
    pass


class QuotaFull(StoreError):
    pass


class Missing(StoreError):
    pass


class CommitmentUsed(StoreError):
    pass


def _connect(path, *, writable=False):
    # as_uri quotes reserved path characters, including ? and #.
    uri = Path(path).absolute().as_uri() + ("?mode=rw" if writable else "?mode=ro")
    db = sqlite3.connect(uri, uri=True, timeout=2.0, isolation_level=None)
    try:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("PRAGMA foreign_keys=ON")
        if db.execute("PRAGMA foreign_keys").fetchone()[0] != 1:
            raise StoreError("SQLite foreign key support is required.")
        if writable:
            db.execute("PRAGMA synchronous=FULL")
            db.execute("PRAGMA secure_delete=ON")
        else:
            db.execute("PRAGMA query_only=ON")
        return db
    except BaseException:
        db.close()
        raise


def _identify(db):
    # Read both in one snapshot even when another process is finishing the v1 -> v2 DDL.
    version, schema = db.execute("SELECT user_version, (SELECT sql FROM sqlite_master WHERE name='owner_receipts') "
                                 "FROM pragma_user_version").fetchone()
    if db.execute("PRAGMA application_id").fetchone()[0] != APP_ID or version not in (1, 2):
        raise StoreError("Not a supported color-workshop database; use the correct data directory.")
    if db.execute("PRAGMA journal_mode").fetchone()[0].lower() != "delete":
        raise StoreError("Unexpected journal mode; inspect this instance offline.")
    if (version == 1 and schema is not None) or (version == 2 and schema != OWNER_SCHEMA):
        raise StoreError("Unexpected withdrawal schema; inspect the instance offline.")
    return version


def _metadata_ok(row):
    try:
        if not (isinstance(row["id"], str) and ID.fullmatch(row["id"]) and plain_name(row["title"]) == row["title"]
                and row["kind"] in LIMITS and 0 < row["size"] <= LIMITS[row["kind"]]
                and re.fullmatch(r"[a-f0-9]{64}", row["sha256"]) and row["state"] in ("pending", "published")
                and datetime.fromisoformat(row["createdUtc"].replace("Z", "+00:00")).utcoffset().total_seconds() == 0):
            raise ValueError()
    except (TypeError, AttributeError, ValueError, OverflowError) as exc:
        raise StoreError("Stored metadata failed verification.") from exc


def _check_payload(row, raw, structure):
    if type(raw) is not bytes or len(raw) != row["size"] or hashlib.sha256(raw).hexdigest() != row["sha256"]:
        raise StoreError("Stored content failed size/digest verification.")
    if structure:
        try:
            validate(row["kind"], raw)
        except InvalidContent as exc:
            raise StoreError("Stored content failed structure verification.") from exc


def _audit(db):
    version = _identify(db)
    if db.execute("PRAGMA integrity_check(1)").fetchone()[0] != "ok":
        raise StoreError("SQLite integrity check failed.")
    if version == 2 and db.execute("PRAGMA foreign_key_check(owner_receipts)").fetchone() is not None:
        raise StoreError("Orphaned withdrawal receipt; inspect the instance offline.")
    count = size = 0
    for row in db.execute("SELECT " + FIELDS + ",content FROM presets ORDER BY seq"):
        _metadata_ok(row)
        _check_payload(row, row["content"], True)
        count += 1
        size += row["size"]
    return {"verifiedEntries": count, "verifiedBytes": size}


def _copy_snapshot(source, destination):
    """Publish a verified standalone DB without replacing any prior file, even under a race."""
    dest = Path(destination).absolute()
    if dest.exists() or dest.is_symlink():
        raise StoreError("Destination already exists; choose a new path.")
    fd, tmp_name = tempfile.mkstemp(prefix=".cw-snapshot-", suffix=".tmp", dir=dest.parent)
    os.close(fd)
    tmp = Path(tmp_name)
    try:
        with closing(_connect(source)) as src, closing(_connect(tmp, writable=True)) as target:
            _identify(src)
            src.backup(target, pages=64, sleep=0.01)
            evidence = _audit(target)
        # mkstemp chose this private path. Hard linking requires NTFS or a POSIX local filesystem.
        # Both processes see an all-or-nothing result; competing backups cannot clobber one another.
        os.link(tmp, dest)
        return evidence
    finally:
        tmp.unlink(missing_ok=True)


def _fresh_dir(root, exclusive=False):
    root.mkdir(mode=0o700, parents=True, exist_ok=not exclusive)
    if root.is_symlink() or not root.is_dir():
        raise StoreError("Choose an ordinary private data directory.")


class Store:
    def __init__(self, root):
        self.root = Path(root).absolute()
        self.path = self.root / DB_FILE

    def open_instance(self):
        _fresh_dir(self.root)
        if self.path.is_symlink():
            raise StoreError("The database path must not be a link.")
        if not self.path.exists():
            if any(self.root.iterdir()):
                raise StoreError("New instance needs an empty private data directory.")
            # Initialize in a new file before publishing it. A crash cannot leave a partly-created
            # database at the live name. An interrupted .tmp stays visible to the operator.
            fd, name = tempfile.mkstemp(prefix=".cw-initialize-", suffix=".tmp", dir=self.root)
            os.close(fd)
            tmp = Path(name)
            try:
                with closing(_connect(tmp, writable=True)) as db, db:
                    db.execute("BEGIN IMMEDIATE")
                    for sql in SCHEMA:
                        db.execute(sql)
                    db.execute(OWNER_SCHEMA)
                    db.execute(f"PRAGMA application_id={APP_ID}")
                    db.execute("PRAGMA user_version=2")
                os.link(tmp, self.path)
            finally:
                tmp.unlink(missing_ok=True)
        # First read after an unclean stop may need to recover a hot rollback journal.
        # Start with a writable connection; ordinary HTTP reads are read-only thereafter.
        with self.connection(writable=True) as db, db:
            # Serialize schema discovery with the upgrade. No HTTP request runs until this commits.
            db.execute("BEGIN IMMEDIATE")
            if _identify(db) == 1:
                db.execute(OWNER_SCHEMA)
                db.execute("PRAGMA user_version=2")
            _identify(db)

    @contextmanager
    def connection(self, writable=False):
        # Do not open a new/foreign store merely because a CLI flag or share ID was mistyped.
        if self.root.is_symlink() or self.path.is_symlink() or not self.path.is_file():
            raise StoreError("No workshop database in this directory.")
        with closing(_connect(self.path, writable=writable)) as db:
            _identify(db)
            yield db

    def add(self, kind, title, raw, *, publish, max_entries, max_bytes, commitment=None):
        # Caller validates content before requesting the short-lived writer lock.
        if commitment is not None and (type(commitment) is not bytes or len(commitment) != 32):
            raise ValueError("invalid withdrawal commitment")
        entry = dict(id=secrets.token_hex(16), title=title, kind=kind, sha256=hashlib.sha256(raw).hexdigest(),
                     size=len(raw), createdUtc=datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z"),
                     state="published" if publish else "pending")
        with self.connection(True) as db, db:
            # Physical DB bound includes page fill, metadata/index overhead and reserved housekeeping
            # room. DELETE journaling avoids a long-lived reader pinning an unbounded WAL.
            page_size = db.execute("PRAGMA page_size").fetchone()[0]
            budget = max_bytes + max_bytes // 8 + max_entries * (2 * page_size + 1024) + 2 * 1024 * 1024
            db.execute(f"PRAGMA max_page_count={max(16, budget // page_size)}")
            db.execute("BEGIN IMMEDIATE")
            used_count, used_bytes = db.execute("SELECT COUNT(*),COALESCE(SUM(size),0) FROM presets").fetchone()
            if used_count >= max_entries or used_bytes + len(raw) > max_bytes:
                raise QuotaFull("instance quota reached")
            db.execute("INSERT INTO presets (" + FIELDS + ",content) VALUES (" + ",".join("?" * 8) + ")",
                       tuple(entry[f] for f in FIELDS.split(",")) + (raw,))
            if commitment is not None:
                # A duplicate bearer commitment may not claim an existing row or publish a second one.
                # Match only this UNIQUE conflict; all other storage errors still fail closed.
                added = db.execute("INSERT INTO owner_receipts(id,commitment) VALUES (?,?) "
                                   "ON CONFLICT(commitment) DO NOTHING", (entry["id"], commitment))
                if added.rowcount != 1:
                    raise CommitmentUsed("withdrawal commitment already in use")
        return entry

    def owner_receipt(self, key):
        digest = hashlib.sha256(key).digest()
        with self.connection() as db:
            row = db.execute("SELECT " + FIELDS + " FROM presets WHERE id=(SELECT id FROM owner_receipts WHERE commitment=?)",
                             (digest,)).fetchone()
        if row is None:
            raise Missing("not found")
        _metadata_ok(row)
        return dict(row), digest.hex()

    def withdraw(self, code, key):
        digest = hashlib.sha256(key).digest()
        with self.connection(True) as db, db:
            db.execute("BEGIN IMMEDIATE")
            row = db.execute("SELECT commitment FROM owner_receipts WHERE id=?", (code,)).fetchone()
            # Only the raw preimage authenticates; IDs, file hashes and the commitment itself do not.
            matched = secrets.compare_digest(digest, row[0] if row is not None else bytes(32))
            if not matched or row is None:
                raise Missing("not found")
            if db.execute("DELETE FROM presets WHERE id=?", (code,)).rowcount != 1:
                raise StoreError("Withdrawal target is inconsistent.")
            # The FK cascade deletes its receipt atomically, for pending and published alike.
        return {"id": code, "withdrawn": True}

    def listing(self, state, kind, offset, limit):
        parts, args = [], []
        for column, value in (("state", state), ("kind", kind)):
            if value is not None:
                parts.append(column + "=?")
                args.append(value)
        sql = "SELECT " + FIELDS + " FROM presets " + ("WHERE " + " AND ".join(parts) if parts else "")
        with self.connection() as db:
            rows = db.execute(sql + " ORDER BY seq DESC LIMIT ? OFFSET ?", (*args, limit + 1, offset)).fetchall()
        for row in rows:
            _metadata_ok(row)
        return {"items": [dict(r) for r in rows[:limit]], "nextOffset": offset + limit if len(rows) > limit else None}

    @staticmethod
    def _select(db, code, *, published, content):
        clause = " AND state='published'" if published else ""
        row = db.execute("SELECT " + FIELDS + (",content" if content else "") + " FROM presets WHERE id=?" + clause, (code,)).fetchone()
        if row is None:
            raise Missing("not found")
        _metadata_ok(row)
        return row

    def fetch(self, code, *, published, content=False, structure=False):
        with self.connection() as db:
            row = self._select(db, code, published=published, content=content)
        if content:
            _check_payload(row, row["content"], structure)
        return {f: row[f] for f in FIELDS.split(",")}, row["content"] if content else None

    def moderate(self, action, code):
        with self.connection(True) as db, db:
            db.execute("BEGIN IMMEDIATE")
            row = self._select(db, code, published=False, content=action == "publish")
            if action == "discard":
                if row["state"] != "pending":
                    raise StoreError("Unpublish before discarding an item.")
                db.execute("DELETE FROM presets WHERE id=?", (code,))
                return {"discarded": code}
            if action == "publish":
                _check_payload(row, row["content"], True)
            state = {"publish": "published", "unpublish": "pending"}[action]
            db.execute("UPDATE presets SET state=? WHERE id=?", (state, code))
            return {"id": code, "state": state}

    def verify(self):
        with self.connection() as db:
            db.execute("BEGIN")
            return _audit(db)

    def backup(self, destination):
        with self.connection():
            return _copy_snapshot(self.path, destination)

    def restore(self, source):
        # An independent new data-dir is the rollback boundary. Never replace a running instance,
        # even if the operator accidentally requests its current path as the target.
        with closing(_connect(source)) as db:
            _identify(db)
        _fresh_dir(self.root, exclusive=True)
        return _copy_snapshot(source, self.path)
