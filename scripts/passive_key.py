"""Bounded, read-only Windows Weixin database-key feasibility probe.

This module has no CLI and does nothing on import. The caller must first verify
that ``pid`` is the intended Weixin process and that the supplied database page
and Weixin.dll belong to that installation/account. Only a SQLCipher page-HMAC
match is returned as evidence. No process writes, injection, privilege changes,
process restart, logging, network operations, or secret persistence are used.

The data layouts were independently implemented from these public format
observations (not copied source): WeChatDataAnalysis key_v4.py/dll_key_scan.py,
and the SQLCipher 4 page layout. Runtime dependencies are Python's standard
library only. Returned bytes remain sensitive in-memory material; callers must
not print them or include them in diagnostics.
"""

from __future__ import annotations

import ctypes
import hashlib
import hmac
import os
import re
import struct
import time
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Iterable, Mapping


PAGE_SIZE = 4096
CHUNK_SIZE = 2 * 1024 * 1024
MAX_USER_ADDRESS = 0x00007FFFFFFF0000
MAX_CANDIDATES = 8192
PROCESS_READ_QUERY = 0x0010 | 0x0400
MEM_COMMIT = 0x1000
MEM_PRIVATE = 0x20000
READABLE = frozenset((0x02, 0x04, 0x08, 0x20, 0x40, 0x80))
_STRING_TAIL = bytes(8) + struct.pack("<QQ", 32, 47)
_DLL_PATTERN = re.compile(
    b"\x48\xBA(.{8}).{3,8}?\x48\xBA(.{8}).{3,8}?"
    b"\x48\xBA(.{8}).{3,8}?\x48\xBA(.{8}).{3,8}?\x48\x85\xC0",
    re.DOTALL,
)
Progress = Callable[[dict], None] | None
Cancel = Callable[[], bool] | object | None


class ProbeError(RuntimeError):
    """A sanitized reason code; never contains paths, addresses, or secret data."""


class ProbeCancelled(ProbeError):
    pass


@dataclass
class CandidateBatch:
    candidates: list[bytes] = field(repr=False)
    complete: bool = True
    regions: int = 0
    bytes_read: int = 0


def _cancelled(cancel: Cancel) -> bool:
    if cancel is None:
        return False
    if callable(cancel):
        return bool(cancel())
    return bool(cancel.is_set())


def _check_cancel(cancel: Cancel) -> None:
    if _cancelled(cancel):
        raise ProbeCancelled("cancelled")


def _report(progress: Progress, stage: str, **counts: int | bool | float) -> None:
    if progress is not None:
        progress(dict(stage=stage, **counts))


def potential_key(value: bytes) -> bool:
    """A search heuristic only; acceptance always requires page authentication."""
    return len(value) == 32 and len(set(value)) >= 15 and sum(32 <= b < 127 for b in value) <= 24


def descriptor_pointers(data: bytes) -> Iterable[int]:
    """Find candidate MSVC string pointers without dereferencing any memory."""
    offset = 8
    while True:
        found = data.find(_STRING_TAIL, offset)
        if found < 0:
            return
        pointer = struct.unpack_from("<Q", data, found - 8)[0]
        if 0x10000 <= pointer <= MAX_USER_ADDRESS - 32:
            yield pointer
        offset = found + 1


def page_key_matches(passphrase: bytes, first_page: bytes) -> bool:
    if len(passphrase) != 32 or len(first_page) != PAGE_SIZE:
        return False
    salt = first_page[:16]
    encryption_key = hashlib.pbkdf2_hmac("sha512", passphrase, salt, 256000, 32)
    mac_key = hashlib.pbkdf2_hmac("sha512", encryption_key, bytes(b ^ 0x3A for b in salt), 2, 32)
    tag = hmac.digest(mac_key, first_page[16:4032] + struct.pack("<I", 1), "sha512")
    return hmac.compare_digest(tag, first_page[4032:4096])


