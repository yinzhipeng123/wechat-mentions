"""Synthetic MMKV/CFB metadata fixtures; no user files are opened."""
from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms
from cryptography.hazmat.decrepit.ciphers.modes import CFB

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import account_identity as identity


def varint(value):
    result = bytearray()
    while value >= 128:
        result.append((value & 127) | 128)
        value >>= 7
    result.append(value)
    return bytes(result)


def entry(key, value):
    return varint(len(key)) + key + varint(len(value)) + value


def username_entry(name):
    encoded = name.encode("utf-8")
    return entry(b"mmkv_key_user_name", varint(len(encoded)) + encoded)


class AccountIdentityTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="mentions-synthetic-identity-")
        self.root = Path(self.temp.name)
        self.path = self.root / "all_users" / "config" / "global_config"
        self.path.parent.mkdir(parents=True)
        self.meta = self.path.with_suffix(".crc")

    def tearDown(self):
        self.temp.cleanup()

    def write_fixture(self, plain, primary_size=None):
        iv = bytes(range(16))
        encryptor = Cipher(algorithms.AES(b"xwechat_crypt_ke"), CFB(iv)).encryptor()
        cipher = encryptor.update(plain) + encryptor.finalize()
        header = bytearray(32)
        header[12:28] = iv
        struct.pack_into("<I", header, 28, len(cipher))
        self.path.write_bytes(struct.pack("<I", len(cipher) if primary_size is None else primary_size) + cipher)
        self.meta.write_bytes(header)

    def test_current_username_round_trip(self):
        self.write_fixture(bytes(4) + entry(b"other-key", b"ignored") + username_entry("synthetic_account"))
        self.assertEqual(identity.current_username(self.root), "synthetic_account")

    def test_last_identity_wins_and_tombstone_clears(self):
        plain = bytes(4) + username_entry("synthetic_old") + username_entry("synthetic_new")
        self.assertEqual(identity.extract_username(plain), "synthetic_new")
        self.assertIsNone(identity.extract_username(plain + entry(b"mmkv_key_user_name", b"")))

    def test_secondary_size_field_recovers_invalid_primary_length(self):
        self.write_fixture(bytes(4) + username_entry("synthetic_account"), primary_size=0xFFFFFFFF)
        self.assertEqual(identity.current_username(self.root), "synthetic_account")

    def test_invalid_username_and_malformed_lengths_are_rejected(self):
        cases = [bytes(4) + username_entry("name/with/slash"),
                 bytes(4) + entry(b"mmkv_key_user_name", varint(120) + b"short"),
                 bytes(4) + b"\x80" * 10,
                 b"\x00\x00",
                 bytes(4) + b"\xff" * 9 + b"\x02"]
        for plain in cases:
            with self.subTest(size=len(plain)):
                with self.assertRaises(ValueError):
                    identity.extract_username(plain)

    def test_missing_truncated_and_oversized_metadata_return_unknown(self):
        self.assertIsNone(identity.current_username(self.root))
        self.write_fixture(bytes(4) + username_entry("synthetic_account"))
        self.meta.write_bytes(b"short")
        self.assertIsNone(identity.current_username(self.root))
        self.meta.write_bytes(bytes(65537))
        self.assertIsNone(identity.current_username(self.root))

    def test_file_change_during_read_returns_unknown(self):
        self.write_fixture(bytes(4) + username_entry("synthetic_account"))
        size = self.path.stat().st_size
        with patch.object(identity, "_file_signature", side_effect=[(size, 1), (32, 1), (size, 2), (32, 1)]):
            self.assertIsNone(identity.current_username(self.root))

    def test_file_read_error_returns_unknown(self):
        self.write_fixture(bytes(4) + username_entry("synthetic_account"))
        with patch.object(identity, "_read_metadata_file", side_effect=OSError("synthetic error")):
            self.assertIsNone(identity.current_username(self.root))

    def test_missing_identity_field_returns_unknown(self):
        self.write_fixture(bytes(4) + entry(b"other-key", b"other-value"))
        self.assertIsNone(identity.current_username(self.root))

    def account_folder(self, name):
        folder = self.root / name
        (folder / "db_storage" / "message").mkdir(parents=True)
        (folder / "db_storage" / "message" / "message_0.db").write_bytes(b"synthetic salt.." + bytes(4081))
        return folder

    def test_discovery_returns_unique_local_accounts_without_online_claim(self):
        second = self.account_folder("synthetic_second_bbbb")
        first = self.account_folder("synthetic_first_aaaa")
        accounts = identity.discover_accounts(self.root)
        self.assertEqual([item["id"] for item in accounts], ["synthetic_first", "synthetic_second"])
        self.assertEqual(accounts[0], {"id": "synthetic_first", "label": "synthetic_first", "folder": str(first)})
        self.assertEqual(accounts[1]["folder"], str(second))

    def test_duplicate_source_identity_is_omitted(self):
        self.account_folder("synthetic_duplicate_aaaa")
        self.account_folder("synthetic_duplicate_bbbb")
        self.account_folder("synthetic_unique_cccc")
        self.assertEqual([item["id"] for item in identity.discover_accounts(self.root)], ["synthetic_unique"])

    def test_unsafe_names_are_not_account_ids(self):
        for name in ("..", ".", "../escape", "name\\escape", "all_users", "space name", "x" * 134):
            with self.subTest(name=name):
                self.assertIsNone(identity.account_id_from_folder(name))
        self.assertEqual(identity.account_id_from_folder("synthetic_id_ABCD"), "synthetic_id")

    def test_reparse_account_or_storage_is_excluded(self):
        folder = self.account_folder("synthetic_account_aaaa")
        original = identity._plain_path
        for blocked in (folder, folder / "db_storage"):
            with patch.object(identity, "_plain_path", side_effect=lambda path: path != blocked and original(path)):
                self.assertEqual(identity.discover_accounts(self.root), [])

    def test_message_sources_reject_linked_files_and_ignore_other_names(self):
        folder = self.account_folder("synthetic_account_aaaa")
        storage = folder / "db_storage"
        (storage / "message" / "message_other.db").write_bytes(b"ignored")
        sources = identity.message_sources(storage)
        self.assertEqual([path.name for path in sources], ["message_0.db"])
        original = identity._plain_path
        with patch.object(identity, "_plain_path", side_effect=lambda path: path != sources[0] and original(path)):
            with self.assertRaises(ValueError):
                identity.message_sources(storage)


if __name__ == "__main__":
    unittest.main()
