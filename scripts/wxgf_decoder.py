"""Decode the verified static WXGF 0x12/0x13 variants using bundled FFmpeg.

All media input is local. HEVC arrives on stdin; the only file inputs are PNGs
created in this decoder's private temporary directory. Network protocols are
disabled, diagnostics are suppressed, and child processes are bounded/cancelled.
"""
from __future__ import annotations

import io
import os
from pathlib import Path
import queue
import re
import struct
import subprocess
import sys
import tempfile
import threading
import time

from backup_store import BackupError, plain_path
from media_adapter import MAX_IMAGE_BYTES, check_cancel, decode_v2, validate_image, _validate_png

MAX_PIXELS = 32000000
MAX_WXGF = 64 * 1024 * 1024


def default_ffmpeg_path():
    if getattr(sys, "frozen", False):
        path = Path(sys.executable).parent / "ffmpeg" / "ffmpeg.exe"
    else:
        path = Path(__file__).resolve().parents[1] / "build" / "ffmpeg-runtime" / "ffmpeg.exe"
    return path if path.is_file() else None


def wxgf_layout(data):
    if not isinstance(data, bytes) or len(data) < 32 or len(data) > MAX_WXGF or data[:4] != b"wxgf":
        raise BackupError("WXGF_LAYOUT_UNSUPPORTED")
    variant = data[4]
    if variant not in (0x12, 0x13):
        raise BackupError("WXGF_LAYOUT_UNSUPPORTED")
    width, height = struct.unpack_from(">HH", data, 7)
    if not width or not height or width * height > MAX_PIXELS:
        raise BackupError("IMAGE_DIMENSIONS_UNSUPPORTED")
    starts = [match.start() for match in re.finditer(b"\x00\x00\x00?\x01", data)
              if match.end() + 1 < len(data) and (data[match.end()] >> 1) & 63 == 32]
    required = 2 if variant == 0x12 else 1
    if len(starts) != required or starts[0] > 4096:
        raise BackupError("WXGF_LAYOUT_UNSUPPORTED")
    segments = []
    for i, start in enumerate(starts):
        end = starts[i + 1] if i + 1 < len(starts) else len(data)
        value = data[start:end]
        nals = [match.end() for match in re.finditer(b"\x00\x00\x00?\x01", value)
                if match.end() + 2 < len(value)]
        types = [(value[offset] >> 1) & 63 for offset in nals]
        # Exactly one independently decodable static picture per plane.
        if not all(kind in types for kind in (32, 33, 34)) or not any(kind in (19, 20, 21) for kind in types):
            raise BackupError("WXGF_LAYOUT_UNSUPPORTED")
        # first_slice_segment_in_pic_flag is the first RBSP bit after the
        # two-byte HEVC NAL header. Count pictures, not slices: a still may
        # contain several slices, while accepting only the first decoded frame
        # would silently truncate an animation or an unknown multi-frame layout.
        pictures = sum(1 for offset in nals if (value[offset] >> 1) & 63 < 32 and value[offset + 2] & 0x80)
        if pictures != 1:
            raise BackupError("WXGF_MULTIFRAME_UNSUPPORTED")
        segments.append(value)
    return width, height, segments


