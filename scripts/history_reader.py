"""Read confirmed mentions from application-owned, validated SQLite snapshots.

The caller must establish the current account's stable identity before calling.
This module never opens live WeChat files, logs messages, or infers a mention from
display names. Bodies are queried only after source metadata confirms a match.
"""
from __future__ import annotations

import hashlib
import io
import json
import re
import sqlite3
import xml.etree.ElementTree as ET
from contextlib import closing
from pathlib import Path

import zstandard

MAX_FIELD_BYTES = 4 * 1024 * 1024
MAX_RECORDS = 100000
MAX_BODY_BYTES = 8 * 1024 * 1024


class HistoryReadError(Exception):
    def __init__(self, code):
        self.code = code
        super().__init__(code)


def _cancelled(cancel):
    return bool(cancel() if callable(cancel) else cancel.is_set()) if cancel is not None else False


def _check_cancel(cancel):
    if _cancelled(cancel):
        raise HistoryReadError("CANCELLED")


def _quote(identifier):
    return '"' + identifier.replace('"', '""') + '"'


def _columns(connection, table):
    return {row[1] for row in connection.execute("PRAGMA table_info(" + _quote(table) + ")")}


def _connect(path, cancel):
    connection = sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro&immutable=1", uri=True)
    connection.execute("PRAGMA query_only=ON")
    connection.set_progress_handler(lambda: 1 if _cancelled(cancel) else 0, 5000)
    return connection


def decode_field(value, compression=0):
    """Decode one known WCDB text field, enforcing an actual output limit."""
    if value is None:
        return None
    if compression not in (None, 0, 4):
        raise HistoryReadError("FIELD_ENCODING_UNSUPPORTED")
    if isinstance(value, str):
        if compression == 4 or len(value) > MAX_FIELD_BYTES or len(value.encode("utf-8")) > MAX_FIELD_BYTES:
            raise HistoryReadError("FIELD_ENCODING_INVALID")
        return value
    if not isinstance(value, (bytes, bytearray, memoryview)) or len(value) > MAX_FIELD_BYTES:
        raise HistoryReadError("FIELD_ENCODING_INVALID")
    raw = bytes(value)
    if compression == 4:
        try:
            with zstandard.ZstdDecompressor(max_window_size=16384).stream_reader(io.BytesIO(raw)) as stream:
                raw = stream.read(MAX_FIELD_BYTES + 1)
        except zstandard.ZstdError:
            raise HistoryReadError("FIELD_ENCODING_INVALID") from None
        if len(raw) > MAX_FIELD_BYTES:
            raise HistoryReadError("FIELD_TOO_LARGE")
    elif compression not in (None, 0):
        raise HistoryReadError("FIELD_ENCODING_UNSUPPORTED")
    try:
        return raw.decode("utf-8", "strict")
    except UnicodeDecodeError:
        raise HistoryReadError("FIELD_ENCODING_INVALID") from None


def _xml(text):
    if not text or len(text) > MAX_FIELD_BYTES:
        return None
    upper = text.upper()
    if "<!DOCTYPE" in upper or "<!ENTITY" in upper:
        return None
    try:
        return ET.fromstring(text)
    except (ET.ParseError, ValueError):
        return None


def _tag(element):
    return element.tag.rsplit("}", 1)[-1] if isinstance(element.tag, str) else ""


def mention_targets(source):
    """None means unknown evidence; an empty set is a known empty target list."""
    root = _xml(source)
    if root is None:
        return None
    sources = [element for element in root.iter() if _tag(element) == "msgsource"]
    lists = [child for element in sources for child in element if _tag(child) == "atuserlist"]
    if not lists or any(len(node) for node in lists):
        return None
    return {part.strip() for node in lists for part in (node.text or "").split(",") if part.strip()}


def classify_mention(source, account_id):
    targets = mention_targets(source)
    if targets is None:
        return "unknown"
    direct = account_id in targets
    everyone = "notify@all" in targets
    if direct and everyone:
        return "direct+all"
    if direct:
        return "direct"
    if everyone:
        return "all"
    return "none"