def _executable_sections(handle, length: int) -> list[tuple[int, int]]:
    """Read only PE metadata and reject truncated or non-x64 images."""
    handle.seek(0)
    dos = handle.read(64)
    if len(dos) != 64 or dos[:2] != b"MZ":
        raise ProbeError("invalid_dll_format")
    pe_offset = struct.unpack_from("<I", dos, 0x3C)[0]
    if pe_offset > length - 24:
        raise ProbeError("invalid_dll_format")
    handle.seek(pe_offset)
    header = handle.read(24)
    if len(header) != 24 or header[:4] != b"PE\x00\x00":
        raise ProbeError("invalid_dll_format")
    machine, section_count = struct.unpack_from("<HH", header, 4)
    optional_size = struct.unpack_from("<H", header, 20)[0]
    section_offset = pe_offset + 24 + optional_size
    if machine != 0x8664 or not 0 < section_count <= 96 or optional_size < 2:
        raise ProbeError("unsupported_dll_format")
    if section_offset + 40 * section_count > length:
        raise ProbeError("invalid_dll_format")
    if handle.read(2) != b"\x0b\x02":
        raise ProbeError("unsupported_dll_format")
    handle.seek(section_offset)
    sections = []
    for _ in range(section_count):
        section = handle.read(40)
        size, offset = struct.unpack_from("<II", section, 16)
        flags = struct.unpack_from("<I", section, 36)[0]
        if offset > length or size > length - offset:
            raise ProbeError("invalid_dll_format")
        if size and flags & 0x20000000:
            sections.append((offset, size))
    return sections


def extract_xor_masks(dll_path: Path, progress: Progress = None, cancel: Cancel = None,
                      *, deadline: float | None = None) -> list[bytes]:
    """Read executable sections only; an absent signature leaves raw-key mode."""
    _check_cancel(cancel)
    if Path(dll_path).name.casefold() != "weixin.dll":
        raise ProbeError("unexpected_dll_name")
    deadline = time.monotonic() + 30 if deadline is None else deadline
    masks: list[bytes] = []
    scanned = 0
    try:
        with Path(dll_path).open("rb") as handle:
            length = os.fstat(handle.fileno()).st_size
            for offset, size in _executable_sections(handle, length):
                overlap = b""
                position = 0
                while position < size:
                    _check_cancel(cancel)
                    if time.monotonic() >= deadline:
                        raise ProbeError("dll_scan_timeout")
                    handle.seek(offset + position)
                    block = handle.read(min(CHUNK_SIZE, size - position))
                    if not block:
                        raise ProbeError("dll_changed_during_scan")
                    data = overlap + block
                    for match in _DLL_PATTERN.finditer(data):
                        mask = b"".join(match.groups())
                        if mask not in masks:
                            masks.append(mask)
                            if len(masks) > 16:
                                raise ProbeError("dll_signature_ambiguous")
                    overlap = data[-100:]
                    position += len(block)
                    scanned += len(block)
            _report(progress, "dll_scan_complete", masks=len(masks), bytes_read=scanned)
    except OSError:
        raise ProbeError("dll_read_failed") from None
    return masks


class _MemoryInfo(ctypes.Structure):
    _fields_ = [
        ("BaseAddress", ctypes.c_uint64), ("AllocationBase", ctypes.c_uint64),
        ("AllocationProtect", ctypes.c_uint32), ("PartitionId", ctypes.c_uint16),
        ("_padding", ctypes.c_uint16), ("RegionSize", ctypes.c_uint64),
        ("State", ctypes.c_uint32), ("Protect", ctypes.c_uint32), ("Type", ctypes.c_uint32),
    ]


class _ProcessReader:
    """The entire Windows API boundary: four read-only operations."""

    def __init__(self, pid: int):
        if os.name != "nt" or ctypes.sizeof(ctypes.c_void_p) != 8:
            raise ProbeError("windows_x64_required")
        if not isinstance(pid, int) or not 0 < pid <= 0xFFFFFFFF:
            raise ProbeError("invalid_process_id")
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        self._open = kernel.OpenProcess
        self._open.argtypes = (ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32)
        self._open.restype = ctypes.c_void_p
        self._read = kernel.ReadProcessMemory
        self._read.argtypes = (ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p,
                               ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t))
        self._read.restype = ctypes.c_int
        self._query = kernel.VirtualQueryEx
        self._query.argtypes = (ctypes.c_void_p, ctypes.c_void_p,
                                ctypes.POINTER(_MemoryInfo), ctypes.c_size_t)
        self._query.restype = ctypes.c_size_t
        self._close = kernel.CloseHandle
        self._close.argtypes = (ctypes.c_void_p,)
        self._close.restype = ctypes.c_int
        self.handle = self._open(PROCESS_READ_QUERY, False, pid)
        if not self.handle:
            raise ProbeError("process_read_access_denied_or_gone")
        self.deadline = float("inf")
        self.cancel = None
        self.scan_incomplete = False

    def close(self) -> None:
        if self.handle:
            self._close(self.handle)
            self.handle = None

    def regions(self) -> Iterable[tuple[int, int]]:
        address = 0
        while address < MAX_USER_ADDRESS:
            _check_cancel(self.cancel)
            if time.monotonic() >= self.deadline:
                self.scan_incomplete = True
                return
            info = _MemoryInfo()
            if self._query(self.handle, ctypes.c_void_p(address), ctypes.byref(info), ctypes.sizeof(info)) != ctypes.sizeof(info):
                # Even an expected end-of-address-space error is conservatively
                # incomplete; a valid matched key remains useful independently.
                self.scan_incomplete = True
                return
            next_address = info.BaseAddress + info.RegionSize
            if info.RegionSize == 0 or next_address <= address:
                return
            if (info.State == MEM_COMMIT and info.Type == MEM_PRIVATE
                    and not info.Protect & (0x100 | 0x01) and (info.Protect & 0xFF) in READABLE):
                yield info.BaseAddress, min(info.RegionSize, MAX_USER_ADDRESS - info.BaseAddress)
            address = next_address

    def read(self, address: int, size: int) -> bytes:
        if not 0x10000 <= address <= MAX_USER_ADDRESS - size or not 0 < size <= CHUNK_SIZE:
            return b""
        buffer = ctypes.create_string_buffer(size)
        count = ctypes.c_size_t()
        self._read(self.handle, ctypes.c_void_p(address), buffer, size, ctypes.byref(count))
        return buffer.raw[:min(count.value, size)]


