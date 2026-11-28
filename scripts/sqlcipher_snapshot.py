"""Independent, read-only SQLCipher 4 snapshot probe.

Only source DB/WAL files are opened for reading. The destination is an atomic,
validated, plaintext SQLite snapshot and must be an application-owned path.
No keys, message content or source paths are logged. This is a feasibility
component, not a claim of complete WeChat history coverage.

WAL framing/checksums follow https://www.sqlite.org/fileformat2.html#wal_format.
SQLCipher parameters are supplied by this project's investigated format contract.
"""
from __future__ import annotations

import hashlib
import hmac
import os
import sqlite3
import struct
import tempfile
import time
from contextlib import closing
from pathlib import Path

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

PAGE_SIZE = 4096
RESERVED = 80
PAYLOAD_END = PAGE_SIZE - RESERVED
MAC_START = PAYLOAD_END + 16
MAX_SOURCE_BYTES = 512 * 1024 * 1024
COPY_CHUNK = 1024 * 1024


class SnapshotError(Exception):
    """Stable, non-sensitive error code suitable for presentation by the caller."""

    def __init__(self, code: str):
        self.code = code
        super().__init__(code)


def _cancelled(cancel) -> bool:
    if cancel is None:
        return False
    return bool(cancel() if callable(cancel) else cancel.is_set())


def _check_cancel(cancel) -> None:
    if _cancelled(cancel):
        raise SnapshotError("CANCELLED")


def _signature(path: Path) -> tuple[int, int, int, int, int] | None:
    try:
        stat = path.stat()
    except FileNotFoundError:
        return None
    return stat.st_dev, stat.st_ino, stat.st_size, stat.st_mtime_ns, stat.st_ctime_ns


def _read_bounded(path: Path, limit: int, cancel) -> bytes:
    _check_cancel(cancel)
    with path.open("rb") as stream:
        # One bytes allocation avoids doubling a large bytearray during conversion.
        data = stream.read(limit + 1)
    _check_cancel(cancel)
    if len(data) > limit:
        raise SnapshotError("SOURCE_TOO_LARGE")
    return data


def _digest_file(path: Path, cancel) -> bytes:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while True:
            _check_cancel(cancel)
            block = stream.read(COPY_CHUNK)
            if not block:
                break
            digest.update(block)
    return digest.digest()


def _stable_source(source: Path, cancel, max_bytes: int, attempts: int):
    """Read matching DB/WAL generations, then check bytes again without caching.

    A second streaming digest detects writes even when an open Windows handle
    delays updating last-write metadata. This avoids claiming filesystem stat
    stability alone is a SQLite snapshot lock. Full HMAC and quick_check validation
    are additional gates before a derived file is published.
    """
    wal_path = Path(str(source) + "-wal")
    journal_path = Path(str(source) + "-journal")
    for attempt in range(attempts):
        # Release a previous unstable attempt before allocating its replacement.
        db = wal = b""
        _check_cancel(cancel)
        before = (_signature(source), _signature(wal_path), _signature(journal_path))
        if before[0] is None:
            raise SnapshotError("SOURCE_MISSING")
        if before[2] is not None and before[2][2] > 0:
            with journal_path.open("rb") as journal:
                if journal.read(8) != b"\x00" * 8:
                    raise SnapshotError("ROLLBACK_JOURNAL_UNSUPPORTED")
        size = before[0][2] + (before[1][2] if before[1] else 0)
        if size > max_bytes:
            raise SnapshotError("SOURCE_TOO_LARGE")
        try:
            db = _read_bounded(source, max_bytes, cancel)
            wal = _read_bounded(wal_path, max_bytes - len(db), cancel) if before[1] else b""
            middle = (_signature(source), _signature(wal_path), _signature(journal_path))
            if before != middle:
                continue
            same_db = hmac.compare_digest(hashlib.sha256(db).digest(), _digest_file(source, cancel))
            same_wal = not before[1] or hmac.compare_digest(hashlib.sha256(wal).digest(), _digest_file(wal_path, cancel))
            after = (_signature(source), _signature(wal_path), _signature(journal_path))
            if before == after and same_db and same_wal:
                return db, wal, before, attempt + 1
        except FileNotFoundError:
            continue
    raise SnapshotError("SOURCE_CHANGED")


def _derive_keys(passphrase: bytes, salt: bytes) -> tuple[bytes, bytes]:
    encryption = hashlib.pbkdf2_hmac("sha512", passphrase, salt, 256000, dklen=32)
    authentication = hashlib.pbkdf2_hmac(
        "sha512", encryption, bytes(value ^ 0x3A for value in salt), 2, dklen=32
    )
    return encryption, authentication


