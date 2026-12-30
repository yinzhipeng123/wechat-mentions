"""Read account-bound attachment events from authenticated static snapshots.

Message bodies are used only for bounded attachment metadata parsing. URLs,
CDN credentials, source paths, and image keys never enter returned event fields.
Resource descriptors are ephemeral and must not be serialized to the ledger.
"""
from __future__ import annotations

from collections import Counter, defaultdict
from contextlib import ExitStack, closing
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3

from account_identity import account_id_from_folder
from backup_store import BackupError, checked_child, plain_path, within
from history_reader import (_columns, _connect, _quote, _safe_shard, _xml,
                            decode_field, stable_message_id, persistent_identity,
                            HistoryReadError)
from media_adapter import (SUPPORTED_VERSION, SUPPORTED_VERSIONS, is_supported_version,
                           check_cancel, derive_image_material,
                           inspect_image, photo_decoder, validate_image)

MAX_EVENTS = 200000
PHOTO_ROLES = {65537: ("original", "_h"), 131073: ("complete-compressed", ""),
               262145: ("preview", "_t")}
HEX32 = re.compile(r"[a-fA-F0-9]{32}")


def _number(value):
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value
    if isinstance(value, str) and re.fullmatch(r"[0-9]{1,19}", value):
        return int(value)
    return None


def _digest(value):
    return hashlib.sha256(json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode()).hexdigest()


def _hex(value):
    return value.lower() if isinstance(value, str) and HEX32.fullmatch(value) else None


def parse_attachment(text, local_type, sender_id=""):
    """Return whitelisted metadata only; do not retain encrypted URL parameters."""
    if not isinstance(text, str):
        return None
    prefix = sender_id + ":\n" if sender_id else ""
    if prefix and text.startswith(prefix):
        text = text[len(prefix):]
    root = _xml(text)
    if root is None:
        return None
    if local_type == 3:
        images = root.findall("img") if root.tag == "msg" else []
        if len(images) != 1:
            return None
        image = images[0]
        lengths = {name: _number(image.get(name)) for name in (
            "hdlength", "tphdlength", "length", "hevc_mid_size", "tplength",
            "cdnthumblength", "tpthumblength")}
        return {"kind": "photo", "original_name": "", "content_md5": _hex(image.get("md5")),
                "lengths": lengths}
    if (local_type & 0xffffffff) == 49:
        apps = root.findall("appmsg") if root.tag == "msg" else []
        if len(apps) != 1 or apps[0].findtext("type") != "6":
            return None
        app = apps[0]
        title = app.findtext("title") or ""
        if len(title) > 4096:
            raise BackupError("ATTACHMENT_NAME_TOO_LONG")
        size = _number(app.findtext("appattach/totallen"))
        return {"kind": "file", "original_name": title, "content_md5": _hex(app.findtext("md5")),
                "expected_size": size}
    return None


def resource_digest(packed):
    """Accept only the observed canonical protobuf field 2 / child field 1.

    A broad hex-string scan could confuse CDN keys and arbitrary fields with a
    resource identifier. Unknown layouts therefore remain unsupported.
    """
    if isinstance(packed, bytes) and len(packed) == 36 and packed[:4] == b"\x12\x22\x0a\x20":
        try:
            return _hex(packed[4:].decode("ascii"))
        except UnicodeError:
            pass
    return None


def _content(values, sender):
    raw = values.get("compress_content")
    if raw:
        codec = values.get("WCDB_CT_compress_content")
        if codec is None:
            codec = 4 if isinstance(raw, bytes) and raw.startswith(b"\x28\xb5\x2f\xfd") else 0
        return decode_field(raw, codec)
    return decode_field(values.get("message_content"), values.get("WCDB_CT_message_content", 0))


