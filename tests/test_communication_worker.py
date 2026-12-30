"""Synthetic authenticated-boundary tests for the communication worker action."""
from contextlib import closing
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import communication_reader
import history_worker as worker
from sqlcipher_snapshot import SnapshotError
from test_communication_reader import CommunicationFixture, PEER, NOW, SYNTHETIC_STATES


class CommunicationWorkerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="communication-worker-synthetic-")
        self.base = Path(self.temp.name)
        self.root = self.base / "wechat-fixture"
        self.root.mkdir()
        self.accounts = ("synthetic_account_a", "synthetic_account_b")
        self.storage = {}
        for index, account in enumerate(self.accounts):
            storage = self.root / (account + "_" + ("aaaa" if index == 0 else "bbbb")) / "db_storage"
            messages = storage / "message"
            contacts = storage / "contact"
            messages.mkdir(parents=True)
            contacts.mkdir()
            fixture = CommunicationFixture(messages, account)
            rows = [fixture.message(1000)]
            if index == 0:
                rows += [fixture.message(2000, account), fixture.message(3000)]
            fixture.database({PEER: rows})
            contact = CommunicationFixture(contacts, account)
            contact.contacts([(PEER, 1, "合成对方", ""), (account, 1, "合成账号 " + str(index + 1), "")])
            self.storage[account] = storage
        self.opened = []
        self.policy = patch.multiple(communication_reader, PERSONAL_CONTACT_TYPES=frozenset((1,)), PERSONAL_CONTACT_FLAGS=frozenset((1, 3)), VALID_INCOMING_STATES=SYNTHETIC_STATES, VALID_OUTGOING_STATES=SYNTHETIC_STATES)
        self.policy.start()

    def tearDown(self):
        self.policy.stop()
        self.temp.cleanup()

    def config(self, account=None):
        return {"action": "communication_summary", "root": str(self.root), "accountId": account or self.accounts[0],
                "version": "4.2.0.53", "processes": [{"pid": 123, "dll": str(self.base / "4.2.0.53/Weixin.dll"), "Started": 100}]}

    def snapshot(self, source, key, destination, **kwargs):
        self.opened.append(source)
        shutil.copyfile(source, destination)
        return {"source_epoch": hashlib.sha256(source.read_bytes()[:16]).hexdigest()}

    def run_main(self, config=None, validate=False, **mocks):
        output = []
        defaults = {"snapshot_database": self.snapshot, "recover": Mock(return_value=b"s" * 32),
                    "process_start_ticks": Mock(return_value=100),
                    "current_username": Mock(side_effect=AssertionError("Explicit communication must not use last-login"))}
        defaults.update(mocks)
        with patch.object(sys, "argv", ["history_worker"] + (["--validate-only"] if validate else [])), \
             patch.object(sys, "stdin", io.StringIO(json.dumps(config or self.config()) + "\n")), \
             patch.object(worker, "emit", side_effect=output.append), \
             patch.object(worker.threading, "Thread"), \
             patch.object(worker.time, "time", return_value=NOW), \
             patch.dict(os.environ, {"LOCALAPPDATA": str(self.base / "local")}), \
             patch.multiple(worker, **defaults):
            code = worker.main()
        return code, output

    def clean_work(self):
        self.assertEqual(list((self.base / "local/WechatMentions/work").glob("read-*")), [])

    def result(self, output):
        return next(item["data"] for item in output if item["type"] == "communication_summary")

    def test_summary_contract_and_cleanup_use_actual_synthetic_reader(self):
        code, output = self.run_main()
        result = self.result(output)
        self.assertEqual(code, 0)
        self.assertEqual(result["accountId"], self.accounts[0])
        self.assertEqual(result["accountName"], "合成账号 1")
        self.assertEqual((result["sourcePid"], result["readAt"]), (123, NOW))
        self.assertEqual((result["records"][0]["pendingSince"], result["records"][0]["lastIncomingAt"]), (3000, 3000))
        self.assertEqual(result["coverage"]["filesRead"], 1)
        self.assertEqual(result["coverage"]["filesTotal"], 1)
        self.assertTrue(result["coverage"]["complete"])
        self.assertNotIn("PRIVATE_BODY", json.dumps(output))
        self.clean_work()

    def test_selected_account_never_uses_other_account_source(self):
        code, output = self.run_main(self.config(self.accounts[1]))
        self.assertEqual(code, 0)
        result = self.result(output)
        self.assertEqual(result["accountId"], self.accounts[1])
        self.assertEqual(result["records"][0]["pendingSince"], 1000)
        self.assertTrue(all(path.is_relative_to(self.storage[self.accounts[1]]) for path in self.opened))
        self.clean_work()

    def test_no_backup_root_resources_or_history_reader_needed(self):
        with patch("backup_worker.scan", side_effect=AssertionError("No backup scan")), \
             patch("history_reader.read_history", side_effect=AssertionError("No mention scan")), \
             patch("attachment_reader.read_attachments", side_effect=AssertionError("No attachments")):
            code, output = self.run_main()
        self.assertEqual(code, 0)
        self.assertEqual({path.name for path in self.opened}, {"message_0.db", "contact.db"})
        self.assertEqual(len(self.result(output)["records"]), 1)

    def test_missing_explicit_account_is_rejected_before_authentication(self):
        config = self.config()
        del config["accountId"]
        recover = Mock(side_effect=AssertionError("No authentication without selection"))
        code, output = self.run_main(config, recover=recover)
        self.assertEqual((code, output), (2, [{"type": "error", "code": "ACCOUNT_REQUIRED"}]))
        recover.assert_not_called()

    def test_unknown_account_cannot_fall_back(self):
        recover = Mock(side_effect=AssertionError("Unknown account"))
        code, output = self.run_main(self.config("synthetic_missing"), recover=recover)
        self.assertEqual((code, output), (2, [{"type": "error", "code": "ACCOUNT_UNKNOWN"}]))
        recover.assert_not_called()

    def test_supported_versions_both_succeed(self):
        for version in ("4.2.0.53", "4.2.1.57", "4.2.2.99"):
            with self.subTest(version=version):
                config = self.config()
                config["version"] = version
                config["processes"] = [{"pid": 123, "dll": str(self.base / version / "Weixin.dll"), "Started": 100}]
                code, output = self.run_main(config)
                self.assertEqual(code, 0)
                self.assertEqual(len(self.result(output)["records"]), 1)
                self.clean_work()

    def test_unsupported_version_is_rejected_before_authentication(self):
        config = self.config()
        config["version"] = "0.0.0.0"
        recover = Mock(side_effect=AssertionError("Unsupported version"))
        code, output = self.run_main(config, recover=recover)
        self.assertEqual((code, output), (2, [{"type": "error", "code": "UNSUPPORTED_VERSION"}]))
        recover.assert_not_called()

    def test_unavailable_key_never_creates_snapshots(self):
        snapshot = Mock(side_effect=AssertionError("No plaintext without key"))
        code, output = self.run_main(recover=Mock(return_value=None), snapshot_database=snapshot)
        self.assertEqual((code, output), (2, [{"type": "error", "code": "KEY_NOT_AVAILABLE"}]))
        snapshot.assert_not_called()
        self.clean_work()

    def test_snapshot_failure_is_reflected_in_total_coverage(self):
        storage = self.storage[self.accounts[0]]
        shutil.copyfile(storage / "message/message_0.db", storage / "message/message_1.db")
        def snapshot(source, key, destination, **kwargs):
            if source.name == "message_1.db":
                raise SnapshotError("PAGE_AUTHENTICATION_FAILED")
            return self.snapshot(source, key, destination, **kwargs)
        code, output = self.run_main(snapshot_database=snapshot)
        result = self.result(output)
        self.assertEqual(code, 0)
        self.assertEqual((result["coverage"]["filesRead"], result["coverage"]["filesTotal"]), (1, 2))
        self.assertFalse(result["coverage"]["complete"])
        self.assertIn({"code": "PAGE_AUTHENTICATION_FAILED", "shard": "message_1.db"}, result["failures"])
        self.clean_work()

    def test_contact_snapshot_failure_never_assumes_personal(self):
        def snapshot(source, key, destination, **kwargs):
            if source.name == "contact.db":
                raise SnapshotError("PAGE_AUTHENTICATION_FAILED")
            return self.snapshot(source, key, destination, **kwargs)
        code, output = self.run_main(snapshot_database=snapshot)
        result = self.result(output)
        self.assertEqual(code, 0)
        self.assertEqual(result["records"], [])
        self.assertFalse(result["coverage"]["complete"])
        self.assertEqual(result["coverage"]["unknownConversations"], 1)
        self.clean_work()

    def test_no_successful_message_snapshot_returns_error_and_cleans(self):
        code, output = self.run_main(snapshot_database=Mock(side_effect=SnapshotError("PAGE_AUTHENTICATION_FAILED")))
        self.assertEqual(code, 2)
        self.assertEqual(output[-1], {"type": "error", "code": "NO_READABLE_SNAPSHOT"})
        self.clean_work()

    def test_wrong_reader_account_result_is_rejected_and_cleans(self):
        real = communication_reader.read_communication
        def wrong(*args, **kwargs):
            result = real(*args, **kwargs)
            result["accountId"] = self.accounts[1]
            return result
        with patch.object(communication_reader, "read_communication", side_effect=wrong):
            with self.assertRaises(worker.WorkerCancelled) as caught:
                self.run_main()
        self.assertEqual(caught.exception.code, "ACCOUNT_CHANGED")
        self.clean_work()

    def test_source_changed_before_emit_is_rejected_and_cleans(self):
        real = communication_reader.read_communication
        def changed(*args, **kwargs):
            result = real(*args, **kwargs)
            source = self.storage[self.accounts[0]] / "message/message_0.db"
            with source.open("r+b") as stream:
                stream.write(b"changed-source!!")
            return result
        with patch.object(communication_reader, "read_communication", side_effect=changed):
            with self.assertRaises(worker.WorkerCancelled) as caught:
                self.run_main()
        self.assertEqual(caught.exception.code, "ACCOUNT_CHANGED")
        self.clean_work()

    def test_cancel_during_reader_propagates_and_cleans_snapshots(self):
        def cancelled(*args, **kwargs):
            guard = kwargs["cancel"]
            guard._cancellation.set()
            guard.require_active()
        with patch.object(communication_reader, "read_communication", side_effect=cancelled):
            with self.assertRaises(worker.WorkerCancelled) as caught:
                self.run_main()
        self.assertEqual(caught.exception.code, "CANCELLED")
        self.clean_work()

    def test_validation_only_omits_account_names_peer_identifiers_and_times(self):
        code, output = self.run_main(validate=True)
        event = next(item for item in output if item["type"] == "communication_validation")
        self.assertEqual(code, 0)
        self.assertEqual(event["recordCount"], 1)
        self.assertTrue(event["identityBound"])
        self.assertTrue(event["plaintextWillBeRemoved"])
        self.assertFalse(event["keyPersisted"])
        encoded = json.dumps(output, ensure_ascii=False)
        self.assertNotIn(PEER, encoded)
        self.assertNotIn(self.accounts[0], encoded)
        self.assertNotIn("合成", encoded)
        self.assertNotIn("pendingSince", encoded)
        self.clean_work()


if __name__ == "__main__":
    unittest.main()
