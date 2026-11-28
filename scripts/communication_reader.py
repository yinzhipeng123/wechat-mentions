"""Private conversation summaries from authenticated, application-owned snapshots.

Only bounded message metadata is selected. Message bodies, attachment contents,
keys and live WeChat paths never enter this module or its returned summaries.
"""
from __future__ import annotations

from contextlib import closing
import hashlib
import json
from pathlib import Path
import re
import sqlite3
import time

from history_reader import (HistoryReadError, _check_cancel, _columns, _connect,
                            _integer, _quote, _safe_shard)

MAX_MESSAGES = 1000000
MAX_CONVERSATIONS = 20000
MAX_NAME_ROWS = 250000
MAX_RESULTS = 20000
MAX_OUTPUT_BYTES = 8 * 1024 * 1024
MAX_ID_LENGTH = 1024
MAX_DISPLAY_LENGTH = 256

# This whitelist is intentionally independent of the group-mention predicate.
# Additional personal-chat combinations require the evidence recorded in
# docs/communication-adapter.md; unfamiliar states remain needs_review.
VALID_INCOMING_STATES = frozenset(((1, 3, 0),))
VALID_OUTGOING_STATES = frozenset(((1, 2, 0), (1, 3, 0)))
# Numeric notification codes alone do not prove a message can be ignored.
IGNORED_MESSAGE_TYPES = frozenset()
PERSONAL_CONTACT_TYPES = frozenset((1,))
PERSONAL_CONTACT_FLAGS = frozenset((1, 3))
CONTACT_CLASSIFICATION_FIELDS = ("local_type", "flag", "delete_flag", "verify_flag", "chat_room_type")
SERVICE_IDENTITIES = frozenset((
    "filehelper", "fmessage", "medianote", "floatbottle", "newsapp", "qqmail",
    "qmessage", "weixin", "weibo", "tmessage", "qqsync", "weixinreminder",
    "notification_messages", "officialaccounts", "appbrandcustomerservicemsg",
    "appbrand_notify_message", "weixin_robot",
    "shakeapp", "lbsapp", "bottlemessage", "feedsapp", "brandsessionholder",
    "mphelper", "masssendapp", "meishiapp", "voipapp", "voicevoipapp",
))


def _identifier(value):
    return isinstance(value, str) and 0 < len(value) <= MAX_ID_LENGTH and not any(ord(ch) < 32 for ch in value)


def _number(value):
    try:
        return _integer(value, "COMMUNICATION_METADATA_INVALID")
    except HistoryReadError:
        return None


def _excluded_identity(identity, account_id):
    return identity == account_id or "@" in identity or identity.startswith("gh_") or identity in SERVICE_IDENTITIES


def _contact_catalog(contact_path, identities, account_id, cancel, failures):
    """Apply the finite personal-contact adapter and return bounded labels."""
    result = {}
    for identity in identities:
        if _excluded_identity(identity, account_id):
            result[identity] = ("excluded", "")
    if contact_path is None:
        failures.append({"code": "COMMUNICATION_CONTACT_UNAVAILABLE", "shard": "contact.db"})
        return result
    try:
        with closing(_connect(contact_path, cancel)) as connection:
            columns = _columns(connection, "contact")
            user = "username" if "username" in columns else "user_name" if "user_name" in columns else None
            if user is None or not set(CONTACT_CLASSIFICATION_FIELDS).issubset(columns):
                raise HistoryReadError("COMMUNICATION_CONTACT_SCHEMA_UNSUPPORTED")
            displays = [field for field in ("remark", "nick_name") if field in columns]
            expressions = [_quote(field) for field in CONTACT_CLASSIFICATION_FIELDS] + ["CASE WHEN length(" + _quote(field) + ")<=? THEN " + _quote(field) + " ELSE NULL END" for field in displays]
            query = "SELECT " + ",".join(expressions) + " FROM contact WHERE " + _quote(user) + "=? LIMIT 2"
            for identity in sorted(identities):
                _check_cancel(cancel)
                if identity in result:
                    continue
                rows = list(connection.execute(query, [MAX_DISPLAY_LENGTH] * len(displays) + [identity]))
                if len(rows) != 1:
                    continue
                row = rows[0]
                kind, flag, deleted, verified, room = (_number(value) for value in row[:5])
                if verified is not None and verified != 0:
                    result[identity] = ("excluded", "")
                    continue
                if kind not in PERSONAL_CONTACT_TYPES or flag not in PERSONAL_CONTACT_FLAGS or (deleted, verified, room) != (0, 0, 0):
                    continue
                label = next((value.strip() for value in row[5:] if isinstance(value, str) and value.strip()), "")
                result[identity] = ("personal", label)
    except (sqlite3.Error, OSError, HistoryReadError) as error:
        _check_cancel(cancel)
        failures.append({"code": getattr(error, "code", "COMMUNICATION_CONTACT_READ_FAILED"), "shard": "contact.db"})
        # A partial contact read must not positively classify an arbitrary prefix.
        return {identity: item for identity, item in result.items() if item[0] == "excluded"}
    return result