class ResourceIndex:
    def __init__(self, resource, hardlink, account_root, cancel):
        self.root = plain_path(account_root)
        self.cancel = cancel
        self.by_server = defaultdict(list)
        self.by_local = defaultdict(list)
        self.details = defaultdict(list)
        self.hardlinks = defaultdict(list)
        self.chat_files = {}
        self.same_copy_cache = {}
        required = {"message_id", "chat_id", "sender_id", "message_local_id", "message_svr_id",
                    "message_local_type", "message_create_time", "packed_info"}
        if not required.issubset(_columns(resource, "MessageResourceInfo")):
            raise BackupError("RESOURCE_SCHEMA_UNSUPPORTED")
        if not {"message_id", "type", "size", "status", "data_index"}.issubset(_columns(resource, "MessageResourceDetail")):
            raise BackupError("RESOURCE_SCHEMA_UNSUPPORTED")
        chats = dict(resource.execute("SELECT rowid,user_name FROM ChatName2Id"))
        senders = dict(resource.execute("SELECT rowid,user_name FROM SenderName2Id"))
        fields = ["message_id", "chat_id", "sender_id", "message_local_id", "message_svr_id",
                  "message_local_type", "message_create_time", "packed_info"]
        for row in resource.execute("SELECT " + ",".join(fields) + " FROM MessageResourceInfo"):
            check_cancel(cancel)
            item = dict(zip(fields, row))
            item["chat"] = chats.get(item["chat_id"])
            item["sender"] = senders.get(item["sender_id"])
            if item["chat"]:
                self.by_server[(item["chat"], item["message_svr_id"])].append(item)
                self.by_local[(item["chat"], item["message_local_id"], item["message_create_time"], item["message_local_type"])].append(item)
        for message, kind, size, status, data_index in resource.execute("SELECT message_id,type,size,status,data_index FROM MessageResourceDetail"):
            detail = {"type": kind, "size": size, "status": status, "data_index": data_index}
            if detail not in self.details[message]:
                self.details[message].append(detail)
        if not {"md5", "file_name", "file_size", "dir1", "dir2", "type"}.issubset(_columns(hardlink, "file_hardlink_info_v4")):
            raise BackupError("HARDLINK_SCHEMA_UNSUPPORTED")
        dirs = dict(hardlink.execute("SELECT rowid,username FROM dir2id"))
        for md5, name, size, dir1, dir2, kind in hardlink.execute("SELECT md5,file_name,file_size,dir1,dir2,type FROM file_hardlink_info_v4"):
            checksum = _hex(md5)
            if checksum:
                self.hardlinks[checksum].append({"name": name, "size": size, "month": dirs.get(dir1), "dir2": dir2, "type": kind})

    def match(self, chat, sender, local, server, stamp, kind):
        if server:
            candidates = self.by_server.get((chat, server), [])
        else:
            candidates = self.by_local.get((chat, local, stamp, kind), [])
        candidates = [item for item in candidates if item["message_create_time"] == stamp and
                      item["message_local_type"] == kind and item["sender"] == sender]
        if not candidates:
            raise BackupError("RESOURCE_ASSOCIATION_MISSING")
        if len(candidates) > 1:
            # A stable server message may have repeated resource index rows
            # after local migration. Only collapse records that prove the same
            # complete resource semantics; differing roles, lengths, states,
            # packed association bytes or indexes remain ambiguous.
            baseline = candidates[0]
            reference_details = self._detail_signature(baseline["message_id"])
            if any(item["packed_info"] != baseline["packed_info"] or
                   self._detail_signature(item["message_id"]) != reference_details for item in candidates[1:]):
                raise BackupError("RESOURCE_ASSOCIATION_AMBIGUOUS")
        return candidates[0]

    def _detail_signature(self, identity):
        return frozenset((item["type"], item["size"], item["status"], item["data_index"])
                         for item in self.details[identity])

    def _photo_paths(self, chat, digest, suffix):
        if chat not in self.chat_files:
            folder = checked_child(self.root, "msg/attach/" + hashlib.md5(chat.encode()).hexdigest())
            index = defaultdict(list)
            if folder.is_dir():
                for month in folder.iterdir():
                    check_cancel(self.cancel)
                    if not re.fullmatch(r"20[0-9]{2}-[0-9]{2}", month.name):
                        continue
                    plain_path(month)
                    image_folder = plain_path(month / "Img")
                    if not image_folder.is_dir():
                        continue
                    for path in image_folder.iterdir():
                        check_cancel(self.cancel)
                        if re.fullmatch(r"[a-fA-F0-9]{32}(?:_[ht])?\.dat", path.name):
                            plain_path(path)
                            if path.is_file():
                                index[path.name.lower()].append(path)
            self.chat_files[chat] = index
        return self.chat_files[chat].get(digest + suffix + ".dat", [])

    def photo_candidates(self, metadata, matched):
        digest = resource_digest(matched["packed_info"])
        if digest is None:
            raise BackupError("RESOURCE_LAYOUT_UNSUPPORTED")
        candidates = []
        incomplete = False
        for kind in (65537, 131073, 262145):
            quality, suffix = PHOTO_ROLES[kind]
            details = [d for d in self.details[matched["message_id"]] if d["type"] == kind and d["data_index"] == "0"]
            if len(details) > 1:
                raise BackupError("RESOURCE_ASSOCIATION_AMBIGUOUS")
            if not details:
                continue
            detail = details[0]
            paths = self._photo_paths(matched["chat"], digest, suffix)
            if not paths:
                continue
            paths = [path for path in paths if path.stat().st_size == detail["size"]]
            if detail["status"] != 1 or not paths:
                incomplete = True
                continue
            if len(paths) > 1:
                # Duplicate cache copies are safe only when their complete
                # bytes agree. A shared filename alone is not enough.
                signatures = tuple((str(path), path.stat().st_size, path.stat().st_mtime_ns) for path in paths)
                equal = self.same_copy_cache.get(signatures)
                if equal is None:
                    hashes = set()
                    for path in paths:
                        digest_state = hashlib.sha256()
                        with path.open("rb") as stream:
                            before = os.fstat(stream.fileno())
                            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                                check_cancel(self.cancel)
                                digest_state.update(chunk)
                            after = os.fstat(stream.fileno())
                        def signature(info):
                            return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns
                        if signature(before) != signature(after) or signature(before) != signature(plain_path(path).stat()):
                            raise BackupError("IMAGE_CACHE_INCOMPLETE")
                        hashes.add(digest_state.digest())
                    equal = len(hashes) == 1
                    self.same_copy_cache[signatures] = equal
                if not equal:
                    raise BackupError("RESOURCE_ASSOCIATION_AMBIGUOUS")
                paths.sort(key=str)
            attrs = ("hdlength", "tphdlength") if quality == "original" else ("length", "hevc_mid_size", "tplength") if quality == "complete-compressed" else ("cdnthumblength", "tpthumblength")
            sizes = {metadata["lengths"].get(name) for name in attrs} - {None, 0}
            candidates.append({"path": paths[0], "quality": quality, "source_size": detail["size"], "lengths": sizes})
        return candidates, incomplete

    def file_resource(self, metadata, matched, account_id):
        checksum, size = metadata["content_md5"], metadata["expected_size"]
        if checksum is None or size is None or size < 0:
            raise BackupError("ATTACHMENT_COMPLETION_UNKNOWN")
        details = [d for d in self.details[matched["message_id"]]
                   if d["type"] & 0xffff == 3 and d["size"] == size and d["status"] == 1]
        if not details:
            raise BackupError("WAITING_LOCAL_DOWNLOAD")
        candidates = []
        for item in self.hardlinks.get(checksum, []):
            if item["type"] != 1 or item["dir2"] != 0 or item["size"] != size:
                continue
            if not isinstance(item["month"], str) or not re.fullmatch(r"20[0-9]{2}-[0-9]{2}", item["month"]):
                continue
            name = item["name"]
            if not isinstance(name, str) or name in (".", "..") or any(char in name for char in ("/", "\\", ":", "\x00")):
                raise BackupError("UNSAFE_PATH")
            path = checked_child(self.root, "msg/file/" + item["month"] + "/" + name)
            if path.is_file() and path.stat().st_size == size:
                candidates.append(path)
        if not candidates:
            raise BackupError("LOCAL_ATTACHMENT_MISSING")
        # Multiple local copies with the same source content digest are not
        # different message associations. The copy engine verifies the digest.
        path = sorted(set(candidates), key=str)[0]
        extension = Path(metadata["original_name"]).suffix
        if len(extension) > 16 or not re.fullmatch(r"\.[A-Za-z0-9]+", extension):
            extension = ""
        return {"path": path, "source_root": self.root, "account_id": account_id,
                "quality": "original", "association_verified": True, "complete": True,
                "expected_size": size, "expected_source_size": size, "expected_md5": checksum,
                "extension": extension}


