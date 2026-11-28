"""Account-scoped, offline attachment manifests. No WeChat credentials or I/O."""
from __future__ import annotations

import csv
import hashlib
import heapq
import itertools
import json
import os
from pathlib import Path
import re
import sqlite3
import stat
import time
import uuid
from datetime import datetime, timezone, timedelta

DEFAULT_ROOT = r"D:\WeChatMentionsBackup"
SCHEMA_VERSION = 1
TIMEZONE = timezone(timedelta(hours=8))
STATUSES = {"discovered", "pending", "missing", "preview_only", "unsupported", "ambiguous",
            "copying", "backed_up", "failed", "target_missing", "target_modified", "cancelled"}
QUALITIES = {"original", "complete-compressed", "preview", "unknown"}

# Keep these display labels in sync with BackupText in src/BackupModels.cs.
# SQL identifiers are fixed here; user input is always bound as a value.
COLUMN_FILTER_FIELDS = {
    "account": ("account_name", "account_id"),
    "conversation": ("conversation_name", "conversation_id"),
    "sender": ("sender_name", "sender_id"),
    "recipient": ("recipient_name", "recipient_id"),
    "direction": ("direction", "NULL"),
    "timestamp": ("timestamp", "NULL"),
    "original_name": ("original_name", "NULL"),
    "kind": ("kind", "NULL"),
    "quality": ("quality", "NULL"),
    "status": ("status", "NULL"),
}
COLUMN_STATUS_TEXT = {
    "discovered": "已发现", "pending": "等待本机下载", "waiting_download": "等待本机下载",
    "missing": "本机副本缺失", "source_missing": "本机副本缺失", "preview_only": "仅有缩略图",
    "unsupported": "格式不支持", "ambiguous": "来源关联不明", "copying": "正在保存",
    "backed_up": "已备份", "failed": "备份失败", "target_missing": "备份文件缺失",
    "target_modified": "备份文件已改动", "conflict": "备份文件已改动", "cancelled": "已暂停，等待继续",
}
COLUMN_QUALITY_TEXT = {
    "original": "消息原件", "complete-compressed": "完整压缩图片",
    "complete_compressed": "完整压缩图片", "preview": "缩略图",
}


def _column_contains(column, value, identity, needle):
    """Search exactly the text shown in a ledger cell, before SQL pagination."""
    if column in ("account", "conversation", "sender", "recipient"):
        text = value or (str(identity) + "（名称未知）" if identity else "未知")
    elif column == "timestamp":
        try:
            text = datetime.fromtimestamp(value).strftime("%Y-%m-%d %H:%M:%S") if value is not None else "时间未知"
        except (ValueError, OverflowError, OSError, TypeError):
            text = "时间未知"
    elif column == "original_name":
        text = value or "原名未提供"
    elif column == "direction":
        text = {"sent": "发送", "received": "接收"}.get(value, "方向未知")
    elif column == "kind":
        text = {"file": "文件", "photo": "照片"}.get(value, "类别未知")
    elif column == "quality":
        text = COLUMN_QUALITY_TEXT.get(value, "未取得完整副本")
    elif column == "status":
        text = COLUMN_STATUS_TEXT.get(value, "状态未知")
    else:
        return False
    return needle in str(text).casefold()


class BackupError(Exception):
    def __init__(self, code):
        self.code = code
        super().__init__(code)


def digest(*parts):
    return hashlib.sha256(json.dumps(parts, ensure_ascii=True, separators=(",", ":")).encode()).hexdigest()


def safe_name(value, fallback="未知", limit=40):
    value = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", str(value or "")).strip().rstrip(". ")
    value = value[:limit].rstrip(". ") or fallback
    if value.split(".")[0].upper() in {"CON", "PRN", "AUX", "NUL", *["COM%d" % n for n in range(1, 10)], *["LPT%d" % n for n in range(1, 10)]}:
        value = "_" + value
    return value