def _event(account_id, peer, row, shard, epoch, now):
    local, server, stamp, sender, kind, status, upload = row
    local, server, stamp, kind, status, upload = (_number(value) for value in (local, server, stamp, kind, status, upload))
    if local is None or local < 0:
        raise HistoryReadError("COMMUNICATION_MESSAGE_ID_INVALID")
    sender = sender if _identifier(sender) else ""
    side = "self" if sender == account_id else "peer" if sender == peer else "unknown"
    if server is not None and server > 0:
        identity = (peer, "server", server)
    else:
        identity = (peer, "local", shard, epoch or "", local)
    valid_time = stamp is not None and 0 < stamp <= 253402214400
    reason = ""
    if kind in IGNORED_MESSAGE_TYPES:
        action = "ignore"
    elif not valid_time or stamp > now:
        action, reason = "unknown", "COMMUNICATION_TIME_INVALID"
    elif side == "unknown":
        action, reason = "unknown", "COMMUNICATION_SENDER_UNKNOWN"
    elif (kind, status, upload) not in (VALID_OUTGOING_STATES if side == "self" else VALID_INCOMING_STATES) or server is None or server <= 0:
        action, reason = "unknown", "COMMUNICATION_MESSAGE_UNVERIFIED"
    else:
        action = "out" if side == "self" else "in"
    stamp = stamp if valid_time else None
    fingerprint = (stamp, sender, kind, status, upload, server)
    return identity, (peer, stamp, action, reason, side, fingerprint)


def _merge_event(events, identity, incoming):
    previous = events.get(identity)
    if previous is None:
        events[identity] = incoming
    elif previous != incoming:
        times = (previous[1], incoming[1])
        # Unknown timestamps cannot be proven older than a later reliable reply.
        stamp = max(times) if all(value is not None for value in times) else None
        events[identity] = (incoming[0], stamp, "conflict", "COMMUNICATION_IDENTITY_CONFLICT", "unknown", ())


def _summarize(peer, events, label):
    outgoing = [item[1] for item in events if item[2] == "out"]
    last_out = max(outgoing) if outgoing else None
    incoming = [item[1] for item in events if item[2] == "in" and (last_out is None or item[1] >= last_out)]
    later = [stamp for stamp in incoming if last_out is None or stamp > last_out]
    same_second = last_out is not None and last_out in incoming
    unknown = [item for item in events if item[2] in ("unknown", "conflict")
               and (item[1] is None or last_out is None or item[1] >= last_out)]
    earliest = min(incoming) if incoming else None
    relevant_unknown = [item for item in unknown if item[4] != "self" or (
        earliest is not None and (item[1] is None or item[1] >= earliest))]
    if not later and not same_second and not relevant_unknown:
        return None
    reason = "COMMUNICATION_SAME_SECOND" if same_second else ""
    if relevant_unknown:
        priority = ("COMMUNICATION_IDENTITY_CONFLICT", "COMMUNICATION_TIME_INVALID", "COMMUNICATION_SENDER_UNKNOWN", "COMMUNICATION_MESSAGE_UNVERIFIED")
        reasons = {item[3] for item in relevant_unknown}
        reason = next((value for value in priority if value in reasons), "COMMUNICATION_MESSAGE_UNVERIFIED")
    return {"conversationId": peer, "peerId": peer, "peerName": label,
            "pendingSince": min(incoming) if incoming else None,
            "lastIncomingAt": max(incoming) if incoming else None,
            "lastOutgoingAt": last_out, "state": "needs_review" if reason else "pending", "reason": reason}


