"""Worker guard tests using synthetic identities and no process/database reads."""
import sys
import io
import hashlib
import json
import os
import sqlite3
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import Mock, patch
from contextlib import closing

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import history_worker as worker
from passive_key import ProbeCancelled
from sqlcipher_snapshot import SnapshotError


class WorkerGuardTests(unittest.TestCase):
    def guard(self, values=("synthetic_account",)):
        self.now = 0.0
        self.cancel = threading.Event()
        self.reader = Mock(side_effect=values)
        return worker.ReadGuard(Path("synthetic-root"), "synthetic_account", self.cancel,
                                identity_reader=self.reader, clock=lambda: self.now)

    def test_many_rows_share_one_check_per_second(self):
        guard = self.guard(("synthetic_account", "synthetic_account"))
        for _ in range(10000):
            self.assertFalse(guard())
        self.assertEqual(self.reader.call_count, 1)
        self.now = 0.999
        self.assertFalse(guard())
        self.assertEqual(self.reader.call_count, 1)
        self.now = 1.0
        self.assertFalse(guard())
        self.assertEqual(self.reader.call_count, 2)

    def test_force_before_result_ignores_cache(self):
        guard = self.guard(("synthetic_account", "different_synthetic_account"))
        guard.require_active(force=True)
        self.now = 0.1
        with self.assertRaises(worker.WorkerCancelled) as caught:
            guard.require_active(force=True)
        self.assertEqual(caught.exception.code, "ACCOUNT_CHANGED")
        self.assertNotIn("synthetic", str(caught.exception))

    def test_unknown_identity_cancels_and_is_latched(self):
        guard = self.guard((None, "synthetic_account"))
        with self.assertRaises(worker.WorkerCancelled) as caught:
            guard.require_active(force=True)
        self.assertEqual(caught.exception.code, "ACCOUNT_UNKNOWN")
        self.assertTrue(guard(force=True))
        self.assertEqual(self.reader.call_count, 1)

    def test_account_change_detected_on_next_interval(self):
        guard = self.guard(("synthetic_account", "different_synthetic_account"))
        self.assertFalse(guard())
        self.now = 1.01
        self.assertTrue(guard())
        self.assertEqual(guard.reason, "ACCOUNT_CHANGED")

    def test_manual_cancel_is_immediate_without_identity_read(self):
        guard = self.guard(())
        self.cancel.set()
        with self.assertRaises(worker.WorkerCancelled) as caught:
            guard.require_active()
        self.assertEqual(caught.exception.code, "CANCELLED")
        self.reader.assert_not_called()

    def test_metadata_read_failure_is_unknown(self):
        guard = self.guard((OSError("synthetic failure"),))
        self.assertTrue(guard())
        self.assertEqual(guard.reason, "ACCOUNT_UNKNOWN")

    def test_snapshot_and_probe_cancel_normalize(self):
        guard = self.guard(("synthetic_account",))
        for error in (SnapshotError("CANCELLED"), ProbeCancelled("cancelled")):
            with self.subTest(kind=type(error).__name__):
                with self.assertRaises(worker.WorkerCancelled) as caught:
                    worker._propagate_cancellation(error, guard)
                self.assertEqual(caught.exception.code, "CANCELLED")

    def test_reader_cancel_normalizes_and_preserves_account_reason(self):
        class ReaderError(Exception):
            code = "CANCELLED"
        guard = self.guard((None,))
        def read(**kwargs):
            raise ReaderError()
        with self.assertRaises(worker.WorkerCancelled) as caught:
            worker._read_guarded(read, guard=guard)
        self.assertEqual(caught.exception.code, "ACCOUNT_UNKNOWN")

    def test_non_cancel_error_stays_an_error(self):
        guard = self.guard(("synthetic_account",))
        error = ValueError("synthetic parse error")
        def read(**kwargs):
            raise error
        with self.assertRaises(ValueError) as caught:
            worker._read_guarded(read, guard=guard)
        self.assertIs(caught.exception, error)

    def test_read_callback_receives_cached_guard(self):
        guard = self.guard(("synthetic_account",))
        def read(cancel, **kwargs):
            self.assertIs(cancel, guard)
            self.assertFalse(cancel())
            return {"synthetic": True}
        self.assertEqual(worker._read_guarded(read, guard=guard), {"synthetic": True})


class SelectedAccountTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="mentions-synthetic-selected-")
        self.root = Path(self.temp.name)
        self.first = self.account("synthetic_first", "aaaa", b"a" * 16)
        self.second = self.account("synthetic_second", "bbbb", b"b" * 16)
        self.cancel = threading.Event()

    def tearDown(self):
        self.temp.cleanup()

    def account(self, name, suffix, salt):
        folder = self.root / (name + "_" + suffix)
        message = folder / "db_storage" / "message"
        message.mkdir(parents=True)
        (message / "message_0.db").write_bytes(salt + bytes(4080))
        return folder

    def guard(self, **kwargs):
        return worker.SelectedAccountGuard(self.root, "synthetic_first", self.cancel, **kwargs)

    def test_selected_guard_never_reads_global_last_login(self):
        with patch.object(worker, "current_username", side_effect=AssertionError("must not read last-login")):
            guard = self.guard()
            guard.require_active(force=True)
            (self.second / "db_storage/message/message_0.db").write_bytes(b"c" * 16 + bytes(4080))
            guard.require_active(force=True)

    def test_selected_salt_change_and_missing_source_abort(self):
        for change in ("salt", "missing"):
            with self.subTest(change=change):
                path = self.first / "db_storage/message/message_0.db"
                path.write_bytes(b"a" * 16 + bytes(4080))
                guard = self.guard()
                if change == "salt":
                    path.write_bytes(b"c" * 16 + bytes(4080))
                else:
                    path.unlink()
                with self.assertRaises(worker.WorkerCancelled) as caught:
                    guard.require_active(force=True)
                self.assertEqual(caught.exception.code, "ACCOUNT_CHANGED")

    def test_live_process_exit_or_pid_reuse_cancels(self):
        for observed in (None, 101):
            with self.subTest(observed=observed):
                reader = Mock(side_effect=[100, observed])
                guard = self.guard(process_reader=reader)
                guard.bind_process(123, 100)
                with self.assertRaises(worker.WorkerCancelled) as caught:
                    guard.require_active(force=True)
                self.assertEqual(caught.exception.code, "ACCOUNT_CHANGED")

    def test_manual_cancel_is_immediate_for_selected_account(self):
        guard = self.guard()
        self.cancel.set()
        with self.assertRaises(worker.WorkerCancelled) as caught:
            guard.require_active()
        self.assertEqual(caught.exception.code, "CANCELLED")

    def test_selected_source_checks_are_cached_but_force_bypasses(self):
        now = [0.0]
        reader = Mock(return_value=("synthetic-state",))
        guard = self.guard(source_reader=reader, clock=lambda: now[0])
        for _ in range(10000):
            self.assertFalse(guard())
        self.assertEqual(reader.call_count, 2)  # Initial binding and first poll.
        now[0] = 0.5
        guard.require_active(force=True)
        self.assertEqual(reader.call_count, 3)

    def test_ambiguous_source_and_path_escape_are_rejected(self):
        for account_id in ("../synthetic_first", str(self.first), "missing"):
            with self.assertRaises(ValueError):
                worker.source_for(self.root, account_id)
        self.account("synthetic_first", "cccc", b"c" * 16)
        with self.assertRaises(ValueError):
            worker.source_for(self.root, "synthetic_first")

    def test_own_contact_name_prefers_remark_and_uses_only_selected_row(self):
        contact = self.root / "contact.db"
        with closing(sqlite3.connect(contact)) as connection:
            connection.execute("CREATE TABLE contact(username TEXT,remark TEXT,nick_name TEXT)")
            connection.executemany("INSERT INTO contact VALUES(?,?,?)", [
                ("synthetic_first", "Selected remark", "Selected nick"),
                ("synthetic_second", "Other remark", "Other nick")])
            connection.commit()
        self.assertEqual(worker.account_display_name(contact, "synthetic_first", self.guard()), "Selected remark")
        with closing(sqlite3.connect(contact)) as connection:
            connection.execute("UPDATE contact SET remark='' WHERE username='synthetic_first'")
            connection.commit()
        self.assertEqual(worker.account_display_name(contact, "synthetic_first", self.guard()), "Selected nick")
        self.assertEqual(worker.account_display_name(contact, "missing", self.guard()), "missing")

    def run_main(self, config, **mocks):
        output = []
        with patch.object(sys, "argv", ["history_worker"]), \
             patch.object(sys, "stdin", io.StringIO(json.dumps(config) + "\n")), \
             patch.object(worker, "emit", side_effect=output.append), \
             patch.object(worker.threading, "Thread"), \
             patch.dict(os.environ, {"LOCALAPPDATA": str(self.root / "local")}), \
             patch.multiple(worker, **mocks):
            code = worker.main()
        return code, output

    def test_accounts_action_needs_no_live_process_and_default_is_local(self):
        config = {"action": "accounts", "root": str(self.root)}
        for current, expected in (("synthetic_second", "synthetic_second"), ("not_local", "synthetic_first"), (None, "synthetic_first")):
            with self.subTest(current=current):
                code, output = self.run_main(config, current_username=Mock(return_value=current),
                                             recover=Mock(side_effect=AssertionError("no scan for discovery")))
                self.assertEqual(code, 0)
                self.assertEqual(output[0]["type"], "accounts")
                self.assertEqual(output[0]["defaultAccountId"], expected)
                self.assertEqual(len(output[0]["accounts"]), 2)

    def test_explicit_read_authenticates_only_selected_first_page(self):
        for account_id, salt in (("synthetic_first", b"a" * 16), ("synthetic_second", b"b" * 16)):
            recovered_pages = []
            opened_sources = []
            def recover(pid, page, dll, **kwargs):
                recovered_pages.append(page[:16])
                return b"k" * 32
            def snapshot(source, key, destination, **kwargs):
                opened_sources.append(source)
                destination.write_bytes(b"synthetic snapshot")
                return {"source_epoch": hashlib.sha256(salt).hexdigest()}
            def read(paths, selected, contacts, **kwargs):
                self.assertEqual(selected, account_id)
                return {"accountId": selected, "records": [], "failures": [], "complete": True}
            config = {"root": str(self.root), "accountId": account_id, "version": worker_version(),
                      "processes": [{"pid": 123, "dll": str(self.root / worker_version() / "Weixin.dll"), "Started": 100}]}
            with patch("history_reader.read_history", side_effect=read):
                code, output = self.run_main(config, recover=recover, snapshot_database=snapshot,
                    process_start_ticks=Mock(return_value=100),
                    current_username=Mock(side_effect=AssertionError("explicit read must not use last-login")))
            self.assertEqual(code, 0)
            self.assertEqual(recovered_pages, [salt])
            self.assertTrue(all(path.parents[2].name.startswith(account_id + "_") for path in opened_sources))
            result = next(event["data"] for event in output if event["type"] == "result")
            self.assertEqual(result["accountId"], account_id)
            self.assertEqual(result["accountName"], account_id)
            self.assertEqual(list((self.root / "local/WechatMentions/work").glob("read-*")), [])

    def selected_config(self):
        return {"root": str(self.root), "accountId": "synthetic_first", "version": worker_version(),
                "processes": [{"pid": 123, "dll": str(self.root / worker_version() / "Weixin.dll"), "Started": 100}]}

    def test_unknown_explicit_id_never_falls_back_to_last_login(self):
        config = self.selected_config()
        config["accountId"] = "synthetic_missing"
        recover = Mock(side_effect=AssertionError("unknown account must not probe"))
        code, output = self.run_main(config, recover=recover,
            current_username=Mock(side_effect=AssertionError("no last-login fallback")))
        self.assertEqual(code, 2)
        self.assertEqual(output, [{"type": "error", "code": "ACCOUNT_UNKNOWN"}])
        recover.assert_not_called()

    def test_pid_incarnation_mismatch_is_not_probed(self):
        recover = Mock(side_effect=AssertionError("reused PID must not probe"))
        code, output = self.run_main(self.selected_config(), recover=recover,
                                     process_start_ticks=Mock(return_value=101))
        self.assertEqual(code, 2)
        self.assertEqual(output, [{"type": "error", "code": "KEY_NOT_AVAILABLE"}])
        recover.assert_not_called()

    def test_failed_live_key_never_creates_plaintext(self):
        snapshot = Mock(side_effect=AssertionError("unauthenticated source must not decrypt"))
        code, output = self.run_main(self.selected_config(), recover=Mock(return_value=None),
            snapshot_database=snapshot, process_start_ticks=Mock(return_value=100))
        self.assertEqual(code, 2)
        self.assertEqual(output, [{"type": "error", "code": "KEY_NOT_AVAILABLE"}])
        snapshot.assert_not_called()

    def test_source_change_before_result_aborts_and_cleans_snapshot(self):
        def snapshot(source, key, destination, **kwargs):
            destination.write_bytes(b"synthetic snapshot")
            return {"source_epoch": hashlib.sha256(b"a" * 16).hexdigest()}
        def read(paths, selected, contacts, **kwargs):
            (self.first / "db_storage/message/message_0.db").write_bytes(b"c" * 16 + bytes(4080))
            return {"accountId": selected, "records": [], "failures": [], "complete": True}
        with patch("history_reader.read_history", side_effect=read):
            with self.assertRaises(worker.WorkerCancelled) as caught:
                self.run_main(self.selected_config(), recover=Mock(return_value=b"k" * 32),
                    snapshot_database=snapshot, process_start_ticks=Mock(return_value=100))
        self.assertEqual(caught.exception.code, "ACCOUNT_CHANGED")
        self.assertEqual(list((self.root / "local/WechatMentions/work").glob("read-*")), [])


    def test_supported_versions_whitelist_and_rejection(self):
        import media_adapter
        self.assertEqual(worker.VERIFIED_VERSIONS, media_adapter.VERIFIED_VERSIONS)
        self.assertEqual(worker.VERIFIED_VERSIONS, frozenset(("4.2.0.53", "4.2.1.56", "4.2.1.57")))
        for version in ("4.2.0.53", "4.2.1.56", "4.2.1.57", "4.2.2.99", "5.0.0.1"):
            with self.subTest(version=version):
                def snapshot(source, key, destination, **kwargs):
                    destination.write_bytes(b"synthetic snapshot")
                    return {"source_epoch": hashlib.sha256(b"a" * 16).hexdigest()}
                config = {"root": str(self.root), "accountId": "synthetic_first", "version": version,
                          "processes": [{"pid": 123, "dll": str(self.root / version / "Weixin.dll"), "Started": 100}]}
                with patch("history_reader.read_history", return_value={"accountId": "synthetic_first", "records": [], "failures": [], "complete": True}):
                    code, output = self.run_main(config, recover=Mock(return_value=b"k" * 32),
                        snapshot_database=snapshot, process_start_ticks=Mock(return_value=100))
                self.assertEqual(code, 0)
                result = next(event["data"] for event in output if event["type"] == "result")
                self.assertEqual(result["sourceVersion"], version)
        for bad_version in ("3.9.10.27", "0.0.0.0", "invalid", "../4.2.1.57", ""):
            with self.subTest(bad_version=bad_version):
                recover = Mock(side_effect=AssertionError("unsupported version must not probe"))
                config = self.selected_config()
                config["version"] = bad_version
                code, output = self.run_main(config, recover=recover)
                self.assertEqual((code, output), (2, [{"type": "error", "code": "UNSUPPORTED_VERSION"}]))
                recover.assert_not_called()
        mismatch = {"root": str(self.root), "accountId": "synthetic_first", "version": "4.2.1.57",
                    "processes": [{"pid": 123, "dll": str(self.root / "4.2.0.53" / "Weixin.dll"), "Started": 100}]}
        recover = Mock(side_effect=AssertionError("mismatched dll folder must not probe"))
        code, output = self.run_main(mismatch, recover=recover, process_start_ticks=Mock(return_value=100))
        self.assertEqual((code, output), (2, [{"type": "error", "code": "KEY_NOT_AVAILABLE"}]))
        recover.assert_not_called()
        non_version_folder = {"root": str(self.root), "accountId": "synthetic_first", "version": "4.2.2.99",
                              "processes": [{"pid": 123, "dll": str(self.root / "Weixin" / "Weixin.dll"), "Started": 100}]}
        def snapshot_ok(source, key, destination, **kwargs):
            destination.write_bytes(b"synthetic snapshot")
            return {"source_epoch": hashlib.sha256(b"a" * 16).hexdigest()}
        with patch("history_reader.read_history", return_value={"accountId": "synthetic_first", "records": [], "failures": [], "complete": True}):
            code, output = self.run_main(non_version_folder, recover=Mock(return_value=b"k" * 32),
                snapshot_database=snapshot_ok, process_start_ticks=Mock(return_value=100))
        self.assertEqual(code, 0)


def worker_version():
    return "4.2.1.57"


if __name__ == "__main__":
    unittest.main()