def _integer(value, code):
    if isinstance(value, bool) or not isinstance(value, (int, str)):
        raise HistoryReadError(code)
    text = str(value)
    if len(text) > 40 or not re.fullmatch(r"[+-]?[0-9]+", text):
        raise HistoryReadError(code)
    return int(text)


def stable_message_id(account_id, group_id, server_id, shard, local_id):
    server = _integer(server_id, "MESSAGE_ID_INVALID") if server_id is not None else 0
    if server:
        identity = [account_id, group_id, "server", str(server)]
    else:
        local = _integer(local_id, "MESSAGE_ID_INVALID")
        identity = [account_id, group_id, "local", shard, str(local)]
    return hashlib.sha256(json.dumps(identity, ensure_ascii=False, separators=(",", ":")).encode("utf-8")).hexdigest()


def _placeholder(message_type):
    return "[消息正文不可用：类型 " + str(message_type) + "]"


def _body(connection, table, columns, local_id, sender_id, local_type):
    try:
        kind = _integer(local_type, "MESSAGE_TYPE_UNKNOWN") & 0xFFFFFFFF
    except HistoryReadError:
        kind = "未知"
    if kind not in (1, 49):
        return _placeholder(kind)
    fields = []
    for name in ("message_content", "WCDB_CT_message_content", "compress_content", "WCDB_CT_compress_content"):
        if name in columns:
            fields.append(name)
    if not fields:
        return _placeholder(kind)
    row = connection.execute(
        "SELECT " + ",".join(_quote(field) for field in fields) + " FROM " + _quote(table) + " WHERE local_id=? LIMIT 1", (local_id,)
    ).fetchone()
    if row is None:
        return _placeholder(kind)
    values = dict(zip(fields, row))
    try:
        raw = values.get("compress_content")
        if raw:
            compression = values.get("WCDB_CT_compress_content")
            if compression is None:
                compression = 4 if isinstance(raw, bytes) and raw.startswith(b"\x28\xb5\x2f\xfd") else 0
            text = decode_field(raw, compression)
        else:
            text = decode_field(values.get("message_content"), values.get("WCDB_CT_message_content", 0))
    except HistoryReadError:
        return _placeholder(kind)
    if text is None or text == "":
        return _placeholder(kind)
    prefix = sender_id + ":\n" if sender_id else None
    if prefix and text.startswith(prefix):
        text = text[len(prefix):]
    if kind == 49:
        root = _xml(text)
        if root is None:
            return _placeholder(kind)
        app = next((element for element in root.iter() if _tag(element) == "appmsg"), None)
        title = next((child for child in app if _tag(child) == "title"), None) if app is not None else None
        # For quote replies (appmsg type 57), the title is the sender's actual
        # reply. Do not invent a body by substituting the referenced message.
        if title is None:
            return _placeholder(kind)
        text = "".join(title.itertext()).strip()
        if not text:
            return _placeholder(kind)
    return text


def _merge_record(previous, incoming):
    old_size = len(previous["body"].encode("utf-8"))
    types = {previous["mentionType"], incoming["mentionType"]}
    if "direct+all" in types or {"direct", "all"}.issubset(types):
        previous["mentionType"] = "direct+all"
    if previous["body"].startswith("[消息正文不可用：") and not incoming["body"].startswith("[消息正文不可用："):
        previous["body"] = incoming["body"]
    return len(previous["body"].encode("utf-8")) - old_size


def _safe_shard(path):
    return re.sub(r"[^A-Za-z0-9_.-]", "_", Path(path).name)[:100]