def plain_path(path):
    """Reject all existing symlinks/junctions, including ancestors of the root."""
    path = Path(os.path.abspath(str(path)))
    for part in (path, *path.parents):
        try:
            info = part.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise BackupError("UNSAFE_LINK")
    return path


def within(path, root):
    try:
        return os.path.commonpath((os.path.normcase(str(path)), os.path.normcase(str(root)))) == os.path.normcase(str(root))
    except ValueError:
        return False


def checked_root(root, source_roots=()):
    if not Path(root).is_absolute():
        raise BackupError("BACKUP_ROOT_NOT_ABSOLUTE")
    if os.name == "nt" and (not re.match(r"^[A-Za-z]:[\\/]", str(root)) or len(str(root).rstrip("\\/")) <= 2):
        raise BackupError("BACKUP_ROOT_NOT_LOCAL_DIRECTORY")
    result = plain_path(root)
    if len(str(result)) > 150:
        raise BackupError("BACKUP_ROOT_TOO_LONG")
    for source in source_roots:
        if within(result, plain_path(source)):
            raise BackupError("BACKUP_INSIDE_WECHAT")
    return result


def checked_child(root, relative):
    value = str(relative)
    if not value or Path(value).is_absolute() or re.match(r"^[A-Za-z]:", value):
        raise BackupError("UNSAFE_PATH")
    if any(part in ("..", "") for part in value.replace("\\", "/").split("/")):
        raise BackupError("UNSAFE_PATH")
    result = plain_path(Path(root) / value)
    if not within(result, plain_path(root)) or result == Path(root):
        raise BackupError("UNSAFE_PATH")
    return result


FIELDS = ("account_id", "account_name", "conversation_id", "conversation_name", "conversation_type",
          "message_id", "identity_scope", "attachment_id", "sender_id", "sender_name", "recipient_id",
          "recipient_name", "recipient_type", "direction", "timestamp", "original_name", "kind")


def normalized_event(event, account_id):
    out = {key: event.get(key, "") for key in FIELDS}
    if out["account_id"] != account_id:
        raise BackupError("ACCOUNT_MISMATCH")
    for key in FIELDS:
        if key == "timestamp":
            value = out[key]
            out[key] = int(value) if isinstance(value, (float, int)) and 0 < value < 253402214400 else None
        else:
            out[key] = str(out[key] or "")[:4096]
    if not all(out[key] for key in ("account_id", "conversation_id", "message_id", "attachment_id")):
        raise BackupError("INCOMPLETE_IDENTITY")
    if out["kind"] not in ("file", "photo"):
        raise BackupError("UNSUPPORTED_ATTACHMENT")
    if out["direction"] not in ("sent", "received", "unknown"):
        out["direction"] = "unknown"
    if out["conversation_type"] not in ("private", "group"):
        out["conversation_type"] = "unknown"
    if out["conversation_type"] == "group":
        out["recipient_id"] = out["conversation_id"]
        out["recipient_name"] = out["conversation_name"]
        out["recipient_type"] = "group"
    return out


def event_identity(event):
    return digest(event["account_id"], event["conversation_id"], event["message_id"],
                  event.get("identity_scope", ""), event["attachment_id"])


def _connect(path, readonly=False):
    plain_path(path)
    for suffix in ("-journal", "-wal", "-shm"):
        plain_path(str(path) + suffix)
    if readonly:
        connection = sqlite3.connect(Path(path).as_uri() + "?mode=ro", uri=True, timeout=10)
    else:
        connection = sqlite3.connect(str(path), timeout=10)
    connection.row_factory = sqlite3.Row
    connection.create_function("wm_column_contains", 4, _column_contains)
    connection.execute("PRAGMA foreign_keys=ON")
    connection.execute("PRAGMA busy_timeout=10000")
    if readonly:
        connection.execute("PRAGMA query_only=ON")
    return connection


