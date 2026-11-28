"""Recoverable local copies. Source paths and decoders never enter the manifest."""
from __future__ import annotations

import errno
import hashlib
import os
from pathlib import Path
import shutil
import stat
import time
import uuid

from backup_store import BackupError, QUALITIES, checked_child, plain_path, within

CHUNK_SIZE = 1024 * 1024


def _cancelled(cancel):
    if cancel and cancel():
        raise BackupError("CANCELLED")


def _signature(info):
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns


def _error_code(error):
    if isinstance(error, BackupError):
        return error.code
    if isinstance(error, PermissionError):
        return "ACCESS_DENIED"
    if isinstance(error, OSError) and error.errno == errno.ENOSPC:
        return "DISK_FULL"
    return "BACKUP_FAILED"


def _hash_file(path, cancel=None):
    sha = hashlib.sha256()
    size = 0
    plain_path(path)
    with Path(path).open("rb") as stream:
        before = _signature(os.fstat(stream.fileno()))
        while True:
            _cancelled(cancel)
            chunk = stream.read(CHUNK_SIZE)
            if not chunk:
                break
            sha.update(chunk)
            size += len(chunk)
        if before != _signature(os.fstat(stream.fileno())):
            raise BackupError("TARGET_CHANGED")
    if before != _signature(plain_path(path).stat()):
        raise BackupError("TARGET_CHANGED")
    return size, sha.hexdigest()


class _HashWriter:
    def __init__(self, stream, expected_size, cancel):
        self.stream = stream
        self.expected_size = expected_size
        self.cancel = cancel
        self.size = 0
        self.sha = hashlib.sha256()
        self.md5 = hashlib.md5()

    def write(self, data):
        _cancelled(self.cancel)
        if self.expected_size is not None and self.size + len(data) > self.expected_size:
            raise BackupError("LENGTH_MISMATCH")
        written = self.stream.write(data)
        if written != len(data):
            raise BackupError("SHORT_WRITE")
        self.sha.update(data)
        self.md5.update(data)
        self.size += written
        return written

    def flush(self):
        self.stream.flush()


