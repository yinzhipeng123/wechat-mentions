"""Private stdio backup actions; offline operations never authenticate WeChat."""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import shutil
import time
import uuid

from backup_store import (BackupError, ManifestStore, checked_root, checked_child,
                          plain_path, within, _selected_accounts, list_accounts, list_conversations, query_backups, export_backups)
from backup_engine import BackupEngine


def offline(config, cancel=None):
    if cancel and cancel():
        raise BackupError("CANCELLED")
    action = config["action"]
    root = checked_root(config["backupRoot"], (config["sourceRoot"],) if config.get("sourceRoot") else ())
    account_id = config.get("accountId", "")
    filters = config.get("filters") or {}
    if not isinstance(filters, dict):
        raise BackupError("INVALID_FILTER")
    if action == "backup_validate":
        # Root validation is read-only; the first actual copy creates directories.
        ancestor = root
        while not ancestor.exists() and ancestor.parent != ancestor:
            ancestor = ancestor.parent
        if not ancestor.is_dir():
            raise BackupError("INVALID_BACKUP_ROOT")
        if shutil.disk_usage(ancestor).free < 64 * 1024 * 1024:
            raise BackupError("DISK_FULL")
        return {"type": action}
    if action in ("backup_accounts", "backup_catalog"):
        failures = []
        response = {"type": action, "accounts": list_accounts(root, failures), "failures": failures}
        if action == "backup_catalog":
            response["conversations"] = list_conversations(root, account_id)
        return response
    if action == "backup_query":
        return {"type": action, "page": query_backups(root, account_id, filters,
                config.get("page", 1), config.get("pageSize", 100))}
    if action == "backup_export":
        failures = []
        _selected_accounts(root, account_id, failures)
        destination = checked_child(root, "exports/清单_" + time.strftime("%Y%m%d_%H%M%S") + "_" + uuid.uuid4().hex[:8] + ".csv")
        count = export_backups(root, destination, account_id, filters, cancel=cancel)
        return {"type": action, "exportedCount": count, "exportPath": str(destination), "failures": failures}
    if action == "backup_verify":
        summary = {"checked": 0, "available": 0, "missing": 0, "modified": 0}
        failures = []
        for account in _selected_accounts(root, account_id, failures):
            if cancel and cancel():
                raise BackupError("CANCELLED")
            with ManifestStore(root, account["account_id"], require_existing=True) as store:
                result = BackupEngine(store, cancel=cancel).verify(filters)
                for key in summary:
                    summary[key] += result[key]
        return {"type": action, "summary": summary, "failures": failures}
    if action == "backup_retry":
        if not account_id or not config.get("eventId"):
            raise BackupError("ACCOUNT_REQUIRED")
        with ManifestStore(root, account_id, require_existing=True) as store:
            store.request_retry(config["eventId"])
        return {"type": action}
    if action == "backup_directory":
        if not account_id or not config.get("eventId"):
            raise BackupError("ACCOUNT_REQUIRED")
        with ManifestStore(root, account_id, require_existing=True) as store:
            identity = config["eventId"]
            record = store.get(identity)
            if record is None:
                raise BackupError("EVENT_NOT_FOUND")
            BackupEngine(store, cancel=cancel).verify({"event_id": identity})
            record = store.get(identity)
            relative = record.get("relative_path") or record.get("preview_path")
            folder = checked_child(store.folder, relative).parent if relative else store.folder
            while not folder.exists() and folder != store.folder:
                folder = folder.parent
            return {"type": action, "directory": str(folder)}
    raise BackupError("UNKNOWN_ACTION")