def _status(error):
    code = error.code if isinstance(error, (BackupError, HistoryReadError)) else "ATTACHMENT_READ_FAILED"
    if code in ("CANCELLED",):
        raise BackupError(code)
    if code in ("LOCAL_ATTACHMENT_MISSING",):
        return "missing", code
    if code in ("WAITING_LOCAL_DOWNLOAD", "ATTACHMENT_COMPLETION_UNKNOWN", "IMAGE_CACHE_INCOMPLETE"):
        return "pending", code
    if code in ("RESOURCE_ASSOCIATION_AMBIGUOUS", "RESOURCE_ASSOCIATION_MISSING", "SENDER_UNKNOWN", "UNVERIFIED_IDENTITY"):
        return "ambiguous", code
    if code in ("IMAGE_FORMAT_UNSUPPORTED", "IMAGE_MATERIAL_UNAVAILABLE", "RESOURCE_LAYOUT_UNSUPPORTED", "IMAGE_CONVERTER_UNAVAILABLE", "IMAGE_DIMENSIONS_UNSUPPORTED", "WXGF_LAYOUT_UNSUPPORTED", "WXGF_MULTIFRAME_UNSUPPORTED", "WXGF_SIZE_UNSUPPORTED"):
        return "unsupported", code
    return "failed", code


