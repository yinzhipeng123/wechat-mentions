"""Synthetic fixtures only; no installed WeChat or personal files are accessed."""
import hashlib
import hmac
import sqlite3
import struct
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import sqlcipher_snapshot as snapshot


PASSWORD = bytes(range(32))
SALT = bytes(range(16))


def empty_database(user_version=0):
    """A valid one-page, empty SQLite database with an 80-byte reserved tail."""
    page = bytearray(4096)
    page[:16] = b"SQLite format 3\x00"
    page[16:24] = bytes([16, 0, 1, 1, 80, 64, 32, 32])
    struct.pack_into(">I", page, 24, 1)  # change counter
    struct.pack_into(">I", page, 28, 1)  # page count
    struct.pack_into(">I", page, 44, 4)  # schema format
    struct.pack_into(">I", page, 56, 1)  # UTF-8
    struct.pack_into(">I", page, 60, user_version)
    struct.pack_into(">I", page, 92, 1)
    struct.pack_into(">I", page, 96, 3040000)
    page[100] = 13  # empty sqlite_schema leaf
    struct.pack_into(">H", page, 105, 4016)
    return bytes(page)


def fixture_keys():
    enc = hashlib.pbkdf2_hmac("sha512", PASSWORD, SALT, 256000, dklen=32)
    mac = hashlib.pbkdf2_hmac("sha512", enc, bytes(x ^ 0x3A for x in SALT), 2, dklen=32)
    return enc, mac


def encrypt_fixture(plain, keys, number=1):
    enc, mac = keys
    iv = bytes([number]) * 16
    start = 16 if number == 1 else 0
    encryptor = Cipher(algorithms.AES(enc), modes.CBC(iv)).encryptor()
    encrypted = encryptor.update(plain[start:4016]) + encryptor.finalize()
    tag = hmac.new(mac, encrypted + iv + struct.pack("<I", number), hashlib.sha512).digest()
    return (SALT if number == 1 else b"") + encrypted + iv + tag


