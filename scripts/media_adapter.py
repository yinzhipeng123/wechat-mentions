"""Version-scoped local image cache decoding; no network or persisted key material.

The V2 layout is independently implemented from the observed 4.2.x caches
(verified on 4.2.0.53 / 4.2.1.56 / 4.2.1.57): 15-byte header, padded AES
prefix, clear middle, single-byte XOR tail. Derived materials are accepted only
against multiple resources in the selected account.
"""
from __future__ import annotations

import ctypes
import hashlib
import os
from pathlib import Path
import re
import struct
import zlib

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

from account_identity import account_id_from_folder
from backup_store import BackupError, checked_child, plain_path, within

SUPPORTED_VERSION = "4.2.1.57"
VERIFIED_VERSIONS = frozenset(("4.2.0.53", "4.2.1.56", "4.2.1.57"))
SUPPORTED_VERSIONS = VERIFIED_VERSIONS
_SUPPORTED_VERSION_RE = re.compile(r"^(?:[4-9]|[1-9][0-9]+)\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$")


def is_supported_version(version) -> bool:
    return isinstance(version, str) and bool(_SUPPORTED_VERSION_RE.fullmatch(version))
V2_MAGIC = bytes.fromhex("070856320807")
MAX_IMAGE_BYTES = 256 * 1024 * 1024
CHUNK = 1024 * 1024


def check_cancel(cancel):
    if cancel is not None and (cancel() if callable(cancel) else cancel.is_set()):
        raise BackupError("CANCELLED")


def image_format(data):
    if data.startswith(b"\xff\xd8\xff"):
        return "jpeg"
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "png"
    if data.startswith((b"GIF87a", b"GIF89a")):
        return "gif"
    if data.startswith(b"wxgf"):
        return "wxgf"
    if len(data) >= 12 and data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "webp"
    return None


def _v2_layout(header, size):
    if len(header) < 15 or header[:6] != V2_MAGIC:
        raise BackupError("IMAGE_FORMAT_UNSUPPORTED")
    aes_size, xor_size = struct.unpack_from("<II", header, 6)
    encrypted_size = aes_size + (16 - aes_size % 16)
    aes_end = 15 + encrypted_size
    xor_start = size - xor_size
    if not 16 <= aes_size <= MAX_IMAGE_BYTES or not aes_end <= xor_start <= size <= MAX_IMAGE_BYTES:
        raise BackupError("IMAGE_CACHE_INCOMPLETE")
    return aes_size, encrypted_size, aes_end, xor_start, size - 15 - (16 - aes_size % 16)


def _decrypt_block(key, block):
    decoder = Cipher(algorithms.AES(key), modes.ECB()).decryptor()
    return decoder.update(block) + decoder.finalize()