def _metadata(path):
    connection = _connect(path, True)
    try:
        if connection.execute("PRAGMA user_version").fetchone()[0] != SCHEMA_VERSION:
            raise BackupError("UNSUPPORTED_MANIFEST_VERSION")
        required = {
            "events": {"event_id", *FIELDS, "name_snapshot", "conversation_snapshot", "timezone", "status", "quality", "relative_path", "preview_path", "size", "sha256", "backup_time", "last_seen", "error_code"},
            "copies": {"event_id", "quality", "status", "target", "partial", "size", "sha256", "backup_time", "error_code"},
            "conversations": {"conversation_id", "folder"},
            "metadata": {"key", "value"},
        }
        for table, columns in required.items():
            actual = {row[1] for row in connection.execute("PRAGMA table_info(" + table + ")")}
            if not columns.issubset(actual):
                raise BackupError("MANIFEST_UNAVAILABLE")
        return dict(connection.execute("SELECT key,value FROM metadata"))
    finally:
        connection.close()


def list_accounts(root=DEFAULT_ROOT, failures=None):
    root = checked_root(root)
    if not root.exists():
        return []
    result = []
    for folder in sorted(root.iterdir()):
        if not folder.is_dir() or not re.search(r"_[0-9a-f]{16}$", folder.name):
            continue
        try:
            plain_path(folder)
            path = folder / "manifest.sqlite3"
            if not path.exists():
                continue
            meta = _metadata(path)
            identity = meta.get("account_id", "")
            if not identity or not folder.name.endswith("_" + digest(identity)[:16]):
                raise BackupError("MANIFEST_ACCOUNT_MISMATCH")
            last_checked = int(meta.get("last_checked", "0"))
        except (BackupError, OSError, sqlite3.DatabaseError, ValueError) as error:
            if failures is not None:
                failures.append({"account_suffix": folder.name[-16:], "code": error.code if isinstance(error, BackupError) else "MANIFEST_UNAVAILABLE"})
            continue
        result.append({"account_id": identity, "account_name": meta.get("account_name", ""),
                       "folder": folder.name, "last_checked": last_checked})
    return result


def _selected_accounts(root, account_id="", failures=None):
    errors = failures if failures is not None else []
    accounts = [item for item in list_accounts(root, errors) if not account_id or item["account_id"] == account_id]
    if account_id and any(item["account_suffix"] == digest(account_id)[:16] for item in errors):
        raise BackupError("MANIFEST_UNAVAILABLE")
    return accounts