def _collect_from_reader(reader, progress: Progress, cancel: Cancel, deadline: float) -> CandidateBatch:
    result = CandidateBatch([])
    seen_pointers: set[int] = set()
    seen_keys: set[bytes] = set()
    read_gap = False
    last_report = 0.0
    for base, size in reader.regions():
        _check_cancel(cancel)
        if time.monotonic() >= deadline:
            result.complete = False
            break
        result.regions += 1
        overlap = b""
        offset = 0
        while offset < size:
            _check_cancel(cancel)
            if time.monotonic() >= deadline:
                result.complete = False
                break
            requested = min(CHUNK_SIZE, size - offset)
            block = reader.read(base + offset, requested)
            if len(block) != requested:
                read_gap = True
            result.bytes_read += len(block)
            for pointer in descriptor_pointers(overlap + block):
                if pointer in seen_pointers:
                    continue
                seen_pointers.add(pointer)
                if len(seen_pointers) % 256 == 0:
                    _check_cancel(cancel)
                    if time.monotonic() >= deadline:
                        result.complete = False
                        break
                candidate = reader.read(pointer, 32)
                if len(candidate) != 32:
                    read_gap = True
                if potential_key(candidate) and candidate not in seen_keys:
                    seen_keys.add(candidate)
                    result.candidates.append(candidate)
                    if len(result.candidates) >= MAX_CANDIDATES:
                        result.complete = False
                        break
                # Bound the auxiliary set as well as retained candidate bytes.
                if len(seen_pointers) >= MAX_CANDIDATES * 16:
                    result.complete = False
                    break
            if not result.complete:
                break
            overlap = block[-31:] if len(block) == requested else b""
            offset += requested
            now = time.monotonic()
            if now - last_report >= 1:
                _report(progress, "memory_scan", regions=result.regions,
                        bytes_read=result.bytes_read, candidates=len(result.candidates))
                last_report = now
        if not result.complete:
            break
    result.complete = result.complete and not read_gap and not getattr(reader, "scan_incomplete", False)
    _report(progress, "memory_scan_complete", complete=result.complete, regions=result.regions,
            bytes_read=result.bytes_read, candidates=len(result.candidates))
    return result


def collect_candidates(pid: int, progress: Progress = None, cancel: Cancel = None,
                       *, deadline: float | None = None) -> CandidateBatch:
    _check_cancel(cancel)
    deadline = time.monotonic() + 90 if deadline is None else min(deadline, time.monotonic() + 90)
    reader = _ProcessReader(pid)
    reader.deadline = deadline
    reader.cancel = cancel
    try:
        return _collect_from_reader(reader, progress, cancel, deadline)
    finally:
        reader.close()


def _passphrases(candidates: Iterable[bytes], masks: Iterable[bytes]) -> Iterable[bytes]:
    masks = tuple(mask for mask in masks if len(mask) == 32)
    seen: set[bytes] = set()
    for candidate in candidates:
        if len(candidate) != 32:
            continue
        # Prefer the current DLL's transformation; also try untransformed older formats.
        variants = [bytes(a ^ b for a, b in zip(candidate, mask)) for mask in masks]
        variants.append(candidate)
        for value in variants:
            if value not in seen:
                seen.add(value)
                yield value


