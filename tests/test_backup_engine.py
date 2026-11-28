"""Fault-injected copies of synthetic bytes; never open or execute attachments."""
import errno
import hashlib
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from backup_store import BackupError, ManifestStore
from backup_engine import BackupEngine
from test_backup_store import fixture


class SimulatedPowerLoss(BaseException):
    pass


class EngineTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.source_root = self.directory / "source"
        self.source_root.mkdir()
        self.source = self.source_root / "synthetic.dat"
        self.source.write_bytes(b"synthetic complete bytes\n" * 100)
        self.store = ManifestStore(self.directory / "backup", "synthetic_a", "合成账号", (self.source_root,))
        self.addCleanup(self.store.close)
        self.engine = BackupEngine(self.store)

    def resource(self, **updates):
        result = dict(path=self.source, source_root=self.source_root, account_id="synthetic_a",
                      quality="original", association_verified=True, complete=True,
                      expected_size=self.source.stat().st_size, expected_md5=hashlib.md5(self.source.read_bytes()).hexdigest())
        result.update(updates)
        return result

    def test_stream_copy_and_idempotent_scan(self):
        row = self.engine.process(fixture(), self.resource())
        self.assertEqual(row["status"], "backed_up")
        target = self.store.folder / row["relative_path"]
        self.assertEqual(target.read_bytes(), self.source.read_bytes())
        self.assertEqual(row["sha256"], hashlib.sha256(target.read_bytes()).hexdigest())
        before = target.stat().st_mtime_ns
        self.engine.process(fixture(), self.resource())
        self.assertEqual(target.stat().st_mtime_ns, before)
        self.assertFalse(list(self.store.folder.rglob("*.partial")))

    def test_same_content_different_messages_keep_events_and_share_copy(self):
        first = self.engine.process(fixture(), self.resource())
        second = self.engine.process(fixture(message="forwarded"), self.resource())
        self.assertNotEqual(first["event_id"], second["event_id"])
        self.assertEqual(self.store.query()["total"], 2)
        self.assertEqual(first["relative_path"], second["relative_path"])
        one, two = self.store.folder / first["relative_path"], self.store.folder / second["relative_path"]
        self.assertEqual(one.stat().st_ino, two.stat().st_ino)

    def test_source_disappears_does_not_delete_completed_copy(self):
        row = self.engine.process(fixture(), self.resource())
        self.source.unlink()
        again = self.engine.process(fixture(), None)
        self.assertEqual(again["status"], "backed_up")
        self.assertTrue((self.store.folder / row["relative_path"]).exists())

    def test_complete_evidence_required_and_unknown_role(self):
        for resource, expected in ((self.resource(complete=False), "pending"),
                                   (self.resource(expected_size=None), "pending"),
                                   (self.resource(association_verified=False), "ambiguous"),
                                   (self.resource(quality="unknown"), "unsupported")):
            with self.subTest(expected=expected):
                self.assertEqual(self.engine.process(fixture(), resource)["status"], expected)
        self.assertFalse(list(self.store.folder.rglob("*.txt")))

    def test_cross_account_descriptor_rejected(self):
        with self.assertRaises(BackupError):
            self.engine.process(fixture(), self.resource(account_id="synthetic_b"))

    def test_source_outside_root_is_not_read(self):
        row = self.engine.process(fixture(), self.resource(source_root=self.source_root / "other"))
        self.assertEqual(row["error_code"], "SOURCE_OUTSIDE_ACCOUNT")

    def test_wrong_length_hash_and_source_length_never_success(self):
        for kwargs in ({"expected_size": 100}, {"expected_md5": "0" * 32}, {"expected_source_size": 1}):
            with self.subTest(kwargs=kwargs):
                row = self.engine.process(fixture(), self.resource(**kwargs))
                self.assertNotEqual(row["status"], "backed_up")
                self.assertFalse(list(self.store.folder.rglob("*.partial")))

    def test_preview_can_upgrade_to_complete_without_duplicate_event(self):
        preview = self.engine.process(fixture(kind="photo"), self.resource(quality="preview", extension=".jpg"))
        self.assertEqual(preview["status"], "preview_only")
        self.assertEqual(preview["relative_path"], "")
        self.assertTrue(preview["preview_path"])
        complete = self.engine.process(fixture(kind="photo"), self.resource(quality="complete-compressed", extension=".jpg"))
        self.assertEqual(complete["status"], "backed_up")
        self.assertEqual(complete["quality"], "complete-compressed")
        self.assertTrue(complete["preview_path"])
        self.assertEqual(self.store.query()["total"], 1)

    def test_decoder_output_and_validator(self):
        def decoder(source, target, cancel):
            target.write(source.read()[::-1])
        expected = self.source.read_bytes()[::-1]
        resource = self.resource(decoder=decoder, expected_md5=hashlib.md5(expected).hexdigest(),
                                 validator=lambda path: path.read_bytes() == expected)
        row = self.engine.process(fixture(), resource)
        self.assertEqual(row["status"], "backed_up")
        self.assertEqual((self.store.folder / row["relative_path"]).read_bytes(), expected)

    def test_invalid_decoded_output_stays_failed(self):
        row = self.engine.process(fixture(), self.resource(validator=lambda path: False))
        self.assertEqual(row["error_code"], "OUTPUT_INVALID")
        self.assertFalse(list(self.store.folder.rglob("*.partial")))

    def test_unknown_wxgf_is_unsupported_and_never_published(self):
        for code in ("WXGF_MULTIFRAME_UNSUPPORTED", "WXGF_SIZE_UNSUPPORTED", "IMAGE_DIMENSIONS_UNSUPPORTED"):
            with self.subTest(code=code):
                def decode(source, target, cancel):
                    target.write(b"partial image output")
                    raise BackupError(code)
                row = self.engine.process(fixture(kind="photo"), self.resource(decoder=decode))
                self.assertEqual(row["status"], "unsupported")
                self.assertEqual(row["error_code"], code)
                self.assertFalse(row["relative_path"])
                self.assertFalse(list(self.store.folder.rglob("*.partial")))

    def test_source_mutation_during_copy_is_pending(self):
        def decoder(source, target, cancel):
            target.write(source.read())
            with self.source.open("ab") as stream:
                stream.write(b"new bytes")
        row = self.engine.process(fixture(), self.resource(decoder=decoder))
        self.assertEqual(row["status"], "pending")
        self.assertEqual(row["error_code"], "SOURCE_CHANGED")

    def test_cancel_cleans_only_own_partial(self):
        calls = 0
        def cancelled():
            nonlocal calls
            calls += 1
            return calls > 4
        self.source.write_bytes(b"x" * (3 * 1024 * 1024))
        engine = BackupEngine(self.store, cancel=cancelled)
        with self.assertRaises(BackupError) as caught:
            engine.process(fixture(), self.resource())
        self.assertEqual(caught.exception.code, "CANCELLED")
        self.assertFalse(list(self.store.folder.rglob("*.partial")))
        self.assertEqual(self.store.query()["records"][0]["status"], "cancelled")

    def test_space_and_permission_errors_are_reported(self):
        with patch("backup_engine.shutil.disk_usage") as usage:
            usage.return_value.free = 0
            row = self.engine.process(fixture(), self.resource())
        self.assertEqual(row["error_code"], "DISK_FULL")
        with patch("backup_engine.os.rename", side_effect=PermissionError("synthetic")):
            row = self.engine.process(fixture(), self.resource())
        self.assertEqual(row["error_code"], "ACCESS_DENIED")
        self.assertFalse(list(self.store.folder.rglob("*.partial")))

    def test_late_target_conflict_never_overwritten(self):
        def hook(stage):
            if stage == "journaled":
                row = self.store.connection.execute("SELECT target FROM copies").fetchone()
                (self.store.folder / row[0]).write_bytes(b"user file")
        row = BackupEngine(self.store, fault=hook).process(fixture(), self.resource())
        path = self.store.connection.execute("SELECT target FROM copies").fetchone()[0]
        self.assertEqual((self.store.folder / path).read_bytes(), b"user file")
        self.engine.recover()
        self.assertEqual(self.store.get(row["event_id"])["status"], "target_modified")

    def test_crash_windows_recover_without_duplicate_or_half_success(self):
        for stage in ("registered", "copied", "journaled", "published", "committed"):
            with self.subTest(stage=stage):
                # Keep this suite on the new-file publication path. Reuse has
                # separate interruption tests in test_backup_dedup.py.
                self.source.write_bytes(("synthetic " + stage).encode() * 100)
                item = fixture(message=stage)
                def crash(point):
                    if point == stage:
                        raise SimulatedPowerLoss()
                with self.assertRaises(SimulatedPowerLoss):
                    BackupEngine(self.store, fault=crash).process(item, self.resource())
                self.engine.recover()
                row = self.engine.process(item, self.resource())
                self.assertEqual(row["status"], "backed_up")
                self.assertEqual((self.store.folder / row["relative_path"]).read_bytes(), self.source.read_bytes())
        self.assertEqual(self.store.query()["total"], 5)
        self.assertFalse(list(self.store.folder.rglob("*.partial")))

    def test_recovery_does_not_clean_unrelated_partial(self):
        unrelated = self.store.folder / "user.partial"
        unrelated.write_bytes(b"keep")
        self.engine.recover()
        self.assertEqual(unrelated.read_bytes(), b"keep")

    def test_verify_deleted_and_edited_files_preserves_provenance(self):
        first = self.engine.process(fixture(), self.resource())
        self.source.write_bytes(b"different synthetic content for edited copy")
        second = self.engine.process(fixture(message="other"), self.resource())
        (self.store.folder / first["relative_path"]).unlink()
        edited = self.store.folder / second["relative_path"]
        edited.write_bytes(b"user changes")
        summary = self.engine.verify()
        self.assertEqual(summary, dict(checked=2, available=0, missing=1, modified=1))
        self.assertEqual(self.store.get(first["event_id"])["backup_time"], first["backup_time"])
        self.engine.process(fixture(message="other"), self.resource())
        self.assertEqual(edited.read_bytes(), b"user changes")
        retry = self.engine.process(fixture(message="other"), self.resource(), retry=True)
        self.assertEqual(retry["status"], "backed_up")
        self.assertNotEqual(retry["relative_path"], second["relative_path"])
        self.assertEqual(edited.read_bytes(), b"user changes")

    def test_removed_copy_can_be_restored(self):
        row = self.engine.process(fixture(), self.resource())
        (self.store.folder / row["relative_path"]).unlink()
        self.engine.verify()
        result = self.engine.process(fixture(), self.resource())
        self.assertEqual(result["status"], "backed_up")
        self.assertEqual(result["relative_path"], row["relative_path"])

    def test_large_copy_remains_streamed(self):
        with self.source.open("wb") as stream:
            for _ in range(20):
                stream.write(b"z" * 1024 * 1024)
        row = self.engine.process(fixture(), self.resource())
        self.assertEqual(row["size"], 20 * 1024 * 1024)
        self.assertEqual(row["status"], "backed_up")

    def test_disk_fills_after_partial_write(self):
        def decoder(source, target, cancel):
            target.write(source.read(128))
            raise OSError(errno.ENOSPC, "synthetic full disk")
        row = self.engine.process(fixture(), self.resource(decoder=decoder))
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["error_code"], "DISK_FULL")
        self.assertFalse(list(self.store.folder.rglob("*.partial")))
        row = self.engine.process(fixture(), self.resource())
        self.assertEqual(row["status"], "backed_up")

    @unittest.skipUnless(os.name == "nt", "Windows junction contract")
    def test_source_junction_escape_rejected(self):
        import _winapi
        outside = self.directory / "outside"
        outside.mkdir()
        (outside / "unrelated.dat").write_bytes(b"unrelated")
        junction = self.source_root / "redirect"
        _winapi.CreateJunction(str(outside), str(junction))
        try:
            row = self.engine.process(fixture(), self.resource(path=junction / "unrelated.dat"))
            self.assertEqual(row["error_code"], "UNSAFE_LINK")
        finally:
            os.rmdir(junction)

    def test_persisted_retry_creates_new_copy_and_clears_request(self):
        row = self.engine.process(fixture(), self.resource())
        original = self.store.folder / row["relative_path"]
        original.write_bytes(b"user modification")
        self.engine.verify({"event_id": row["event_id"]})
        self.store.request_retry(row["event_id"])
        result = self.engine.process(fixture(), self.resource())
        self.assertEqual(result["status"], "backed_up")
        self.assertFalse(result["retry_requested"])
        self.assertNotEqual(result["relative_path"], row["relative_path"])
        self.assertEqual(original.read_bytes(), b"user modification")

    def test_verify_can_cancel_and_filter_one_event(self):
        one = self.engine.process(fixture(), self.resource())
        two = self.engine.process(fixture(message="other"), self.resource())
        summary = self.engine.verify({"event_id": one["event_id"]})
        self.assertEqual(summary["checked"], 1)
        with self.assertRaises(BackupError) as caught:
            BackupEngine(self.store, cancel=lambda: True).verify()
        self.assertEqual(caught.exception.code, "CANCELLED")
        self.assertEqual(self.store.get(two["event_id"])["status"], "backed_up")

    def test_preview_verify_never_promotes_to_full_backup(self):
        row = self.engine.process(fixture(kind="photo"), self.resource(quality="preview", extension=".jpg"))
        self.engine.verify()
        self.assertEqual(self.store.get(row["event_id"])["status"], "preview_only")
        (self.store.folder / row["preview_path"]).unlink()
        self.engine.verify()
        self.assertEqual(self.store.get(row["event_id"])["status"], "target_missing")

    def test_bad_timestamp_uses_normalized_unknown_folder(self):
        row = self.engine.process(fixture(timestamp="not a time"), self.resource())
        self.assertEqual(row["status"], "backed_up")
        self.assertTrue(row["relative_path"].startswith("时间未知/"))


if __name__ == "__main__":
    unittest.main()