def _run(executable, arguments, data, target, cancel=None, timeout=45):
    """Bounded producer/consumer pipes keep cancellation and output responsive."""
    executable = plain_path(executable)
    if executable.name.lower() != "ffmpeg.exe" or not executable.is_file():
        raise BackupError("IMAGE_CONVERTER_UNAVAILABLE")
    check_cancel(cancel)
    process = subprocess.Popen([str(executable), "-hide_banner", "-loglevel", "error", "-nostdin",
                                "-max_alloc", str(MAX_IMAGE_BYTES), *arguments],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                               creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    chunks = queue.Queue(maxsize=4)
    stopped = threading.Event()
    failures = []

    def feed():
        try:
            if data:
                for offset in range(0, len(data), 65536):
                    if stopped.is_set():
                        break
                    process.stdin.write(data[offset:offset + 65536])
        except (OSError, ValueError):
            failures.append(True)
        finally:
            try:
                process.stdin.close()
            except OSError:
                pass

    def drain():
        try:
            while not stopped.is_set():
                chunk = process.stdout.read(65536)
                while not stopped.is_set():
                    try:
                        chunks.put(chunk, timeout=.1)
                        break
                    except queue.Full:
                        pass
                if not chunk:
                    break
        except (OSError, ValueError):
            failures.append(True)
        finally:
            try:
                process.stdout.close()
            except OSError:
                pass

    sender = threading.Thread(target=feed, daemon=True)
    receiver = threading.Thread(target=drain, daemon=True)
    sender.start()
    receiver.start()
    size = 0
    start = time.monotonic()
    try:
        while True:
            check_cancel(cancel)
            if time.monotonic() - start > timeout:
                raise BackupError("IMAGE_CONVERSION_TIMEOUT")
            try:
                chunk = chunks.get(timeout=.1)
            except queue.Empty:
                if not receiver.is_alive():
                    raise BackupError("IMAGE_CONVERSION_FAILED")
                continue
            if not chunk:
                break
            size += len(chunk)
            if size > MAX_IMAGE_BYTES:
                raise BackupError("IMAGE_OUTPUT_TOO_LARGE")
            target.write(chunk)
        process.wait(timeout=5)
        sender.join(timeout=5)
        receiver.join(timeout=5)
        if process.returncode != 0 or not size or failures:
            raise BackupError("IMAGE_CONVERSION_FAILED")
    except subprocess.TimeoutExpired:
        raise BackupError("IMAGE_CONVERSION_TIMEOUT") from None
    finally:
        stopped.set()
        if process.poll() is None:
            process.kill()
            process.wait(timeout=5)
        sender.join(timeout=5)
        receiver.join(timeout=5)


def _png_dimensions(path):
    with Path(path).open("rb") as stream:
        header = stream.read(26)
    if len(header) < 26 or header[:8] != b"\x89PNG\r\n\x1a\n" or header[12:16] != b"IHDR":
        raise BackupError("IMAGE_CONVERSION_FAILED")
    return struct.unpack_from(">II", header, 16), header[25]


def _single_png(path):
    # image2pipe concatenates images. A second image must not hide after IEND.
    with Path(path).open("rb") as stream:
        return _validate_png(stream) and not stream.read(1)


def convert_wxgf(data, target, executable, cancel=None, work_parent=None):
    width, height, segments = wxgf_layout(data)
    if work_parent is None:
        work_parent = Path(os.environ.get("LOCALAPPDATA", tempfile.gettempdir())) / "WechatMentions" / "work"
    work_parent = plain_path(work_parent)
    work_parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="image-", dir=work_parent) as temp:
        folder = Path(temp)
        files = []
        for index, segment in enumerate(segments):
            check_cancel(cancel)
            path = folder / ("plane-" + str(index) + ".png")
            with path.open("xb") as stream:
                _run(executable, ["-protocol_whitelist", "pipe", "-xerror", "-err_detect", "explode", "-threads", "1", "-f", "hevc",
                                  "-i", "pipe:0", "-frames:v", "2", "-threads", "1", "-f", "image2pipe",
                                  "-c:v", "png", "pipe:1"], segment, stream, cancel)
            dimensions, _ = _png_dimensions(path)
            # HEVC may pad an odd dimension by one pixel; the WXGF header is
            # the display rectangle, so reject other mismatches rather than
            # rescaling an unrelated frame.
            if dimensions[0] not in (width, width + 1) or dimensions[1] not in (height, height + 1):
                raise BackupError("IMAGE_DIMENSIONS_MISMATCH")
            if not _single_png(path) or not validate_image(path, executable, cancel):
                raise BackupError("IMAGE_CONVERSION_FAILED")
            files.append(path)
        output = folder / "output.png"
        with output.open("xb") as stream:
            if len(files) == 2:
                # Verified 0x12 stores alpha first, then colour. Preserve both.
                arguments = ["-protocol_whitelist", "file,pipe", "-i", str(files[1]), "-i", str(files[0]),
                             "-filter_complex", "[0:v][1:v]alphamerge,crop=" + str(width) + ":" + str(height)]
            else:
                arguments = ["-protocol_whitelist", "file,pipe", "-i", str(files[0]),
                             "-vf", "crop=" + str(width) + ":" + str(height)]
            _run(executable, arguments + ["-frames:v", "1", "-threads", "1", "-f", "image2pipe", "-c:v", "png", "pipe:1"], None, stream, cancel)
        dimensions, color = _png_dimensions(output)
        if dimensions != (width, height) or (len(files) == 2 and color != 6) or not _single_png(output) or not validate_image(output, executable, cancel):
            raise BackupError("IMAGE_CONVERSION_FAILED")
        with output.open("rb") as stream:
            while True:
                check_cancel(cancel)
                chunk = stream.read(65536)
                if not chunk:
                    break
                target.write(chunk)


def wxgf_photo_decoder(material, executable, expected_input_size):
    if isinstance(expected_input_size, bool) or not isinstance(expected_input_size, int) or expected_input_size <= 0:
        raise BackupError("IMAGE_CACHE_INCOMPLETE")
    if expected_input_size > MAX_WXGF:
        raise BackupError("WXGF_SIZE_UNSUPPORTED")

    class LimitedBuffer(io.BytesIO):
        def write(self, data):
            if self.tell() + len(data) > expected_input_size:
                raise BackupError("IMAGE_CACHE_INCOMPLETE")
            return super().write(data)

    def decode(source, target, cancel=None):
        buffer = LimitedBuffer()
        decode_v2(source, buffer, material, cancel)
        if buffer.tell() != expected_input_size or buffer.tell() > MAX_WXGF:
            raise BackupError("IMAGE_CACHE_INCOMPLETE")
        convert_wxgf(buffer.getvalue(), target, executable, cancel)
    return decode
