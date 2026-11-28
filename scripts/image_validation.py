"""Fully decode local images before publishing a successful backup.

Header inspection and GDI+ dimensions do not prove an intact pixel stream. The
bundled decoder receives bytes on stdin, with no file/network input protocols,
and hashes every decoded frame. No attachment names or decoder logs are exposed.
"""
from __future__ import annotations

import io
import os
import re
import struct

from backup_store import BackupError, plain_path

MAX_HASH_OUTPUT = 8 * 1024 * 1024
FRAME_HASH = re.compile(rb"\s*0,\s*-?[0-9]+,\s*-?[0-9]+,\s*[0-9]+,\s*([0-9]+),\s*[a-fA-F0-9]{64}\s*")


def _jpeg_end(data):
    """Locate the structural EOI, ignoring marker-like bytes in segment data.

WeChat may append metadata after a complete JPEG. Preserve those bytes in the
backup, while asking the decoder to validate exactly the JPEG codestream.
"""
    if not data.startswith(b"\xff\xd8"):
        return 0
    position = 2
    saw_scan = False
    while position < len(data):
        if data[position] != 0xff:
            return 0
        while position < len(data) and data[position] == 0xff:
            position += 1
        if position >= len(data):
            return 0
        marker = data[position]
        position += 1
        if marker == 0xd9:
            return position if saw_scan else 0
        if marker in (0x00, 0xd8) or 0xd0 <= marker <= 0xd7:
            return 0
        if marker == 0x01:
            continue
        if position + 2 > len(data):
            return 0
        length = struct.unpack_from(">H", data, position)[0]
        if length < 2 or position + length > len(data):
            return 0
        position += length
        if marker != 0xda:
            continue
        saw_scan = True
        while position < len(data):
            start = data.find(b"\xff", position)
            if start < 0:
                return 0
            after = start + 1
            while after < len(data) and data[after] == 0xff:
                after += 1
            if after >= len(data):
                return 0
            if data[after] == 0x00 or 0xd0 <= data[after] <= 0xd7:
                position = after + 1
                continue
            position = start
            break
    return 0


def _gif_frames(data):
    """Count complete image blocks; FFmpeg accepts EOF after a partial GIF."""
    if len(data) < 14 or data[:6] not in (b"GIF87a", b"GIF89a"):
        return 0
    position = 13
    if data[10] & 0x80:
        position += 3 * (2 << (data[10] & 7))
    frames = 0
    while position < len(data):
        block = data[position]
        position += 1
        if block == 0x3b:
            return frames if position == len(data) else 0
        if block == 0x21:
            position += 1  # Extension label; contents use length-prefixed blocks.
        elif block == 0x2c:
            if position + 9 > len(data):
                return 0
            width, height = struct.unpack_from("<HH", data, position + 4)
            if not width or not height:
                return 0
            packed = data[position + 8]
            position += 9
            if packed & 0x80:
                position += 3 * (2 << (packed & 7))
            if position >= len(data) or not 2 <= data[position] <= 8:
                return 0
            position += 1  # LZW minimum code size, then length-prefixed data.
            frames += 1
        else:
            return 0
        while True:
            if position >= len(data):
                return 0
            length = data[position]
            position += 1
            if not length:
                break
            position += length
            if position > len(data):
                return 0
    return 0


def _png_frames(data):
    """Recognize APNG controls only at validated PNG chunk boundaries."""
    position = 8
    declared = None
    controls = 0
    while position + 12 <= len(data):
        length, tag = struct.unpack_from(">I4s", data, position)
        if tag == b"acTL":
            if declared is not None or length != 8:
                return 0, False
            declared = struct.unpack_from(">I", data, position + 8)[0]
        elif tag == b"fcTL":
            if declared is None or length != 26:
                return 0, False
            controls += 1
        elif tag == b"fdAT" and declared is None:
            return 0, False
        position += length + 12
    if declared is None:
        return 1, False
    return (declared if declared > 0 and controls == declared else 0), True


