"""Synthetic fixtures for the send combinations verified in the adapter notes."""
import hashlib
import sqlite3
import unittest
from contextlib import closing
from unittest.mock import patch

import test_history_reader as base
from test_history_reader import ACCOUNT, ROOM, reader, source


class ReplyHistoryTests(unittest.TestCase):
    setUp = base.HistoryTests.setUp
    tearDown = base.HistoryTests.tearDown

    def database(self, name="message_0.db", rows=(), states=None):
        path = base.HistoryTests.database(self, name, rows)
        table = "Msg_" + hashlib.md5(ROOM.encode()).hexdigest()
        with closing(sqlite3.connect(path)) as db:
            db.execute("INSERT INTO Name2Id(rowid,user_name) VALUES(3,?)", (ACCOUNT,))
            db.execute('ALTER TABLE "' + table + '" ADD COLUMN status INTEGER DEFAULT 2')
            db.execute('ALTER TABLE "' + table + '" ADD COLUMN upload_status INTEGER DEFAULT 0')
            for local, state, upload in states or []:
                db.execute('UPDATE "' + table + '" SET status=?,upload_status=? WHERE local_id=?', (state, upload, local))
            db.commit()
        return path

    def mention(self, local=1, stamp=1000, server=None, kind=1, body="mention"):
        return base.HistoryTests.row(local=local, stamp=stamp, server=100 + local if server is None else server, kind=kind, body=body)

    def speech(self, local=2, stamp=1001, server=None, kind=1, sender=3):
        value = list(self.mention(local, stamp, server, kind))
        value[3] = sender
        value[4] = "<msgsource/>"
        value[7] = "NOT TO BE READ OR EXPOSED"
        return tuple(value)

    def test_ordinary_self_without_at_metadata_covers_all_earlier_only(self):
        path = self.database(rows=[self.mention(1, 100), self.mention(2, 101), self.speech(3, 200), self.mention(4, 201)])
        with patch.object(reader, "_body", wraps=reader._body) as body:
            result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(body.call_count, 3)
        self.assertEqual([r["replyTime"] for r in result["records"]], [None, 200, 200])
        self.assertTrue(result["replyCoverage"]["complete"])
        self.assertEqual(result["counts"]["unknown"], 1)

    def test_same_second_is_uncertain_but_later_valid_message_wins(self):
        path = self.database(rows=[self.mention(), self.speech(stamp=1000)])
        record = reader.read_history([path], ACCOUNT, None)["records"][0]
        self.assertIsNone(record["replyTime"])
        self.assertEqual(record["replyEvidence"], "same-second-uncertain")
        later = self.database("message_1.db", [self.speech(local=3, stamp=1002)])
        record = reader.read_history([path, later], ACCOUNT, None)["records"][0]
        self.assertEqual(record["replyTime"], 1002)

    def test_other_sender_account_and_group_are_isolated(self):
        path = self.database(rows=[self.mention(), self.speech(sender=2)])
        result = reader.read_history([path], ACCOUNT, None)
        self.assertIsNone(result["records"][0]["replyTime"])
        with closing(sqlite3.connect(path)) as db:
            second = "another@chatroom"
            old = "Msg_" + hashlib.md5(ROOM.encode()).hexdigest()
            new = "Msg_" + hashlib.md5(second.encode()).hexdigest()
            db.execute("INSERT INTO Name2Id(user_name) VALUES(?)", (second,))
            db.execute('CREATE TABLE "' + new + '" AS SELECT * FROM "' + old + '" WHERE local_id=2')
            db.execute('UPDATE "' + new + '" SET real_sender_id=3')
            db.commit()
        self.assertIsNone(reader.read_history([path], ACCOUNT, None)["records"][0]["replyTime"])
        self.assertEqual(reader.read_history([path], "other_account", None)["records"], [])

    def test_failed_pending_unknown_system_and_unacknowledged_rows_are_excluded(self):
        for state, upload, kind, server in ((0, 0, 1, 102), (1, 0, 1, 102), (4, 0, 1, 102),
                (999, 0, 1, 102), (None, 0, 1, 102), (2, 2, 1, 102), (2, 0, 10000, 102),
                (2, 0, 10002, 102), (2, 0, 1, 0), (2, 0, 1, -102), (2, 0, 9999, 102)):
            name = "message_" + str(abs(hash((state, upload, kind, server)))) + ".db"
            with self.subTest(state=state, upload=upload, kind=kind, server=server):
                path = self.database(name, [self.mention(), self.speech(server=server, kind=kind)], [(2, state, upload)])
                result = reader.read_history([path], ACCOUNT, None)
                self.assertIsNone(result["records"][0]["replyTime"])
                self.assertEqual(result["replyCoverage"]["unverifiedSelf"], 1)
                self.assertFalse(result["replyCoverage"]["complete"])

    def test_verified_nontext_speech_does_not_read_body(self):
        for index, kind in enumerate((3, 49 + (6 << 32), 43, 49 + (57 << 32))):
            path = self.database("message_" + str(index) + ".db", [self.mention(), self.speech(kind=kind)], [(2, 3, 0)])
            with patch.object(reader, "_body", wraps=reader._body) as body:
                record = reader.read_history([path], ACCOUNT, None)["records"][0]
            self.assertEqual(record["replyTime"], 1001)
            self.assertEqual(body.call_count, 1)

    def test_cross_shard_late_reply_and_order_are_stable(self):
        first = self.database(rows=[self.mention()])
        second = self.database("message_9.db", [self.speech(stamp=200000)])
        a = reader.read_history([first, second], ACCOUNT, None)
        b = reader.read_history([second, first], ACCOUNT, None)
        self.assertEqual(a, b)
        self.assertEqual(a["records"][0]["replyTime"], 200000)

    def test_bad_or_truncated_shard_contributes_no_reply(self):
        first = self.database(rows=[self.mention()])
        bad = self.database("message_1.db", [self.speech(), self.speech(local=3, stamp=-1)])
        result = reader.read_history([first, bad], ACCOUNT, None)
        self.assertIsNone(result["records"][0]["replyTime"])
        self.assertEqual(result["replyCoverage"]["shardsRead"], 1)
        truncated = self.database("message_2.db", [self.speech(), self.mention(3)])
        with patch.object(reader, "MAX_RECORDS", 1):
            result = reader.read_history([first, truncated], ACCOUNT, None)
        self.assertIsNone(result["records"][0]["replyTime"])

    def test_conflicting_duplicate_self_evidence_is_discarded(self):
        a = self.database(rows=[self.mention(), self.speech(server=999)])
        b = self.database("message_1.db", [self.speech(server=999, sender=2)])
        result = reader.read_history([a, b], ACCOUNT, None)
        self.assertIsNone(result["records"][0]["replyTime"])
        self.assertEqual(result["replyCoverage"]["conflicts"], 1)

    def test_conflicting_mention_identity_cannot_get_automatic_status(self):
        a = self.database(rows=[self.mention(), self.speech()])
        b = self.database("message_1.db", [self.mention(stamp=999)])
        result = reader.read_history([a, b], ACCOUNT, None)
        self.assertEqual(result["records"][0]["identityType"], "conflict")
        self.assertIsNone(result["records"][0]["replyTime"])
        self.assertEqual(result["records"][0]["replyEvidence"], "identity-conflict")

    def test_unknown_identity_is_not_self(self):
        path = self.database(rows=[self.mention(), self.speech(sender=999)])
        result = reader.read_history([path], ACCOUNT, None)
        self.assertIsNone(result["records"][0]["replyTime"])
        self.assertEqual(result["replyCoverage"]["unknownSender"], 1)

    def test_reply_identity_limit_is_explicit_and_does_not_change_mentions(self):
        path = self.database(rows=[self.mention(), self.speech()])
        with patch.object(reader, "MAX_REPLY_IDENTITIES", 1):
            result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(len(result["records"]), 1)
        self.assertIsNone(result["records"][0]["replyTime"])
        self.assertTrue(result["replyCoverage"]["limitReached"])

    def test_local_identity_epoch_and_fingerprint_prevent_reuse(self):
        path = self.database(rows=[self.mention(server=0)])
        epochs = {path.name: "a" * 64}
        one = reader.read_history([path], ACCOUNT, None, shard_epochs=epochs)["records"][0]
        self.assertEqual(one["identityType"], "local-epoch")
        two = reader.read_history([path], ACCOUNT, None, shard_epochs={path.name: "b" * 64})["records"][0]
        self.assertEqual(one["id"], two["id"])
        self.assertNotEqual(one["identityScope"], two["identityScope"])
        table = "Msg_" + hashlib.md5(ROOM.encode()).hexdigest()
        with closing(sqlite3.connect(path)) as db:
            db.execute('UPDATE "' + table + '" SET message_content=? WHERE local_id=1', ("replacement",))
            db.commit()
        three = reader.read_history([path], ACCOUNT, None, shard_epochs=epochs)["records"][0]
        self.assertNotEqual(one["identityFingerprint"], three["identityFingerprint"])
        self.assertEqual(one["identityScope"], three["identityScope"])
        self.assertEqual(reader.read_history([path], ACCOUNT, None)["records"][0]["identityType"], "unverified")

    def test_nonfirst_shard_epoch_bound_independently_and_append_is_stable(self):
        first = self.database(rows=[self.mention()])
        other = self.database("message_8.db", [self.mention(server=0)])
        epochs = {first.name: "a" * 64, other.name: "b" * 64}
        result = reader.read_history([first, other], ACCOUNT, None, shard_epochs=epochs)
        before = next(r for r in result["records"] if r["identityType"] == "local-epoch")
        epochs[other.name] = "c" * 64
        after = next(r for r in reader.read_history([first, other], ACCOUNT, None, shard_epochs=epochs)["records"] if r["identityType"] == "local-epoch")
        self.assertNotEqual(before["identityScope"], after["identityScope"])
        self.assertEqual(result["records"][0]["id"], reader.read_history([first, other], ACCOUNT, None, shard_epochs=epochs)["records"][0]["id"])
        appended = self.database("message_9.db", [self.mention(20)])
        unchanged = next(r for r in reader.read_history([other, appended], ACCOUNT, None, shard_epochs=epochs)["records"] if r["identityType"] == "local-epoch")
        self.assertEqual(after["identityScope"], unchanged["identityScope"])
        self.assertEqual(after["identityFingerprint"], unchanged["identityFingerprint"])

    def test_local_photo_identity_hashes_underlying_content_not_display_placeholder(self):
        path = self.database(rows=[self.mention(server=0, kind=3, body="<img md5='synthetic-one'/>")])
        epochs = {path.name: "a" * 64}
        one = reader.read_history([path], ACCOUNT, None, shard_epochs=epochs)["records"][0]
        table = "Msg_" + hashlib.md5(ROOM.encode()).hexdigest()
        with closing(sqlite3.connect(path)) as db:
            db.execute('UPDATE "' + table + '" SET message_content=?', ("<img md5='synthetic-two'/>",))
            db.commit()
        two = reader.read_history([path], ACCOUNT, None, shard_epochs=epochs)["records"][0]
        self.assertEqual(one["body"], two["body"])
        self.assertNotEqual(one["identityFingerprint"], two["identityFingerprint"])

    def test_direct_and_all_dedup_keeps_one_reply_and_stable_server_marker(self):
        a = self.database(rows=[self.mention(), self.speech()])
        row = list(self.mention())
        row[4] = source("notify@all")
        b = self.database("message_1.db", [tuple(row)])
        records = reader.read_history([a, b], ACCOUNT, None)["records"]
        self.assertEqual(len(records), 1)
        self.assertEqual(records[0]["mentionType"], "direct+all")
        self.assertEqual(records[0]["replyTime"], 1001)
        self.assertEqual(records[0]["identityType"], "server")


if __name__ == "__main__":
    unittest.main()