def _names(connection, identifiers, cancel):
    names = {}
    if connection is None:
        return names
    tables = {row[0] for row in connection.execute("SELECT name FROM sqlite_schema WHERE type='table'")}
    for table in ("contact", "stranger"):
        if table not in tables:
            continue
        columns = _columns(connection, table)
        user = "username" if "username" in columns else "user_name" if "user_name" in columns else None
        displays = [field for field in ("remark", "nick_name") if field in columns]
        if not user or not displays:
            continue
        for identity in identifiers - names.keys():
            check_cancel(cancel)
            row = connection.execute("SELECT " + ",".join(_quote(v) for v in displays) + " FROM " + _quote(table) + " WHERE " + _quote(user) + "=? LIMIT 1", (identity,)).fetchone()
            if row:
                name = next((v.strip() for v in row if isinstance(v, str) and v.strip() and len(v) <= 4096), None)
                if name:
                    names[identity] = name
    return names


def read_attachments(snapshot_paths, account_id, account_root, resource_path, hardlink_path,
                     contact_path=None, *, shard_epochs=None, image_material=None, cancel=None,
                     progress=None, version=SUPPORTED_VERSION, image_config_root=None, ffmpeg_path=None):
    if not is_supported_version(version):
        raise BackupError("UNSUPPORTED_VERSION")
    root = plain_path(account_root)
    if account_id_from_folder(root.name) != account_id:
        raise BackupError("ACCOUNT_MISMATCH")
    if resource_path is None or hardlink_path is None:
        raise BackupError("ATTACHMENT_RESOURCE_SNAPSHOT_UNAVAILABLE")
    failures, staged, seen_paths = [], {}, set()
    with ExitStack() as stack:
        resource = stack.enter_context(closing(_connect(resource_path, cancel)))
        hardlink = stack.enter_context(closing(_connect(hardlink_path, cancel)))
        index = ResourceIndex(resource, hardlink, root, cancel)
        for raw_path in sorted(snapshot_paths, key=lambda p: Path(p).name):
            path = Path(raw_path).resolve()
            if path in seen_paths:
                continue
            seen_paths.add(path)
            shard = _safe_shard(path)
            current = {}
            try:
                with closing(_connect(path, cancel)) as connection:
                    names = dict(connection.execute("SELECT rowid,user_name FROM Name2Id"))
                    tables = {r[0] for r in connection.execute("SELECT name FROM sqlite_schema WHERE type='table'")}
                    for chat in sorted({v for v in names.values() if isinstance(v, str) and 0 < len(v) <= 1024}):
                        table = "Msg_" + hashlib.md5(chat.encode()).hexdigest()
                        if table not in tables:
                            continue
                        columns = _columns(connection, table)
                        fields = ["local_id", "server_id", "local_type", "real_sender_id", "create_time"]
                        if not set(fields + ["message_content"]).issubset(columns):
                            raise BackupError("MESSAGE_SCHEMA_UNSUPPORTED")
                        fields += [v for v in ("message_content", "WCDB_CT_message_content", "compress_content", "WCDB_CT_compress_content") if v in columns]
                        query = "SELECT " + ",".join(_quote(v) for v in fields) + " FROM " + _quote(table) + " WHERE local_type=3 OR (local_type & 4294967295)=49"
                        for values in connection.execute(query):
                            check_cancel(cancel)
                            row = dict(zip(fields, values))
                            sender = names.get(row["real_sender_id"], "")
                            sender = sender if isinstance(sender, str) and len(sender) <= 1024 else ""
                            metadata = parse_attachment(_content(row, sender), row["local_type"], sender)
                            if metadata is None:
                                continue
                            local, server, stamp, kind = (row[v] for v in ("local_id", "server_id", "create_time", "local_type"))
                            if not isinstance(stamp, int) or stamp < 0 or stamp > 253402214400:
                                stamp = None
                            identity = stable_message_id(account_id, chat, server, shard, local)
                            fingerprint = _digest([metadata, sender, stamp, kind])
                            persistent = persistent_identity(account_id, chat, server, shard, (shard_epochs or {}).get(shard), stamp, sender, kind, fingerprint)
                            scope = persistent["identityScope"]
                            if persistent["identityType"] == "local-epoch":
                                scope = _digest([scope, persistent["identityFingerprint"]])
                            group = chat.endswith("@chatroom")
                            direction = "sent" if sender == account_id else "received" if sender and (group or sender == chat) else "unknown"
                            recipient = chat if group or direction == "sent" else account_id if direction == "received" else ""
                            event = {"account_id": account_id, "account_name": "", "conversation_id": chat,
                                     "conversation_name": "", "conversation_type": "group" if group else "private",
                                     "message_id": identity, "identity_scope": scope, "attachment_id": "primary",
                                     "sender_id": sender, "sender_name": "", "recipient_id": recipient, "recipient_name": "",
                                     "recipient_type": "group" if group else "person", "direction": direction,
                                     "timestamp": stamp, "original_name": metadata["original_name"], "kind": metadata["kind"],
                                     "status": "discovered", "error_code": ""}
                            try:
                                if persistent["identityType"] == "unverified":
                                    raise BackupError("UNVERIFIED_IDENTITY")
                                if direction == "unknown":
                                    raise BackupError("SENDER_UNKNOWN")
                                matched = index.match(chat, sender, local, server, stamp, kind)
                                if metadata["kind"] == "photo":
                                    candidates, incomplete = index.photo_candidates(metadata, matched)
                                    descriptor = ("photo", candidates, incomplete)
                                else:
                                    descriptor = ("file", index.file_resource(metadata, matched, account_id))
                            except (BackupError, OSError) as error:
                                event["status"], event["error_code"] = _status(error)
                                descriptor = None
                            item = (event, descriptor, fingerprint)
                            key = (identity, scope)
                            if key in current and (current[key][0].get("error_code") == "MESSAGE_IDENTITY_CONFLICT" or current[key][2] != fingerprint):
                                current[key][0].update(status="ambiguous", error_code="MESSAGE_IDENTITY_CONFLICT")
                                current[key] = (current[key][0], None, current[key][2])
                            else:
                                current[key] = item
                            if len(current) + len(staged) > MAX_EVENTS:
                                raise BackupError("ATTACHMENT_RESULT_LIMIT")
                for key, item in current.items():
                    if key in staged and (staged[key][0].get("error_code") == "MESSAGE_IDENTITY_CONFLICT" or item[0].get("error_code") == "MESSAGE_IDENTITY_CONFLICT" or staged[key][2] != item[2]):
                        staged[key][0].update(status="ambiguous", error_code="MESSAGE_IDENTITY_CONFLICT")
                        staged[key] = (staged[key][0], None, staged[key][2])
                    else:
                        staged[key] = item
            except (sqlite3.Error, OSError, BackupError, HistoryReadError) as error:
                check_cancel(cancel)
                failures.append({"shard": shard, "code": getattr(error, "code", "ATTACHMENT_SHARD_FAILED")})
            if progress:
                progress({"stage": "attachments", "discovered": len(staged), "shardsDone": len(seen_paths)})
        templates = [candidate["path"] for _, descriptor, _ in staged.values()
                     if descriptor and descriptor[0] == "photo" for candidate in descriptor[1]]
        if image_material is None and templates:
            image_material = derive_image_material(account_id, root, templates, cancel, config_root=image_config_root)
        events = [item[0] for item in staged.values()]
        contacts = stack.enter_context(closing(_connect(contact_path, cancel))) if contact_path else None
        identifiers = {event[field] for event in events for field in ("account_id", "conversation_id", "sender_id", "recipient_id") if event[field]}
        try:
            names = _names(contacts, identifiers, cancel)
        except (OSError, sqlite3.Error):
            names = {}
            failures.append({"code": "CONTACT_READ_FAILED", "shard": "contact.db"})
        items = []
        for event, descriptor, _ in staged.values():
            check_cancel(cancel)
            for field in ("account", "conversation", "sender", "recipient"):
                event[field + "_name"] = names.get(event[field + "_id"], "未知")
            selected = None
            if descriptor and descriptor[0] == "file":
                selected = descriptor[1]
            elif descriptor:
                candidates, incomplete = descriptor[1:]
                error = BackupError("ATTACHMENT_COMPLETION_UNKNOWN" if incomplete else "LOCAL_ATTACHMENT_MISSING")
                for candidate in candidates:
                    try:
                        info = inspect_image(candidate["path"], image_material)
                        if info["decoded_size"] not in candidate["lengths"]:
                            raise BackupError("ATTACHMENT_COMPLETION_UNKNOWN")
                        if info["format"] == "wxgf":
                            from wxgf_decoder import default_ffmpeg_path, wxgf_photo_decoder
                            executable = ffmpeg_path or default_ffmpeg_path()
                            if executable is None:
                                raise BackupError("IMAGE_CONVERTER_UNAVAILABLE")
                            decoder = wxgf_photo_decoder(image_material, executable, info["decoded_size"])
                            expected_size, extension = None, ".png"
                        elif info["format"] in ("jpeg", "png", "gif"):
                            decoder = photo_decoder(image_material)
                            expected_size = info["decoded_size"]
                            extension = ".jpg" if info["format"] == "jpeg" else "." + info["format"]
                        else:
                            raise BackupError("IMAGE_FORMAT_UNSUPPORTED")
                        selected = {"path": candidate["path"], "source_root": root, "account_id": account_id,
                                    "quality": candidate["quality"], "association_verified": True, "complete": True,
                                    "expected_size": expected_size, "expected_source_size": info["source_size"],
                                    "extension": extension, "decoder": decoder,
                                    "validator": lambda path: validate_image(path, ffmpeg_path=ffmpeg_path, cancel=cancel)}
                        event["status"] = "preview_only" if candidate["quality"] == "preview" else "discovered"
                        break
                    except (BackupError, OSError) as issue:
                        error = issue
                if selected is None:
                    event["status"], event["error_code"] = _status(error)
            items.append((event, selected))
    return {"items": items, "failures": failures, "complete": not failures,
            "counts": dict(Counter(event["status"] for event, _ in items))}