def source_signature(storage, sources):
    """Stat hints only; every resumed source read still authenticates its pages."""
    storage = plain_path(storage)
    sources = sorted((plain_path(path) for path in sources), key=lambda path: str(path).lower())
    entries = []
    for path in [*sources, storage / "contact/contact.db", storage / "message/message_resource.db", storage / "hardlink/hardlink.db"]:
        if not within(path, storage) or path == storage:
            raise BackupError("SOURCE_OUTSIDE_ACCOUNT")
        for item in (path, Path(str(path) + "-wal")):
            plain_path(item)
            try:
                info = item.stat()
                # The first 16 bytes are only a database generation hint. They are
                # hashed into the signature and never emitted or persisted raw.
                salt = ""
                if item == path:
                    with item.open("rb") as stream:
                        salt = hashlib.sha256(stream.read(16)).hexdigest()
                entries.append((str(item.relative_to(storage)), info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns, salt))
            except FileNotFoundError:
                entries.append((str(item.relative_to(storage)), None))
    return hashlib.sha256(json.dumps(entries, separators=(",", ":")).encode()).hexdigest()


def should_rescan(store, signature, now=None, source_epoch=None, force_full=False):
    """A metadata hint never suppresses pending downloads or periodic reconciliation."""
    now = int(time.time() if now is None else now)
    if force_full:
        return True
    saved_epoch = store.get_metadata("source_epoch", "")
    if not saved_epoch or (source_epoch is not None and source_epoch != saved_epoch):
        return True
    if signature != store.get_metadata("source_signature", "") or store.has_pending():
        return True
    try:
        last_scan = int(store.get_metadata("last_full_scan", "0"))
    except (ValueError, TypeError):
        return True
    return last_scan <= 0 or now < last_scan or now - last_scan >= 600


def scan(config, snapshots, contacts, resources, hardlinks, epochs, guard, progress):
    from attachment_reader import read_attachments
    from history_worker import account_display_name, source_for
    identity = config["accountId"]
    # Explicit bounded acceptance scans use the production copy path without
    # publishing a checkpoint for unprocessed history. The UI omits this field.
    max_items = config.get("maxItems")
    if max_items is not None and (type(max_items) is not int or not 1 <= max_items <= 100):
        raise BackupError("INVALID_SCAN_LIMIT")
    storage = source_for(Path(config["root"]), identity)
    guard.require_active(force=True)
    result = read_attachments(snapshots, identity, storage.parent, resources, hardlinks,
                              contacts, shard_epochs=epochs, cancel=guard, progress=progress,
                              version=config["version"])
    guard.require_active(force=True)
    name = account_display_name(contacts, identity, guard)
    with ManifestStore(config["backupRoot"], identity, name, source_roots=(config["root"],)) as store:
        engine = BackupEngine(store, cancel=guard)
        engine.recover()
        items = result["items"]
        limited = max_items is not None and len(items) > max_items
        if limited:
            items = items[:max_items]
        for index, (event, resource) in enumerate(items):
            guard.require_active()
            event["account_name"] = name
            engine.process(event, resource)
            progress({"stage": "backup", "current": index + 1, "total": len(items), "complete": index + 1 == len(items)})
        guard.require_active(force=True)
        store.set_metadata("last_checked", int(time.time()))
        store.set_metadata("source_epoch", hashlib.sha256(json.dumps(epochs, sort_keys=True).encode()).hexdigest())
        # Failed/partial sources are intentionally re-read on the next cycle.
        if result.get("complete") and config.get("snapshotComplete") and not limited:
            store.set_metadata("source_signature", config["sourceSignature"])
            store.set_metadata("last_full_scan", int(time.time()))
        counts = dict(store.connection.execute("SELECT status,COUNT(*) FROM events GROUP BY status"))
        failed = sum(counts.get(status, 0) for status in ("failed", "target_modified", "target_missing"))
        backed = counts.get("backed_up", 0)
        total = sum(counts.values())
        return {"accountId": identity, "scanned": len(items), "backedUp": backed,
                "failed": failed, "pending": total - backed - failed,
                "sourceComplete": bool(result.get("complete") and config.get("snapshotComplete") and not limited),
                "limitedScan": limited,
                "totalAvailable": len(result["items"]),
                "readAt": time.strftime("%Y-%m-%d %H:%M:%S")}