def derive_image_material(account_id, account_root, template_paths, cancel=None, *, config_root=None):
    """Use local filename metadata; never scan unrelated files or persist material.

    A candidate must decrypt three distinct account-owned cache blocks to
    supported signatures and valid complete PKCS7 prefix padding. Missing
    templates/material leaves photos unavailable; it does not affect files.
    """
    account_root = plain_path(account_root)
    if account_id_from_folder(account_root.name) != account_id:
        raise BackupError("ACCOUNT_MISMATCH")
    templates = []
    seen = set()
    for value in template_paths:
        check_cancel(cancel)
        path = plain_path(value)
        if not within(path, account_root):
            raise BackupError("SOURCE_OUTSIDE_ACCOUNT")
        try:
            with path.open("rb") as stream:
                size = os.fstat(stream.fileno()).st_size
                header = stream.read(31)
                aes_size, encrypted, _, _, _ = _v2_layout(header, size)
                if encrypted > 1024 * 1024:
                    continue
                stream.seek(15)
                block = stream.read(encrypted)
            signature = hashlib.sha256(block).digest()
            if len(block) != encrypted or signature in seen:
                continue
            seen.add(signature)
            templates.append((block, aes_size))
            if len(templates) == 3:
                break
        except (OSError, BackupError):
            continue
    if len(templates) < 3:
        return None
    root = plain_path(config_root or (Path(os.environ.get("APPDATA", Path.home() / "AppData/Roaming")) / "Tencent/xwechat"))
    if not root.is_dir():
        return None
    # The documented local statistics files contain UIN in their basename.
    # No file contents, credentials, or other profile fields are read.
    uins = set()
    visited = 0
    for directory, names, files in os.walk(root, followlinks=False):
        check_cancel(cancel)
        names[:] = [name for name in names if _ordinary_child(Path(directory) / name)]
        for name in files:
            visited += 1
            if visited > 20000:
                break
            match = re.fullmatch(r"key_([0-9]{1,20})_[A-Za-z0-9_.-]*\.statistic", name)
            if match and _ordinary_child(Path(directory) / name):
                uins.add(match.group(1))
        if visited > 20000:
            break
    matches = []
    for uin in sorted(uins):
        check_cancel(cancel)
        key = hashlib.md5((uin + account_id).encode("utf-8")).hexdigest()[:16].encode("ascii")
        good = True
        for block, size in templates:
            clear = _decrypt_block(key, block)
            padding = 16 - size % 16
            if (image_format(clear) is None or clear[-padding:] != bytes([padding]) * padding):
                good = False
                break
        if good:
            matches.append((key, int(uin) & 255))
    return matches[0] if len(matches) == 1 else None


def _ordinary_child(path):
    try:
        plain_path(path)
        return True
    except (OSError, BackupError):
        return False


def inspect_image(path, material):
    """Inspect a bounded header. Full decode and validation happen during copy."""
    path = plain_path(path)
    with path.open("rb") as stream:
        size = os.fstat(stream.fileno()).st_size
        header = stream.read(31)
    if material is None:
        raise BackupError("IMAGE_MATERIAL_UNAVAILABLE")
    _, _, _, _, decoded_size = _v2_layout(header, size)
    fmt = image_format(_decrypt_block(material[0], header[15:31]))
    if fmt is None:
        raise BackupError("IMAGE_FORMAT_UNSUPPORTED")
    return {"format": fmt, "source_size": size, "decoded_size": decoded_size}


def decode_v2(source, target, material, cancel=None):
    check_cancel(cancel)
    source.seek(0, os.SEEK_END)
    size = source.tell()
    source.seek(0)
    header = source.read(15)
    aes_size, encrypted, aes_end, xor_start, _ = _v2_layout(header, size)
    if material is None or len(material[0]) != 16 or not 0 <= material[1] <= 255:
        raise BackupError("IMAGE_MATERIAL_UNAVAILABLE")
    decoder = Cipher(algorithms.AES(material[0]), modes.ECB()).decryptor()
    remaining = encrypted
    pending = b""
    while remaining:
        check_cancel(cancel)
        data = source.read(min(CHUNK, remaining))
        if not data:
            raise BackupError("IMAGE_CACHE_INCOMPLETE")
        remaining -= len(data)
        pending += decoder.update(data)
        if len(pending) > 16:
            target.write(pending[:-16])
            pending = pending[-16:]
    pending += decoder.finalize()
    padding = 16 - aes_size % 16
    if len(pending) < padding or pending[-padding:] != bytes([padding]) * padding:
        raise BackupError("IMAGE_DECODE_FAILED")
    target.write(pending[:-padding])
    remaining = xor_start - aes_end
    while remaining:
        check_cancel(cancel)
        data = source.read(min(CHUNK, remaining))
        if not data:
            raise BackupError("IMAGE_CACHE_INCOMPLETE")
        target.write(data)
        remaining -= len(data)
    translation = bytes(value ^ material[1] for value in range(256))
    remaining = size - xor_start
    while remaining:
        check_cancel(cancel)
        data = source.read(min(CHUNK, remaining))
        if not data:
            raise BackupError("IMAGE_CACHE_INCOMPLETE")
        target.write(data.translate(translation))
        remaining -= len(data)