def _verify_page(page: bytes | memoryview, number: int, mac_key: bytes) -> None:
    if len(page) != PAGE_SIZE or not 1 <= number < 0xFFFFFFFF:
        raise SnapshotError("INVALID_PAGE")
    start = 16 if number == 1 else 0
    digest = hmac.new(mac_key, digestmod=hashlib.sha512)
    digest.update(page[start:MAC_START])
    digest.update(struct.pack("<I", number))
    if not hmac.compare_digest(digest.digest(), page[MAC_START:PAGE_SIZE]):
        raise SnapshotError("PAGE_AUTHENTICATION_FAILED")


def _decrypt_page(page: bytes | memoryview, number: int, enc_key: bytes, mac_key: bytes) -> bytes:
    _verify_page(page, number, mac_key)
    start = 16 if number == 1 else 0
    cipher = Cipher(algorithms.AES(enc_key), modes.CBC(bytes(page[PAYLOAD_END:MAC_START]))).decryptor()
    plain = cipher.update(page[start:PAYLOAD_END]) + cipher.finalize()
    prefix = b"SQLite format 3\x00" if number == 1 else b""
    # SQLite ignores the reserved tail. Preserve it to maintain its page layout.
    return prefix + plain + bytes(page[PAYLOAD_END:PAGE_SIZE])


def _wal_checksum(data: bytes | memoryview, byteorder: str, state=(0, 0)) -> tuple[int, int]:
    if len(data) % 8:
        raise SnapshotError("WAL_CHECKSUM_INPUT_INVALID")
    first, second = state
    unpack = struct.Struct(byteorder + "II").unpack_from
    for offset in range(0, len(data), 8):
        one, two = unpack(data, offset)
        first = (first + one + second) & 0xFFFFFFFF
        second = (second + two + first) & 0xFFFFFFFF
    return first, second


def _wal_overlay(wal: bytes, mac_key: bytes, cancel, max_pages: int):
    """Return page-number -> byte-offset of the latest committed WAL version.

    Valid uncommitted frames and stale frames with a different generation salt
    are ignored. Same-generation checksum/authentication failures are rejected;
    they are never silently described as a successful complete scan.
    """
    result = {
        "overlay": {}, "committed_size": 0, "valid_frames": 0,
        "committed_frames": 0, "uncommitted_frames": 0, "ignored_tail_bytes": 0,
    }
    if not wal:
        return result
    if len(wal) < 32:
        raise SnapshotError("WAL_HEADER_INVALID")
    magic, version, page_size = struct.unpack_from(">III", wal)
    if magic not in (0x377F0682, 0x377F0683) or version != 3007000 or page_size != PAGE_SIZE:
        raise SnapshotError("WAL_HEADER_UNSUPPORTED")
    order = "<" if magic == 0x377F0682 else ">"
    checksum = _wal_checksum(memoryview(wal)[:24], order)
    if checksum != struct.unpack_from(">II", wal, 24):
        raise SnapshotError("WAL_HEADER_CHECKSUM_FAILED")
    salts = wal[16:24]
    pending: dict[int, int] = {}
    pending_count = 0
    position = 32
    while position + 24 + PAGE_SIZE <= len(wal):
        _check_cancel(cancel)
        number, commit_size = struct.unpack_from(">II", wal, position)
        if wal[position + 8:position + 16] != salts:
            result["ignored_tail_bytes"] = len(wal) - position
            break
        if not 1 <= number <= max_pages or commit_size > max_pages:
            raise SnapshotError("WAL_PAGE_RANGE_INVALID")
        body_start = position + 24
        page = memoryview(wal)[body_start:body_start + PAGE_SIZE]
        next_checksum = _wal_checksum(memoryview(wal)[position:position + 8], order, checksum)
        next_checksum = _wal_checksum(page, order, next_checksum)
        if next_checksum != struct.unpack_from(">II", wal, position + 16):
            raise SnapshotError("WAL_FRAME_CHECKSUM_FAILED")
        _verify_page(page, number, mac_key)
        checksum = next_checksum
        pending[number] = body_start
        pending_count += 1
        result["valid_frames"] += 1
        if commit_size:
            result["overlay"].update(pending)
            # Truncation must discard older pages so later growth cannot revive
            # a page from a previous transaction beyond the truncation boundary.
            result["overlay"] = {p: value for p, value in result["overlay"].items() if p <= commit_size}
            result["committed_size"] = commit_size
            result["committed_frames"] += pending_count
            pending.clear()
            pending_count = 0
        position += 24 + PAGE_SIZE
    else:
        result["ignored_tail_bytes"] = len(wal) - position
    result["uncommitted_frames"] = pending_count
    return result


