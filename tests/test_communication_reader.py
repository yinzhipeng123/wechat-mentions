"""Synthetic round/classification contract tests; no live WeChat data is read."""
from contextlib import closing
import hashlib
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import communication_reader as reader
from history_reader import HistoryReadError

ACCOUNT = "synthetic_account"
PEER = "synthetic_peer"
NOW = 1800000000
# These are injected synthetic policy fixtures, not evidence about WeChat.
SYNTHETIC_STATES = frozenset((kind, 2, 0) for kind in (1, 3, 34, 47, 49 + (6 << 32)))


class CommunicationFixture:
    def __init__(self, root, account=ACCOUNT):
        self.root, self.account = Path(root), account
        self.contact = self.root / "contact.db"

    def contacts(self, rows=None, schema="username TEXT, local_type INTEGER, remark TEXT, nick_name TEXT, flag INTEGER DEFAULT 3, delete_flag INTEGER DEFAULT 0, verify_flag INTEGER DEFAULT 0, chat_room_type INTEGER DEFAULT 0"):
        with closing(sqlite3.connect(self.contact)) as db:
            db.execute("CREATE TABLE contact(" + schema + ")")
            if rows is None:
                rows = [(PEER, 1, "合成联系人", "Synthetic peer")]
            for row in rows:
                db.execute("INSERT INTO contact(username,local_type,remark,nick_name) VALUES(" + ",".join("?" for _ in row) + ")", row)
            db.commit()
        return self.contact

    def message(self, stamp, sender=None, *, server=None, local=None, kind=1, status=2, upload=0):
        return {"local": local, "server": server, "stamp": stamp, "sender": sender or PEER,
                "kind": kind, "status": status, "upload": upload}

    def database(self, chats, name="message_0.db"):
        path = self.root / name
        names = sorted({self.account, *chats.keys(), *(row["sender"] for rows in chats.values() for row in rows if row["sender"])})
        mapping = {name: index + 1 for index, name in enumerate(names)}
        with closing(sqlite3.connect(path)) as db:
            db.execute("CREATE TABLE Name2Id(user_name TEXT)")
            db.executemany("INSERT INTO Name2Id(rowid,user_name) VALUES(?,?)", [(value, key) for key, value in mapping.items()])
            for peer, rows in chats.items():
                table = "Msg_" + hashlib.md5(peer.encode("utf-8")).hexdigest()
                db.execute('CREATE TABLE "' + table + '"(local_id INTEGER,server_id INTEGER,create_time INTEGER,real_sender_id INTEGER,local_type INTEGER,status INTEGER,upload_status INTEGER,message_content TEXT)')
                for index, row in enumerate(rows):
                    local = row["local"] if row["local"] is not None else index + 1
                    server = row["server"] if row["server"] is not None else index + 10001
                    db.execute('INSERT INTO "' + table + '" VALUES(?,?,?,?,?,?,?,?)',
                               (local, server, row["stamp"], mapping.get(row["sender"], 999999), row["kind"], row["status"], row["upload"], "PRIVATE_BODY_MUST_NOT_BE_SELECTED"))
            db.commit()
        return path


class CommunicationReaderTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="communication-synthetic-")
        self.root = Path(self.temp.name)
        self.fixture = CommunicationFixture(self.root)
        self.fixture.contacts()
        self.policy = patch.multiple(reader, PERSONAL_CONTACT_TYPES=frozenset((1,)), PERSONAL_CONTACT_FLAGS=frozenset((1, 3)), VALID_INCOMING_STATES=SYNTHETIC_STATES, VALID_OUTGOING_STATES=SYNTHETIC_STATES)
        self.policy.start()

    def tearDown(self):
        self.policy.stop()
        self.temp.cleanup()

    def read(self, rows, **kwargs):
        path = self.fixture.database({PEER: rows})
        return reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW, **kwargs)

    def row(self, stamp, sender=None, **kwargs):
        return self.fixture.message(stamp, sender, **kwargs)

    def test_followup_does_not_reset_first_waiting_message(self):
        first = NOW - (7 * 24 + 10) * 3600 - 59 * 60
        result = self.read([self.row(first), self.row(NOW - 3600)])
        item = result["records"][0]
        self.assertEqual((item["pendingSince"], item["lastIncomingAt"], item["state"]), (first, NOW - 3600, "pending"))
        self.assertIsNone(item["lastOutgoingAt"])
        self.assertTrue(result["coverage"]["complete"])

    def test_later_effective_self_message_closes_round(self):
        self.assertEqual(self.read([self.row(1000), self.row(1001, ACCOUNT)])["records"], [])

    def test_new_incoming_after_reply_reopens_at_new_start(self):
        item = self.read([self.row(1000), self.row(1001, ACCOUNT), self.row(2000), self.row(3000)])["records"][0]
        self.assertEqual((item["pendingSince"], item["lastIncomingAt"], item["lastOutgoingAt"]), (2000, 3000, 1001))

    def test_outgoing_only_does_not_create_pending_contact(self):
        self.assertEqual(self.read([self.row(1000, ACCOUNT), self.row(2000, ACCOUNT)])["records"], [])

    def test_each_verified_nontext_policy_type_closes_round(self):
        for index, kind in enumerate(sorted(kind for kind, _, _ in SYNTHETIC_STATES)):
            path = self.fixture.database({PEER: [self.row(1000), self.row(1001, ACCOUNT, kind=kind)]}, "message_%d.db" % index)
            self.assertEqual(reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)["records"], [])

    def test_unverified_type_state_upload_and_zero_server_need_review(self):
        for index, changes in enumerate(({"kind": 999}, {"status": 1}, {"status": 5}, {"upload": 2}, {"server": 0})):
            path = self.fixture.database({PEER: [self.row(1000), self.row(1001, ACCOUNT, **changes)]}, "message_%d.db" % index)
            result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
            self.assertEqual(result["records"][0]["state"], "needs_review")
            self.assertIsNone(result["records"][0]["lastOutgoingAt"])
            self.assertEqual(result["coverage"]["unknownMessages"], 1)
            self.assertFalse(result["coverage"]["complete"])

    def test_unknown_self_before_wait_does_not_pollute_current_round(self):
        item = self.read([self.row(900, ACCOUNT, kind=999), self.row(1000)])["records"][0]
        self.assertEqual(item["state"], "pending")
        self.assertEqual(item["pendingSince"], 1000)

    def test_later_reliable_reply_clears_old_unknown_and_new_round_is_clean(self):
        item = self.read([self.row(1000), self.row(1001, ACCOUNT, kind=999), self.row(1002, ACCOUNT), self.row(2000)])["records"][0]
        self.assertEqual((item["state"], item["pendingSince"]), ("pending", 2000))

    def test_unknown_incoming_alone_is_review_without_invented_start(self):
        item = self.read([self.row(1000, kind=999)])["records"][0]
        self.assertEqual(item["state"], "needs_review")
        self.assertIsNone(item["pendingSince"])
        self.assertIsNone(item["lastIncomingAt"])

    def test_unknown_self_without_any_incoming_does_not_create_round(self):
        self.assertEqual(self.read([self.row(1000, ACCOUNT, kind=999)])["records"], [])

    def test_unverified_notification_codes_cannot_close_or_confirm_wait(self):
        item = self.read([self.row(1000), self.row(2000, ACCOUNT, kind=10000), self.row(3000, ACCOUNT, kind=10002)])["records"][0]
        self.assertEqual((item["pendingSince"], item["state"]), (1000, "needs_review"))

    def test_same_second_does_not_use_ids_or_row_order_to_guess(self):
        rows = [self.row(1000, server=20), self.row(1000, ACCOUNT, server=1), self.row(1001, server=30)]
        first = self.fixture.database({PEER: rows}, "message_0.db")
        second = self.fixture.database({PEER: list(reversed(rows))}, "message_1.db")
        for path in (first, second):
            item = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)["records"][0]
            self.assertEqual((item["state"], item["reason"], item["pendingSince"]), ("needs_review", "COMMUNICATION_SAME_SECOND", 1000))

    def test_later_reply_resolves_same_second_then_new_wait_is_normal(self):
        item = self.read([self.row(1000), self.row(1000, ACCOUNT), self.row(1001, ACCOUNT), self.row(1002)])["records"][0]
        self.assertEqual((item["state"], item["pendingSince"]), ("pending", 1002))

    def test_foreign_sender_cannot_end_or_start_confirmed_private_round(self):
        item = self.read([self.row(1000), self.row(1001, "synthetic_other_account")])["records"][0]
        self.assertEqual((item["state"], item["reason"]), ("needs_review", "COMMUNICATION_SENDER_UNKNOWN"))

    def test_unknown_sender_mapping_is_not_assumed_peer(self):
        path = self.fixture.database({PEER: [self.row(1000)]})
        table = "Msg_" + hashlib.md5(PEER.encode()).hexdigest()
        with closing(sqlite3.connect(path)) as db:
            db.execute('UPDATE "' + table + '" SET real_sender_id=99999')
            db.commit()
        item = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)["records"][0]
        self.assertEqual(item["reason"], "COMMUNICATION_SENDER_UNKNOWN")
        self.assertIsNone(item["pendingSince"])

    def test_future_and_invalid_timestamp_are_review(self):
        for index, stamp in enumerate((NOW + 1, -1, None, "bad")):
            path = self.fixture.database({PEER: [self.row(1000), self.row(stamp, ACCOUNT)]}, "message_%d.db" % index)
            item = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)["records"][0]
            self.assertEqual((item["state"], item["reason"]), ("needs_review", "COMMUNICATION_TIME_INVALID"))

    def test_future_incoming_has_no_confirmed_pending_start(self):
        item = self.read([self.row(NOW + 1)])["records"][0]
        self.assertEqual(item["state"], "needs_review")
        self.assertIsNone(item["pendingSince"])

    def test_cross_shard_dedup_and_order_are_deterministic(self):
        duplicate = self.row(1000, server=1)
        first = self.fixture.database({PEER: [duplicate, self.row(1001, ACCOUNT, server=2)]}, "message_0.db")
        second = self.fixture.database({PEER: [duplicate, self.row(2000, server=3)]}, "message_1.db")
        one = reader.read_communication([first, second], ACCOUNT, self.fixture.contact, now=NOW)
        two = reader.read_communication([second, first, first], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(one, two)
        self.assertEqual(len(one["records"]), 1)
        self.assertEqual(one["records"][0]["pendingSince"], 2000)
        self.assertEqual(one["coverage"]["conflicts"], 0)

    def test_conflicting_duplicate_never_supplies_positive_reply(self):
        first = self.fixture.database({PEER: [self.row(1000, server=1), self.row(2000, ACCOUNT, server=2)]}, "message_0.db")
        second = self.fixture.database({PEER: [self.row(2000, server=2)]}, "message_1.db")
        result = reader.read_communication([first, second], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(result["records"][0]["reason"], "COMMUNICATION_IDENTITY_CONFLICT")
        self.assertEqual(result["coverage"]["conflicts"], 1)

    def test_reply_after_conflict_closes_old_round(self):
        first = self.fixture.database({PEER: [self.row(1000, server=1), self.row(2000, ACCOUNT, server=2), self.row(3000, ACCOUNT, server=3), self.row(4000, server=4)]}, "message_0.db")
        second = self.fixture.database({PEER: [self.row(2000, server=2)]}, "message_1.db")
        item = reader.read_communication([first, second], ACCOUNT, self.fixture.contact, now=NOW)["records"][0]
        self.assertEqual((item["state"], item["pendingSince"]), ("pending", 4000))

    def test_same_server_id_in_different_conversations_stays_separate(self):
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("INSERT INTO contact(username,local_type,remark,nick_name) VALUES(?,?,?,?)", ("synthetic_peer_b", 1, "同名", ""))
            db.execute("UPDATE contact SET remark='同名'")
            db.commit()
        path = self.fixture.database({PEER: [self.row(1000, server=1)], "synthetic_peer_b": [self.row(2000, "synthetic_peer_b", server=1)]})
        result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(len(result["records"]), 2)
        self.assertEqual({record["peerName"] for record in result["records"]}, {"同名"})
        self.assertEqual(result["coverage"]["conflicts"], 0)

    def test_two_accounts_same_peer_do_not_share_replies(self):
        first = self.fixture.database({PEER: [self.row(1000), self.row(2000, ACCOUNT)]})
        second_dir = self.root / "account_b"
        second_dir.mkdir()
        second = CommunicationFixture(second_dir, "synthetic_account_b")
        second.contacts()
        other = second.database({PEER: [second.message(1000)]})
        self.assertEqual(reader.read_communication([first], ACCOUNT, self.fixture.contact, now=NOW)["records"], [])
        result = reader.read_communication([other], second.account, second.contact, now=NOW)
        self.assertEqual(result["accountId"], second.account)
        self.assertEqual(result["records"][0]["pendingSince"], 1000)

    def test_failed_shard_discards_its_staged_incoming_and_reply(self):
        good = self.fixture.database({PEER: [self.row(1000, server=1)]}, "message_0.db")
        bad = self.fixture.database({PEER: [self.row(2000, ACCOUNT, server=2), self.row(3000, local="bad", server=3)]}, "message_1.db")
        result = reader.read_communication([good, bad], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(result["records"][0]["state"], "pending")
        self.assertEqual(result["records"][0]["pendingSince"], 1000)
        self.assertEqual(result["coverage"]["filesRead"], 1)
        self.assertFalse(result["coverage"]["complete"])

    def test_raw_row_limit_discards_partial_shard(self):
        with patch.object(reader, "MAX_MESSAGES", 2):
            result = self.read([self.row(1000), self.row(2000), self.row(3000, ACCOUNT)])
        self.assertEqual(result["records"], [])
        self.assertEqual(result["coverage"]["filesRead"], 0)
        self.assertTrue(result["coverage"]["limitReached"])

    def test_result_byte_limit_is_visible(self):
        with patch.object(reader, "MAX_OUTPUT_BYTES", 1):
            result = self.read([self.row(1000)])
        self.assertEqual(result["records"], [])
        self.assertTrue(result["coverage"]["limitReached"])
        self.assertFalse(result["coverage"]["complete"])

    def test_group_service_self_and_unknown_contacts_do_not_enter_personal_top(self):
        peers = (PEER, "synthetic_room@chatroom", "gh_synthetic", "filehelper", ACCOUNT, "synthetic_unclassified")
        path = self.fixture.database({peer: [self.row(1000, peer)] for peer in peers})
        result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual([row["peerId"] for row in result["records"]], [PEER])
        self.assertEqual(result["coverage"]["excludedConversations"], 4)
        self.assertEqual(result["coverage"]["unknownConversations"], 1)
        self.assertFalse(result["coverage"]["complete"])

    def test_no_positive_contact_policy_does_not_assume_all_non_groups_personal(self):
        with patch.object(reader, "PERSONAL_CONTACT_TYPES", frozenset()):
            result = self.read([self.row(1000)])
        self.assertEqual(result["records"], [])
        self.assertEqual(result["coverage"]["unknownConversations"], 1)

    def test_verified_service_without_gh_prefix_is_excluded(self):
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("UPDATE contact SET verify_flag=24")
            db.commit()
        result = self.read([self.row(1000)])
        self.assertEqual(result["records"], [])
        self.assertEqual(result["coverage"]["excludedConversations"], 1)

    def test_unverified_contact_category_flags_deleted_and_room_are_unknown(self):
        path = self.fixture.database({PEER: [self.row(1000)]})
        for column, value in (("local_type", 3), ("flag", 4), ("delete_flag", 1), ("chat_room_type", 1)):
            with closing(sqlite3.connect(self.fixture.contact)) as db:
                db.execute("UPDATE contact SET local_type=1,flag=3,delete_flag=0,chat_room_type=0")
                db.execute("UPDATE contact SET " + column + "=?", (value,))
                db.commit()
            result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
            self.assertEqual(result["records"], [])
            self.assertEqual(result["coverage"]["unknownConversations"], 1)

    def test_absent_contact_classification_fields_are_not_guessed(self):
        path = self.fixture.database({PEER: [self.row(1000)]})
        old = self.root / "old-contact.db"
        with closing(sqlite3.connect(old)) as db:
            db.execute("CREATE TABLE contact(username TEXT, local_type INTEGER, remark TEXT)")
            db.execute("INSERT INTO contact VALUES(?,?,?)", (PEER, 1, "合成联系人"))
            db.commit()
        result = reader.read_communication([path], ACCOUNT, old, now=NOW)
        self.assertEqual(result["records"], [])
        self.assertFalse(result["coverage"]["complete"])
        self.assertIn({"code": "COMMUNICATION_CONTACT_SCHEMA_UNSUPPORTED", "shard": "contact.db"}, result["failures"])

    def test_oversized_display_name_does_not_enter_output(self):
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("UPDATE contact SET remark=?,nick_name=''", ("x" * 10000,))
            db.commit()
        result = self.read([self.row(1000)])
        self.assertEqual(result["records"][0]["peerName"], "")
        self.assertNotIn("x" * 1000, json.dumps(result))

    def test_conversation_limit_counts_excluded_and_unknown_across_shards(self):
        first = self.fixture.database({"filehelper": [self.row(1000, "filehelper")], "gh_synthetic": [self.row(1000, "gh_synthetic")]}, "message_0.db")
        second = self.fixture.database({PEER: [self.row(1000)]}, "message_1.db")
        with patch.object(reader, "MAX_CONVERSATIONS", 2):
            result = reader.read_communication([first, second], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(result["records"], [])
        self.assertTrue(result["coverage"]["limitReached"])
        self.assertEqual(result["coverage"]["filesRead"], 1)

    def test_contact_missing_schema_duplicates_or_snapshot_fail_closed(self):
        path = self.fixture.database({PEER: [self.row(1000)]})
        missing = reader.read_communication([path], ACCOUNT, None, now=NOW)
        self.assertEqual(missing["records"], [])
        self.assertFalse(missing["coverage"]["complete"])
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("INSERT INTO contact(username,local_type,remark,nick_name) VALUES(?,?,?,?)", (PEER, 1, "duplicate", ""))
            db.commit()
        duplicate = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(duplicate["records"], [])
        self.assertEqual(duplicate["coverage"]["unknownConversations"], 1)

    def test_display_name_falls_back_without_changing_peer_identity(self):
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("UPDATE contact SET remark='',nick_name='' ")
            db.commit()
        result = self.read([self.row(1000)])
        self.assertEqual(result["records"][0]["peerId"], PEER)
        self.assertEqual(result["records"][0]["peerName"], "")
        self.assertEqual(result["coverage"]["missingNames"], 1)

    def test_does_not_select_body_or_emit_it(self):
        real_connect = reader._connect
        def metadata_only(path, cancel):
            connection = real_connect(path, cancel)
            def authorize(action, field1, field2, database, source):
                if action == sqlite3.SQLITE_READ and field2 in ("message_content", "compress_content", "source"):
                    raise AssertionError("Body or mention content selected")
                return sqlite3.SQLITE_OK
            connection.set_authorizer(authorize)
            return connection
        with patch.object(reader, "_connect", side_effect=metadata_only):
            result = self.read([self.row(1000)])
        self.assertEqual(len(result["records"]), 1)
        self.assertNotIn("PRIVATE_BODY", json.dumps(result))

    def test_cancellation_propagates_instead_of_returning_partial_success(self):
        with self.assertRaises(HistoryReadError) as caught:
            self.read([self.row(1000)], cancel=lambda: True)
        self.assertEqual(caught.exception.code, "CANCELLED")

    def test_invalid_account_clock_and_empty_inputs(self):
        for account in ("", "../escape", "a" * 129):
            with self.assertRaises(HistoryReadError):
                reader.read_communication([], account, None, now=NOW)
        for now in (-1, 0, True, "1000"):
            with self.assertRaises(HistoryReadError):
                reader.read_communication([], ACCOUNT, None, now=now)
        result = reader.read_communication([], ACCOUNT, None, now=NOW)
        self.assertFalse(result["coverage"]["complete"])
        self.assertEqual(result["records"], [])

    def test_duplicate_shard_name_is_reported_without_merging_local_identity(self):
        first = self.fixture.database({PEER: [self.row(1000)]})
        other_dir = self.root / "other"
        other_dir.mkdir()
        second = CommunicationFixture(other_dir).database({PEER: [self.row(2000, ACCOUNT)]})
        result = reader.read_communication([first, second], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertFalse(result["coverage"]["complete"])
        self.assertTrue(any(item["code"] == "DUPLICATE_SHARD_NAME" for item in result["failures"]))


class ShippedCommunicationPolicyTests(unittest.TestCase):
    """Synthetic metadata exercising the shipped policy, without policy mocks.

    The source evidence and unsupported combinations are documented separately;
    these tests prove the policy is implemented, not that a fixture is evidence.
    """

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="communication-policy-")
        self.fixture = CommunicationFixture(self.temp.name)
        self.fixture.contacts()
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("UPDATE contact SET flag=1")
            db.commit()

    def tearDown(self):
        self.temp.cleanup()

    def read(self, rows, name="message_0.db"):
        path = self.fixture.database({PEER: rows}, name)
        return reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)

    def test_verified_incoming_text_starts_and_verified_outgoing_closes(self):
        for index, status in enumerate((2, 3)):
            rows = [self.fixture.message(1000, status=3), self.fixture.message(1001, ACCOUNT, status=status)]
            result = self.read(rows, "message_%d.db" % index)
            self.assertEqual(result["records"], [])
            self.assertTrue(result["coverage"]["complete"])

    def test_incoming_state_two_is_not_promoted_from_outgoing_evidence(self):
        result = self.read([self.fixture.message(1000, status=2)])
        self.assertEqual(result["records"][0]["state"], "needs_review")
        self.assertIsNone(result["records"][0]["pendingSince"])

    def test_unverified_media_and_notification_codes_remain_review(self):
        for index, kind in enumerate((3, 34, 47, 49 + (6 << 32), 10000, 10002)):
            result = self.read([self.fixture.message(1000, status=3), self.fixture.message(1001, ACCOUNT, kind=kind)], "message_%d.db" % index)
            self.assertEqual(result["records"][0]["state"], "needs_review")
            self.assertIsNone(result["records"][0]["lastOutgoingAt"])
            self.assertFalse(result["coverage"]["complete"])

    def test_confirmed_personal_flag_and_explicit_system_exclusion(self):
        path = self.fixture.database({PEER: [self.fixture.message(1000, status=3)],
                                      "filehelper": [self.fixture.message(1000, "filehelper", status=3)]})
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("INSERT INTO contact(username,local_type,remark,nick_name,flag) VALUES('filehelper',1,'','',1)")
            db.commit()
        result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual([item["peerId"] for item in result["records"]], [PEER])
        self.assertEqual(result["records"][0]["state"], "pending")
        self.assertEqual(result["coverage"]["excludedConversations"], 1)

    def test_allowed_contact_flag_three_uses_the_full_classification_tuple(self):
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("UPDATE contact SET flag=3")
            db.commit()
        result = self.read([self.fixture.message(1000, status=3)])
        self.assertEqual([item["peerId"] for item in result["records"]], [PEER])
        self.assertEqual(result["coverage"]["unknownConversations"], 0)
        self.assertTrue(result["coverage"]["complete"])

    def test_nonpersonal_at_suffix_is_excluded_even_with_allowed_contact_flags(self):
        peer = "synthetic_peer@openim"
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.execute("INSERT INTO contact(username,local_type,remark,nick_name,flag) VALUES(?,1,'','',1)", (peer,))
            db.commit()
        path = self.fixture.database({peer: [self.fixture.message(1000, peer, status=3)]})
        result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(result["records"], [])
        self.assertEqual(result["coverage"]["excludedConversations"], 1)

    def test_reserved_system_identities_are_excluded_despite_personal_like_fields(self):
        peers = ("mphelper", "masssendapp", "brandsessionholder", "voicevoipapp")
        with closing(sqlite3.connect(self.fixture.contact)) as db:
            db.executemany("INSERT INTO contact(username,local_type,remark,nick_name,flag) VALUES(?,1,'','',1)", [(peer,) for peer in peers])
            db.commit()
        path = self.fixture.database({peer: [self.fixture.message(1000, peer, status=3)] for peer in peers})
        result = reader.read_communication([path], ACCOUNT, self.fixture.contact, now=NOW)
        self.assertEqual(result["records"], [])
        self.assertEqual(result["coverage"]["excludedConversations"], len(peers))


if __name__ == "__main__":
    unittest.main()