def _validate_png(stream):
    if stream.read(8) != b"\x89PNG\r\n\x1a\n":
        return False
    saw_header = saw_data = False
    while True:
        header = stream.read(8)
        if len(header) != 8:
            return False
        length, tag = struct.unpack(">I4s", header)
        if length > MAX_IMAGE_BYTES:
            return False
        if not saw_header:
            if tag != b"IHDR" or length != 13:
                return False
            saw_header = True
        crc = zlib.crc32(tag)
        left = length
        while left:
            data = stream.read(min(CHUNK, left))
            if not data:
                return False
            crc = zlib.crc32(data, crc)
            left -= len(data)
        expected = stream.read(4)
        if len(expected) != 4 or crc & 0xffffffff != struct.unpack(">I", expected)[0]:
            return False
        saw_data |= tag == b"IDAT"
        if tag == b"IEND":
            return length == 0 and saw_data


def _gdiplus_validate(path):
    """Use the OS image decoder without displaying or executing the attachment."""
    if os.name != "nt":
        return None
    class Startup(ctypes.Structure):
        _fields_ = [("version", ctypes.c_uint32), ("callback", ctypes.c_void_p),
                    ("background", ctypes.c_int), ("external", ctypes.c_int)]
    gdip = ctypes.WinDLL("gdiplus")
    token = ctypes.c_size_t()
    startup = Startup(1, None, 0, 0)
    gdip.GdiplusStartup.argtypes = [ctypes.POINTER(ctypes.c_size_t), ctypes.POINTER(Startup), ctypes.c_void_p]
    gdip.GdipLoadImageFromFile.argtypes = [ctypes.c_wchar_p, ctypes.POINTER(ctypes.c_void_p)]
    gdip.GdipGetImageWidth.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint)]
    gdip.GdipGetImageHeight.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint)]
    gdip.GdipDisposeImage.argtypes = [ctypes.c_void_p]
    gdip.GdiplusShutdown.argtypes = [ctypes.c_size_t]
    if gdip.GdiplusStartup(ctypes.byref(token), ctypes.byref(startup), None):
        return False
    image = ctypes.c_void_p()
    try:
        if gdip.GdipLoadImageFromFile(str(Path(path).resolve()), ctypes.byref(image)):
            return False
        width, height = ctypes.c_uint(), ctypes.c_uint()
        return (gdip.GdipGetImageWidth(image, ctypes.byref(width)) == 0 and
                gdip.GdipGetImageHeight(image, ctypes.byref(height)) == 0 and
                0 < width.value <= 65535 and 0 < height.value <= 65535 and
                width.value * height.value <= 100000000)
    finally:
        if image:
            gdip.GdipDisposeImage(image)
        gdip.GdiplusShutdown(token)


def validate_image(path, ffmpeg_path=None, cancel=None):
    check_cancel(cancel)
    path = plain_path(path)
    if not 0 < path.stat().st_size <= MAX_IMAGE_BYTES:
        return False
    with path.open("rb") as stream:
        fmt = image_format(stream.read(16))
        stream.seek(0)
        if fmt == "png" and not _validate_png(stream):
            return False
        if fmt not in ("jpeg", "png", "gif"):
            return False
        if fmt == "jpeg":
            data = stream.read(MAX_IMAGE_BYTES + 1)
            if b"\xff\xd9" not in data or b"\xff\xda" not in data:
                return False
    os_result = _gdiplus_validate(path)
    if os_result is False:
        return False
    # Loading dimensions may leave pixel data undecoded. Require every frame
    # to decode before the storage engine publishes a successful copy.
    from image_validation import strict_decode_image
    return strict_decode_image(path, ffmpeg_path, cancel)


def photo_decoder(material):
    def decode(source, target, cancel=None):
        decode_v2(source, target, material, cancel)
    return decode
