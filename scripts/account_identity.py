"""Read only the stable username field from Weixin's local account metadata.

This is an independent implementation of the observed MMKV/CFB file layout.
The last-login field alone is not proof of a currently connected account: callers
must also verify the database key against the selected live Weixin process.
"""
from __future__ import annotations

import re
import stat
import struct
from pathlib import Path
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms
from cryptography.hazmat.decrepit.ciphers.modes import CFB


def _plain_path(path: Path) -> bool:
    """Reject symbolic links and Windows junction/reparse points."""
    info = path.lstat()
    return not stat.S_ISLNK(info.st_mode) and not getattr(info, "st_file_attributes", 0) & 0x400


def account_id_from_folder(name: str) -> str | None:
    if not isinstance(name, str) or not re.fullmatch(r"[A-Za-z0-9_.-]{1,133}", name):
        return None
    candidate = re.sub(r"_[0-9a-fA-F]{4}$", "", name)
    if candidate in (".", "..", "all_users") or not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", candidate):
        return None
    return candidate


def discover_accounts(root: Path) -> list[dict]:
    """List unique local data folders, without claiming an account is online.

    Labels are stable local IDs until a verified read can obtain the account's
    own contact name. Duplicate IDs and links outside the selected root are
    omitted rather than choosing an arbitrary source.
    """
    try:
        root = Path(root).resolve(strict=True)
        candidates = []
        for folder in root.iterdir():
            identity = account_id_from_folder(folder.name)
            if identity is None:
                continue
            try:
                if not _plain_path(folder) or not folder.is_dir() or folder.resolve(strict=True).parent != root:
                    continue
                storage = folder / "db_storage"
                if not _plain_path(storage) or not storage.is_dir() or storage.resolve(strict=True).parent != folder:
                    continue
            except (OSError, ValueError):
                continue
            candidates.append({"id": identity, "label": identity, "folder": str(folder)})
        counts = {}
        for item in candidates:
            counts[item["id"]] = counts.get(item["id"], 0) + 1
        return sorted((item for item in candidates if counts[item["id"]] == 1), key=lambda item: item["id"])
    except (OSError, ValueError):
        return []


def message_sources(storage: Path) -> list[Path]:
    """Return ordinary message files within this account's ordinary directory."""
    storage = Path(storage).resolve(strict=True)
    message = storage / "message"
    if not _plain_path(message) or not message.is_dir() or message.resolve(strict=True).parent != storage:
        raise ValueError("INVALID_ACCOUNT_SOURCE")
    result = []
    for path in message.glob("message_*.db"):
        if not re.fullmatch(r"message_[0-9]+\.db", path.name):
            continue
        if not _plain_path(path) or not path.is_file() or path.resolve(strict=True).parent != message:
            raise ValueError("INVALID_ACCOUNT_SOURCE")
        result.append(path)
    return sorted(result)


def _varint(data, offset):
    value = 0
    for shift in range(0, 64, 7):
        if offset >= len(data):
            raise ValueError("invalid_account_metadata")
        byte = data[offset]
        offset += 1
        if shift == 63 and byte > 1:
            raise ValueError("invalid_account_metadata")
        value |= (byte & 127) << shift
        if not byte & 128:
            return value, offset
    raise ValueError("invalid_account_metadata")


def extract_username(plain):
    if len(plain) < 4:
        raise ValueError("invalid_account_metadata")
    offset = 4
    result = None
    while offset < len(plain):
        length, offset = _varint(plain, offset)
        if length > len(plain) - offset:
            raise ValueError("invalid_account_metadata")
        key = plain[offset:offset + length]
        offset += length
        size, offset = _varint(plain, offset)
        if size > len(plain) - offset:
            raise ValueError("invalid_account_metadata")
        if key == b"mmkv_key_user_name":
            if not size:
                result = None
            else:
                value = plain[offset:offset + size]
                text_size, start = _varint(value, 0)
                if start + text_size != len(value) or text_size > 128:
                    raise ValueError("invalid_account_metadata")
                candidate = value[start:].decode("utf-8", "strict")
                if not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", candidate):
                    raise ValueError("invalid_account_metadata")
                result = candidate
        offset += size
    return result


def _file_signature(path):
    stat = path.stat()
    return stat.st_size, stat.st_mtime_ns, stat.st_ctime_ns, stat.st_dev, stat.st_ino


def _read_metadata_file(path, limit):
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    if len(data) > limit:
        raise ValueError("invalid_account_metadata")
    return data


def current_username(root: Path):
    path = root / "all_users" / "config" / "global_config"
    meta = path.with_suffix(".crc")
    try:
        before = tuple(_file_signature(p) for p in (path, meta))
        if before[0][0] > 4 * 1024 * 1024 or before[1][0] > 65536:
            return None
        data = _read_metadata_file(path, 4 * 1024 * 1024)
        header = _read_metadata_file(meta, 65536)
        after = tuple(_file_signature(p) for p in (path, meta))
        if before != after or len(data) < 8 or len(header) < 32:
            return None
        size = struct.unpack_from("<I", data)[0]
        if not 0 < size <= len(data) - 4:
            size = struct.unpack_from("<I", header, 28)[0]
        if not 0 < size <= len(data) - 4:
            return None
        decryptor = Cipher(algorithms.AES(b"xwechat_crypt_ke"), CFB(header[12:28])).decryptor()
        return extract_username(decryptor.update(data[4:4 + size]) + decryptor.finalize())
    except (OSError, ValueError, UnicodeError):
        return None