def checksum_fixture(data, endian, state=(0, 0)):
    # Written separately from the implementation to test byte-order handling.
    values = struct.unpack(endian + str(len(data) // 4) + "I", data)
    s0, s1 = state
    for i in range(0, len(values), 2):
        s0 = (s0 + values[i] + s1) % 2**32
        s1 = (s1 + values[i + 1] + s0) % 2**32
    return s0, s1


def wal_fixture(frames, endian="<", salt=b"12345678"):
    magic = 0x377F0682 if endian == "<" else 0x377F0683
    header = struct.pack(">IIII", magic, 3007000, 4096, 0) + salt
    checksum = checksum_fixture(header, endian)
    result = bytearray(header + struct.pack(">II", *checksum))
    for number, committed_size, page in frames:
        prefix = struct.pack(">II", number, committed_size)
        checksum = checksum_fixture(prefix + page, endian, checksum)
        result.extend(prefix + salt + struct.pack(">II", *checksum) + page)
    return bytes(result)


class SnapshotTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.keys = fixture_keys()

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="WechatMentionsSnapshotTest-")
        self.root = Path(self.temp.name)
        self.source = self.root / "source.db"
        self.output = self.root / "derived" / "snapshot.db"
        self.source.write_bytes(encrypt_fixture(empty_database(), self.keys))

    def tearDown(self):
        self.temp.cleanup()

    def read_version(self):
        with closing(sqlite3.connect(self.output.as_uri() + "?mode=ro&immutable=1", uri=True)) as connection:
            return connection.execute("PRAGMA user_version").fetchone()[0]

    def assert_error(self, code, **kwargs):
        with self.assertRaises(snapshot.SnapshotError) as raised:
            snapshot.snapshot_database(self.source, kwargs.pop("key", PASSWORD), self.output, **kwargs)
        self.assertEqual(raised.exception.code, code)
        self.assertNotIn(str(self.source), str(raised.exception))

    def test_decrypts_valid_database_without_touching_source(self):
        before = self.source.read_bytes()
        metadata = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(self.read_version(), 0)
        self.assertEqual(metadata["integrity"], "ok")
        self.assertEqual(metadata["page_count"], 1)
        self.assertEqual(self.source.read_bytes(), before)
        self.assertFalse(Path(str(self.source) + "-shm").exists())
        self.assertEqual(self.output.read_bytes()[20], 80)

    def test_wrong_key_does_not_replace_existing_output(self):
        self.output.parent.mkdir()
        self.output.write_bytes(b"preserve old snapshot")
        self.assert_error("PAGE_AUTHENTICATION_FAILED", key=b"wrong".ljust(32, b"!"))
        self.assertEqual(self.output.read_bytes(), b"preserve old snapshot")

    def test_epoch_is_authenticated_salt_and_stable_across_appended_wal(self):
        before = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(before["source_epoch"], hashlib.sha256(SALT).hexdigest())
        page = encrypt_fixture(empty_database(17), self.keys)
        Path(str(self.source) + "-wal").write_bytes(wal_fixture([(1, 1, page)]))
        after = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(before["source_epoch"], after["source_epoch"])
        self.assertEqual(self.read_version(), 17)

    def test_recreated_database_with_new_authenticated_salt_changes_epoch(self):
        before = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        other_salt = bytes(reversed(range(16)))
        with patch(__name__ + ".SALT", other_salt):
            keys = fixture_keys()
            self.source.write_bytes(encrypt_fixture(empty_database(), keys))
        after = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertNotEqual(before["source_epoch"], after["source_epoch"])
        self.assertEqual(after["source_epoch"], hashlib.sha256(other_salt).hexdigest())

    def test_tampered_ciphertext_fails(self):
        data = bytearray(self.source.read_bytes())
        data[100] ^= 1
        self.source.write_bytes(data)
        self.assert_error("PAGE_AUTHENTICATION_FAILED")

    def test_wal_commit_and_uncommitted_tail_both_endians(self):
        for endian in ("<", ">"):
            with self.subTest(endian=endian):
                first = encrypt_fixture(empty_database(42), self.keys)
                second = encrypt_fixture(empty_database(99), self.keys)
                wal_path = Path(str(self.source) + "-wal")
                wal_path.write_bytes(wal_fixture([(1, 1, first), (1, 0, second)], endian))
                before = hashlib.sha256(self.source.read_bytes() + wal_path.read_bytes()).digest()
                meta = snapshot.snapshot_database(self.source, PASSWORD, self.output)
                self.assertEqual(self.read_version(), 42)
                self.assertEqual(meta["wal_committed_frames"], 1)
                self.assertEqual(meta["wal_uncommitted_frames"], 1)
                self.assertEqual(hashlib.sha256(self.source.read_bytes() + wal_path.read_bytes()).digest(), before)

    def test_wal_multiple_commits_use_latest(self):
        a = encrypt_fixture(empty_database(42), self.keys)
        b = encrypt_fixture(empty_database(43), self.keys)
        Path(str(self.source) + "-wal").write_bytes(wal_fixture([(1, 1, a), (1, 1, b)]))
        snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(self.read_version(), 43)

    def test_uncommitted_only_wal_does_not_override_base(self):
        page = encrypt_fixture(empty_database(99), self.keys)
        Path(str(self.source) + "-wal").write_bytes(wal_fixture([(1, 0, page)]))
        snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(self.read_version(), 0)

    def test_wal_checksum_corruption_is_explicit_failure(self):
        page = encrypt_fixture(empty_database(42), self.keys)
        wal = bytearray(wal_fixture([(1, 1, page)]))
        wal[32 + 16] ^= 1
        Path(str(self.source) + "-wal").write_bytes(wal)
        self.assert_error("WAL_FRAME_CHECKSUM_FAILED")

    def test_wal_header_checksum_corruption(self):
        wal = bytearray(wal_fixture([]))
        wal[24] ^= 1
        Path(str(self.source) + "-wal").write_bytes(wal)
        self.assert_error("WAL_HEADER_CHECKSUM_FAILED")

    def test_wal_valid_checksum_but_tampered_mac_fails(self):
        page = bytearray(encrypt_fixture(empty_database(42), self.keys))
        page[4035] ^= 1
        Path(str(self.source) + "-wal").write_bytes(wal_fixture([(1, 1, page)]))
        self.assert_error("PAGE_AUTHENTICATION_FAILED")

    def test_wal_previous_generation_and_partial_tail_ignored(self):
        page = encrypt_fixture(empty_database(42), self.keys)
        wal = wal_fixture([(1, 1, page)])
        old_frame = wal_fixture([(1, 1, page)], salt=b"87654321")[32:]
        Path(str(self.source) + "-wal").write_bytes(wal + old_frame + b"partial")
        meta = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(self.read_version(), 42)
        self.assertEqual(meta["wal_ignored_tail_bytes"], len(old_frame) + len(b"partial"))

    def test_authenticated_but_invalid_sqlite_not_published(self):
        plain = bytearray(empty_database())
        plain[100] = 0xFF
        self.source.write_bytes(encrypt_fixture(plain, self.keys))
        self.assert_error("SQLITE_INTEGRITY_FAILED")
        self.assertFalse(self.output.exists())
        self.assertFalse(list(self.output.parent.glob(".snapshot-*")))

    def test_source_changes_retry_and_then_reject(self):
        def mismatch(path, cancel):
            return b"\xff" * 32
        with patch.object(snapshot, "_digest_file", side_effect=mismatch) as mocked:
            self.assert_error("SOURCE_CHANGED", max_attempts=2)
            self.assertEqual(mocked.call_count, 2)
        self.assertFalse(self.output.exists())

    def test_one_unstable_read_can_recover(self):
        real = snapshot._digest_file
        calls = [0]
        def first_mismatch(path, cancel):
            calls[0] += 1
            return b"\xff" * 32 if calls[0] == 1 else real(path, cancel)
        with patch.object(snapshot, "_digest_file", side_effect=first_mismatch):
            meta = snapshot.snapshot_database(self.source, PASSWORD, self.output)
        self.assertEqual(meta["read_attempts"], 2)

    def test_destination_cannot_be_source(self):
        with self.assertRaises(snapshot.SnapshotError) as raised:
            snapshot.snapshot_database(self.source, PASSWORD, self.source)
        self.assertEqual(raised.exception.code, "DESTINATION_IS_SOURCE")

    def test_cancel_and_size_limits(self):
        self.assert_error("CANCELLED", cancel=lambda: True)
        Path(str(self.source) + "-wal").write_bytes(wal_fixture([]))
        self.assert_error("SOURCE_TOO_LARGE", max_bytes=4096)

    def test_source_signatures_detect_changed_metadata(self):
        original = snapshot._signature
        calls = [0]
        def altered(path):
            value = original(path)
            if path == self.source:
                calls[0] += 1
                return value[:3] + (value[3] + calls[0], value[4])
            return value
        with patch.object(snapshot, "_signature", side_effect=altered):
            self.assert_error("SOURCE_CHANGED", max_attempts=2)


if __name__ == "__main__":
    unittest.main()