def _validate_plain(path: Path, cancel) -> None:
    _check_cancel(cancel)
    try:
        with closing(sqlite3.connect(path.as_uri() + "?mode=ro&immutable=1", uri=True)) as connection:
            connection.execute("PRAGMA query_only=ON")
            connection.set_progress_handler(lambda: 1 if _cancelled(cancel) else 0, 1000)
            rows = connection.execute("PRAGMA quick_check").fetchall()
            if rows != [("ok",)]:
                raise SnapshotError("SQLITE_INTEGRITY_FAILED")
    except sqlite3.Error:
        _check_cancel(cancel)
        raise SnapshotError("SQLITE_INTEGRITY_FAILED") from None


def snapshot_database(
    source: Path,
    passphrase: bytes,
    destination: Path,
    cancel=None,
    *,
    max_bytes: int = MAX_SOURCE_BYTES,
    max_attempts: int = 3,
) -> dict:
    """Publish a validated static SQLite snapshot and return non-sensitive metadata.

    ``cancel`` may be a zero-argument callable or a threading.Event. Failures
    preserve an existing destination. The caller owns the destination's lifetime
    and must store it in a private application directory or delete it after use.
    This function does not persist the passphrase and does not infer account ID.
    """
    temporary: Path | None = None
    started = time.monotonic()
    try:
        source = Path(source).resolve(strict=True)
        destination = Path(destination).resolve(strict=False)
        if destination == source or destination == Path(str(source) + "-wal"):
            raise SnapshotError("DESTINATION_IS_SOURCE")
        if destination.exists() and os.path.samefile(source, destination):
            raise SnapshotError("DESTINATION_IS_SOURCE")
        if not isinstance(passphrase, bytes) or len(passphrase) != 32:
            raise SnapshotError("KEY_FORMAT_INVALID")
        if not 1 <= max_attempts <= 10 or max_bytes < PAGE_SIZE:
            raise SnapshotError("LIMIT_INVALID")
        db, wal, signatures, attempts = _stable_source(source, cancel, max_bytes, max_attempts)
        if len(db) < PAGE_SIZE or len(db) % PAGE_SIZE:
            raise SnapshotError("DATABASE_SIZE_INVALID")
        encryption, authentication = _derive_keys(passphrase, db[:16])
        _verify_page(memoryview(db)[:PAGE_SIZE], 1, authentication)
        _check_cancel(cancel)
        overlay = _wal_overlay(wal, authentication, cancel, max_bytes // PAGE_SIZE)
        total_pages = overlay["committed_size"] or len(db) // PAGE_SIZE
        destination.parent.mkdir(parents=True, exist_ok=True)
        fd, temp_name = tempfile.mkstemp(prefix=".snapshot-", suffix=".db", dir=destination.parent)
        temporary = Path(temp_name)
        try:
            with os.fdopen(fd, "wb") as output:
                for number in range(1, total_pages + 1):
                    _check_cancel(cancel)
                    if number in overlay["overlay"]:
                        offset = overlay["overlay"][number]
                        raw = memoryview(wal)[offset:offset + PAGE_SIZE]
                    else:
                        offset = (number - 1) * PAGE_SIZE
                        raw = memoryview(db)[offset:offset + PAGE_SIZE]
                    plain = _decrypt_page(raw, number, encryption, authentication)
                    if number == 1:
                        if plain[16:18] != b"\x10\x00" or plain[20] != RESERVED:
                            raise SnapshotError("DATABASE_FORMAT_UNSUPPORTED")
                    output.write(plain)
                output.flush()
                os.fsync(output.fileno())
            _validate_plain(temporary, cancel)
            _check_cancel(cancel)
            os.replace(temporary, destination)
            temporary = None
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
                temporary = None
        return {
            "source_epoch": hashlib.sha256(db[:16]).hexdigest(),
            "page_count": total_pages,
            "source_bytes": len(db),
            "wal_bytes": len(wal),
            "wal_valid_frames": overlay["valid_frames"],
            "wal_committed_frames": overlay["committed_frames"],
            "wal_uncommitted_frames": overlay["uncommitted_frames"],
            "wal_ignored_tail_bytes": overlay["ignored_tail_bytes"],
            "read_attempts": attempts,
            "source_mtime_ns": signatures[0][3],
            "duration_seconds": round(time.monotonic() - started, 3),
            "integrity": "ok",
        }
    except SnapshotError:
        raise
    except FileNotFoundError:
        raise SnapshotError("SOURCE_MISSING") from None
    except OSError:
        raise SnapshotError("FILE_ACCESS_FAILED") from None
