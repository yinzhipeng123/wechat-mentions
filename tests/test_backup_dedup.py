"""Content reuse, legacy compatibility, and recovery using synthetic files only."""
import csv
import hashlib
import io
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from backup_engine import BackupEngine
from backup_store import BackupError, ManifestStore, export_backups, query_backups
from test_backup_store import fixture


class SimulatedPowerLoss(BaseException):
    pass


class ContentDedupTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.root = self.directory / "backup"
        self.source_root = self.directory / "source"
        self.source_root.mkdir()
        self.source = self.source_root / "synthetic.bin"
        self.payload = b"synthetic complete content\n" * 40
        self.source.write_bytes(self.payload)
        self.store = ManifestStore(self.root, "synthetic_a", "合成账号", (self.source_root,))
        self.addCleanup(self.store.close)
        self.engine = BackupEngine(self.store)

    def resource(self, **updates):
        resource = dict(path=self.source, source_root=self.source_root,
                        account_id="synthetic_a", quality="original", complete=True,
                        association_verified=True, expected_size=self.source.stat().st_size,
                        expected_md5=hashlib.md5(self.source.read_bytes()).hexdigest())
        resource.update(updates)
        return resource

    def saved_files(self):
        return sorted(path for path in self.store.folder.rglob("*")
                      if path.is_file() and not path.name.startswith("manifest.sqlite3")
                      and not path.name.endswith(".partial"))

    def assert_no_partials(self):
        self.assertFalse(list(self.store.folder.rglob(".wm-*.partial")))

    def pair(self, **event_updates):
        first = self.engine.process(fixture(), self.resource())
        second = self.engine.process(fixture(message="second", **event_updates), self.resource())
        self.assertEqual(first["relative_path"], second["relative_path"])
        return first, second

    def seed_legacy(self, event, data=None, quality="original"):
        """Publish the schema-1 representation used before content reuse existed."""
        data = self.payload if data is None else data
        identity = self.store.upsert_event(event)
        relative = self.store.target_name(self.store.get(identity), identity, quality)
        target = self.store.folder / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        sha = hashlib.sha256(data).hexdigest()
        with self.store.connection:
            self.store.connection.execute(
                "INSERT INTO copies(event_id,quality,status,target,size,sha256,backup_time) "
                "VALUES(?,?,'complete',?,?,?,?)",
                (identity, quality, relative, len(data), sha, 1795737601))
            self.store.connection.execute(
                "UPDATE events SET status='backed_up',quality=?,relative_path=?,size=?,"
                "sha256=?,backup_time=? WHERE event_id=?",
                (quality, relative, len(data), sha, 1795737601, identity))
        return self.store.get(identity)

    def test_ten_messages_keep_sources_and_names_but_only_one_file(self):
        rows = []
        for number in range(10):
            item = fixture(message="message_%d" % number,
                           conversation_id="private_%d" % number,
                           conversation_name="合成会话%d" % number,
                           conversation_type="private", recipient_type="person",
                           sender_id="sender_%d" % number, sender_name="发件人%d" % number,
                           recipient_id="receiver_%d" % number, recipient_name="收件人%d" % number,
                           direction="sent" if number % 2 else "received",
                           original_name="改名%d.txt" % number, timestamp=1795737600 + number)
            rows.append(self.engine.process(item, self.resource()))
        self.assertTrue(all(row["status"] == "backed_up" for row in rows))
        self.assertEqual(len({row["event_id"] for row in rows}), 10)
        self.assertEqual(len({row["relative_path"] for row in rows}), 1)
        self.assertEqual(len(self.saved_files()), 1)
        self.assertEqual(self.store.query()["total"], 10)
        for number, row in enumerate(rows):
            self.assertEqual(row["sender_name"], "发件人%d" % number)
            self.assertEqual(row["recipient_name"], "收件人%d" % number)
            self.assertEqual(row["original_name"], "改名%d.txt" % number)
            self.assertEqual(row["timestamp"], 1795737600 + number)
        page = query_backups(self.root, "synthetic_a", page=2, page_size=3)
        self.assertEqual(page["total"], 10)
        self.assertEqual(len(page["records"]), 3)
        filtered = query_backups(self.root, "synthetic_a", filters={"conversation_id": "private_4"})
        self.assertEqual(filtered["total"], 1)
        self.assertEqual(filtered["records"][0]["event_id"], rows[4]["event_id"])
        target = self.directory / "sources.csv"
        self.assertEqual(export_backups(self.root, target, "synthetic_a"), 10)
        exported = list(csv.DictReader(io.StringIO(target.read_text(encoding="utf-8-sig"))))
        self.assertEqual(len(exported), 10)
        self.assertEqual(len({row["相对保存路径"] for row in exported}), 1)
        self.assertEqual(len({row["原始名称"] for row in exported}), 10)
        self.assert_no_partials()

    def test_same_name_and_size_with_different_bytes_is_not_merged(self):
        first = self.engine.process(fixture(), self.resource())
        self.source.write_bytes(b"z" * len(self.payload))
        second = self.engine.process(fixture(message="different"), self.resource())
        self.assertEqual(first["size"], second["size"])
        self.assertNotEqual(first["sha256"], second["sha256"])
        self.assertNotEqual(first["relative_path"], second["relative_path"])
        self.assertEqual(len(self.saved_files()), 2)
        self.assertEqual((self.store.folder / first["relative_path"]).read_bytes(), self.payload)

    def test_equal_content_in_two_accounts_stays_independent(self):
        first = self.engine.process(fixture(), self.resource())
        with ManifestStore(self.root, "synthetic_b", "合成账号B", (self.source_root,)) as other:
            second = BackupEngine(other).process(fixture(account="synthetic_b"),
                                                  self.resource(account_id="synthetic_b"))
            one = self.store.folder / first["relative_path"]
            two = other.folder / second["relative_path"]
            self.assertNotEqual(one, two)
            self.assertNotEqual(one.stat().st_ino, two.stat().st_ino)
            self.assertEqual(one.read_bytes(), two.read_bytes())
        self.assertEqual(query_backups(self.root, "synthetic_a")["total"], 1)
        self.assertEqual(query_backups(self.root, "synthetic_b")["total"], 1)

    def test_reopen_keeps_shared_files_without_source_or_recopied_target(self):
        first, second = self.pair()
        target = self.store.folder / first["relative_path"]
        before = (target.stat().st_ino, target.stat().st_mtime_ns)
        self.source.unlink()
        self.store.close()
        with ManifestStore(self.root, "synthetic_a") as reopened:
            engine = BackupEngine(reopened)
            for item in (fixture(), fixture(message="second")):
                result = engine.process(item, None)
                self.assertEqual(result["status"], "backed_up")
                self.assertEqual(result["relative_path"], first["relative_path"])
            self.assertEqual(engine.verify()["available"], 2)
            self.assertEqual(reopened.get(second["event_id"])["status"], "backed_up")
        self.assertEqual((target.stat().st_ino, target.stat().st_mtime_ns), before)
        self.assertEqual(target.read_bytes(), self.payload)

    def test_original_names_with_different_extensions_remain_distinct_metadata(self):
        first = self.engine.process(fixture(original_name="report.txt"), self.resource())
        second = self.engine.process(fixture(message="renamed", original_name="renamed.data"), self.resource())
        self.assertEqual(first["relative_path"], second["relative_path"])
        self.assertEqual(first["original_name"], "report.txt")
        self.assertEqual(second["original_name"], "renamed.data")
        self.assertEqual(len(self.saved_files()), 1)

    def test_decoded_final_bytes_are_the_deduplication_key(self):
        first = self.engine.process(fixture(kind="photo"), self.resource(extension=".png"))
        self.source.write_bytes(b"encoded synthetic container")
        calls = []
        def decode(source, writer, cancel):
            calls.append(source.read())
            writer.write(self.payload)
        second = self.engine.process(fixture(message="decoded", kind="photo"), self.resource(
            extension=".png", decoder=decode, expected_size=len(self.payload),
            expected_md5=hashlib.md5(self.payload).hexdigest(),
            validator=lambda path: path.read_bytes() == self.payload))
        self.assertEqual(calls, [b"encoded synthetic container"])
        self.assertEqual(second["status"], "backed_up")
        self.assertEqual(first["relative_path"], second["relative_path"])
        self.assertEqual(len(self.saved_files()), 1)

    def test_matching_digest_does_not_bypass_new_source_validation(self):
        first = self.engine.process(fixture(), self.resource())
        cases = (
            {"association_verified": False}, {"complete": False},
            {"expected_md5": "0" * 32}, {"expected_size": len(self.payload) + 1},
            {"validator": lambda path: False},
        )
        for number, changes in enumerate(cases):
            with self.subTest(number=number):
                row = self.engine.process(fixture(message="invalid_%d" % number), self.resource(**changes))
                self.assertNotEqual(row["status"], "backed_up")
                self.assertFalse(row["relative_path"])
        self.assertEqual((self.store.folder / first["relative_path"]).read_bytes(), self.payload)
        self.assertEqual(len(self.saved_files()), 1)
        self.assert_no_partials()

    def test_preview_and_full_copies_do_not_substitute_for_each_other(self):
        full = self.engine.process(fixture(kind="photo"), self.resource(extension=".jpg"))
        preview = self.engine.process(fixture(message="preview", kind="photo"),
                                      self.resource(quality="preview", extension=".jpg"))
        other = self.engine.process(fixture(message="second_preview", kind="photo"),
                                    self.resource(quality="preview", extension=".jpg"))
        self.assertEqual(preview["status"], "preview_only")
        self.assertFalse(preview["relative_path"])
        self.assertNotEqual(preview["preview_path"], full["relative_path"])
        self.assertEqual(preview["preview_path"], other["preview_path"])
        upgraded = self.engine.process(fixture(message="preview", kind="photo"),
                                       self.resource(quality="complete-compressed", extension=".jpg"))
        self.assertEqual(upgraded["status"], "backed_up")
        self.assertEqual(upgraded["quality"], "complete-compressed")
        self.assertEqual(upgraded["relative_path"], full["relative_path"])
        self.assertEqual(upgraded["preview_path"], preview["preview_path"])
        self.assertEqual(self.store.get(other["event_id"])["status"], "preview_only")
        self.assertEqual(self.store.get(full["event_id"])["quality"], "original")
        self.assertEqual(len(self.saved_files()), 2)

    def test_missing_candidate_is_not_reported_as_successful_reuse(self):
        first = self.engine.process(fixture(), self.resource())
        target = self.store.folder / first["relative_path"]
        target.unlink()
        second = self.engine.process(fixture(message="after_delete"), self.resource())
        self.assertEqual(second["status"], "backed_up")
        self.assertEqual((self.store.folder / second["relative_path"]).read_bytes(), self.payload)
        # Whether recovery reuses the old name or a new name, the original
        # event must accurately reflect availability rather than stale success.
        original = self.store.get(first["event_id"])
        if target.exists():
            self.assertEqual(original["status"], "backed_up")
        else:
            self.assertEqual(original["status"], "target_missing")

    def test_modified_candidate_is_preserved_and_not_reused(self):
        first, second = self.pair()
        target = self.store.folder / first["relative_path"]
        target.write_bytes(b"user edits" * 10)
        new = self.engine.process(fixture(message="new_after_edit"), self.resource())
        self.assertEqual(new["status"], "backed_up")
        self.assertNotEqual(new["relative_path"], first["relative_path"])
        self.assertEqual(target.read_bytes(), b"user edits" * 10)
        self.assertEqual(self.store.get(first["event_id"])["status"], "target_modified")
        self.assertEqual(self.store.get(second["event_id"])["status"], "target_modified")

    def test_single_event_verify_marks_all_missing_refs_and_restore_repairs_them(self):
        first, second = self.pair()
        target = self.store.folder / first["relative_path"]
        target.unlink()
        summary = self.engine.verify({"event_id": first["event_id"]})
        self.assertEqual(summary["checked"], 1)
        for row in (first, second):
            updated = self.store.get(row["event_id"])
            self.assertEqual(updated["status"], "target_missing")
            self.assertEqual(updated["backup_time"], row["backup_time"])
        restored = self.engine.process(fixture(), self.resource())
        self.assertEqual(restored["relative_path"], first["relative_path"])
        self.assertEqual(target.read_bytes(), self.payload)
        self.assertEqual(self.store.get(first["event_id"])["status"], "backed_up")
        self.assertEqual(self.store.get(second["event_id"])["status"], "backed_up")
        self.assertEqual(len(self.saved_files()), 1)

    def test_shared_modification_requires_individual_explicit_retry(self):
        first, second = self.pair()
        target = self.store.folder / first["relative_path"]
        target.write_bytes(b"preserve user modification")
        self.engine.verify({"event_id": first["event_id"]})
        self.engine.process(fixture(), self.resource())
        self.engine.process(fixture(message="second"), self.resource())
        self.assertEqual(target.read_bytes(), b"preserve user modification")
        self.assertEqual(self.store.get(first["event_id"])["status"], "target_modified")
        self.assertEqual(self.store.get(second["event_id"])["status"], "target_modified")
        self.store.request_retry(first["event_id"])
        retried = self.engine.process(fixture(), self.resource())
        self.assertEqual(retried["status"], "backed_up")
        self.assertFalse(retried["retry_requested"])
        self.assertNotEqual(retried["relative_path"], first["relative_path"])
        self.assertEqual(self.store.get(second["event_id"])["status"], "target_modified")
        second_retry = self.engine.process(fixture(message="second"), self.resource(), retry=True)
        self.assertEqual(second_retry["relative_path"], retried["relative_path"])
        self.assertEqual(target.read_bytes(), b"preserve user modification")
        self.assertEqual(len(self.saved_files()), 2)

    def test_shared_preview_loss_does_not_invalidate_already_available_full_photo(self):
        first = self.engine.process(fixture(kind="photo"), self.resource(quality="preview", extension=".jpg"))
        other = self.engine.process(fixture(message="other", kind="photo"), self.resource(quality="preview", extension=".jpg"))
        upgraded = self.engine.process(fixture(kind="photo"), self.resource(extension=".jpg"))
        (self.store.folder / first["preview_path"]).unlink()
        self.engine.verify({"event_id": other["event_id"]})
        self.assertEqual(self.store.get(other["event_id"])["status"], "target_missing")
        self.assertEqual(self.store.get(first["event_id"])["status"], "backed_up")
        self.assertTrue((self.store.folder / upgraded["relative_path"]).is_file())
        self.engine.process(fixture(message="other", kind="photo"), self.resource(quality="preview", extension=".jpg"))
        self.assertEqual(self.store.get(other["event_id"])["status"], "preview_only")
        self.assertEqual(self.store.get(first["event_id"])["status"], "backed_up")

    def test_recovering_old_preview_does_not_hide_full_copy_damage(self):
        for damaged in ("modified", "missing"):
            with self.subTest(damaged=damaged):
                item = fixture(message=damaged, kind="photo")
                preview = self.engine.process(item, self.resource(quality="preview", extension=".jpg"))
                full = self.engine.process(item, self.resource(extension=".jpg"))
                target = self.store.folder / full["relative_path"]
                if damaged == "modified":
                    target.write_bytes(b"edited full photo")
                else:
                    target.unlink()
                self.engine.verify({"event_id": full["event_id"]})
                before = self.store.get(full["event_id"])
                with self.store.connection:
                    self.store.connection.execute("UPDATE copies SET status='ready' WHERE event_id=? AND quality='preview'",
                                                  (preview["event_id"],))
                self.engine.recover()
                after = self.store.get(full["event_id"])
                for key in ("status", "quality", "relative_path", "error_code"):
                    self.assertEqual(after[key], before[key])
                self.assertEqual(after["status"], "target_" + damaged)
                self.assertEqual(after["quality"], "original")
                self.assertEqual(after["preview_path"], preview["preview_path"])

    def test_recovering_superseded_full_quality_keeps_current_damaged_reference(self):
        item = fixture(kind="photo")
        old = self.engine.process(item, self.resource(extension=".jpg"))
        self.source.write_bytes(b"different compressed image bytes")
        self.store.mark_status(old["event_id"], "target_modified")
        current = self.engine.process(item, self.resource(quality="complete-compressed", extension=".jpg"), retry=True)
        self.assertNotEqual(current["relative_path"], old["relative_path"])
        (self.store.folder / current["relative_path"]).unlink()
        self.engine.verify({"event_id": current["event_id"]})
        with self.store.connection:
            self.store.connection.execute("UPDATE copies SET status='ready' WHERE event_id=? AND quality='original'",
                                          (old["event_id"],))
        self.engine.recover()
        after = self.store.get(current["event_id"])
        self.assertEqual(after["status"], "target_missing")
        self.assertEqual(after["quality"], "complete-compressed")
        self.assertEqual(after["relative_path"], current["relative_path"])

    def test_preview_rebuild_success_or_failure_preserves_damaged_full_status(self):
        for damaged in ("missing", "modified"):
            for valid_preview in (True, False):
                with self.subTest(damaged=damaged, valid_preview=valid_preview):
                    name = damaged + str(valid_preview)
                    self.source.write_bytes(self.payload + name.encode())
                    item = fixture(message=name, kind="photo")
                    preview = self.engine.process(item, self.resource(quality="preview", extension=".jpg"))
                    full = self.engine.process(item, self.resource(extension=".jpg"))
                    preview_target = self.store.folder / preview["preview_path"]
                    full_target = self.store.folder / full["relative_path"]
                    preview_target.unlink()
                    if damaged == "missing":
                        full_target.unlink()
                    else:
                        full_target.write_bytes(b"user-edited full photo")
                    self.engine.verify({"event_id": full["event_id"]})
                    before = self.store.get(full["event_id"])
                    result = self.engine.process(item, self.resource(
                        quality="preview", extension=".jpg", validator=lambda path: valid_preview),
                        retry=(damaged == "modified"))
                    self.assertEqual(result["status"], "target_" + damaged)
                    self.assertEqual(result["quality"], "original")
                    self.assertEqual(result["relative_path"], full["relative_path"])
                    self.assertEqual(result["error_code"], before["error_code"])
                    self.assertEqual((self.store.folder / result["preview_path"]).exists(), valid_preview)
                    if damaged == "modified":
                        self.assertEqual(full_target.read_bytes(), b"user-edited full photo")
                    else:
                        self.assertFalse(full_target.exists())
                    self.assert_no_partials()

    def test_existing_separate_copies_remain_and_new_messages_reuse_one(self):
        first = self.seed_legacy(fixture())
        second = self.seed_legacy(fixture(message="legacy_second", conversation_id="legacy_other"))
        paths = [self.store.folder / row["relative_path"] for row in (first, second)]
        self.assertNotEqual(paths[0], paths[1])
        before = [(path.read_bytes(), path.stat().st_mtime_ns, path.stat().st_ino) for path in paths]
        self.store.close()
        with ManifestStore(self.root, "synthetic_a") as reopened:
            engine = BackupEngine(reopened)
            engine.process(fixture(), self.resource())
            engine.process(fixture(message="legacy_second", conversation_id="legacy_other"), self.resource())
            new = engine.process(fixture(message="new"), self.resource())
            self.assertIn(new["relative_path"], (first["relative_path"], second["relative_path"]))
            self.assertEqual(reopened.get(first["event_id"])["relative_path"], first["relative_path"])
            self.assertEqual(reopened.get(second["event_id"])["relative_path"], second["relative_path"])
            self.assertEqual(reopened.connection.execute("PRAGMA user_version").fetchone()[0], 1)
            self.assertEqual(reopened.query()["total"], 3)
        self.assertEqual(before, [(path.read_bytes(), path.stat().st_mtime_ns, path.stat().st_ino) for path in paths])
        self.assertEqual(len(self.saved_files()), 2)

    def test_legacy_schema_without_new_indexes_is_readable_and_reusable(self):
        first = self.seed_legacy(fixture())
        # The earlier schema only had these explicitly named indexes.
        with self.store.connection:
            indexes = list(self.store.connection.execute("SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL"))
            for index in indexes:
                if index[0] not in ("events_time", "events_filter"):
                    self.store.connection.execute('DROP INDEX "' + index[0].replace('"', '""') + '"')
        manifest = self.store.path
        self.store.close()
        before = manifest.read_bytes()
        self.assertEqual(query_backups(self.root, "synthetic_a")["total"], 1)
        self.assertEqual(manifest.read_bytes(), before)
        with ManifestStore(self.root, "synthetic_a") as reopened:
            result = BackupEngine(reopened).process(fixture(message="after_upgrade"), self.resource())
            self.assertEqual(result["relative_path"], first["relative_path"])
        self.assertEqual(len(self.saved_files()), 1)

    def test_bad_candidate_does_not_prevent_reuse_of_other_good_legacy_copy(self):
        first = self.seed_legacy(fixture())
        second = self.seed_legacy(fixture(message="legacy_second"))
        changed = self.store.folder / first["relative_path"]
        changed.write_bytes(b"user edits")
        new = self.engine.process(fixture(message="new"), self.resource())
        self.assertEqual(new["status"], "backed_up")
        self.assertEqual(new["relative_path"], second["relative_path"])
        self.assertEqual(changed.read_bytes(), b"user edits")
        self.assertEqual(len(self.saved_files()), 2)

    def test_tampered_candidate_path_does_not_escape_account(self):
        original = self.seed_legacy(fixture())
        outside = self.store.folder.parent / "outside.bin"
        outside.write_bytes(self.payload)
        with self.store.connection:
            self.store.connection.execute("UPDATE copies SET target='../outside.bin' WHERE event_id=?", (original["event_id"],))
            self.store.connection.execute("UPDATE events SET relative_path='../outside.bin' WHERE event_id=?", (original["event_id"],))
        result = self.engine.process(fixture(message="safe_new"), self.resource())
        self.assertEqual(result["status"], "backed_up")
        self.assertNotEqual(result["relative_path"], "../outside.bin")
        self.assertEqual((self.store.folder / result["relative_path"]).read_bytes(), self.payload)
        self.assertEqual(outside.read_bytes(), self.payload)
        self.assertNotEqual(self.store.get(original["event_id"])["status"], "backed_up")

    @unittest.skipUnless(os.name == "nt", "Windows junction contract")
    def test_candidate_junction_is_not_followed(self):
        import _winapi
        original = self.seed_legacy(fixture())
        outside = self.directory / "outside"
        outside.mkdir()
        (outside / "file.bin").write_bytes(self.payload)
        junction = self.store.folder / "redirect"
        _winapi.CreateJunction(str(outside), str(junction))
        try:
            with self.store.connection:
                self.store.connection.execute("UPDATE copies SET target='redirect/file.bin' WHERE event_id=?", (original["event_id"],))
                self.store.connection.execute("UPDATE events SET relative_path='redirect/file.bin' WHERE event_id=?", (original["event_id"],))
            result = self.engine.process(fixture(message="safe_new"), self.resource())
            self.assertEqual(result["status"], "backed_up")
            self.assertNotEqual(result["relative_path"], "redirect/file.bin")
            self.assertEqual(self.store.get(original["event_id"])["status"], "target_modified")
            self.assertEqual((outside / "file.bin").read_bytes(), self.payload)
        finally:
            os.rmdir(junction)

    def test_reuse_crashes_recover_without_extra_file_or_partial(self):
        original = self.engine.process(fixture(), self.resource())
        target = self.store.folder / original["relative_path"]
        unrelated = self.store.folder / "user.partial"
        unrelated.write_bytes(b"unrelated keep")
        for stage in ("dedup_candidate", "dedup_partial_removed", "dedup_journaled", "dedup_committed"):
            with self.subTest(stage=stage):
                item = fixture(message=stage, conversation_id="conversation_" + stage)
                def crash(point):
                    if point == stage:
                        raise SimulatedPowerLoss()
                with self.assertRaises(SimulatedPowerLoss):
                    BackupEngine(self.store, fault=crash).process(item, self.resource())
                self.engine.recover()
                result = self.engine.process(item, self.resource())
                self.assertEqual(result["status"], "backed_up")
                self.assertEqual(result["relative_path"], original["relative_path"])
                self.assertEqual(target.read_bytes(), self.payload)
                self.assertEqual(len(self.saved_files()), 1)
                self.assert_no_partials()
                self.assertEqual(unrelated.read_bytes(), b"unrelated keep")
        self.assertEqual(self.store.query()["total"], 5)

    def test_cancel_reuse_preserves_original_and_can_resume(self):
        original = self.engine.process(fixture(), self.resource())
        for stage in ("dedup_candidate", "dedup_partial_removed", "dedup_journaled"):
            with self.subTest(stage=stage):
                def cancel(point):
                    if point == stage:
                        raise BackupError("CANCELLED")
                item = fixture(message=stage, conversation_id="cancel_" + stage)
                with self.assertRaises(BackupError) as caught:
                    BackupEngine(self.store, fault=cancel).process(item, self.resource())
                self.assertEqual(caught.exception.code, "CANCELLED")
                self.engine.recover()
                result = self.engine.process(item, self.resource())
                self.assertEqual(result["status"], "backed_up")
                self.assertEqual(result["relative_path"], original["relative_path"])
                self.assertEqual(len(self.saved_files()), 1)
                self.assert_no_partials()

    def test_failed_partial_cleanup_keeps_recovery_ownership(self):
        original = self.engine.process(fixture(), self.resource())
        item = fixture(message="cleanup_retry", conversation_id="another")
        with patch.object(self.engine, "_remove_partial", side_effect=PermissionError("synthetic locked temporary file")):
            result = self.engine.process(item, self.resource())
        self.assertNotEqual(result["status"], "backed_up")
        journal = self.store.connection.execute("SELECT partial FROM copies WHERE event_id=? AND quality='original'",
                                               (result["event_id"],)).fetchone()
        self.assertTrue(journal["partial"])
        self.assertTrue((self.store.folder / journal["partial"]).is_file())
        self.engine.recover()
        result = self.engine.process(item, self.resource())
        self.assertEqual(result["status"], "backed_up")
        self.assertEqual(result["relative_path"], original["relative_path"])
        self.assertEqual(len(self.saved_files()), 1)
        self.assert_no_partials()

    def test_candidate_mutation_after_validation_never_reuses_wrong_bytes(self):
        original = self.engine.process(fixture(), self.resource())
        target = self.store.folder / original["relative_path"]
        def mutate(stage):
            if stage == "dedup_candidate":
                target.write_bytes(b"user changes after validation")
        result = BackupEngine(self.store, fault=mutate).process(fixture(message="raced"), self.resource())
        self.assertEqual(target.read_bytes(), b"user changes after validation")
        self.assertEqual(result["status"], "backed_up")
        self.assertNotEqual(result["relative_path"], original["relative_path"])
        self.assertEqual((self.store.folder / result["relative_path"]).read_bytes(), self.payload)
        self.assertEqual(self.store.get(original["event_id"])["status"], "target_modified")
        self.assert_no_partials()

    def test_candidate_deletion_after_partial_cleanup_is_not_false_success(self):
        original = self.engine.process(fixture(), self.resource())
        target = self.store.folder / original["relative_path"]
        def remove(stage):
            if stage == "dedup_partial_removed":
                target.unlink()
        item = fixture(message="raced_after_cleanup", conversation_id="another")
        result = BackupEngine(self.store, fault=remove).process(item, self.resource())
        self.assertNotEqual(result["status"], "backed_up")
        self.engine.recover()
        result = self.engine.process(item, self.resource())
        self.assertEqual(result["status"], "backed_up")
        self.assertEqual((self.store.folder / result["relative_path"]).read_bytes(), self.payload)
        self.assert_no_partials()

    def test_recovery_rechecks_shared_target_after_interruption(self):
        original = self.engine.process(fixture(), self.resource())
        target = self.store.folder / original["relative_path"]
        item = fixture(message="interrupted_reference")
        def crash(stage):
            if stage == "dedup_journaled":
                raise SimulatedPowerLoss()
        with self.assertRaises(SimulatedPowerLoss):
            BackupEngine(self.store, fault=crash).process(item, self.resource())
        target.write_bytes(b"changed while stopped")
        result = self.engine.recover()
        self.assertGreaterEqual(result["conflicts"], 1)
        rows = list(self.store.iter_rows())
        self.assertTrue(all(row["status"] != "backed_up" for row in rows))
        self.assertEqual(target.read_bytes(), b"changed while stopped")
        self.assert_no_partials()

    def test_recovered_old_quality_on_same_target_preserves_current_quality(self):
        event = fixture(kind="photo")
        current = self.engine.process(event, self.resource(quality="complete-compressed", extension=".jpg"))
        with self.store.connection:
            self.store.connection.execute(
                "INSERT INTO copies(event_id,quality,status,target,size,sha256) "
                "VALUES(?,'original','ready',?,?,?)",
                (current["event_id"], current["relative_path"], current["size"], current["sha256"]))
        self.assertEqual(self.engine.recover()["recovered"], 1)
        recovered = self.store.get(current["event_id"])
        self.assertEqual(recovered["status"], "backed_up")
        self.assertEqual(recovered["quality"], "complete-compressed")
        self.assertEqual(recovered["relative_path"], current["relative_path"])
        self.assertEqual(len(self.saved_files()), 1)

    def test_new_quality_publication_recovers_after_full_copy_was_missing(self):
        event = fixture(kind="photo")
        original = self.engine.process(event, self.resource(extension=".jpg"))
        (self.store.folder / original["relative_path"]).unlink()
        self.engine.verify()
        replacement = b"synthetic complete compressed replacement"
        self.source.write_bytes(replacement)
        def crash(stage):
            if stage == "published":
                raise SimulatedPowerLoss()
        with self.assertRaises(SimulatedPowerLoss):
            BackupEngine(self.store, fault=crash).process(
                event, self.resource(quality="complete-compressed", extension=".jpg"))
        self.assertEqual(self.store.get(original["event_id"])["status"], "copying")
        self.assertEqual(self.engine.recover()["recovered"], 1)
        recovered = self.store.get(original["event_id"])
        self.assertEqual(recovered["status"], "backed_up")
        self.assertEqual(recovered["quality"], "complete-compressed")
        self.assertEqual(recovered["sha256"], hashlib.sha256(replacement).hexdigest())
        self.assertEqual((self.store.folder / recovered["relative_path"]).read_bytes(), replacement)
        self.assert_no_partials()


if __name__ == "__main__":
    unittest.main()
