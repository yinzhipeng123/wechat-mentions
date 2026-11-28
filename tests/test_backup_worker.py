"""Private-protocol backup operations with synthetic stores and no live WeChat."""
import hashlib
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import backup_worker
import history_worker
from backup_store import ManifestStore, BackupError, list_accounts
from backup_engine import BackupEngine
from test_backup_store import fixture


class OfflineWorkerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.root = self.directory / "backup"
        self.store = ManifestStore(self.root, "synthetic_a", "合成账号")
        self.addCleanup(self.store.close)
        self.first = self.store.upsert_event(fixture(status="pending"))
        self.second = self.store.upsert_event(fixture(message="another", conversation_id="other_group", kind="photo"))

    def request(self, action, **updates):
        return dict(action=action, backupRoot=str(self.root), **updates)

    def test_history_worker_offline_branch_needs_no_wechat_root_or_process(self):
        config = self.request("backup_query", accountId="synthetic_a")
        output = io.StringIO()
        with patch.object(sys, "stdin", io.StringIO(json.dumps(config) + "\n")), \
             patch.object(sys, "stdout", output), patch.object(sys, "argv", ["reader"]), \
             patch.object(history_worker.threading, "Thread"), \
             patch.object(history_worker, "recover", side_effect=AssertionError("must not authenticate")), \
             patch.object(history_worker, "source_for", side_effect=AssertionError("must not locate live account")), \
             patch.object(history_worker, "snapshot_database", side_effect=AssertionError("must not read source")):
            code = history_worker.main()
        self.assertEqual(code, 0)
        response = json.loads(output.getvalue())
        self.assertEqual(response["type"], "backup_query")
        self.assertEqual(response["page"]["total"], 2)

    def test_catalog_and_query_fields_match_offline_protocol(self):
        catalog = backup_worker.offline(self.request("backup_catalog", accountId="synthetic_a"))
        self.assertEqual(catalog["accounts"][0]["account_id"], "synthetic_a")
        self.assertEqual(len(catalog["conversations"]), 2)
        self.assertTrue(all({"conversation_id", "conversation_name", "account_id"} <= set(item) for item in catalog["conversations"]))
        response = backup_worker.offline(self.request("backup_query", accountId="synthetic_a", filters={"kind": "file"}, page=20, pageSize=1))
        self.assertEqual(response["page"]["total"], 1)
        self.assertEqual(response["page"]["page"], 1)
        self.assertEqual(response["page"]["records"][0]["event_id"], self.first)

    def test_export_location_filters_and_uniqueness(self):
        config = self.request("backup_export", accountId="synthetic_a", filters={"event_id": self.first})
        first = backup_worker.offline(config)
        second = backup_worker.offline(config)
        path = Path(first["exportPath"])
        self.assertEqual(path.parent, self.root / "exports")
        self.assertEqual(first["exportedCount"], 1)
        self.assertNotEqual(first["exportPath"], second["exportPath"])
        self.assertTrue(path.read_bytes().startswith(b"\xef\xbb\xbf"))

    def test_retry_is_single_event_and_cannot_create_unknown_account(self):
        backup_worker.offline(self.request("backup_retry", accountId="synthetic_a", eventId=self.first))
        self.assertTrue(self.store.get(self.first)["retry_requested"])
        self.assertFalse(self.store.get(self.second)["retry_requested"])
        before = list_accounts(self.root)
        with self.assertRaises(BackupError):
            backup_worker.offline(self.request("backup_retry", accountId="synthetic_b", eventId=self.first))
        self.assertEqual(before, list_accounts(self.root))
        with self.assertRaises(BackupError):
            backup_worker.offline(self.request("backup_retry", accountId="synthetic_a", eventId="other-account-record"))

    def copy_fixture(self):
        source_root = self.directory / "source"
        source_root.mkdir(exist_ok=True)
        source = source_root / "synthetic.bin"
        source.write_bytes(b"synthetic bytes")
        resource = dict(path=source, source_root=source_root, account_id="synthetic_a", quality="original",
                        complete=True, association_verified=True, expected_size=source.stat().st_size)
        return BackupEngine(self.store).process(fixture(), resource)

    def test_directory_operation_checks_target_and_never_opens_file(self):
        row = self.copy_fixture()
        target = self.store.folder / row["relative_path"]
        target.unlink()
        with patch("os.startfile", side_effect=AssertionError("worker must not launch anything")):
            response = backup_worker.offline(self.request("backup_directory", accountId="synthetic_a", eventId=self.first))
        self.assertEqual(Path(response["directory"]), target.parent)
        self.assertEqual(self.store.get(self.first)["status"], "target_missing")

    def test_directory_rejects_tampered_manifest_path(self):
        with self.store.connection:
            self.store.connection.execute("UPDATE events SET relative_path='../escape' WHERE event_id=?", (self.first,))
        with self.assertRaises(BackupError):
            backup_worker.offline(self.request("backup_directory", accountId="synthetic_a", eventId=self.first))

    def test_verify_returns_counts_and_preserves_filter(self):
        self.copy_fixture()
        result = backup_worker.offline(self.request("backup_verify", accountId="synthetic_a", filters={"event_id": self.first}))
        self.assertEqual(result["summary"], dict(checked=1, available=1, missing=0, modified=0))
        self.assertEqual(self.store.get(self.second)["status"], "discovered")

    def test_column_filters_apply_to_query_export_and_verify(self):
        self.copy_fixture()
        filters = {"columns": {"kind": "文件", "status": "已备份", "original_name": ".TXT"}}
        query = backup_worker.offline(self.request("backup_query", filters=filters, page=99, pageSize=1))
        self.assertEqual(query["page"]["total"], 1)
        self.assertEqual(query["page"]["page"], 1)
        self.assertEqual(query["page"]["records"][0]["event_id"], self.first)
        export = backup_worker.offline(self.request("backup_export", filters=filters))
        self.assertEqual(export["exportedCount"], 1)
        result = backup_worker.offline(self.request("backup_verify", filters=filters))
        self.assertEqual(result["summary"], dict(checked=1, available=1, missing=0, modified=0))
        self.assertEqual(self.store.get(self.second)["status"], "discovered")

    def test_cancellation_and_invalid_filter(self):
        for action in ("backup_export", "backup_verify", "backup_catalog"):
            with self.subTest(action=action), self.assertRaises(BackupError) as caught:
                backup_worker.offline(self.request(action), cancel=lambda: True)
            self.assertEqual(caught.exception.code, "CANCELLED")
        with self.assertRaises(BackupError):
            backup_worker.offline(self.request("backup_query", filters="not a dictionary"))

    def test_validate_does_not_create_directory_and_rejects_source_root(self):
        new_root = self.directory / "not_created"
        result = backup_worker.offline(dict(action="backup_validate", backupRoot=str(new_root)))
        self.assertEqual(result["type"], "backup_validate")
        self.assertFalse(new_root.exists())
        with self.assertRaises(BackupError):
            backup_worker.offline(dict(action="backup_validate", backupRoot=str(new_root), sourceRoot=str(self.directory)))

    def test_corrupt_manifest_catalog_reports_safe_failure_and_keeps_other_account(self):
        with ManifestStore(self.root, "synthetic_b", "合成B") as second:
            second.upsert_event(fixture(account="synthetic_b"))
        path = self.store.path
        self.store.close()
        path.write_bytes(b"synthetic damaged data")
        response = backup_worker.offline(self.request("backup_catalog"))
        self.assertEqual([item["account_id"] for item in response["accounts"]], ["synthetic_b"])
        self.assertEqual(len(response["failures"]), 1)
        self.assertEqual(set(response["failures"][0]), {"account_suffix", "code"})
        for action in ("backup_export", "backup_verify", "backup_query"):
            with self.subTest(action=action), self.assertRaises(BackupError) as caught:
                backup_worker.offline(self.request(action, accountId="synthetic_a"))
            self.assertEqual(caught.exception.code, "MANIFEST_UNAVAILABLE")


class ScanWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.source_root = self.directory / "source"
        self.source_root.mkdir()
        self.storage = self.source_root / "synthetic_a" / "db_storage"
        self.storage.mkdir(parents=True)
        self.root = self.directory / "backup"
        self.config = dict(accountId="synthetic_a", root=str(self.source_root),
                           backupRoot=str(self.root), version="4.2.0.53",
                           sourceSignature="a" * 64, snapshotComplete=True)
        self.epochs = {"message_0.db": "b" * 64}

    def scan(self, items, complete=True):
        with patch("attachment_reader.read_attachments", return_value={"items": items, "complete": complete}), \
             patch.object(history_worker, "source_for", return_value=self.storage), \
             patch.object(history_worker, "account_display_name", return_value="合成账号"):
            return backup_worker.scan(self.config, [], None, None, None,
                                      self.epochs, Mock(return_value=False), Mock())

    def resource(self):
        source = self.source_root / "synthetic-complete.txt"
        source.write_bytes(b"synthetic complete attachment")
        return dict(path=source, source_root=self.source_root, account_id="synthetic_a",
                    quality="original", association_verified=True, complete=True,
                    expected_size=source.stat().st_size,
                    expected_md5=hashlib.md5(source.read_bytes()).hexdigest())

    def test_old_download_after_reopen_and_older_insert_survive_reconciliation(self):
        old = fixture(timestamp=100, status="missing")
        self.assertEqual(self.scan([(old, None)])["pending"], 1)
        with ManifestStore(self.root, "synthetic_a", require_existing=True) as store:
            self.assertTrue(backup_worker.should_rescan(store, "a" * 64))
        resource = self.resource()
        self.assertEqual(self.scan([(old, resource)])["backedUp"], 1)
        # A newly indexed message may be older than the previous time watermark.
        older = fixture(message="late-older-message", timestamp=50)
        self.assertEqual(self.scan([(old, resource), (older, resource)])["backedUp"], 2)
        with ManifestStore(self.root, "synthetic_a", require_existing=True) as store:
            page = store.query()
            self.assertEqual(page["total"], 2)
            self.assertEqual({row["timestamp"] for row in page["records"]}, {50, 100})
            self.assertFalse(list(store.folder.rglob("*.partial")))
            self.assertEqual(len({row["event_id"] for row in page["records"]}), 2)
            self.assertEqual(len({row["relative_path"] for row in page["records"]}), 1)
            self.assertEqual(len(list(store.folder.rglob("*.txt"))), 1)

    def test_failed_shard_never_advances_success_checkpoint(self):
        self.scan([])
        for incomplete in ("snapshot", "adapter"):
            with self.subTest(incomplete=incomplete):
                self.config["sourceSignature"] = "c" * 64
                self.config["snapshotComplete"] = incomplete != "snapshot"
                self.scan([], complete=incomplete != "adapter")
                with ManifestStore(self.root, "synthetic_a", require_existing=True) as store:
                    self.assertEqual(store.get_metadata("source_signature"), "a" * 64)
                    self.assertTrue(backup_worker.should_rescan(store, "c" * 64))

    def test_cancelled_scan_never_commits_checkpoint_and_can_resume(self):
        with patch("attachment_reader.read_attachments", return_value={"items": [(fixture(), self.resource())], "complete": True}), \
             patch.object(history_worker, "source_for", return_value=self.storage), \
             patch.object(history_worker, "account_display_name", return_value="合成账号"):
            with self.assertRaises(BackupError):
                backup_worker.scan(self.config, [], None, None, None,
                                   self.epochs, Mock(return_value=True), Mock())
        with ManifestStore(self.root, "synthetic_a", require_existing=True) as store:
            self.assertEqual(store.get_metadata("source_signature", ""), "")
        self.assertEqual(self.scan([(fixture(), self.resource())])["backedUp"], 1)

    def test_bounded_acceptance_never_claims_or_checkpoints_complete_history(self):
        self.config["maxItems"] = 1
        resource = self.resource()
        items = [(fixture(message=str(index)), resource) for index in range(3)]
        summary = self.scan(items)
        self.assertTrue(summary["limitedScan"])
        self.assertFalse(summary["sourceComplete"])
        self.assertEqual(summary["scanned"], 1)
        self.assertEqual(summary["backedUp"], 1)
        with ManifestStore(self.root, "synthetic_a", require_existing=True) as store:
            self.assertEqual(store.get_metadata("source_signature", ""), "")
        del self.config["maxItems"]
        self.assertEqual(self.scan(items)["backedUp"], 3)
        for invalid in (True, 0, -1, 101, "1"):
            self.config["maxItems"] = invalid
            with self.assertRaises(BackupError):
                self.scan(items)


class ScanHintTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.storage = self.directory / "storage"
        (self.storage / "message").mkdir(parents=True)
        self.source = self.storage / "message" / "message_0.db"
        self.source.write_bytes(b"synthetic-salt01" + b"synthetic payload")
        self.store = ManifestStore(self.directory / "backup", "synthetic_a")
        self.addCleanup(self.store.close)

    def test_signature_changes_for_new_db_wal_and_epoch(self):
        first = backup_worker.source_signature(self.storage, [self.source])
        self.assertRegex(first, r"^[0-9a-f]{64}$")
        Path(str(self.source) + "-wal").write_bytes(b"synthetic wal")
        second = backup_worker.source_signature(self.storage, [self.source])
        self.assertNotEqual(first, second)
        info = self.source.stat()
        self.source.write_bytes(b"replaced-salt02_" + b"synthetic payload")
        os.utime(self.source, ns=(info.st_atime_ns, info.st_mtime_ns))
        self.assertNotEqual(second, backup_worker.source_signature(self.storage, [self.source]))

    def test_source_list_order_independent_and_escape_rejected(self):
        other = self.storage / "message" / "message_1.db"
        other.write_bytes(b"another synthetic source")
        self.assertEqual(backup_worker.source_signature(self.storage, [self.source, other]),
                         backup_worker.source_signature(self.storage, [other, self.source]))
        outside = self.directory / "outside.db"
        outside.write_bytes(b"unrelated synthetic")
        with self.assertRaises(BackupError):
            backup_worker.source_signature(self.storage, [outside])

    def saved_hint(self):
        signature = backup_worker.source_signature(self.storage, [self.source])
        self.store.set_metadata("source_epoch", "a" * 64)
        self.store.set_metadata("source_signature", signature)
        self.store.set_metadata("last_full_scan", 1000)
        return signature

    def test_rescan_defaults_and_ten_minute_reconciliation(self):
        self.assertTrue(backup_worker.should_rescan(self.store, "a" * 64, now=1000))
        signature = self.saved_hint()
        self.assertFalse(backup_worker.should_rescan(self.store, signature, now=1599))
        self.assertTrue(backup_worker.should_rescan(self.store, signature, now=1599, force_full=True))
        self.assertTrue(backup_worker.should_rescan(self.store, signature, now=1600))
        self.assertTrue(backup_worker.should_rescan(self.store, signature, now=999))

    def test_pending_late_download_changed_epoch_or_signature_force_scan(self):
        signature = self.saved_hint()
        self.assertTrue(backup_worker.should_rescan(self.store, "b" * 64, now=1001))
        self.assertTrue(backup_worker.should_rescan(self.store, signature, now=1001, source_epoch="b" * 64))
        self.assertFalse(backup_worker.should_rescan(self.store, signature, now=1001, source_epoch="a" * 64))
        identity = self.store.upsert_event(fixture(status="pending", timestamp=100))
        self.assertTrue(backup_worker.should_rescan(self.store, signature, now=1001))
        self.store.mark_status(identity, "backed_up")
        self.assertFalse(backup_worker.should_rescan(self.store, signature, now=1001))
        self.store.mark_status(identity, "failed")
        self.assertTrue(backup_worker.should_rescan(self.store, signature, now=1001))


if __name__ == "__main__":
    unittest.main()
