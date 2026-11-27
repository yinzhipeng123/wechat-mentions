"""Bounded local feasibility check; stdout contains counts only, never chat/key data."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone, timedelta
import hashlib
import json
import re
import sqlite3
import tempfile
import time
import xml.etree.ElementTree as ET
from pathlib import Path

import zstandard


def emit(**event):
    print(json.dumps(event, ensure_ascii=True), flush=True)


def decode_source(value, compression):
    if value is None:
        return None
    if isinstance(value, bytes):
        if compression == 4:
            value = zstandard.ZstdDecompressor().decompress(value, max_output_size=4 * 1024 * 1024)
        return value.decode("utf-8", "strict")
    return str(value)


def targets(source):
    if not source or "<!DOCTYPE" in source.upper() or "<!ENTITY" in source.upper():
        return None
    try:
        root = ET.fromstring(source)
    except ET.ParseError:
        return None
    node = root.find("atuserlist") if root.tag == "msgsource" else root.find(".//msgsource/atuserlist")
    if node is None:
        return None
    return {part.strip() for part in (node.text or "").split(",") if part.strip()}


def sample_counts(database, account):
    """Inspect source metadata only; do not SELECT message bodies or display names."""
    counts = {"groups_scanned": 0, "messages_scanned": 0, "direct_mentions": 0,
              "everyone_mentions": 0, "unknown_metadata": 0, "historical_direct": 0,
              "stable_id_present": 0, "duplicate_ids": 0}
    uri = database.as_uri() + "?mode=ro&immutable=1"
    seen = set()
    with sqlite3.connect(uri, uri=True) as connection:
        tables = {row[0] for row in connection.execute("SELECT name FROM sqlite_schema WHERE type='table'")}
        if "Name2Id" not in tables:
            raise RuntimeError("unsupported_schema")
        rooms = [row[0] for row in connection.execute("SELECT user_name FROM Name2Id WHERE user_name LIKE '%@chatroom'")]
        for room in rooms:
            name = "Msg_" + hashlib.md5(room.encode("utf-8")).hexdigest()
            if name not in tables:
                continue
            columns = {row[1] for row in connection.execute('PRAGMA table_info("' + name + '")')}
            required = {"local_id", "server_id", "create_time", "source"}
            if not required.issubset(columns):
                raise RuntimeError("unsupported_schema")
            compression = '"WCDB_CT_source"' if "WCDB_CT_source" in columns else "0"
            query = 'SELECT local_id,server_id,create_time,source,' + compression + ' FROM "' + name + '"'
            counts["groups_scanned"] += 1
            for local_id, server_id, timestamp, source, encoding in connection.execute(query):
                counts["messages_scanned"] += 1
                identity = (room, str(server_id)) if server_id else (room, database.name, local_id)
                counts["stable_id_present"] += int(bool(server_id) or local_id is not None)
                if identity in seen:
                    counts["duplicate_ids"] += 1
                    continue
                seen.add(identity)
                try:
                    mentioned = targets(decode_source(source, encoding))
                except (UnicodeDecodeError, zstandard.ZstdError):
                    mentioned = None
                if mentioned is None:
                    counts["unknown_metadata"] += 1
                    continue
                direct = account in mentioned
                counts["direct_mentions"] += int(direct)
                counts["everyone_mentions"] += int("notify@all" in mentioned)
                first_use_day = datetime(2026, 11, 27, tzinfo=timezone(timedelta(hours=8))).timestamp()
                counts["historical_direct"] += int(direct and timestamp < first_use_day)
    return counts


def main():
    from passive_key import recover_many
    from sqlcipher_snapshot import snapshot_database
    from account_identity import current_username

    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--root", type=Path, required=True)
    args = parser.parse_args()
    observed_identity = current_username(args.root)
    if not observed_identity:
        emit(stage="stopped", reason="account_identity_unverified")
        return 3
    accounts = []
    for path in sorted(args.root.glob("*/db_storage/message/message_0.db")):
        directory = path.parents[2]
        account = re.sub(r"_[0-9a-f]{4}$", "", directory.name)
        if account != observed_identity or len(accounts) >= 4:
            continue
        with path.open("rb") as stream:
            page = stream.read(4096)
        if len(page) == 4096:
            accounts.append((path, account, page))
    pages = {"account-" + str(i + 1): item[2] for i, item in enumerate(accounts)}
    emit(stage="start", databases=len(pages), identity_metadata_available=bool(observed_identity))
    progress_time = [0.0]
    def progress(event):
        now = time.monotonic()
        if now - progress_time[0] >= 5 or event.get("complete"):
            emit(**event)
            progress_time[0] = now
    keys = recover_many(args.pid, pages, args.dll, progress=progress)
    emit(stage="validation", matched_accounts=len(keys))
    if len(keys) != 1:
        emit(stage="stopped", reason="no_unique_account_match")
        return 2
    alias, key = next(iter(keys.items()))
    selected = int(alias.rsplit("-", 1)[1]) - 1
    path, account, _ = accounts[selected]
    identity_match = account == observed_identity
    emit(stage="identity", metadata_matches_key_verified_source=identity_match)
    if not identity_match:
        emit(stage="stopped", reason="account_identity_unverified")
        return 3
    with tempfile.TemporaryDirectory(prefix="WechatMentionsProbe-") as temporary:
        destination = Path(temporary) / "sample.db"
        started = time.monotonic()
        snapshot_database(path, key, destination)
        counts = sample_counts(destination, account)
        emit(stage="history_sample", **counts, duration_seconds=round(time.monotonic() - started, 2))
    emit(stage="complete", plaintext_snapshot_removed=True, key_persisted=False)
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as exc:
        # Suppress exceptions' values because filenames may contain account identifiers.
        emit(stage="failed", error_type=type(exc).__name__)
        raise SystemExit(1)