def verify_candidates(candidates: Iterable[bytes], pages: Mapping[str, bytes], masks: Iterable[bytes] = (),
                      progress: Progress = None, cancel: Cancel = None,
                      *, deadline: float | None = None) -> dict[str, bytes]:
    """Return authenticated matches only; unmatched targets remain absent.

    A timeout returns any authenticated subset and reports ``complete=False``.
    Cancellation raises ProbeCancelled. Target aliases are never sent to progress.
    """
    _check_cancel(cancel)
    if not pages or len(pages) > 16 or any(len(page) != PAGE_SIZE for page in pages.values()):
        raise ProbeError("invalid_database_pages")
    deadline = time.monotonic() + 120 if deadline is None else min(deadline, time.monotonic() + 120)
    found: dict[str, bytes] = {}
    checked = 0
    exhausted = False
    timed_out = False
    pending = {}
    variants = iter(_passphrases(candidates, masks))
    targets = tuple(pages.items())
    current = None
    target_index = 0

    def next_task():
        nonlocal current, target_index
        while True:
            if current is None or target_index >= len(targets):
                current = next(variants)
                target_index = 0
            alias, page = targets[target_index]
            target_index += 1
            if alias not in found:
                return alias, page, current

    def collect_completed(completed):
        nonlocal checked
        for future in completed:
            alias, phrase = pending.pop(future)
            if future.cancelled():
                continue
            checked += 1
            if future.result():
                found[alias] = phrase
        if completed:
            _report(progress, "key_verification", checked=checked, matched=len(found), targets=len(targets))

    # At most four submitted jobs exist. Timeout drains only already-started
    # jobs; cancellation never waits for them or consumes their results.
    executor = ThreadPoolExecutor(max_workers=min(4, os.cpu_count() or 1))
    try:
        while len(found) < len(targets):
            _check_cancel(cancel)
            if time.monotonic() >= deadline:
                timed_out = True
                break
            while len(pending) < 4 and not exhausted:
                try:
                    alias, page, phrase = next_task()
                except StopIteration:
                    exhausted = True
                    break
                pending[executor.submit(page_key_matches, phrase, page)] = (alias, phrase)
            if not pending:
                break
            completed, _ = wait(pending, timeout=min(0.1, max(0, deadline - time.monotonic())), return_when=FIRST_COMPLETED)
            _check_cancel(cancel)
            if time.monotonic() >= deadline:
                timed_out = True
            collect_completed(completed)
            if timed_out:
                break

        if timed_out:
            # A worker can authenticate the correct candidate just after the
            # deadline. Preserve that evidence without starting another job.
            for future in list(pending):
                if future.cancel():
                    pending.pop(future)
            while pending:
                _check_cancel(cancel)
                completed, _ = wait(pending, timeout=0.1, return_when=FIRST_COMPLETED)
                _check_cancel(cancel)
                collect_completed(completed)
        else:
            for future in pending:
                future.cancel()
        _check_cancel(cancel)
    except BaseException:
        # Python cannot interrupt an in-flight hashlib call. Let those at most
        # four jobs finish privately; the cancelled caller returns immediately.
        executor.shutdown(wait=False, cancel_futures=True)
        raise
    else:
        executor.shutdown(wait=False, cancel_futures=True)
    _report(progress, "key_verification_complete", complete=not timed_out and ((exhausted and not pending) or len(found) == len(targets)),
            checked=checked, matched=len(found), targets=len(targets))
    return found


def recover_many(pid: int, pages: Mapping[str, bytes], dll_path: Path,
                 progress: Progress = None, cancel: Cancel = None) -> dict[str, bytes]:
    """One scan per PID; capped at 180 seconds plus in-flight KDF completion."""
    if not pages or len(pages) > 16 or any(len(page) != PAGE_SIZE for page in pages.values()):
        raise ProbeError("invalid_database_pages")
    started = time.monotonic()
    masks = extract_xor_masks(Path(dll_path), progress, cancel, deadline=started + 30)
    batch = collect_candidates(pid, progress, cancel, deadline=started + 90)
    result = verify_candidates(batch.candidates, pages, masks, progress, cancel,
                               deadline=min(started + 180, time.monotonic() + 120))
    _report(progress, "probe_complete", matched=len(result), targets=len(pages),
            scan_complete=batch.complete, elapsed_seconds=round(time.monotonic() - started, 2))
    return result


def recover(pid: int, db_first_page: bytes, dll_path: Path,
            progress: Progress = None, cancel: Cancel = None) -> bytes | None:
    return recover_many(pid, {"target": db_first_page}, dll_path, progress, cancel).get("target")