class BackupEngine:
    def __init__(self, store, cancel=None, fault=None):
        self.store = store
        self.cancel = cancel
        # Deterministic interruption hook used by tests; no hook in production.
        self.fault = fault

    def _checkpoint(self, stage):
        if self.fault:
            self.fault(stage)
        _cancelled(self.cancel)

    def _copy_row(self, identity, quality):
        row = self.store.connection.execute("SELECT * FROM copies WHERE event_id=? AND quality=?", (identity, quality)).fetchone()
        return dict(row) if row else None

    def _set_copy(self, identity, quality, **values):
        if not set(values).issubset({"status", "target", "partial", "size", "sha256", "backup_time", "error_code"}):
            raise BackupError("INVALID_COPY_UPDATE")
        with self.store.connection:
            self.store.connection.execute("UPDATE copies SET " + ",".join(key + "=?" for key in values) + " WHERE event_id=? AND quality=?", (*values.values(), identity, quality))

    def _finish(self, identity, quality, row):
        status = "preview_only" if quality == "preview" else "backed_up"
        now = row.get("backup_time") or int(time.time())
        with self.store.connection:
            self.store.connection.execute("UPDATE copies SET status='complete',partial='',backup_time=?,error_code='' WHERE event_id=? AND quality=?", (now, identity, quality))
            if quality == "preview":
                self.store.connection.execute("UPDATE events SET preview_path=?,status=CASE WHEN status='backed_up' THEN status ELSE 'preview_only' END,quality=CASE WHEN status='backed_up' THEN quality ELSE 'preview' END,error_code='' WHERE event_id=?", (row["target"], identity))
            else:
                self.store.connection.execute("UPDATE events SET status=?,quality=?,relative_path=?,size=?,sha256=?,backup_time=?,error_code='' WHERE event_id=?", (status, quality, row["target"], row["size"], row["sha256"], now, identity))
                self.store.connection.execute("DELETE FROM metadata WHERE key=?", ("retry:" + identity,))

    def _owned_partial(self, row):
        partial = row.get("partial", "")
        if not partial:
            return None
        # Only the exact UUID-bearing path journaled for this task can be removed.
        target = checked_child(self.store.folder, row["target"])
        result = checked_child(self.store.folder, partial)
        if result.parent != target.parent or not result.name.startswith(".wm-") or not result.name.endswith(".partial"):
            raise BackupError("UNSAFE_PARTIAL")
        middle = result.name[4:-8]
        if len(middle) != 32 or any(char not in "0123456789abcdef" for char in middle):
            raise BackupError("UNSAFE_PARTIAL")
        return result

    def _remove_partial(self, row):
        partial = self._owned_partial(row)
        if partial is not None and partial.exists():
            plain_path(partial)
            partial.unlink()

    def process(self, event, resource=None, retry=False):
        _cancelled(self.cancel)
        identity = self.store.upsert_event(event)
        existing = self.store.get(identity)
        retry = retry or existing.get("retry_requested", False)
        # A vanished source never invalidates a previously published copy.
        if existing["status"] == "backed_up":
            return existing
        if existing["status"] == "target_modified" and not retry:
            return existing
        if not resource:
            state = event.get("status", "missing")
            if state not in ("pending", "missing", "unsupported", "ambiguous", "preview_only"):
                state = "missing"
            self.store.mark_status(identity, state, event.get("error_code", "LOCAL_COPY_UNAVAILABLE"))
            return self.store.get(identity)
        quality = resource.get("quality", "unknown")
        if resource.get("account_id") != self.store.account_id:
            raise BackupError("ACCOUNT_MISMATCH")
        if not resource.get("association_verified"):
            self.store.mark_status(identity, "ambiguous", "ASSOCIATION_UNVERIFIED")
            return self.store.get(identity)
        if quality not in QUALITIES or quality == "unknown":
            self.store.mark_status(identity, "unsupported", "RESOURCE_ROLE_UNKNOWN")
            return self.store.get(identity)
        expected = resource.get("expected_size")
        if expected is not None and (isinstance(expected, bool) or not isinstance(expected, int) or expected < 0):
            raise BackupError("INVALID_EXPECTED_LENGTH")
        # Size stability and our own hash are insufficient. The adapter must provide
        # verified complete-resource evidence, and an expected length or validator.
        validator = resource.get("validator")
        if not resource.get("complete") or (expected is None and not callable(validator)):
            self.store.mark_status(identity, "pending", "COMPLETENESS_UNVERIFIED", quality)
            return self.store.get(identity)
        source = None
        row = None
        try:
            source_root = plain_path(resource["source_root"])
            source = plain_path(resource["path"])
            if not within(source, source_root) or source == source_root:
                raise BackupError("SOURCE_OUTSIDE_ACCOUNT")
            # Do not allow the destination to be within any supplied source scope.
            if within(self.store.root, source_root):
                raise BackupError("BACKUP_INSIDE_WECHAT")
            info = source.stat()
            if not stat.S_ISREG(info.st_mode):
                raise BackupError("SOURCE_NOT_FILE")
            source_expected = resource.get("expected_source_size")
            if source_expected is not None and info.st_size != source_expected:
                raise BackupError("SOURCE_LENGTH_MISMATCH")
            old_copy = self._copy_row(identity, quality)
            if old_copy and old_copy["status"] == "complete" and existing["status"] != "target_modified":
                # Preview can be revisited without duplicate files; full copies are
                # inspected separately by verify(), which does not touch the source.
                target = checked_child(self.store.folder, old_copy["target"])
                if target.exists():
                    size, sha = _hash_file(target, self.cancel)
                    if size == old_copy["size"] and sha == old_copy["sha256"]:
                        self._finish(identity, quality, old_copy)
                        return self.store.get(identity)
                    self.store.mark_status(identity, "target_modified", "TARGET_MODIFIED")
                    return self.store.get(identity)
            target_relative = old_copy["target"] if old_copy else self.store.target_name(existing, identity, quality, resource.get("extension", ""))
            if retry and existing["status"] == "target_modified":
                target_relative = self.store.target_name(existing, identity, quality, resource.get("extension", ""), retry=True)
            target = checked_child(self.store.folder, target_relative)
            target.parent.mkdir(parents=True, exist_ok=True)
            plain_path(target.parent)
            if target.exists():
                raise BackupError("TARGET_EXISTS")
            expected_space = expected if expected is not None else info.st_size
            if shutil.disk_usage(target.parent).free < expected_space + 1024 * 1024:
                raise BackupError("DISK_FULL")
            partial = target.parent / (".wm-" + uuid.uuid4().hex + ".partial")
            partial_relative = partial.relative_to(self.store.folder).as_posix()
            if old_copy and old_copy.get("partial"):
                self._remove_partial(old_copy)
            with self.store.connection:
                self.store.connection.execute("INSERT OR REPLACE INTO copies(event_id,quality,status,target,partial) VALUES(?,?,'copying',?,?)", (identity, quality, target_relative, partial_relative))
                self.store.connection.execute("UPDATE events SET status='copying',error_code='' WHERE event_id=?", (identity,))
            row = self._copy_row(identity, quality)
            self._checkpoint("registered")
            with source.open("rb") as input_stream, partial.open("xb") as output_stream:
                opened = os.fstat(input_stream.fileno())
                if _signature(opened) != _signature(info):
                    raise BackupError("SOURCE_CHANGED")
                writer = _HashWriter(output_stream, expected, self.cancel)
                decoder = resource.get("decoder")
                if decoder is None:
                    while True:
                        _cancelled(self.cancel)
                        chunk = input_stream.read(CHUNK_SIZE)
                        if not chunk:
                            break
                        writer.write(chunk)
                else:
                    decoder(input_stream, writer, self.cancel)
                if expected is not None and writer.size != expected:
                    raise BackupError("LENGTH_MISMATCH")
                if resource.get("expected_md5") and writer.md5.hexdigest() != str(resource["expected_md5"]).lower():
                    raise BackupError("SOURCE_HASH_MISMATCH")
                if resource.get("expected_sha256") and writer.sha.hexdigest() != str(resource["expected_sha256"]).lower():
                    raise BackupError("SOURCE_HASH_MISMATCH")
                if _signature(os.fstat(input_stream.fileno())) != _signature(info):
                    raise BackupError("SOURCE_CHANGED")
                output_stream.flush()
                os.fsync(output_stream.fileno())
            plain_path(source)
            if _signature(source.stat()) != _signature(info):
                raise BackupError("SOURCE_CHANGED")
            if validator is not None and not validator(partial):
                raise BackupError("OUTPUT_INVALID")
            self._checkpoint("copied")
            # Durable expected digest precedes publication, making the rename/DB
            # commit gap recoverable without accepting an unrelated target file.
            self._set_copy(identity, quality, status="ready", size=writer.size, sha256=writer.sha.hexdigest())
            row = self._copy_row(identity, quality)
            self._checkpoint("journaled")
            plain_path(partial)
            plain_path(target)
            if target.exists():
                raise BackupError("TARGET_EXISTS")
            # On Windows rename is an atomic non-replacing move on this volume.
            # The application is Windows-only; refusing non-Windows avoids POSIX
            # os.rename's replace semantics in an accidental deployment.
            if os.name != "nt":
                raise BackupError("WINDOWS_REQUIRED")
            os.rename(partial, target)
            self._checkpoint("published")
            self._finish(identity, quality, row)
            self._checkpoint("committed")
            return self.store.get(identity)
        except Exception as error:
            code = _error_code(error)
            # Published files are preserved even if committing the manifest failed.
            if row:
                try:
                    self._remove_partial(row)
                except OSError:
                    pass
                target = checked_child(self.store.folder, row["target"])
                if target.exists() and row.get("sha256"):
                    # Keep the durable ready journal for recover().
                    if code == "CANCELLED":
                        raise BackupError(code) from None
                    self.store.mark_status(identity, "failed", "COMMIT_PENDING")
                    return self.store.get(identity)
                self._set_copy(identity, quality, status="failed", partial="", error_code=code)
            status = {"CANCELLED": "cancelled", "SOURCE_CHANGED": "pending", "SOURCE_LENGTH_MISMATCH": "pending", "LENGTH_MISMATCH": "pending", "TARGET_EXISTS": "target_modified"}.get(code, "failed")
            if code in ("IMAGE_FORMAT_UNSUPPORTED", "WXGF_LAYOUT_UNSUPPORTED", "WXGF_MULTIFRAME_UNSUPPORTED",
                        "WXGF_SIZE_UNSUPPORTED", "IMAGE_DIMENSIONS_UNSUPPORTED", "IMAGE_CONVERTER_UNAVAILABLE"):
                status = "unsupported"
            if isinstance(error, FileNotFoundError):
                status, code = "missing", "LOCAL_COPY_UNAVAILABLE"
            self.store.mark_status(identity, status, code, quality)
            if code == "CANCELLED":
                raise BackupError(code) from None
            return self.store.get(identity)

    def recover(self):
        summary = {"recovered": 0, "retry": 0, "conflicts": 0}
        rows = list(self.store.connection.execute("SELECT * FROM copies WHERE status IN ('copying','ready')"))
        for raw in rows:
            _cancelled(self.cancel)
            row = dict(raw)
            target = checked_child(self.store.folder, row["target"])
            identity, quality = row["event_id"], row["quality"]
            if target.exists():
                size, sha = _hash_file(target, self.cancel)
                if row["sha256"] and size == row["size"] and sha == row["sha256"]:
                    self._finish(identity, quality, row)
                    self._remove_partial(row)
                    summary["recovered"] += 1
                    continue
                self._set_copy(identity, quality, status="failed", error_code="TARGET_CONFLICT")
                self.store.mark_status(identity, "target_modified", "TARGET_CONFLICT")
                summary["conflicts"] += 1
            else:
                self._remove_partial(row)
                self._set_copy(identity, quality, status="failed", partial="", error_code="INTERRUPTED")
                self.store.mark_status(identity, "pending", "INTERRUPTED")
                summary["retry"] += 1
        return summary

    def verify(self, filters=None):
        summary = {"checked": 0, "available": 0, "missing": 0, "modified": 0}
        identities = [row["event_id"] for row in self.store.iter_rows(filters)]
        for identity in identities:
            _cancelled(self.cancel)
            event = self.store.get(identity)
            relative = event["relative_path"] or event["preview_path"]
            if not relative:
                continue
            is_preview = not event["relative_path"]
            copy = self._copy_row(identity, "preview") if is_preview else None
            expected_size = copy["size"] if copy else event["size"]
            expected_sha = copy["sha256"] if copy else event["sha256"]
            summary["checked"] += 1
            target = checked_child(self.store.folder, relative)
            if not target.exists():
                self.store.mark_status(identity, "target_missing", "TARGET_MISSING")
                summary["missing"] += 1
                continue
            try:
                size, sha = _hash_file(target, self.cancel)
            except BackupError as error:
                if error.code == "CANCELLED":
                    raise
                size, sha = None, None
            if size != expected_size or sha != expected_sha:
                self.store.mark_status(identity, "target_modified", "TARGET_MODIFIED")
                summary["modified"] += 1
            else:
                self.store.mark_status(identity, "preview_only" if is_preview else "backed_up")
                summary["available"] += 1
        return summary
