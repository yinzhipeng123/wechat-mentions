"""Synthetic-only manifest/path/CSV tests; no WeChat data or process access."""
import csv
from datetime import datetime
import io
import os
from pathlib import Path
import sqlite3
import sys
import tempfile
import tracemalloc
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from backup_store import (ManifestStore, BackupError, safe_name, checked_child, checked_root,
                          list_accounts, list_conversations, query_backups, export_backups, event_identity)


def fixture(account="synthetic_a", message="message_1", **updates):
    value = dict(account_id=account, account_name="合成账号", conversation_id="group_1", conversation_name="合成群聊",
                 conversation_type="group", message_id=message, identity_scope="epoch", attachment_id="attachment",
                 sender_id="person", sender_name="合成发送人", recipient_id="group_1", recipient_name="合成群聊",
                 recipient_type="group", direction="received", timestamp=1795737600, original_name="合成文件.txt", kind="file")
    value.update(updates)
    return value


class StoreTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name) / "backup"
        self.store = ManifestStore(self.root, "synthetic_a", "合成账号")
        self.addCleanup(self.store.close)

    def test_idempotent_rescan_retains_distinct_message_events(self):
        first = self.store.upsert_event(fixture())
        self.assertEqual(first, self.store.upsert_event(fixture()))
        second = self.store.upsert_event(fixture(message="other_message"))
        self.assertNotEqual(first, second)
        self.assertEqual(self.store.query()["total"], 2)

    def test_account_boundaries_and_source_epoch(self):
        with self.assertRaises(BackupError):
            self.store.upsert_event(fixture(account="synthetic_b"))
        first = self.store.upsert_event(fixture())
        second = self.store.upsert_event(fixture(identity_scope="new_epoch"))
        self.assertNotEqual(first, second)

    def test_names_update_without_renaming_directories_or_rewriting_snapshot(self):
        identity = self.store.upsert_event(fixture())
        target = self.store.target_name(fixture(), identity, "original")
        changed = fixture(conversation_name="重命名", account_name="另一个显示名")
        self.store.upsert_event(changed)
        self.assertEqual(target, self.store.target_name(changed, identity, "original"))
        row = self.store.get(identity)
        self.assertEqual(row["conversation_name"], "重命名")
        self.assertEqual(row["conversation_snapshot"], "合成群聊")
        folder = self.store.folder
        self.store.close()
        with ManifestStore(self.root, "synthetic_a", "新名") as other:
            self.assertEqual(other.folder, folder)

    def test_offline_query_does_not_require_source_directory(self):
        self.store.upsert_event(fixture())
        self.store.close()
        records = query_backups(self.root)
        self.assertEqual(records["total"], 1)
        self.assertEqual(list_accounts(self.root)[0]["account_id"], "synthetic_a")

    def test_group_recipient_is_group(self):
        identity = self.store.upsert_event(fixture(recipient_id="made_up_person", recipient_name="错误"))
        row = self.store.get(identity)
        self.assertEqual(row["recipient_id"], "group_1")
        self.assertEqual(row["recipient_name"], "合成群聊")

    def test_pagination_combines_filters(self):
        for number in range(27):
            self.store.upsert_event(fixture(message=str(number), timestamp=1000 + number,
                                           kind="photo" if number % 2 else "file"))
        result = self.store.query({"kind": "photo", "from_time": 1003, "to_time": 1021}, 500, 3)
        self.assertEqual(result["total"], 10)
        self.assertEqual(result["page"], 4)
        self.assertEqual(len(result["records"]), 1)
        self.assertEqual(result["records"][0]["timestamp"], 1003)

    def test_cross_account_global_order(self):
        self.store.upsert_event(fixture(timestamp=5))
        with ManifestStore(self.root, "synthetic_b", "B") as other:
            other.upsert_event(fixture(account="synthetic_b", timestamp=10))
        result = query_backups(self.root, page=2, page_size=1)
        self.assertEqual(result["total"], 2)
        self.assertEqual(result["records"][0]["account_id"], "synthetic_a")

    def test_every_column_matches_displayed_text(self):
        stamp = 1795737600
        wanted = self.store.upsert_event(fixture(
            account_name="目标账号 Alpha", conversation_name="目标会话 Beta", conversation_type="private",
            sender_name="发送者 Gamma", recipient_name="接收者 Delta", direction="sent",
            timestamp=stamp, original_name="报表_Quarterly.XLSX", kind="file"))
        self.store.mark_status(wanted, "backed_up", quality="original")
        other = self.store.upsert_event(fixture(
            message="other", account_name="另一账号", conversation_name="另一会话", conversation_type="private",
            sender_name="另一发送人", recipient_name="另一接收人", direction="received", timestamp=1,
            original_name="图片.jpg", kind="photo"))
        self.store.mark_status(other, "preview_only", quality="preview")
        columns = {
            "account": "alpha", "conversation": "beta", "sender": "GAMMA", "recipient": "delta",
            "direction": "发送", "timestamp": datetime.fromtimestamp(stamp).strftime("%Y-%m-%d %H:%M:%S"),
            "original_name": "quarterly.xlsx", "kind": "文件", "quality": "原件", "status": "已备份",
        }
        for column, needle in columns.items():
            with self.subTest(column=column):
                result = self.store.query({"columns": {column: needle}})
                self.assertEqual(result["total"], 1)
                self.assertEqual(result["records"][0]["event_id"], wanted)
        self.assertEqual(self.store.query({"columns": columns})["total"], 1)
        self.assertEqual(self.store.query({"columns": dict(columns, direction="接收")})["total"], 0)

    def test_column_filter_fallback_labels_and_unicode_casefold(self):
        identity = self.store.upsert_event(fixture(
            account_name="", conversation_name="", conversation_type="private", sender_name="", sender_id="",
            recipient_name="", recipient_id="Receiver_A", direction="unknown", timestamp=None, original_name=""))
        for column, needle in {"account": "synthetic_a（名称未知）", "conversation": "group_1（名称未知）",
                               "sender": "未知", "recipient": "receiver_a（名称未知）", "direction": "方向未知",
                               "timestamp": "时间未知", "original_name": "原名未提供", "quality": "未取得完整副本"}.items():
            with self.subTest(column=column):
                self.assertEqual(self.store.query({"columns": {column: needle}})["records"][0]["event_id"], identity)
        other = self.store.upsert_event(fixture(message="unicode", original_name="Straße_说明.txt"))
        self.assertEqual(self.store.query({"columns": {"original_name": "STRASSE_说明"}})["records"][0]["event_id"], other)

    def test_column_filters_precede_global_pagination_and_combine_with_existing_filters(self):
        expected = []
        for account in ("synthetic_a", "synthetic_b"):
            with ManifestStore(self.root, account, "合成账号") as store:
                for number in range(12):
                    identity = store.upsert_event(fixture(
                        account=account, message=str(number), timestamp=1000 + number,
                        original_name="目标.xlsx" if number % 2 == 0 else "跳过.txt"))
                    if number in (4, 6, 8):
                        expected.append(identity)
        filters = {"from_time": 1003, "to_time": 1009, "kind": "file", "direction": "received",
                   "columns": {"original_name": "xlsx", "conversation": "群聊"}}
        pages = [query_backups(self.root, filters=filters, page=page, page_size=2) for page in (1, 2, 3)]
        self.assertTrue(all(result["total"] == 6 and result["pages"] == 3 for result in pages))
        self.assertEqual({row["event_id"] for result in pages for row in result["records"]}, set(expected))
        self.assertEqual([row["timestamp"] for result in pages for row in result["records"]], [1008, 1008, 1006, 1006, 1004, 1004])
        self.assertEqual(query_backups(self.root, "synthetic_a", filters)["total"], 3)
        last = query_backups(self.root, filters=filters, page=99, page_size=2)
        self.assertEqual(last["page"], 3)
        self.assertEqual(query_backups(self.root, filters={"columns": {"original_name": "does not exist"}})["total"], 0)

    def test_column_filters_treat_wildcards_quotes_as_literal_and_empty_as_clear(self):
        wanted = self.store.upsert_event(fixture(original_name="100%_O'Reilly.txt"))
        self.store.upsert_event(fixture(message="other", original_name="100xxOReilly.txt"))
        for needle in ("%", "_", "O'Reilly", "100%_"):
            with self.subTest(needle=needle):
                records = self.store.query({"columns": {"original_name": needle}})["records"]
                self.assertEqual([row["event_id"] for row in records], [wanted])
        self.assertEqual(self.store.query({"columns": {"original_name": "' OR 1=1 --"}})["total"], 0)
        self.assertEqual(self.store.query({"columns": {"original_name": "  \t", "sender": ""}})["total"], 2)
        self.assertEqual(self.store.query({"columns": {}})["total"], 2)
        self.assertEqual(self.store.query({"columns": {"original_name": "  O'Reilly  "}})["total"], 1)

    def test_column_filter_contract_rejects_unknown_columns_and_non_text(self):
        self.store.upsert_event(fixture())
        for columns in ("filename", [], {"not_a_column": "a"}, {"original_name": ["a"]},
                        {"original_name) OR 1=1 --": "a"}):
            with self.subTest(columns=columns), self.assertRaises(BackupError) as caught:
                self.store.query({"columns": columns})
            self.assertEqual(caught.exception.code, "INVALID_FILTER")

    def test_column_filtered_export_matches_all_pages_and_keeps_schema(self):
        self.store.upsert_event(fixture(original_name="匹配_1.xlsx"))
        self.store.upsert_event(fixture(message="excluded", original_name="无关.txt"))
        with ManifestStore(self.root, "synthetic_b", "合成B") as second:
            second.upsert_event(fixture(account="synthetic_b", original_name="匹配_2.XLSX"))
        filters = {"columns": {"original_name": ".xlsx", "direction": "接收"}}
        result = query_backups(self.root, filters=filters, page_size=1)
        target = self.root / "exports" / "columns.csv"
        self.assertEqual(result["total"], 2)
        self.assertEqual(export_backups(self.root, target, filters=filters), 2)
        rows = list(csv.reader(io.StringIO(target.read_text(encoding="utf-8-sig"))))
        self.assertEqual({row[13] for row in rows[1:]}, {"匹配_1.xlsx", "匹配_2.XLSX"})
        self.assertEqual(self.store.connection.execute("PRAGMA user_version").fetchone()[0], 1)

    def test_unknown_timestamp_and_long_windows_filename(self):
        item = fixture(timestamp=None, original_name="CON." + "很长" * 90 + ".txt")
        identity = self.store.upsert_event(item)
        name = self.store.target_name(item, identity, "original")
        self.assertTrue(name.startswith("时间未知/"))
        self.assertLessEqual(len(str(self.store.folder / name)), 225)
        self.assertIn("_CON.", name)
        self.assertTrue(name.endswith(".txt"))
        self.assertEqual(self.store.get(identity)["original_name"], item["original_name"])

    def test_reserved_names_illegal_characters_and_collision(self):
        self.assertEqual(safe_name("NUL.txt"), "_NUL.txt")
        self.assertEqual(safe_name("a/b\\c:*? ."), "a_b_c___")
        first = fixture()
        second = fixture(message="another")
        self.assertNotEqual(self.store.target_name(first, self.store.upsert_event(first), "original"),
                            self.store.target_name(second, self.store.upsert_event(second), "original"))

    def test_root_and_relative_escape_rejected(self):
        for name in ("../escape", "C:\\escape", "../../else", "sub/../x"):
            with self.subTest(name=name), self.assertRaises(BackupError):
                checked_child(self.root, name)
        with self.assertRaises(BackupError):
            checked_root(self.root / "inside", (self.root,))
        with self.assertRaises(BackupError):
            checked_root("relative")
        if os.name == "nt":
            for root in ("D:\\", r"\\synthetic-server\share\backup", r"\\?\D:\backup"):
                with self.subTest(root=root), self.assertRaises(BackupError):
                    checked_root(root)

    def test_future_schema_is_not_rebuilt_or_changed(self):
        self.store.upsert_event(fixture())
        path = self.store.path
        self.store.connection.execute("PRAGMA user_version=999")
        self.store.connection.commit()
        self.store.close()
        before = path.read_bytes()
        with self.assertRaises(BackupError):
            ManifestStore(self.root, "synthetic_a")
        self.assertEqual(before, path.read_bytes())

    def test_corrupt_manifest_preserved(self):
        path = self.store.path
        self.store.close()
        path.write_bytes(b"synthetic damaged database")
        with self.assertRaises(sqlite3.DatabaseError):
            ManifestStore(self.root, "synthetic_a")
        self.assertEqual(path.read_bytes(), b"synthetic damaged database")

    def test_csv_roundtrip_formula_guard_and_filter(self):
        self.store.upsert_event(fixture(original_name='  =SUM(1,2)\n中文"名称"'))
        self.store.upsert_event(fixture(message="other", kind="photo"))
        target = self.root / "exports" / "synthetic.csv"
        count = export_backups(self.root, target, "synthetic_a", {"kind": "file"})
        self.assertEqual(count, 1)
        self.assertTrue(target.read_bytes().startswith(b"\xef\xbb\xbf"))
        rows = list(csv.reader(io.StringIO(target.read_text(encoding="utf-8-sig"))))
        self.assertEqual(len(rows), 2)
        self.assertEqual(rows[1][13], '\'  =SUM(1,2)\n中文"名称"')
        with self.assertRaises(FileExistsError):
            export_backups(self.root, target)

    def test_unknown_schema_does_not_overwrite_arbitrary_database(self):
        self.store.close()
        with sqlite3.connect(str(self.store.path)) as database:
            database.execute("PRAGMA user_version=0")
        original = self.store.path.read_bytes()
        with self.assertRaises(BackupError):
            ManifestStore(self.root, "synthetic_a")
        self.assertEqual(original, self.store.path.read_bytes())

    @unittest.skipUnless(os.name == "nt", "Windows junction contract")
    def test_junction_target_and_root_rejected(self):
        import _winapi
        outside = Path(self.temp.name) / "outside"
        outside.mkdir()
        junction = self.root / "redirect"
        _winapi.CreateJunction(str(outside), str(junction))
        try:
            with self.assertRaises(BackupError):
                checked_child(self.root, "redirect/secret.txt")
            with self.assertRaises(BackupError):
                checked_root(junction / "new_backup")
        finally:
            os.rmdir(junction)

    def test_store_only_persists_whitelisted_metadata(self):
        self.store.upsert_event(fixture(source_path="synthetic-private-source", aes_key="synthetic-not-a-real-key", body="synthetic-chat-body"))
        contents = self.store.path.read_bytes()
        self.assertNotIn(b"synthetic-private-source", contents)
        self.assertNotIn(b"synthetic-not-a-real-key", contents)
        self.assertNotIn(b"synthetic-chat-body", contents)

    def test_offline_conversations_include_pending_files(self):
        self.store.upsert_event(fixture(status="pending"))
        self.store.upsert_event(fixture(message="second", conversation_id="group_2", status="missing"))
        choices = list_conversations(self.root, "synthetic_a")
        self.assertEqual(len(choices), 2)
        self.assertEqual({item["conversation_id"] for item in choices}, {"group_1", "group_2"})
        self.assertTrue(all(item["account_id"] == "synthetic_a" for item in choices))

    def test_checkpoints_only_store_digests_and_times(self):
        self.store.set_metadata("source_signature", "a" * 64)
        self.store.set_metadata("source_epoch", "b" * 64)
        self.store.set_metadata("last_full_scan", 1795737600)
        self.assertEqual(self.store.get_metadata("source_signature"), "a" * 64)
        self.assertEqual(self.store.get_metadata()["last_full_scan"], "1795737600")
        self.assertEqual(self.store.get_metadata("missing", "default"), "default")
        with self.assertRaises(BackupError):
            self.store.set_metadata("source_signature", "C:\\synthetic-private-source")
        self.assertFalse(self.store.has_pending())
        identity = self.store.upsert_event(fixture(status="pending"))
        self.assertTrue(self.store.has_pending())
        self.store.mark_status(identity, "backed_up")
        self.assertFalse(self.store.has_pending())

    def test_single_event_retry_is_account_scoped_and_persistent(self):
        one = self.store.upsert_event(fixture())
        two = self.store.upsert_event(fixture(message="other"))
        self.store.request_retry(one)
        self.assertTrue(self.store.get(one)["retry_requested"])
        self.assertFalse(self.store.get(two)["retry_requested"])
        self.assertEqual(self.store.query({"event_id": one})["total"], 1)
        with self.assertRaises(BackupError):
            self.store.request_retry("unknown-or-other-account")
        self.store.close()
        with ManifestStore(self.root, "synthetic_a") as reopened:
            self.assertTrue(reopened.get(one)["retry_requested"])
            self.assertFalse(any(key.startswith("retry:") for key in reopened.get_metadata()))

    def test_cancelled_export_is_not_published_and_cleans_its_partial(self):
        self.store.upsert_event(fixture())
        target = self.root / "exports" / "cancelled.csv"
        with self.assertRaises(BackupError) as caught:
            export_backups(self.root, target, cancel=lambda: True)
        self.assertEqual(caught.exception.code, "CANCELLED")
        self.assertFalse(target.exists())
        self.assertFalse(list(target.parent.glob("*.partial")))

    def test_deep_multi_account_page_keeps_memory_bounded(self):
        # Bulk synthetic rows avoid measuring setup/SQLite transactions; this tests
        # the old large-page failure mode where every previous page was retained.
        for account in ("synthetic_a", "synthetic_b"):
            with ManifestStore(self.root, account, "合成账号") as store:
                identity = store.upsert_event(fixture(account=account))
                template = store.get(identity)
                columns = [key for key in template if key != "retry_requested"]
                values = []
                for number in range(2000):
                    record = dict(template, event_id="bulk_%s_%06d" % (account, number),
                                  message_id="bulk_%06d" % number, timestamp=100000 + number)
                    values.append(tuple(record[key] for key in columns))
                with store.connection:
                    store.connection.executemany("INSERT INTO events(" + ",".join(columns) + ") VALUES(" + ",".join("?" for _ in columns) + ")", values)
        tracemalloc.start()
        try:
            result = query_backups(self.root, page=199, page_size=20)
            _, peak = tracemalloc.get_traced_memory()
        finally:
            tracemalloc.stop()
        self.assertEqual(result["total"], 4002)
        self.assertEqual(len(result["records"]), 20)
        self.assertLess(peak, 2 * 1024 * 1024)

    def test_bad_other_account_does_not_block_healthy_account(self):
        self.store.upsert_event(fixture())
        path = self.store.path
        self.store.close()
        path.write_bytes(b"synthetic broken A manifest")
        original = path.read_bytes()
        with ManifestStore(self.root, "synthetic_b", "合成账号B") as other:
            other.upsert_event(fixture(account="synthetic_b"))
            self.assertEqual(other.query()["total"], 1)
        result = query_backups(self.root, "synthetic_b")
        self.assertEqual(result["total"], 1)
        self.assertEqual(len(result["failures"]), 1)
        self.assertEqual(result["failures"][0]["code"], "MANIFEST_UNAVAILABLE")
        with self.assertRaises(BackupError):
            query_backups(self.root, "synthetic_a")
        self.assertEqual(path.read_bytes(), original)

    def test_partial_schema_with_valid_version_is_not_recreated(self):
        with self.store.connection:
            self.store.connection.execute("DROP TABLE copies")
        path = self.store.path
        self.store.close()
        original = path.read_bytes()
        with ManifestStore(self.root, "synthetic_b", "合成B") as other:
            other.upsert_event(fixture(account="synthetic_b"))
        result = query_backups(self.root)
        self.assertEqual(result["total"], 1)
        self.assertEqual(result["failures"][0]["code"], "MANIFEST_UNAVAILABLE")
        with self.assertRaises(BackupError):
            ManifestStore(self.root, "synthetic_a")
        self.assertEqual(path.read_bytes(), original)


if __name__ == "__main__":
    unittest.main()
