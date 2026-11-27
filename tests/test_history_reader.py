import hashlib
import sqlite3
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

import zstandard

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import history_reader as reader

ACCOUNT = "wxid_me"
ROOM = "12345@chatroom"
SENDER = "wxid_sender"


def source(*targets, cdata=False):
    value = ",".join(targets)
    if cdata:
        value = "<![CDATA[" + value + "]]>"
    return "<msgsource><atuserlist>" + value + "</atuserlist></msgsource>"


class HistoryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="WechatMentionsReaderTest-")
        self.root = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def database(self, name="message_0.db", rows=(), body_column=True):
        path = self.root / name
        table = "Msg_" + hashlib.md5(ROOM.encode()).hexdigest()
        with closing(sqlite3.connect(path)) as connection:
            connection.execute("CREATE TABLE Name2Id(user_name TEXT)")
            connection.executemany("INSERT INTO Name2Id(rowid,user_name) VALUES(?,?)", [(1, ROOM), (2, SENDER)])
            columns = "local_id INTEGER,server_id INTEGER,create_time INTEGER,real_sender_id INTEGER,source BLOB,WCDB_CT_source INTEGER,local_type INTEGER"
            if body_column:
                columns += ",message_content BLOB,WCDB_CT_message_content INTEGER"
            connection.execute('CREATE TABLE "' + table + '"(' + columns + ')')
            for row in rows:
                values = row if body_column else row[:7]
                connection.execute('INSERT INTO "' + table + '" VALUES(' + ",".join("?" for _ in values) + ')', values)
            connection.commit()
        return path

    @staticmethod
    def row(local=1, server=100, stamp=1000, targets=None, body="hello", kind=1, codec=0, source_codec=0):
        return (local, server, stamp, 2, targets if targets is not None else source(ACCOUNT), source_codec, kind, body, codec)

    def test_exact_identity_cdata_rename_and_same_display_name(self):
        self.assertEqual(reader.classify_mention(source(ACCOUNT, cdata=True), ACCOUNT), "direct")
        self.assertEqual(reader.classify_mention(source("wxid_me_other"), ACCOUNT), "none")
        self.assertEqual(reader.classify_mention(source("old_display_name"), ACCOUNT), "none")
        self.assertEqual(reader.classify_mention(source(ACCOUNT), "new_display_name"), "none")
        self.assertEqual(reader.classify_mention(source(ACCOUNT, "notify@all"), ACCOUNT), "direct+all")

    def test_unknown_missing_dtd_plaintext_and_empty(self):
        self.assertEqual(reader.classify_mention(None, ACCOUNT), "unknown")
        self.assertEqual(reader.classify_mention("@wxid_me", ACCOUNT), "unknown")
        self.assertEqual(reader.classify_mention("<msgsource/>", ACCOUNT), "unknown")
        self.assertEqual(reader.classify_mention(source(), ACCOUNT), "none")
        attack = '<!DOCTYPE x [<!ENTITY a "wxid_me">]><msgsource><atuserlist>&a;</atuserlist></msgsource>'
        self.assertEqual(reader.classify_mention(attack, ACCOUNT), "unknown")
        self.assertEqual(reader.classify_mention("<msgsource><atuserlist><nested>wxid_me</nested></atuserlist></msgsource>", ACCOUNT), "unknown")

    def test_reads_bodies_only_for_confirmed_mentions(self):
        rows = [self.row(), self.row(local=2, server=101, targets="<msgsource/>", body="@wxid_me ordinary"), self.row(local=3, server=102, targets=source("another"))]
        path = self.database(rows=rows)
        original = reader._body
        with patch.object(reader, "_body", wraps=original) as load:
            result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(load.call_count, 1)
        self.assertEqual(result["counts"], {"direct": 1, "all": 0, "scanned": 3, "unknown": 1, "groupsScanned": 1})
        self.assertTrue(result["complete"])

    def test_zstd_source_body_and_output_limit(self):
        compress = zstandard.ZstdCompressor().compress
        path = self.database(rows=[self.row(targets=compress(source(ACCOUNT).encode()), source_codec=4, body=compress((SENDER + ":\nreply").encode()), codec=4)])
        result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(result["records"][0]["body"], "reply")
        with patch.object(reader, "MAX_FIELD_BYTES", 256):
            with self.assertRaises(reader.HistoryReadError):
                reader.decode_field(compress(b"x" * 1000), 4)

    def test_negative_and_large_ids_dedup_across_shards(self):
        first = self.database(rows=[self.row(server=-9223372036854775807), self.row(local=2, server=9007199254740993, stamp=900)])
        second = self.database("message_1.db", rows=[self.row(local=99, server=-9223372036854775807, targets=source("notify@all")), self.row(local=100, server=9007199254740994, stamp=900)])
        result = reader.read_history([second, first], ACCOUNT, None)
        self.assertEqual(len(result["records"]), 3)
        self.assertEqual(result["records"][0]["mentionType"], "direct+all")
        self.assertEqual(result["counts"]["direct"], 3)
        self.assertEqual(result["counts"]["all"], 1)
        self.assertEqual(result["records"], reader.read_history([first, second], ACCOUNT, None)["records"])

    def test_fallback_id_is_shard_and_local_not_body_time(self):
        a = self.database(rows=[self.row(server=0), self.row(local=2, server=0)])
        b = self.database("message_1.db", rows=[self.row(server=0)])
        result = reader.read_history([a, a, b], ACCOUNT, None)
        self.assertEqual(len(result["records"]), 3)
        self.assertEqual(len({r["id"] for r in result["records"]}), 3)
        other = reader.read_history([a], "another_account", None)
        self.assertEqual(other["records"], [])

    def test_separate_accounts_keep_targets_results_and_ids_isolated(self):
        accounts = ("wxid_account_a", "wxid_account_b")
        for server in (100, -100, 0):
            with self.subTest(server=server):
                snapshots = []
                for index, account in enumerate(accounts):
                    folder = self.root / ("account_" + str(index) + "_" + str(server))
                    folder.mkdir()
                    snapshots.append(self.database(
                        str(folder.relative_to(self.root) / "message_0.db"),
                        rows=[
                            self.row(local=1, server=server, targets=source(account), body="same message"),
                            self.row(local=2, server=101, targets=source(accounts[1 - index]), body="same message"),
                        ],
                    ))
                results = []
                for account, snapshot in zip(accounts, snapshots):
                    with patch.object(reader, "_body", wraps=reader._body) as load:
                        result = reader.read_history([snapshot], account, None)
                    self.assertEqual(load.call_count, 1)
                    self.assertEqual(load.call_args.args[3], 1)
                    self.assertEqual(result["accountId"], account)
                    self.assertEqual(result["counts"], {
                        "direct": 1, "all": 0, "scanned": 2, "unknown": 0, "groupsScanned": 1,
                    })
                    self.assertTrue(result["complete"])
                    self.assertEqual(len(result["records"]), 1)
                    record = result["records"][0]
                    self.assertEqual(record["mentionType"], "direct")
                    self.assertEqual(record["body"], "same message")
                    self.assertEqual(record["groupId"], ROOM)
                    self.assertEqual(record["id"], reader.stable_message_id(account, ROOM, server, "message_0.db", 1))
                    results.append(result)
                self.assertNotEqual(results[0]["records"][0]["id"], results[1]["records"][0]["id"])
                # Reading the other account cannot mutate or retain this one's
                # results, even with the same shard basename, group and message IDs.
                for index in (1, 0):
                    self.assertEqual(reader.read_history([snapshots[index]], accounts[index], None), results[index])

    def test_contacts_only_for_matches_prefer_remark(self):
        path = self.database(rows=[self.row()])
        contacts = self.root / "contact.db"
        with closing(sqlite3.connect(contacts)) as connection:
            connection.execute("CREATE TABLE contact(username TEXT,remark TEXT,nick_name TEXT)")
            connection.executemany("INSERT INTO contact VALUES(?,?,?)", [(ROOM, "Team remark", "Team nick"), (SENDER, "", "Sender nick"), ("unrelated", "private", "other")])
            connection.commit()
        result = reader.read_history([path], ACCOUNT, contacts)
        self.assertEqual(result["records"][0]["groupName"], "Team remark")
        self.assertEqual(result["records"][0]["senderName"], "Sender nick")
        self.assertEqual(result["groups"], [{"id": ROOM, "name": "Team remark"}])

    def test_missing_body_and_unsupported_type(self):
        path = self.database(rows=[self.row()], body_column=False)
        self.assertIn("不可用", reader.read_history([path], ACCOUNT, None)["records"][0]["body"])
        image = self.database("message_1.db", rows=[self.row(kind=3)])
        with patch.object(reader, "decode_field", wraps=reader.decode_field) as decode:
            record = reader.read_history([image], ACCOUNT, None)["records"][0]
        self.assertEqual(record["body"], "[消息正文不可用：类型 3]")
        self.assertEqual(decode.call_count, 1)  # source only, image body is not queried

    def test_quote_reply_uses_title_and_exact_sender_prefix(self):
        xml = '<msg><appmsg><title>My reply</title><type>57</type><refermsg><content>Someone else</content></refermsg></appmsg></msg>'
        path = self.database(rows=[self.row(kind=49, body=SENDER + ":\n" + xml), self.row(local=2, server=101, body="wxid_other:\nKeep prefix")])
        bodies = {r["body"] for r in reader.read_history([path], ACCOUNT, None)["records"]}
        self.assertEqual(bodies, {"My reply", "wxid_other:\nKeep prefix"})

    def test_broken_shard_does_not_erase_good_and_errors_hide_paths(self):
        good = self.database(rows=[self.row()])
        bad = self.root / "message_1.db"
        bad.write_bytes(b"not sqlite")
        result = reader.read_history([good, bad], ACCOUNT, None)
        self.assertFalse(result["complete"])
        self.assertEqual(len(result["records"]), 1)
        self.assertEqual(result["failures"], [{"code": "SHARD_READ_FAILED", "shard": "message_1.db"}])

    def test_bad_row_discards_its_entire_shard(self):
        path = self.database(rows=[self.row(), self.row(local=2, server=101, stamp=-1)])
        result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(result["records"], [])
        self.assertEqual(result["counts"]["scanned"], 0)
        self.assertEqual(result["failures"][0]["code"], "MESSAGE_TIME_INVALID")

    def test_limit_is_partial_and_cancel_is_explicit(self):
        path = self.database(rows=[self.row(local=i, server=100+i) for i in range(4)])
        with patch.object(reader, "MAX_RECORDS", 2):
            result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(len(result["records"]), 2)
        self.assertFalse(result["complete"])
        self.assertEqual(result["failures"][0]["code"], "RESULT_LIMIT_REACHED")
        cancelled = reader.read_history([path], ACCOUNT, None, cancel=lambda: True)
        self.assertFalse(cancelled["complete"])
        self.assertEqual(cancelled["failures"][0]["code"], "CANCELLED")

    def test_source_files_unchanged(self):
        path = self.database(rows=[self.row()])
        before = hashlib.sha256(path.read_bytes()).digest()
        reader.read_history([path], ACCOUNT, None)
        self.assertEqual(hashlib.sha256(path.read_bytes()).digest(), before)
        self.assertFalse(Path(str(path) + "-wal").exists())
        self.assertFalse(Path(str(path) + "-shm").exists())

    def test_duplicate_does_not_consume_record_limit(self):
        first = self.database(rows=[self.row()])
        second = self.database("message_1.db", rows=[self.row(local=9), self.row(local=10, server=101)])
        with patch.object(reader, "MAX_RECORDS", 2):
            result = reader.read_history([first, second], ACCOUNT, None)
        self.assertTrue(result["complete"])
        self.assertEqual(len(result["records"]), 2)

    def test_body_memory_limit_is_explicit_partial(self):
        path = self.database(rows=[self.row(body="a" * 100), self.row(local=2, server=101, body="b" * 100)])
        with patch.object(reader, "MAX_BODY_BYTES", 150):
            result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(len(result["records"]), 1)
        self.assertFalse(result["complete"])
        self.assertEqual(result["failures"][0]["code"], "BODY_LIMIT_REACHED")

    def test_unknown_source_compression_does_not_become_match(self):
        path = self.database(rows=[self.row(targets=b"bad compressed bytes", source_codec=4)])
        result = reader.read_history([path], ACCOUNT, None)
        self.assertEqual(result["records"], [])
        self.assertEqual(result["counts"]["unknown"], 1)


if __name__ == "__main__":
    unittest.main()
