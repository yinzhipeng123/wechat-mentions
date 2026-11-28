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

    def _update_target_events(self, relative, size=None, sha=None, missing=False, error_code=""):
        # Only the current, user-visible reference is affected. An old preview
        # or superseded quality must not downgrade a healthy full backup.
        if not relative:
            return
        rows = self.store.connection.execute(
            "SELECT e.event_id,e.relative_path,e.size,e.sha256,"
            "c.size AS preview_size,c.sha256 AS preview_sha FROM events e "
            "LEFT JOIN copies c ON c.event_id=e.event_id AND c.quality='preview' "
            "WHERE e.relative_path=? OR (e.relative_path='' AND e.preview_path=?)",
            (relative, relative)).fetchall()
        for event in rows:
            preview = not event["relative_path"]
            expected_size = event["preview_size"] if preview else event["size"]
            expected_sha = event["preview_sha"] if preview else event["sha256"]
            if missing:
                status, code = "target_missing", "TARGET_MISSING"
            elif size is not None and size == expected_size and sha == expected_sha:
                status, code = ("preview_only" if preview else "backed_up"), ""
            else:
                status, code = "target_modified", error_code or "TARGET_MODIFIED"
            self.store.connection.execute("UPDATE events SET status=?,error_code=? WHERE event_id=?",
                                          (status, code, event["event_id"]))

    def _sync_target(self, relative, size=None, sha=None, missing=False, error_code=""):
        with self.store.connection:
            self._update_target_events(relative, size, sha, missing, error_code)

    def _inspect_target(self, relative):
        """Hash the real file and refresh every active reference in this account."""
        try:
            target = checked_child(self.store.folder, relative)
            before = _signature(target.stat())
            size, sha = _hash_file(target, self.cancel)
            if before != _signature(plain_path(target).stat()):
                raise BackupError("TARGET_CHANGED")
        except FileNotFoundError:
            self._sync_target(relative, missing=True)
            return None
        except (OSError, BackupError) as error:
            if isinstance(error, BackupError) and error.code == "CANCELLED":
                raise
            self._sync_target(relative, error_code=_error_code(error))
            return None
        self._sync_target(relative, size, sha)
        return {"target": relative, "signature": before, "size": size, "sha256": sha}

    def _duplicate_candidates(self, row, quality):
        for relative in self.store.content_candidates(row["size"], row["sha256"], quality):
            _cancelled(self.cancel)
            candidate = self._inspect_target(relative)
            if candidate and candidate["size"] == row["size"] and candidate["sha256"] == row["sha256"]:
                yield candidate

    def _candidate_unchanged(self, candidate):
        try:
            target = checked_child(self.store.folder, candidate["target"])
            if _signature(target.stat()) == candidate["signature"]:
                return True
        except (OSError, BackupError):
            pass
        # A changed/deleted candidate is never accepted based on a stale digest.
        self._inspect_target(candidate["target"])
        return False

    def _finish(self, identity, quality, row, preserve_current=False, active_publication=False):
        status = "preview_only" if quality == "preview" else "backed_up"
        now = row.get("backup_time") or int(time.time())
        current = self.store.get(identity) if preserve_current else None
        active_publication = active_publication or (current and (current["status"] == "copying" or current["error_code"] == "COMMIT_PENDING"))
        superseded = (current and current["relative_path"]
                      and ((current["quality"] != quality and not active_publication)
                           or (current["status"] == "backed_up" and current["relative_path"] != row["target"])))
        with self.store.connection:
            self.store.connection.execute("UPDATE copies SET status='complete',partial='',backup_time=?,error_code='' WHERE event_id=? AND quality=?", (now, identity, quality))
            if quality == "preview":
                self.store.connection.execute("UPDATE events SET preview_path=?,status=CASE WHEN relative_path<>'' THEN status ELSE 'preview_only' END,quality=CASE WHEN relative_path<>'' THEN quality ELSE 'preview' END,error_code=CASE WHEN relative_path<>'' THEN error_code ELSE '' END WHERE event_id=?", (row["target"], identity))
            elif not superseded:
                self.store.connection.execute("UPDATE events SET status=?,quality=?,relative_path=?,size=?,sha256=?,backup_time=?,error_code='' WHERE event_id=?", (status, quality, row["target"], row["size"], row["sha256"], now, identity))
                self.store.connection.execute("DELETE FROM metadata WHERE key=?", ("retry:" + identity,))
            self._update_target_events(row["target"], row["size"], row["sha256"])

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
        preserve_full = quality == "preview" and bool(existing["relative_path"])
        if preserve_full:
            # A secondary preview task cannot replace the state of the primary
            # full reference, including while copying, failing or cancelling.
            self._inspect_target(existing["relative_path"])
            existing = self.store.get(identity)
            if existing["status"] == "backed_up":
                return existing
        if not resource.get("association_verified"):
            if not preserve_full:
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
            if not preserve_full:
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
                    self._sync_target(old_copy["target"], size, sha)
                    if not preserve_full:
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
                if not preserve_full:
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
            for candidate in self._duplicate_candidates(row, quality):
                self._checkpoint("dedup_candidate")
                if not self._candidate_unchanged(candidate):
                    continue
                # Retain ownership of the original partial until it is gone.
                # If interrupted here, the old ready journal simply retries.
                self._remove_partial(row)
                self._checkpoint("dedup_partial_removed")
                if not self._candidate_unchanged(candidate):
                    raise BackupError("DEDUP_TARGET_CHANGED")
                unshared_target = row["target"]
                self._set_copy(identity, quality, target=candidate["target"], partial="")
                row = self._copy_row(identity, quality)
                self._checkpoint("dedup_journaled")
                if not self._candidate_unchanged(candidate):
                    # The candidate disappeared after publication was planned.
                    # Keep the failed task on its own unused path for retry,
                    # without taking ownership of the shared/modified file.
                    self._set_copy(identity, quality, target=unshared_target)
                    row = self._copy_row(identity, quality)
                    raise BackupError("DEDUP_TARGET_CHANGED")
                self._finish(identity, quality, row)
                self._checkpoint("dedup_committed")
                return self.store.get(identity)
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
                cleanup_pending = False
                try:
                    self._remove_partial(row)
                except (OSError, BackupError):
                    cleanup_pending = True
                target = checked_child(self.store.folder, row["target"])
                if cleanup_pending or (target.exists() and row.get("sha256")):
                    # Keep the durable ready journal for recover().
                    if code == "CANCELLED":
                        raise BackupError(code) from None
                    if not preserve_full:
                        self.store.mark_status(identity, "failed", "CLEANUP_PENDING" if cleanup_pending else "COMMIT_PENDING")
                    return self.store.get(identity)
                self._set_copy(identity, quality, status="failed", partial="", error_code=code)
            status = {"CANCELLED": "cancelled", "SOURCE_CHANGED": "pending", "SOURCE_LENGTH_MISMATCH": "pending", "LENGTH_MISMATCH": "pending", "DEDUP_TARGET_CHANGED": "pending", "TARGET_EXISTS": "target_modified"}.get(code, "failed")
            if code in ("IMAGE_FORMAT_UNSUPPORTED", "WXGF_LAYOUT_UNSUPPORTED", "WXGF_MULTIFRAME_UNSUPPORTED",
                        "WXGF_SIZE_UNSUPPORTED", "IMAGE_DIMENSIONS_UNSUPPORTED", "IMAGE_CONVERTER_UNAVAILABLE"):
                status = "unsupported"
            if isinstance(error, FileNotFoundError):
                status, code = "missing", "LOCAL_COPY_UNAVAILABLE"
            if not preserve_full:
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
            initial_event = self.store.get(identity)
            active_publication = initial_event["status"] == "copying" or initial_event["error_code"] == "COMMIT_PENDING"
            if target.exists():
                candidate = self._inspect_target(row["target"])
                if candidate and row["sha256"] and candidate["size"] == row["size"] and candidate["sha256"] == row["sha256"]:
                    self._remove_partial(row)
                    self._finish(identity, quality, row, preserve_current=True, active_publication=active_publication)
                    summary["recovered"] += 1
                    continue
                self._remove_partial(row)
                self._set_copy(identity, quality, status="failed", partial="", error_code="TARGET_CONFLICT")
                current = self.store.get(identity)
                if not current["relative_path"] or current["relative_path"] == row["target"]:
                    self.store.mark_status(identity, "target_modified", "TARGET_CONFLICT")
                summary["conflicts"] += 1
            else:
                self._sync_target(row["target"], missing=True)
                self._remove_partial(row)
                self._set_copy(identity, quality, status="failed", partial="", error_code="INTERRUPTED")
                current = self.store.get(identity)
                if not current["relative_path"] or current["relative_path"] == row["target"]:
                    self.store.mark_status(identity, "pending", "INTERRUPTED")
                summary["retry"] += 1
        return summary

    def verify(self, filters=None):
        summary = {"checked": 0, "available": 0, "missing": 0, "modified": 0}
        identities = [row["event_id"] for row in self.store.iter_rows(filters)]
        inspected = set()
        for identity in identities:
            _cancelled(self.cancel)
            event = self.store.get(identity)
            relative = event["relative_path"] or event["preview_path"]
            if not relative:
                continue
            summary["checked"] += 1
            if relative not in inspected:
                self._inspect_target(relative)
                inspected.add(relative)
            current = self.store.get(identity)
            if current["status"] == "target_missing":
                summary["missing"] += 1
            elif current["status"] == "target_modified":
                summary["modified"] += 1
            else:
                summary["available"] += 1
        return summary
