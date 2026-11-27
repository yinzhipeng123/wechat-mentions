"""Synthetic-only tests. No test opens or enumerates a real process."""
import hashlib
import hmac
import io
import ctypes
from pathlib import Path
import struct
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

from scripts import passive_key as probe


def authenticated_page(key, salt=bytes(range(16))):
    page = bytearray((index * 7) % 256 for index in range(4096))
    page[:16] = salt
    derived = hashlib.pbkdf2_hmac("sha512", key, salt, 256000, 32)
    mac = hashlib.pbkdf2_hmac("sha512", derived, bytes(x ^ 58 for x in salt), 2, 32)
    page[4032:] = hmac.digest(mac, bytes(page[16:4032]) + struct.pack("<I", 1), "sha512")
    return bytes(page)


def descriptor(pointer):
    return struct.pack("<QQQQ", pointer, 0, 32, 47)


def fake_pe(code, executable=True):
    image = bytearray(1024 + len(code))
    image[:2] = b"MZ"
    struct.pack_into("<I", image, 0x3C, 128)
    image[128:132] = b"PE\0\0"
    struct.pack_into("<HH", image, 132, 0x8664, 1)
    struct.pack_into("<H", image, 148, 240)
    struct.pack_into("<H", image, 152, 0x20B)
    section = 392
    struct.pack_into("<II", image, section + 16, len(code), 1024)
    struct.pack_into("<I", image, section + 36, 0x20000000 if executable else 0x40000000)
    image[1024:] = code
    return bytes(image)


class FakeReader:
    def __init__(self, data, key):
        self.data = data
        self.key = key
        self.requests = []

    def regions(self):
        yield 0x10000, len(self.data)

    def read(self, address, size):
        self.requests.append((address, size))
        if address == 0x20000000 and size == 32:
            return self.key
        start = address - 0x10000
        return self.data[start:start + size]


class PassiveKeyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.key = bytes((i * 19 + 5) % 256 for i in range(32))
        cls.page = authenticated_page(cls.key)

    def test_descriptor_requires_exact_layout_and_user_pointer(self):
        self.assertEqual(list(probe.descriptor_pointers(b"padding" + descriptor(0x20000000))), [0x20000000])
        self.assertEqual(list(probe.descriptor_pointers(descriptor(1))), [])
        wrong = bytearray(descriptor(0x20000000))
        wrong[24] = 48
        self.assertEqual(list(probe.descriptor_pointers(wrong)), [])

    def test_win64_region_structure_layout(self):
        self.assertEqual(ctypes.sizeof(probe._MemoryInfo), 48)
        self.assertEqual(probe._MemoryInfo.RegionSize.offset, 24)
        self.assertEqual(probe._MemoryInfo.State.offset, 32)
        self.assertEqual(probe.PROCESS_READ_QUERY, 0x410)

    def test_descriptor_truncated_is_ignored(self):
        self.assertEqual(list(probe.descriptor_pointers(descriptor(0x20000000)[:-1])), [])

    def test_candidate_heuristic_excludes_plain_text_and_repetition(self):
        self.assertTrue(probe.potential_key(self.key))
        self.assertFalse(probe.potential_key(b"A" * 32))
        self.assertFalse(probe.potential_key(bytes(range(32, 64))))
        self.assertFalse(probe.potential_key(b"short"))

    def test_hmac_rejects_wrong_key_and_tampered_page(self):
        self.assertTrue(probe.page_key_matches(self.key, self.page))
        self.assertFalse(probe.page_key_matches(bytes(reversed(self.key)), self.page))
        damaged = bytearray(self.page)
        damaged[200] ^= 1
        self.assertFalse(probe.page_key_matches(self.key, bytes(damaged)))
        self.assertFalse(probe.page_key_matches(self.key, self.page[:2048]))

    def test_scan_finds_descriptor_across_chunk_boundary_once(self):
        data = bytearray(probe.CHUNK_SIZE + 64)
        offset = probe.CHUNK_SIZE - 17
        data[offset:offset + 32] = descriptor(0x20000000)
        reader = FakeReader(bytes(data), self.key)
        result = probe._collect_from_reader(reader, None, None, time.monotonic() + 5)
        self.assertEqual(result.candidates, [self.key])
        self.assertTrue(result.complete)
        self.assertTrue(all(size <= probe.CHUNK_SIZE for _, size in reader.requests))
        self.assertNotIn(self.key.hex(), repr(result))

    def test_expired_scan_is_incomplete_without_reads(self):
        reader = FakeReader(b"data", self.key)
        result = probe._collect_from_reader(reader, None, None, time.monotonic() - 1)
        self.assertFalse(result.complete)
        self.assertEqual(reader.requests, [])

    def test_region_query_failure_is_not_complete(self):
        reader = FakeReader(b"data", self.key)
        reader.scan_incomplete = True
        result = probe._collect_from_reader(reader, None, None, time.monotonic() + 1)
        self.assertFalse(result.complete)

    def test_partial_memory_read_is_not_complete(self):
        reader = FakeReader(b"data", self.key)
        with patch.object(reader, "read", return_value=b"d"):
            result = probe._collect_from_reader(reader, None, None, time.monotonic() + 1)
        self.assertFalse(result.complete)

    def test_xor_mask_extracted_from_executable_section_only(self):
        mask = bytes(range(32))
        code = b"".join(b"\x48\xBA" + mask[i:i+8] + b"\x90" * 4 for i in range(0, 32, 8)) + b"\x48\x85\xC0"
        with tempfile.TemporaryDirectory(prefix="mentions-synthetic-") as directory:
            path = Path(directory) / "Weixin.dll"
            path.write_bytes(fake_pe(code))
            self.assertEqual(probe.extract_xor_masks(path), [mask])
            path.write_bytes(fake_pe(code, executable=False))
            self.assertEqual(probe.extract_xor_masks(path), [])

    def test_pe_rejects_out_of_bounds_section(self):
        image = bytearray(fake_pe(b"code"))
        struct.pack_into("<I", image, 392 + 20, len(image) + 1)
        with self.assertRaises(probe.ProbeError):
            probe._executable_sections(io.BytesIO(image), len(image))

    def test_verify_multiple_pages_and_xor_passphrase(self):
        mask = bytes(range(32))
        raw = bytes(a ^ b for a, b in zip(self.key, mask))
        other = authenticated_page(self.key, salt=bytes(range(16, 32)))
        events = []
        found = probe.verify_candidates([raw], {"one": self.page, "two": other}, [mask], events.append)
        self.assertEqual(found, {"one": self.key, "two": self.key})
        self.assertTrue(events[-1]["complete"])
        self.assertFalse(any(isinstance(v, bytes) for event in events for v in event.values()))
        self.assertNotIn("one", str(events))

    def test_timeout_reports_incomplete(self):
        events = []
        found = probe.verify_candidates([self.key], {"one": self.page}, progress=events.append, deadline=time.monotonic() - 1)
        self.assertEqual(found, {})
        self.assertFalse(events[-1]["complete"])

    def test_timeout_with_queued_jobs_does_not_claim_exhaustive_verification(self):
        events = []
        def slow_match(key, page):
            time.sleep(0.03)
            return False
        with patch.object(probe, "page_key_matches", slow_match):
            found = probe.verify_candidates([self.key], {"one": self.page}, progress=events.append,
                                            deadline=time.monotonic() + 0.005)
        self.assertEqual(found, {})
        self.assertFalse(events[-1]["complete"])

    def test_timeout_preserves_success_of_already_running_job(self):
        events = []
        calls = []
        def slow_match(key, page):
            calls.append(key)
            time.sleep(0.03)
            return key == self.key
        candidates = [self.key] + [bytes([index]) * 32 for index in range(1, 9)]
        with patch.object(probe, "page_key_matches", slow_match):
            found = probe.verify_candidates(candidates, {"one": self.page}, progress=events.append,
                                            deadline=time.monotonic() + 0.005)
        self.assertEqual(found, {"one": self.key})
        self.assertLessEqual(len(calls), 4)
        self.assertEqual(events[-1]["matched"], 1)
        self.assertFalse(events[-1]["complete"])

    def test_cancel_does_not_wait_for_or_collect_inflight_success(self):
        cancel = threading.Event()
        release = threading.Event()
        finished = threading.Event()
        events = []
        def blocked_match(key, page):
            cancel.set()
            release.wait(timeout=0.5)
            finished.set()
            return True
        try:
            with patch.object(probe, "page_key_matches", blocked_match):
                with self.assertRaises(probe.ProbeCancelled):
                    probe.verify_candidates([self.key], {"one": self.page}, progress=events.append, cancel=cancel)
            self.assertFalse(finished.is_set())
            self.assertFalse(any(event.get("stage") == "key_verification_complete" for event in events))
            self.assertFalse(any(event.get("matched") for event in events))
        finally:
            release.set()
            finished.wait(timeout=1)

    def test_cancel_before_process_open(self):
        cancel = threading.Event()
        cancel.set()
        with patch.object(probe, "_ProcessReader") as reader:
            with self.assertRaises(probe.ProbeCancelled):
                probe.collect_candidates(123, cancel=cancel)
            reader.assert_not_called()

    def test_invalid_pages_rejected_before_any_process_read(self):
        with patch.object(probe, "_ProcessReader") as reader:
            with self.assertRaises(probe.ProbeError):
                probe.recover_many(123, {"one": b"short"}, Path("Weixin.dll"))
            reader.assert_not_called()


if __name__ == "__main__":
    unittest.main()