class ManifestStore:
    def __init__(self, root, account_id, account_name="", source_roots=(), create=True, require_existing=False):
        self.root = checked_root(root, source_roots)
        self.account_id = str(account_id)
        if not self.account_id:
            raise BackupError("ACCOUNT_REQUIRED")
        self.readonly = not create
        # Opening B must not inspect A's manifest. A damaged/unsupported account
        # remains untouched and cannot prevent another configured account working.
        suffix = "_" + digest(self.account_id)[:16]
        matches = [folder for folder in self.root.iterdir() if folder.is_dir() and folder.name.endswith(suffix)] if self.root.exists() else []
        if len(matches) > 1:
            raise BackupError("DUPLICATE_ACCOUNT_MANIFEST")
        if matches:
            self.folder = checked_child(self.root, matches[0].name)
        elif not create or require_existing:
            raise BackupError("MANIFEST_NOT_FOUND")
        else:
            self.folder = checked_child(self.root, safe_name(account_name, "账号", 24) + "_" + digest(self.account_id)[:16])
            self.folder.mkdir(parents=True, exist_ok=True)
            plain_path(self.folder)
        self.path = self.folder / "manifest.sqlite3"
        existed = self.path.exists()
        if require_existing and not existed:
            raise BackupError("MANIFEST_NOT_FOUND")
        if existed:
            meta = _metadata(self.path)
            if meta.get("account_id") != self.account_id:
                raise BackupError("MANIFEST_ACCOUNT_MISMATCH")
        self.connection = _connect(self.path, not create)
        try:
            if not existed:
                self._initialize(account_name)
            if create:
                # Optional indexes keep schema 1 and existing successful copies
                # intact. Read-only catalog/query operations never migrate data.
                with self.connection:
                    self.connection.execute("CREATE INDEX IF NOT EXISTS copies_content ON copies(size,sha256,status)")
                    self.connection.execute("CREATE INDEX IF NOT EXISTS events_target ON events(relative_path)")
                    self.connection.execute("CREATE INDEX IF NOT EXISTS events_preview ON events(preview_path)")
            if create and account_name:
                self.set_metadata("account_name", account_name)
        except BaseException:
            self.close()
            raise

    def _initialize(self, account_name):
        if self.connection.execute("SELECT COUNT(*) FROM sqlite_master").fetchone()[0]:
            raise BackupError("UNRECOGNIZED_MANIFEST")
        with self.connection:
            self.connection.execute("CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL)")
            columns = ",".join(key + (" INTEGER" if key == "timestamp" else " TEXT NOT NULL") for key in FIELDS)
            self.connection.execute("CREATE TABLE events(event_id TEXT PRIMARY KEY," + columns + ",name_snapshot TEXT NOT NULL,conversation_snapshot TEXT NOT NULL,timezone TEXT NOT NULL,status TEXT NOT NULL,quality TEXT NOT NULL DEFAULT 'unknown',relative_path TEXT NOT NULL DEFAULT '',preview_path TEXT NOT NULL DEFAULT '',size INTEGER,sha256 TEXT NOT NULL DEFAULT '',backup_time INTEGER,last_seen INTEGER NOT NULL,error_code TEXT NOT NULL DEFAULT '')")
            self.connection.execute("CREATE INDEX events_time ON events(timestamp DESC,event_id)")
            self.connection.execute("CREATE INDEX events_filter ON events(conversation_id,direction,kind,status)")
            self.connection.execute("CREATE TABLE conversations(conversation_id TEXT PRIMARY KEY,folder TEXT NOT NULL)")
            self.connection.execute("CREATE TABLE copies(event_id TEXT NOT NULL REFERENCES events(event_id),quality TEXT NOT NULL,status TEXT NOT NULL,target TEXT NOT NULL,partial TEXT NOT NULL DEFAULT '',size INTEGER,sha256 TEXT NOT NULL DEFAULT '',backup_time INTEGER,error_code TEXT NOT NULL DEFAULT '',PRIMARY KEY(event_id,quality))")
            self.connection.executemany("INSERT INTO metadata VALUES(?,?)", (("account_id", self.account_id), ("account_name", str(account_name or "")), ("created", str(int(time.time())))))
            self.connection.execute("PRAGMA user_version=1")

    def close(self):
        if self.connection is not None:
            self.connection.close()
            self.connection = None

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def set_metadata(self, key, value):
        if key not in ("account_name", "last_checked", "source_epoch", "source_signature", "last_full_scan", "last_error"):
            raise BackupError("INVALID_METADATA")
        text = str(value)
        if key in ("source_epoch", "source_signature") and text and not re.fullmatch(r"[0-9a-fA-F]{16,128}", text):
            raise BackupError("INVALID_SOURCE_DIGEST")
        if key in ("last_checked", "last_full_scan") and not re.fullmatch(r"[0-9]{1,15}", text):
            raise BackupError("INVALID_CHECKPOINT_TIME")
        with self.connection:
            self.connection.execute("INSERT OR REPLACE INTO metadata VALUES(?,?)", (key, text[:4096]))

    def get_metadata(self, key=None, default=None):
        if key is None:
            return {row[0]: row[1] for row in self.connection.execute("SELECT key,value FROM metadata") if not row[0].startswith("retry:")}
        row = self.connection.execute("SELECT value FROM metadata WHERE key=?", (str(key),)).fetchone()
        return row[0] if row else default

    def has_pending(self):
        return self.connection.execute("SELECT 1 FROM events WHERE status <> 'backed_up' LIMIT 1").fetchone() is not None

    def request_retry(self, identity):
        """Persist one account-bound request; actual copy requires fresh source auth."""
        row = self.get(identity)
        if row is None:
            raise BackupError("BACKUP_RECORD_NOT_FOUND")
        if row["status"] != "backed_up":
            with self.connection:
                self.connection.execute("INSERT OR REPLACE INTO metadata VALUES(?, '1')", ("retry:" + identity,))
        return self.get(identity)

    def clear_retry(self, identity):
        with self.connection:
            self.connection.execute("DELETE FROM metadata WHERE key=?", ("retry:" + identity,))

    def content_candidates(self, size, sha256, quality):
        """Hints only: callers must verify the actual account-local file bytes."""
        preview = 1 if quality == "preview" else 0
        rows = self.connection.execute(
            "SELECT DISTINCT target FROM copies WHERE size=? AND sha256=? "
            "AND status='complete' AND (quality='preview')=? ORDER BY target",
            (size, sha256, preview))
        return [row[0] for row in rows]

    def upsert_event(self, event):
        item = normalized_event(event, self.account_id)
        identity = event_identity(item)
        status = event.get("status", "discovered")
        if status not in STATUSES - {"backed_up", "copying", "target_missing", "target_modified"}:
            status = "discovered"
        old = self.get(identity)
        with self.connection:
            if old is None:
                columns = ("event_id", *FIELDS, "name_snapshot", "conversation_snapshot", "timezone", "status", "last_seen")
                values = (identity, *(item[key] for key in FIELDS), item["original_name"], item["conversation_name"], "Asia/Shanghai", status, int(time.time()))
                self.connection.execute("INSERT INTO events(" + ",".join(columns) + ") VALUES(" + ",".join("?" for _ in columns) + ")", values)
            else:
                # Names may improve; identity/ownership and published copies cannot be rewritten.
                updates = {key: item[key] for key in ("account_name", "conversation_name", "sender_name", "recipient_name") if item[key]}
                updates["last_seen"] = int(time.time())
                self.connection.execute("UPDATE events SET " + ",".join(key + "=?" for key in updates) + " WHERE event_id=?", (*updates.values(), identity))
        return identity

    def get(self, identity):
        row = self.connection.execute("SELECT * FROM events WHERE event_id=?", (identity,)).fetchone()
        if row is None:
            return None
        result = dict(row)
        result["retry_requested"] = self.get_metadata("retry:" + identity) == "1"
        return result

    def mark_status(self, identity, status, error_code="", quality=None):
        if status not in STATUSES:
            raise BackupError("INVALID_STATUS")
        if error_code and not re.fullmatch(r"[A-Z0-9_]{1,80}", error_code):
            error_code = "BACKUP_FAILED"
        with self.connection:
            self.connection.execute("UPDATE events SET status=?,error_code=?,quality=COALESCE(?,quality) WHERE event_id=?", (status, error_code, quality, identity))

    def target_name(self, event, identity, quality, extension="", retry=False):
        row = self.connection.execute("SELECT folder FROM conversations WHERE conversation_id=?", (event["conversation_id"],)).fetchone()
        if row:
            conversation = row[0]
        else:
            conversation = safe_name(event.get("conversation_name"), "会话", 22) + "_" + digest(event["conversation_id"])[:12]
            with self.connection:
                self.connection.execute("INSERT INTO conversations VALUES(?,?)", (event["conversation_id"], conversation))
        stamp = event.get("timestamp")
        date = datetime.fromtimestamp(stamp, TIMEZONE) if stamp else None
        month = date.strftime("%Y-%m") if date else "时间未知"
        prefix = (date.strftime("%d_%H%M%S") if date else "时间未知") + "_" + identity[:16]
        category = "预览" if quality == "preview" else ("照片" if event["kind"] == "photo" else "文件")
        extension = extension if re.fullmatch(r"\.[a-zA-Z0-9]{1,10}", extension or "") else ""
        raw_name = str(event.get("original_name") or "附件" + extension)
        suffix = Path(raw_name.replace("\\", "/")).suffix[:11]
        cleaned = safe_name(raw_name, "附件" + extension, 4096)
        original = cleaned if len(cleaned) <= 60 else cleaned[:60 - len(suffix)].rstrip(". ") + safe_name(suffix, "", 11)
        if event["kind"] == "photo":
            original = "照片" + extension
        relative = Path(month) / conversation / category / (prefix + "_" + original)
        # Reserve enough room for a task-specific partial suffix under MAX_PATH.
        budget = 225 - len(str(self.folder / relative.parent)) - len(prefix) - 2
        if budget < 12:
            raise BackupError("BACKUP_PATH_TOO_LONG")
        if len(original) > budget:
            suffix = Path(original).suffix[:11]
            original = original[:budget - len(suffix)].rstrip(". ") + suffix
            relative = relative.parent / (prefix + "_" + original)
        if retry:
            extra = "_重试_" + digest(time.time_ns())[:8]
            allowed = 225 - len(str(self.folder / relative.parent)) - 1 - len(relative.suffix) - len(extra)
            relative = relative.with_name(relative.stem[:allowed] + extra + relative.suffix)
        checked_child(self.folder, relative)
        return relative.as_posix()

    def query(self, filters=None, page=1, page_size=100):
        where, parameters = _where(filters)
        page_size = max(1, min(500, int(page_size)))
        total = self.connection.execute("SELECT COUNT(*) FROM events" + where, parameters).fetchone()[0]
        pages = max(1, (total + page_size - 1) // page_size)
        page = max(1, min(pages, int(page)))
        rows = self.connection.execute("SELECT * FROM events" + where + " ORDER BY timestamp DESC,event_id LIMIT ? OFFSET ?", (*parameters, page_size, (page - 1) * page_size))
        return {"records": [dict(row) for row in rows], "total": total, "page": page, "pages": pages, "page_size": page_size}

    def export_csv(self, destination, filters=None, cancel=None):
        return _export_rows(destination, self.iter_rows(filters), cancel)

    def iter_rows(self, filters=None):
        where, parameters = _where(filters)
        for row in self.connection.execute("SELECT * FROM events" + where + " ORDER BY timestamp DESC,event_id", parameters):
            yield dict(row)


def _where(filters):
    filters = filters or {}
    if not isinstance(filters, dict):
        raise BackupError("INVALID_FILTER")
    conditions, parameters = [], []
    for name in ("account_id", "event_id", "conversation_id", "direction", "kind", "status"):
        if filters.get(name):
            conditions.append(name + "=?")
            parameters.append(str(filters[name]))
    for name, operator in (("from_time", ">="), ("to_time", "<=")):
        if filters.get(name) is not None:
            conditions.append("timestamp" + operator + "?")
            parameters.append(int(filters[name]))
    columns = filters.get("columns")
    if columns is not None:
        if not isinstance(columns, dict):
            raise BackupError("INVALID_FILTER")
        for column, value in columns.items():
            if column not in COLUMN_FILTER_FIELDS or not isinstance(value, str):
                raise BackupError("INVALID_FILTER")
            needle = value.strip().casefold()
            if needle:
                field, identity = COLUMN_FILTER_FIELDS[column]
                conditions.append("wm_column_contains(?," + field + "," + identity + ",?)")
                parameters.extend((column, needle))
    return ((" WHERE " + " AND ".join(conditions)) if conditions else ""), tuple(parameters)


CSV_FIELDS = ("account_id", "account_name", "conversation_id", "conversation_name", "conversation_type", "sender_id", "sender_name", "recipient_id", "recipient_name", "recipient_type", "direction", "timestamp", "timezone", "original_name", "kind", "quality", "status", "relative_path", "preview_path", "size", "sha256", "backup_time", "error_code", "message_id", "attachment_id", "event_id")
CSV_NAMES = ("账号标识", "账号", "会话标识", "会话", "会话类型", "发送者标识", "发送人", "接收者标识", "接收人或群", "接收方类型", "方向", "消息时间戳", "时区", "原始名称", "类别", "副本质量", "状态", "相对保存路径", "预览路径", "字节数", "SHA256", "备份时间戳", "原因", "消息标识", "附件标识", "记录标识")


def csv_value(value):
    if value is None:
        return ""
    text = str(value)
    if text.lstrip(" \t\r\n\ufeff").startswith(("=", "+", "-", "@")) or text.startswith(("\t", "\r", "\n")):
        return "'" + text
    return text


def _export_rows(destination, rows, cancel=None):
    target = plain_path(destination)
    target.parent.mkdir(parents=True, exist_ok=True)
    plain_path(target)
    if target.exists():
        raise FileExistsError("EXPORT_EXISTS")
    temporary = target.parent / (".wm-export-" + uuid.uuid4().hex + ".partial")
    count = 0
    iterator = iter(rows)
    try:
        with temporary.open("x", encoding="utf-8-sig", newline="") as stream:
            writer = csv.writer(stream)
            writer.writerow(CSV_NAMES)
            for row in iterator:
                if cancel and cancel():
                    raise BackupError("CANCELLED")
                writer.writerow(csv_value(row.get(key)) for key in CSV_FIELDS)
                count += 1
            stream.flush()
            os.fsync(stream.fileno())
        if cancel and cancel():
            raise BackupError("CANCELLED")
        plain_path(target)
        plain_path(temporary)
        if os.name != "nt":
            raise BackupError("WINDOWS_REQUIRED")
        os.rename(temporary, target)
        return count
    finally:
        if hasattr(iterator, "close"):
            iterator.close()
        plain_path(temporary)
        if temporary.exists():
            temporary.unlink()


def query_backups(root=DEFAULT_ROOT, account_id="", filters=None, page=1, page_size=100):
    failures = []
    accounts = _selected_accounts(root, account_id, failures)
    page_size = max(1, min(500, int(page_size)))
    requested = max(1, int(page))
    # At most page * page_size candidates per account; no full manifest JSON materialization.
    totals, stores = 0, []
    try:
        for account in accounts:
            store = ManifestStore(root, account["account_id"], create=False)
            stores.append(store)
            where, parameters = _where(filters)
            count = store.connection.execute("SELECT COUNT(*) FROM events" + where, parameters).fetchone()[0]
            totals += count
        pages = max(1, (totals + page_size - 1) // page_size)
        page = min(requested, pages)
        limit = page * page_size
        iterators = []
        for store in stores:
            where, parameters = _where(filters)
            cursor = store.connection.execute("SELECT * FROM events" + where + " ORDER BY timestamp DESC,event_id LIMIT ?", (*parameters, limit))
            def decorate(cursor, folder):
                for row in cursor:
                    record = dict(row)
                    record["account_folder"] = folder
                    yield record
            iterators.append(decorate(cursor, store.folder.name))
        merged = heapq.merge(*iterators, key=lambda row: (-(row["timestamp"] or 0), row["event_id"]))
        records = list(itertools.islice(merged, (page - 1) * page_size, page * page_size))
        return {"records": records, "total": totals, "page": page, "pages": pages, "page_size": page_size, "accounts": accounts, "failures": failures}
    finally:
        for store in stores:
            store.close()


def export_backups(root, destination, account_id="", filters=None, cancel=None):
    def rows():
        for item in _selected_accounts(root, account_id):
            with ManifestStore(root, item["account_id"], create=False) as store:
                yield from store.iter_rows(filters)
    return _export_rows(destination, rows(), cancel)


def list_conversations(root=DEFAULT_ROOT, account_id=""):
    """Offline filter choices include unavailable attachments, not only copies."""
    result = []
    for account in _selected_accounts(root, account_id):
        with ManifestStore(root, account["account_id"], create=False) as store:
            rows = store.connection.execute("SELECT conversation_id,MAX(conversation_name) AS conversation_name,MAX(conversation_type) AS conversation_type,COUNT(*) AS count FROM events GROUP BY conversation_id ORDER BY conversation_name,conversation_id")
            for row in rows:
                record = dict(row)
                record["account_id"] = account["account_id"]
                result.append(record)
    return result