def _resolve_names(records, contact_path, cancel, failures):
    names = {}
    identifiers = {item[key] for item in records for key in ("groupId", "senderId") if item[key]}
    if contact_path is not None:
        try:
            with closing(_connect(contact_path, cancel)) as connection:
                tables = {row[0] for row in connection.execute("SELECT name FROM sqlite_schema WHERE type='table'")}
                usable = []
                for table in ("contact", "stranger"):
                    if table not in tables:
                        continue
                    columns = _columns(connection, table)
                    user_column = "username" if "username" in columns else "user_name" if "user_name" in columns else None
                    display_columns = [name for name in ("remark", "nick_name") if name in columns]
                    if user_column and display_columns:
                        usable.append((table, user_column, display_columns))
                for identifier in sorted(identifiers):
                    _check_cancel(cancel)
                    for table, user_column, display_columns in usable:
                        row = connection.execute("SELECT " + ",".join(_quote(col) for col in display_columns) + " FROM " + _quote(table) + " WHERE " + _quote(user_column) + "=? LIMIT 1", (identifier,)).fetchone()
                        if row:
                            name = next((v for v in row if isinstance(v, str) and v.strip() and len(v) < 4096), None)
                            if name:
                                names[identifier] = name
                                break
        except (sqlite3.Error, OSError, HistoryReadError):
            failures.append({"code": "CANCELLED" if _cancelled(cancel) else "CONTACT_READ_FAILED", "shard": "contact.db"})
    for item in records:
        item["groupName"] = names.get(item["groupId"], "未知群聊（" + item["groupId"] + "）")
        item["senderName"] = names.get(item["senderId"], "未知发送人" + ("（" + item["senderId"] + "）" if item["senderId"] else ""))