def read_communication(snapshot_paths, account_id, contact_path, cancel=None, progress=None,
                       shard_epochs=None, now=None):
    """Compute current rounds before UI filtering, using metadata only."""
    if not isinstance(account_id, str) or not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", account_id):
        raise HistoryReadError("ACCOUNT_ID_INVALID")
    now = int(time.time()) if now is None else now
    if type(now) is not int or not 0 < now <= 253402214400:
        raise HistoryReadError("COMMUNICATION_CLOCK_INVALID")
    failures, paths, path_names = [], [], set()
    for path in sorted({Path(value).resolve() for value in snapshot_paths}, key=lambda value: (value.name, str(value))):
        shard = _safe_shard(path)
        if shard in path_names:
            failures.append({"code": "DUPLICATE_SHARD_NAME", "shard": shard})
            continue
        path_names.add(shard)
        paths.append(path)
    events, conversations, observed_conversations = {}, set(), set()
    excluded, unknown_contacts, contacts = set(), set(), {}
    scanned = files_read = 0
    limit = False
    for index, path in enumerate(paths):
        shard = _safe_shard(path)
        staged, staged_peers = {}, set()
        try:
            _check_cancel(cancel)
            with closing(_connect(path, cancel)) as connection:
                if "user_name" not in _columns(connection, "Name2Id"):
                    raise HistoryReadError("COMMUNICATION_SCHEMA_UNSUPPORTED")
                names = {}
                for name_row in connection.execute("SELECT rowid,CASE WHEN length(user_name)<=? THEN user_name ELSE NULL END FROM Name2Id LIMIT ?", (MAX_ID_LENGTH, MAX_NAME_ROWS + 1)):
                    _check_cancel(cancel)
                    if len(names) >= MAX_NAME_ROWS:
                        raise HistoryReadError("COMMUNICATION_LIMIT_REACHED")
                    names[name_row[0]] = name_row[1] if _identifier(name_row[1]) else ""
                tables = {row[0] for row in connection.execute("SELECT name FROM sqlite_schema WHERE type='table' AND name GLOB 'Msg_*' LIMIT ?", (MAX_NAME_ROWS + 1,))}
                if len(tables) > MAX_NAME_ROWS:
                    raise HistoryReadError("COMMUNICATION_LIMIT_REACHED")
                peers = {name for name in names.values() if name and "Msg_" + hashlib.md5(name.encode("utf-8")).hexdigest() in tables}
                if len(observed_conversations | peers) > MAX_CONVERSATIONS:
                    raise HistoryReadError("COMMUNICATION_LIMIT_REACHED")
                observed_conversations.update(peers)
                newly_seen = peers - contacts.keys()
                contacts.update(_contact_catalog(contact_path, newly_seen, account_id, cancel, failures))
                for peer in sorted(peers):
                    _check_cancel(cancel)
                    classification = contacts.get(peer, ("unknown", ""))[0]
                    if classification == "excluded":
                        excluded.add(peer)
                        continue
                    if classification != "personal":
                        unknown_contacts.add(peer)
                        continue
                    staged_peers.add(peer)
                    table = "Msg_" + hashlib.md5(peer.encode("utf-8")).hexdigest()
                    columns = _columns(connection, table)
                    required = ("local_id", "server_id", "create_time", "real_sender_id", "local_type", "status", "upload_status")
                    if not set(required).issubset(columns):
                        raise HistoryReadError("COMMUNICATION_SCHEMA_UNSUPPORTED")
                    query = "SELECT " + ",".join(_quote(column) for column in required) + " FROM " + _quote(table)
                    for raw in connection.execute(query):
                        _check_cancel(cancel)
                        if scanned >= MAX_MESSAGES:
                            raise HistoryReadError("COMMUNICATION_LIMIT_REACHED")
                        scanned += 1
                        values = (*raw[:3], names.get(raw[3], ""), *raw[4:])
                        identity, event = _event(account_id, peer, values, shard, (shard_epochs or {}).get(shard), now)
                        _merge_event(staged, identity, event)
                        if progress and scanned % 500 == 0:
                            progress({"stage": "communication", "scanned": scanned, "conversations": len(conversations | staged_peers), "shardsDone": files_read})
            for identity, event in staged.items():
                _merge_event(events, identity, event)
            conversations.update(staged_peers)
            files_read += 1
        except (sqlite3.Error, OSError, HistoryReadError) as error:
            _check_cancel(cancel)
            code = getattr(error, "code", "COMMUNICATION_SHARD_FAILED")
            failures.append({"code": code, "shard": shard})
            if code == "COMMUNICATION_LIMIT_REACHED":
                limit = True
        if progress:
            progress({"stage": "communication", "scanned": scanned, "conversations": len(conversations), "shardsDone": files_read, "complete": index + 1 == len(paths) or limit})
        if limit:
            break
    grouped = {}
    for event in events.values():
        _check_cancel(cancel)
        grouped.setdefault(event[0], []).append(event)
    records = []
    for peer, values in sorted(grouped.items()):
        _check_cancel(cancel)
        record = _summarize(peer, values, contacts[peer][1])
        if record is not None:
            records.append(record)
    records.sort(key=lambda item: (item["state"] != "pending", item["pendingSince"] or 253402300799, item["peerId"]))
    bounded, size = [], 0
    for record in records:
        encoded_size = len(json.dumps(record, ensure_ascii=True, separators=(",", ":")).encode("utf-8")) + 1
        if len(bounded) >= MAX_RESULTS or size + encoded_size > MAX_OUTPUT_BYTES:
            limit = True
            failures.append({"code": "COMMUNICATION_RESULT_LIMIT", "shard": ""})
            break
        bounded.append(record)
        size += encoded_size
    unknown_messages = sum(event[2] == "unknown" for event in events.values())
    conflicts = sum(event[2] == "conflict" for event in events.values())
    missing_names = sum(not contacts[peer][1] for peer in conversations)
    if not paths:
        failures.append({"code": "NO_MESSAGE_SNAPSHOTS", "shard": ""})
    return {"accountId": account_id, "records": bounded, "failures": failures,
            "coverage": {"complete": not failures and not unknown_contacts and not unknown_messages and not conflicts and not limit,
                         "filesRead": files_read, "filesTotal": len(paths), "unknownConversations": len(unknown_contacts),
                         "unknownMessages": unknown_messages, "conflicts": conflicts, "limitReached": limit,
                         "scanned": scanned, "conversations": len(conversations), "excludedConversations": len(excluded),
                         "missingNames": missing_names}}
