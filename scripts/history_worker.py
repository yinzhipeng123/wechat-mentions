"""Private local stdio worker. Chat records go only to the parent desktop UI.

--validate-only suppresses record bodies/names and emits anonymous acceptance
counts for development. No MCP service, network endpoint or key file exists.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import sqlite3
import sys
import tempfile
import threading
import time
from contextlib import closing

from account_identity import current_username, discover_accounts, message_sources, _plain_path
from passive_key import recover, ProbeError, ProbeCancelled
from sqlcipher_snapshot import snapshot_database, SnapshotError

VERIFIED_VERSIONS = frozenset(("4.2.0.53", "4.2.1.56", "4.2.1.57"))
SUPPORTED_VERSIONS = VERIFIED_VERSIONS
_SUPPORTED_VERSION_RE = re.compile(r"^(?:[4-9]|[1-9][0-9]+)\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$")
_VERSION_FOLDER_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){2,3}$")


def is_supported_version(version) -> bool:
    return isinstance(version, str) and bool(_SUPPORTED_VERSION_RE.fullmatch(version))


class WorkerCancelled(ProbeCancelled):
    """One non-sensitive cancellation contract for all worker stages."""

    def __init__(self, code="CANCELLED"):
        self.code = code
        super().__init__(code)


class ReadGuard:
    """Cache identity checks briefly, but latch any loss/change until abort.

    The initial identity is supplied by the caller; it must still be checked
    against a live process key. No identity value is exposed in this object's
    representation, exceptions, or progress messages.
    """

    def __init__(self, root, identity, cancellation, *, identity_reader=None, clock=None, interval=1.0):
        self._root = root
        self._identity = identity
        self._cancellation = cancellation
        self._read_identity = identity_reader or current_username
        self._clock = clock or time.monotonic
        self._interval = max(0.0, interval)
        self._last_check = float("-inf")
        self.reason = None

    def __call__(self, *, force=False):
        if self.reason is not None:
            return True
        if self._cancellation.is_set():
            self.reason = "CANCELLED"
            return True
        now = self._clock()
        if force or now - self._last_check >= self._interval:
            self._last_check = now
            try:
                observed = self._read_identity(self._root)
            except (OSError, ValueError):
                observed = None
            if not observed:
                self.reason = "ACCOUNT_UNKNOWN"
            elif observed != self._identity:
                self.reason = "ACCOUNT_CHANGED"
        return self.reason is not None

    def require_active(self, *, force=False):
        if self(force=force):
            raise WorkerCancelled(self.reason)


def process_start_ticks(pid):
    """Return a live process creation time in .NET ticks, using query access only."""
    if os.name != "nt":
        return None
    import ctypes
    from ctypes import wintypes
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.GetProcessTimes.argtypes = (wintypes.HANDLE,) + (ctypes.POINTER(wintypes.FILETIME),) * 4
    kernel.GetProcessTimes.restype = wintypes.BOOL
    kernel.GetExitCodeProcess.argtypes = (wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD))
    kernel.GetExitCodeProcess.restype = wintypes.BOOL
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    kernel.CloseHandle.restype = wintypes.BOOL
    handle = kernel.OpenProcess(0x1000, False, int(pid))
    if not handle:
        return None
    try:
        times = [wintypes.FILETIME() for _ in range(4)]
        status = wintypes.DWORD()
        if not kernel.GetProcessTimes(handle, *(ctypes.byref(value) for value in times)):
            return None
        if not kernel.GetExitCodeProcess(handle, ctypes.byref(status)) or status.value != 259:
            return None
        return ((times[0].dwHighDateTime << 32) | times[0].dwLowDateTime) + 504911232000000000
    finally:
        kernel.CloseHandle(handle)


def selected_source_state(root, identity):
    storage = source_for(root, identity)
    folder = storage.parent
    info = folder.stat()
    sources = message_sources(storage)
    if not sources:
        raise ValueError("NO_MESSAGE_DATABASE")
    with sources[0].open("rb") as stream:
        salt = stream.read(16)
    if len(salt) != 16:
        raise ValueError("INVALID_ACCOUNT_SOURCE")
    return str(folder), info.st_dev, info.st_ino, str(sources[0]), salt


class SelectedAccountGuard(ReadGuard):
    """Bind an explicit selection to its source and authenticated process.

    Global last-login metadata is deliberately irrelevant to this mode. State
    and process checks remain cached for row loops and forced at read boundaries.
    """
    def __init__(self, root, identity, cancellation, *, source_reader=None,
                 process_reader=None, clock=None, interval=1.0):
        self._source_reader = source_reader or selected_source_state
        self._process_reader = process_reader or process_start_ticks
        self._selected_identity = identity
        self._bound_process = None
        state = self._source_reader(root, identity)
        super().__init__(root, state, cancellation, identity_reader=self._observed_state,
                         clock=clock, interval=interval)

    def _observed_state(self, root):
        state = self._source_reader(root, self._selected_identity)
        if self._bound_process is not None:
            pid, started = self._bound_process
            if self._process_reader(pid) != started:
                return None
        return state

    def __call__(self, *, force=False):
        result = super().__call__(force=force)
        if self.reason == "ACCOUNT_UNKNOWN":
            self.reason = "ACCOUNT_CHANGED"
        return result

    def bind_process(self, pid, started):
        if started is None:
            raise WorkerCancelled("ACCOUNT_CHANGED")
        self._bound_process = int(pid), int(started)
        self.require_active(force=True)


def _propagate_cancellation(error, guard):
    if guard() or isinstance(error, ProbeCancelled) or getattr(error, "code", None) == "CANCELLED":
        raise WorkerCancelled(guard.reason or "CANCELLED") from None


def _read_guarded(reader, *args, guard, **kwargs):
    try:
        return reader(*args, cancel=guard, **kwargs)
    except Exception as error:
        _propagate_cancellation(error, guard)
        raise


def emit(value):
    print(json.dumps(value, ensure_ascii=True, separators=(",", ":")), flush=True)


def source_for(root, identity):
    candidates = [Path(account["folder"]) / "db_storage" for account in discover_accounts(root)
                  if account["id"] == identity]
    if len(candidates) != 1:
        raise ValueError("ACCOUNT_SOURCE_AMBIGUOUS")
    return candidates[0]


def account_display_name(contact_path, identity, guard):
    """Read only the selected account's own contact row into the UI result."""
    guard.require_active()
    if contact_path is None:
        return identity
    try:
        with closing(sqlite3.connect(Path(contact_path).as_uri() + "?mode=ro&immutable=1", uri=True)) as connection:
            connection.set_progress_handler(lambda: 1 if guard() else 0, 1000)
            columns = {row[1] for row in connection.execute('PRAGMA table_info("contact")')}
            username = "username" if "username" in columns else "user_name" if "user_name" in columns else None
            displays = [name for name in ("remark", "nick_name") if name in columns]
            if username and displays:
                sql = 'SELECT ' + ','.join('"' + name + '"' for name in displays) + ' FROM "contact" WHERE "' + username + '"=? LIMIT 1'
                row = connection.execute(sql, (identity,)).fetchone()
                if row:
                    label = next((value.strip() for value in row if isinstance(value, str) and value.strip() and len(value) < 4096), None)
                    if label:
                        guard.require_active()
                        return label
    except (sqlite3.Error, OSError):
        guard.require_active(force=True)
    return identity


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--validate-only", action="store_true")
    args = parser.parse_args()
    config = json.loads(sys.stdin.readline())
    if str(config.get("action", "")).startswith("backup_") and config["action"] != "backup_scan":
        from backup_worker import offline
        from backup_store import BackupError
        cancellation = threading.Event()
        def offline_commands():
            for line in sys.stdin:
                if line.strip() == "cancel":
                    cancellation.set()
                    return
            cancellation.set()
        threading.Thread(target=offline_commands, daemon=True).start()
        try:
            emit(offline(config, cancellation.is_set))
            return 0
        except BackupError as error:
            emit({"type": "error", "code": error.code})
            return 2
    root = Path(config["root"]).resolve(strict=True)
    if config.get("action") == "accounts":
        accounts = discover_accounts(root)
        default = current_username(root)
        if default not in {account["id"] for account in accounts}:
            default = accounts[0]["id"] if accounts else None
        emit({"type": "accounts", "accounts": accounts, "defaultAccountId": default})
        return 0
    from history_reader import read_history
    if not is_supported_version(config.get("version")):
        emit({"type": "error", "code": "UNSUPPORTED_VERSION"})
        return 2
    explicit = "accountId" in config
    if config.get("action") == "communication_summary" and not explicit:
        emit({"type": "error", "code": "ACCOUNT_REQUIRED"})
        return 2
    identity = config.get("accountId") if explicit else current_username(root)
    if not isinstance(identity, str) or not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", identity):
        emit({"type": "error", "code": "ACCOUNT_UNKNOWN"})
        return 2
    try:
        storage = source_for(root, identity)
        sources = message_sources(storage)
    except (ValueError, OSError):
        emit({"type": "error", "code": "ACCOUNT_UNKNOWN"})
        return 2
    if not sources:
        emit({"type": "error", "code": "NO_MESSAGE_DATABASE"})
        return 2
    cancellation = threading.Event()
    def read_commands():
        for line in sys.stdin:
            if line.strip() == "cancel":
                cancellation.set()
                return
        # Parent disconnected: do not continue processing in the background.
        cancellation.set()
    threading.Thread(target=read_commands, daemon=True).start()
    cancelled = (SelectedAccountGuard(root, identity, cancellation) if explicit
                 else ReadGuard(root, identity, cancellation))
    # Do not rely on the earlier discovery read; files/commands may have changed.
    cancelled.require_active(force=True)
    def progress(event):
        now = time.monotonic()
        if now - progress.last < 1 and not event.get("complete"):
            return
        progress.last = now
        safe = {key: value for key, value in event.items()
                if isinstance(value, (int, float, bool)) and key not in ("key", "pid")}
        emit({"type": "progress", "stage": event.get("stage", "reading"), **safe})
    progress.last = 0.0
    key = None
    source_pid = 0
    with sources[0].open("rb") as stream:
        page = stream.read(4096)
    # C# enumerates only the verified version of Weixin.exe with Weixin.dll.
    # Most recently started first; every candidate still requires a page MAC match.
    for process in config["processes"][:4]:
        cancelled.require_active()
        dll = Path(process["dll"])
        if dll.name.lower() != "weixin.dll":
            continue
        if _VERSION_FOLDER_RE.fullmatch(dll.parent.name) and dll.parent.name != config["version"]:
            continue
        started = process_start_ticks(int(process["pid"])) if explicit else None
        if explicit and (started is None or (process.get("Started") is not None and process["Started"] != started)):
            continue
        try:
            key = recover(int(process["pid"]), page, dll, progress=progress, cancel=cancelled)
        except ProbeError as error:
            _propagate_cancellation(error, cancelled)
            continue
        if key:
            source_pid = int(process["pid"])
            if explicit:
                cancelled.bind_process(source_pid, started)
            break
    if not key:
        emit({"type": "error", "code": "KEY_NOT_AVAILABLE"})
        return 2
    cancelled.require_active(force=True)
    source_signature_before = None
    if config.get("action") == "backup_scan":
        from backup_worker import source_signature, should_rescan
        from backup_store import ManifestStore, list_accounts
        from backup_engine import BackupEngine
        source_signature_before = source_signature(storage, sources)
        existing = any(item["account_id"] == identity for item in list_accounts(config["backupRoot"]))
        if existing:
            with ManifestStore(config["backupRoot"], identity, source_roots=(root,), require_existing=True) as store:
                BackupEngine(store, cancel=cancelled).recover()
                if not should_rescan(store, source_signature_before, force_full=config.get("forceFullScan", False)):
                    # We still authenticated this account/process above. The hint
                    # only skips unchanged metadata between full reconciliations.
                    cancelled.require_active(force=True)
                    store.set_metadata("last_checked", int(time.time()))
                    counts = dict(store.connection.execute("SELECT status,COUNT(*) FROM events GROUP BY status"))
                    backed = counts.get("backed_up", 0)
                    failed = sum(counts.get(state, 0) for state in ("failed", "target_modified", "target_missing"))
                    emit({"type": "backup_scan", "summary": {"accountId": identity, "sourcePid": source_pid,
                          "scanned": 0, "backedUp": backed, "failed": failed,
                          "pending": sum(counts.values()) - backed - failed,
                          "filesRead": 0, "filesTotal": len(sources), "usedCache": True,
                          "sourceComplete": True,
                          "readAt": time.strftime("%Y-%m-%d %H:%M:%S")}})
                    return 0
    failures = []
    snapshots = []
    metadata = []
    shard_epochs = {}
    # Private per-user temporary storage, removed on success, failure or cancel.
    temp_parent = Path(os.environ["LOCALAPPDATA"]) / "WechatMentions" / "work"
    temp_parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="read-", dir=temp_parent) as directory:
        temporary = Path(directory)
        for index, source in enumerate(sources):
            cancelled.require_active()
            emit({"type": "progress", "stage": "snapshot", "current": index + 1, "total": len(sources)})
            destination = temporary / source.name
            try:
                information = snapshot_database(source, key, destination, cancel=cancelled)
                snapshots.append(destination)
                metadata.append(information)
                shard_epochs[source.name] = information["source_epoch"]
            except SnapshotError as error:
                _propagate_cancellation(error, cancelled)
                failures.append({"code": error.code, "shard": source.name})
        if not snapshots:
            emit({"type": "error", "code": "NO_READABLE_SNAPSHOT"})
            return 2
        contact_source = storage / "contact" / "contact.db"
        contacts = None
        if contact_source.is_file():
            try:
                if (not _plain_path(contact_source.parent) or not _plain_path(contact_source)
                        or contact_source.parent.resolve(strict=True).parent != storage
                        or contact_source.resolve(strict=True).parent != contact_source.parent):
                    raise SnapshotError("INVALID_ACCOUNT_SOURCE")
                contacts = temporary / "contact.db"
                snapshot_database(contact_source, key, contacts, cancel=cancelled)
            except SnapshotError as error:
                _propagate_cancellation(error, cancelled)
                contacts = None
                failures.append({"code": error.code, "shard": "contact"})
        if config.get("action") == "backup_scan":
            from backup_worker import scan, source_signature
            from backup_store import BackupError
            extra = {}
            for name, relative in (("resources", "message/message_resource.db"), ("hardlinks", "hardlink/hardlink.db")):
                extra_source = storage / relative
                extra[name] = None
                try:
                    if (not _plain_path(extra_source.parent) or not _plain_path(extra_source)
                            or extra_source.parent.resolve(strict=True).parent != storage
                            or extra_source.resolve(strict=True).parent != extra_source.parent):
                        raise SnapshotError("INVALID_ACCOUNT_SOURCE")
                    destination = temporary / (name + ".db")
                    snapshot_database(extra_source, key, destination, cancel=cancelled)
                    extra[name] = destination
                except (SnapshotError, OSError) as error:
                    _propagate_cancellation(error, cancelled)
                    failures.append({"code": getattr(error, "code", "SOURCE_MISSING"), "shard": name})
            config["snapshotComplete"] = (not failures and len(snapshots) == len(sources)
                                           and source_signature_before == source_signature(storage, sources))
            config["sourceSignature"] = source_signature_before
            try:
                summary = scan(config, snapshots, contacts, extra["resources"], extra["hardlinks"],
                               shard_epochs, cancelled, progress)
            except BackupError as error:
                _propagate_cancellation(error, cancelled)
                emit({"type": "error", "code": error.code})
                return 2
            cancelled.require_active(force=True)
            summary.update(sourcePid=source_pid, filesRead=len(snapshots), filesTotal=len(sources))
            emit({"type": "backup_scan", "summary": summary})
            return 0
        if config.get("action") == "communication_summary":
            from communication_reader import read_communication
            read_at = int(time.time())
            result = _read_guarded(read_communication, snapshots, identity, contacts, guard=cancelled,
                                   progress=progress, shard_epochs=shard_epochs, now=read_at)
            cancelled.require_active(force=True)
            if result.get("accountId") != identity:
                raise WorkerCancelled("ACCOUNT_CHANGED")
            result["failures"].extend(failures)
            result["coverage"]["filesTotal"] = len(sources)
            result["coverage"]["complete"] = bool(result["coverage"]["complete"] and not failures)
            result["sourcePid"] = source_pid
            result["readAt"] = read_at
            result["accountName"] = account_display_name(contacts, identity, cancelled)
            cancelled.require_active(force=True)
            if args.validate_only:
                emit({"type": "communication_validation", "recordCount": len(result["records"]),
                      "coverage": result["coverage"], "failures": result["failures"],
                      "identityBound": result["accountId"] == identity,
                      "plaintextWillBeRemoved": True, "keyPersisted": False})
            else:
                emit({"type": "communication_summary", "data": result})
            return 0
        result = _read_guarded(read_history, snapshots, identity, contacts, guard=cancelled, progress=progress,
                               shard_epochs=shard_epochs)
        cancelled.require_active(force=True)
        if result.get("accountId") != identity:
            raise WorkerCancelled("ACCOUNT_CHANGED")
        result["failures"].extend(failures)
        result["complete"] = bool(result["complete"] and not failures)
        if "replyCoverage" in result:
            result["replyCoverage"]["shardsTotal"] = len(sources)
            result["replyCoverage"]["complete"] = bool(result["replyCoverage"]["complete"] and not failures)
        result["sourcePid"] = source_pid
        result["filesRead"] = len(snapshots)
        result["filesTotal"] = len(sources)
        result["readAt"] = time.strftime("%Y-%m-%d %H:%M:%S")
        result["sourceVersion"] = config["version"]
        result["accountName"] = account_display_name(contacts, identity, cancelled)
        if args.validate_only:
            # Re-read the same static snapshots to verify deterministic identity and dedup.
            again = _read_guarded(read_history, snapshots, identity, contacts, guard=cancelled, shard_epochs=shard_epochs)
            stable = [r["id"] for r in result["records"]] == [r["id"] for r in again["records"]]
            schema = []
            connection = sqlite3.connect(snapshots[0].as_uri() + "?mode=ro&immutable=1", uri=True)
            try:
                table = connection.execute("SELECT name FROM sqlite_schema WHERE type='table' AND name GLOB 'Msg_*' LIMIT 1").fetchone()
                if table and re.fullmatch(r"Msg_[a-fA-F0-9]+", table[0]):
                    schema = [row[1] for row in connection.execute('PRAGMA table_info("' + table[0] + '")')]
            finally:
                connection.close()
            cancelled.require_active(force=True)
            emit({"type": "validation", "counts": result["counts"], "recordCount": len(result["records"]),
                  "filesRead": len(snapshots), "filesTotal": len(sources), "groups": len(result["groups"]),
                  "complete": result["complete"], "failures": result["failures"], "repeatIdsStable": stable,
                  "identityBound": result["accountId"] == identity,
                  "accountNameAvailable": result["accountName"] != identity,
                  "distinctIds": len({record["id"] for record in result["records"]}),
                  "messageColumns": schema, "plaintextWillBeRemoved": True, "keyPersisted": False})
        else:
            cancelled.require_active(force=True)
            emit({"type": "result", "data": result})
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stdin.reconfigure(encoding="utf-8")
    try:
        raise SystemExit(main())
    except (ProbeCancelled, KeyboardInterrupt) as error:
        emit({"type": "cancelled", "code": getattr(error, "code", "CANCELLED")})
        raise SystemExit(3)
    except Exception as error:
        # Never include exception text: SQLite and paths can contain private data.
        emit({"type": "error", "code": "READ_FAILED", "errorType": type(error).__name__})
        raise SystemExit(1)