class _FrameHashes:
    """Bound the receipt and require at least one fully decoded pixel frame."""
    def __init__(self):
        self.size = 0
        self.pending = b""
        self.frames = 0

    def write(self, data):
        self.size += len(data)
        if self.size > MAX_HASH_OUTPUT:
            raise BackupError("IMAGE_VALIDATION_TOO_LARGE")
        self.pending += data
        while b"\n" in self.pending:
            line, self.pending = self.pending.split(b"\n", 1)
            if not line.strip() or line.startswith(b"#"):
                continue
            matched = FRAME_HASH.fullmatch(line)
            if matched is None or int(matched.group(1)) <= 0:
                raise BackupError("IMAGE_VALIDATION_FAILED")
            self.frames += 1
        if len(self.pending) > 4096:
            raise BackupError("IMAGE_VALIDATION_FAILED")
        return len(data)


def strict_decode_image(path, ffmpeg_path=None, cancel=None):
    """Return true only after full successful decode; cancellation propagates.

Missing runtime and unsupported/corrupt inputs are false. GIF animations retain
all their frames: the validator imposes no frame-count or first-frame shortcut.
The caller still validates source association, expected length, and PNG framing.
"""
    from media_adapter import MAX_IMAGE_BYTES, check_cancel, image_format, _validate_png
    from wxgf_decoder import _run, default_ffmpeg_path

    check_cancel(cancel)
    try:
        executable = ffmpeg_path or default_ffmpeg_path()
        if executable is None:
            return False
        path = plain_path(path)
        with path.open("rb") as stream:
            initial = os.fstat(stream.fileno())
            if not 0 < initial.st_size <= MAX_IMAGE_BYTES:
                return False
            data = bytearray()
            while True:
                check_cancel(cancel)
                chunk = stream.read(min(1024 * 1024, MAX_IMAGE_BYTES + 1 - len(data)))
                if not chunk:
                    break
                data.extend(chunk)
                if len(data) > MAX_IMAGE_BYTES:
                    return False
            final = os.fstat(stream.fileno())
            if ((initial.st_dev, initial.st_ino, initial.st_size, initial.st_mtime_ns, initial.st_ctime_ns) !=
                    (final.st_dev, final.st_ino, final.st_size, final.st_mtime_ns, final.st_ctime_ns)):
                return False
        fmt = image_format(data)
        if fmt not in ("jpeg", "png", "gif"):
            return False
        expected_frames = None
        animated_png = False
        if fmt == "gif":
            expected_frames = _gif_frames(data)
            if not expected_frames:
                return False
        elif fmt == "png":
            framing = io.BytesIO(data)
            if not _validate_png(framing) or framing.read(1):
                return False
            expected_frames, animated_png = _png_frames(data)
            if not expected_frames:
                return False
        else:
            jpeg_end = _jpeg_end(data)
            if not jpeg_end:
                return False
            data = data[:jpeg_end]
            expected_frames = 1
        demuxer = {"jpeg": "jpeg_pipe", "png": "png_pipe", "gif": "gif"}[fmt]
        if animated_png:
            demuxer = "apng"
        arguments = ["-protocol_whitelist", "pipe", "-xerror", "-err_detect", "explode",
                     "-threads", "1", "-f", demuxer]
        if fmt == "gif" or animated_png:
            arguments += ["-ignore_loop", "1"]
        arguments += ["-i", "pipe:0", "-map", "0:v:0", "-an", "-sn", "-dn",
                      "-threads", "1", "-fps_mode", "passthrough", "-c:v", "rawvideo",
                      "-f", "framehash", "-hash", "sha256", "pipe:1"]
        receipt = _FrameHashes()
        _run(executable, arguments, data, receipt, cancel)
        return (receipt.frames > 0 and not receipt.pending.strip() and
                (expected_frames is None or receipt.frames == expected_frames))
    except BackupError as error:
        if error.code == "CANCELLED":
            raise
        return False
    except (OSError, ValueError):
        return False