def read_history(snapshot_paths: list[Path], account_id: str, contact_path: Path | None, cancel=None, progress=None) -> dict:
    """Read local confirmed mentions. ``complete`` refers only to provided shards.

    Missing/invalid mention evidence is counted as unknown, never as a match.
    Observed timestamp extrema do not certify gap-free history. A failed shard
    contributes no records, and is explicitly reported while other shards survive.
    """
    records = {}
    groups_scanned = set()
    failures = []
    scanned = unknown = 0
    span_min = span_max = None
    if not isinstance(account_id, str) or not account_id or len(account_id) > 256:
        raise HistoryReadError("ACCOUNT_ID_INVALID")
    paths = []
    seen_paths = set()
    seen_shards = set()
    for value in snapshot_paths:
        path = Path(value).resolve()
        if path in seen_paths:
            continue
        seen_paths.add(path)
        shard = _safe_shard(path)
        if shard in seen_shards:
            failures.append({"code": "DUPLICATE_SHARD_NAME", "shard": shard})
            continue
        seen_shards.add(shard)
        paths.append(path)
    if not paths:
        failures.append({"code": "NO_MESSAGE_SNAPSHOTS", "shard": ""})
    stop = False
    body_bytes = 0
    for shard_index, path in enumerate(sorted(paths, key=lambda p: p.name)):
        shard = _safe_shard(path)
        staged = {}
        staged_groups = set()
        staged_scanned = staged_unknown = 0
        staged_new = staged_body_bytes = 0
        staged_min = staged_max = None
        limit_hit = False
        limit_code = "RESULT_LIMIT_REACHED"
        try:
            _check_cancel(cancel)
            with closing(_connect(path, cancel)) as connection:
                tables = {row[0] for row in connection.execute("SELECT name FROM sqlite_schema WHERE type='table'")}
                if "Name2Id" not in tables or "user_name" not in _columns(connection, "Name2Id"):
                    raise HistoryReadError("SCHEMA_UNSUPPORTED")
                rooms = [row[0] for row in connection.execute("SELECT user_name FROM Name2Id WHERE user_name LIKE ?", ("%@chatroom",))]
                sender_cache = {}
                for group_id in sorted(set(rooms)):
                    _check_cancel(cancel)
                    if not isinstance(group_id, str) or len(group_id) > 1024:
                        raise HistoryReadError("GROUP_ID_INVALID")
                    table = "Msg_" + hashlib.md5(group_id.encode("utf-8")).hexdigest()
                    if table not in tables:
                        continue
                    columns = _columns(connection, table)
                    required = {"local_id", "server_id", "create_time", "real_sender_id", "source"}
                    if not required.issubset(columns):
                        raise HistoryReadError("SCHEMA_UNSUPPORTED")
                    compression = '"WCDB_CT_source"' if "WCDB_CT_source" in columns else "0"
                    kind_column = '"local_type"' if "local_type" in columns else '"type"' if "type" in columns else "NULL"
                    query = "SELECT local_id,server_id,create_time,real_sender_id,source," + compression + "," + kind_column + " FROM " + _quote(table)
                    for local_id, server_id, stamp, sender, source, codec, kind in connection.execute(query):
                        _check_cancel(cancel)
                        timestamp = _integer(stamp, "MESSAGE_TIME_INVALID")
                        if timestamp < 0 or timestamp > 253402300799:
                            raise HistoryReadError("MESSAGE_TIME_INVALID")
                        staged_scanned += 1
                        staged_min = timestamp if staged_min is None else min(timestamp, staged_min)
                        staged_max = timestamp if staged_max is None else max(timestamp, staged_max)
                        try:
                            classification = classify_mention(decode_field(source, codec), account_id)
                        except HistoryReadError:
                            classification = "unknown"
                        if classification == "unknown":
                            staged_unknown += 1
                        if progress and staged_scanned % 500 == 0:
                            progress({"stage": "scan", "scanned": scanned + staged_scanned, "matched": len(records) + staged_new, "shardsDone": shard_index})
                        if classification in ("unknown", "none"):
                            continue
                        identity = stable_message_id(account_id, group_id, server_id, shard, local_id)
                        if identity not in records and identity not in staged and len(records) + staged_new >= MAX_RECORDS:
                            limit_hit = True
                            break
                        if sender not in sender_cache:
                            found = connection.execute("SELECT user_name FROM Name2Id WHERE rowid=? LIMIT 1", (sender,)).fetchone()
                            sender_cache[sender] = found[0] if found and isinstance(found[0], str) and len(found[0]) <= 1024 else ""
                        sender_id = sender_cache[sender]
                        body = _body(connection, table, columns, local_id, sender_id, kind)
                        size = len(body.encode("utf-8"))
                        if body_bytes + staged_body_bytes + size > MAX_BODY_BYTES:
                            limit_hit = True
                            limit_code = "BODY_LIMIT_REACHED"
                            break
                        item = {
                            "id": identity, "groupId": group_id, "groupName": "", "senderId": sender_id,
                            "senderName": "", "timestamp": timestamp,
                            "body": body, "mentionType": classification,
                        }
                        if identity in staged:
                            staged_body_bytes += _merge_record(staged[identity], item)
                        else:
                            staged[identity] = item
                            staged_body_bytes += size
                            if identity not in records:
                                staged_new += 1
                    if limit_hit:
                        break
                    staged_groups.add(group_id)
            for identity, item in staged.items():
                if identity in records:
                    _merge_record(records[identity], item)
                else:
                    records[identity] = item
            scanned += staged_scanned
            unknown += staged_unknown
            groups_scanned.update(staged_groups)
            body_bytes += staged_body_bytes
            if staged_min is not None:
                span_min = staged_min if span_min is None else min(span_min, staged_min)
                span_max = staged_max if span_max is None else max(span_max, staged_max)
            if limit_hit:
                failures.append({"code": limit_code, "shard": shard})
                stop = True
        except (sqlite3.Error, OSError, HistoryReadError) as error:
            code = error.code if isinstance(error, HistoryReadError) else "SHARD_READ_FAILED"
            if _cancelled(cancel):
                code = "CANCELLED"
                stop = True
            failures.append({"code": code, "shard": shard})
        if progress:
            progress({"stage": "scan", "scanned": scanned, "matched": len(records), "shardsDone": shard_index + 1})
        if stop:
            break
    result_records = sorted(records.values(), key=lambda item: (-item["timestamp"], item["groupId"], item["id"]))
    _resolve_names(result_records, contact_path, cancel, failures)
    groups = {item["groupId"]: item["groupName"] for item in result_records}
    return {
        "records": result_records,
        "groups": [{"id": key, "name": value} for key, value in sorted(groups.items())],
        "counts": {
            "direct": sum(item["mentionType"] in ("direct", "direct+all") for item in result_records),
            "all": sum(item["mentionType"] in ("all", "direct+all") for item in result_records),
            "scanned": scanned, "unknown": unknown, "groupsScanned": len(groups_scanned),
        },
        "spanMin": span_min, "spanMax": span_max, "failures": failures,
        "complete": not failures, "accountId": account_id,
    }
