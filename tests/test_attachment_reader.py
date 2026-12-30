import hashlib
import io
import os
import re
import shutil
from pathlib import Path
import sqlite3
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch
import zlib

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
from attachment_reader import parse_attachment, read_attachments, resource_digest
from backup_store import BackupError
from media_adapter import (V2_MAGIC, decode_v2, derive_image_material, inspect_image,
                           validate_image, _v2_layout)
from wxgf_decoder import wxgf_layout, convert_wxgf, default_ffmpeg_path, _single_png, wxgf_photo_decoder, MAX_WXGF


def png(width=2, height=2, color=10):
    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xffffffff)
    raw = (b"\0" + bytes((color, 20, 30)) * width) * height
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)) +
            chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def cache(data, material, aes_size=32, xor_size=16):
    aes_size = min(aes_size, len(data))
    xor_size = min(xor_size, len(data) - aes_size)
    padding = 16 - aes_size % 16
    enc = Cipher(algorithms.AES(material[0]), modes.ECB()).encryptor()
    prefix = enc.update(data[:aes_size] + bytes([padding]) * padding) + enc.finalize()
    tail = bytes(v ^ material[1] for v in data[-xor_size:]) if xor_size else b""
    middle = data[aes_size:len(data) - xor_size] if xor_size else data[aes_size:]
    return V2_MAGIC + struct.pack("<II", aes_size, xor_size) + b"\0" + prefix + middle + tail


class AttachmentFixture:
    def __init__(self, parent, account="account_a"):
        self.root = parent / account
        self.root.mkdir()
        self.account = account
        self.message = parent / "message_0.db"
        self.resource = parent / "resource.db"
        self.hardlink = parent / "hardlink.db"
        self.material = (b"0123456789abcdef", 0x44)
        self.names = {account: 1, "friend": 2, "room@chatroom": 3}
        self.next = 1
        with sqlite3.connect(self.message) as c:
            c.execute("CREATE TABLE Name2Id(user_name TEXT)")
            c.executemany("INSERT INTO Name2Id(rowid,user_name) VALUES(?,?)", [(n, name) for name, n in self.names.items()])
        with sqlite3.connect(self.resource) as c:
            c.execute("CREATE TABLE ChatName2Id(user_name TEXT)")
            c.execute("CREATE TABLE SenderName2Id(user_name TEXT)")
            for table in ("ChatName2Id", "SenderName2Id"):
                c.executemany("INSERT INTO " + table + "(rowid,user_name) VALUES(?,?)", [(n, name) for name, n in self.names.items()])
            c.execute("CREATE TABLE MessageResourceInfo(message_id INTEGER,chat_id INTEGER,sender_id INTEGER,message_local_id INTEGER,message_svr_id INTEGER,message_local_type INTEGER,message_create_time INTEGER,packed_info BLOB)")
            c.execute("CREATE TABLE MessageResourceDetail(message_id INTEGER,type INTEGER,size INTEGER,status INTEGER,data_index TEXT)")
        with sqlite3.connect(self.hardlink) as c:
            c.execute("CREATE TABLE dir2id(username TEXT)")
            c.execute("INSERT INTO dir2id(rowid,username) VALUES(1,'2026-11')")
            c.execute("CREATE TABLE file_hardlink_info_v4(md5 TEXT,file_name TEXT,file_size INTEGER,dir1 INTEGER,dir2 INTEGER,type INTEGER)")

    def add(self, chat="friend", sent=False, kind="file", server=None, title="report.txt", content=None, quality="complete-compressed", resource_status=1):
        local = self.next
        self.next += 1
        sender = self.account if sent else "friend"
        server = local * 100 if server is None else server
        stamp = 1795700000 + local
        message_type = 3 if kind == "photo" else 49 + (6 << 32)
        table = "Msg_" + hashlib.md5(chat.encode()).hexdigest()
        payload = content or (png(color=local) if kind == "photo" else b"synthetic file " + str(local).encode())
        md5 = hashlib.md5(payload).hexdigest()
        packed = b""
        if kind == "file":
            body = '<msg><appmsg><type>6</type><title>' + title + '</title><appattach><totallen>' + str(len(payload)) + '</totallen></appattach><md5>' + md5 + '</md5></appmsg></msg>'
            folder = self.root / "msg/file/2026-11"
            folder.mkdir(parents=True, exist_ok=True)
            path = folder / ("file-" + str(local) + ".txt")
            path.write_bytes(payload)
            with sqlite3.connect(self.hardlink) as c:
                c.execute("INSERT INTO file_hardlink_info_v4 VALUES(?,?,?,?,?,?)", (md5, path.name, len(payload), 1, 0, 1))
            resource_type, resource_size = 2031619, len(payload)
        else:
            resource_md5 = hashlib.md5(("resource" + str(local)).encode()).hexdigest()
            packed = b"\x12\x22\x0a\x20" + resource_md5.encode()
            suffix, resource_type, attr = {"original": ("_h", 65537, "hdlength"), "complete-compressed": ("", 131073, "length"), "preview": ("_t", 262145, "cdnthumblength")}[quality]
            body = '<msg><img md5="' + md5 + '" ' + attr + '="' + str(len(payload)) + '"/></msg>'
            folder = self.root / "msg/attach" / hashlib.md5(chat.encode()).hexdigest() / "2026-11/Img"
            folder.mkdir(parents=True, exist_ok=True)
            path = folder / (resource_md5 + suffix + ".dat")
            path.write_bytes(cache(payload, self.material))
            resource_size = path.stat().st_size
        with sqlite3.connect(self.message) as c:
            c.execute('CREATE TABLE IF NOT EXISTS "' + table + '"(local_id INTEGER,server_id INTEGER,local_type INTEGER,real_sender_id INTEGER,create_time INTEGER,message_content TEXT,WCDB_CT_message_content INTEGER)')
            c.execute('INSERT INTO "' + table + '" VALUES(?,?,?,?,?,?,0)', (local, server, message_type, self.names[sender], stamp, body))
        with sqlite3.connect(self.resource) as c:
            c.execute("INSERT INTO MessageResourceInfo VALUES(?,?,?,?,?,?,?,?)", (local, self.names[chat], self.names[sender], local, server, message_type, stamp, packed))
            c.execute("INSERT INTO MessageResourceDetail VALUES(?,?,?,?,?)", (local, resource_type, resource_size, resource_status, "0"))
        return path

    def read(self, **kwargs):
        return read_attachments([self.message], self.account, self.root, self.resource, self.hardlink,
                                shard_epochs={"message_0.db": "a" * 64}, image_material=self.material, **kwargs)


class AttachmentReaderTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.parent = Path(self.temp.name)
        self.fixture = AttachmentFixture(self.parent)

    def tearDown(self):
        self.temp.cleanup()

    def test_matrix_directions_and_groups(self):
        for chat in ("friend", "room@chatroom"):
            for sent in (False, True):
                for kind in ("file", "photo"):
                    self.fixture.add(chat, sent, kind)
        result = self.fixture.read()
        self.assertEqual(8, len(result["items"]))
        self.assertTrue(result["complete"])
        for event, resource in result["items"]:
            self.assertIsNotNone(resource)
            self.assertEqual("friend" if event["direction"] == "received" else self.fixture.account, event["sender_id"])
            expected = "room@chatroom" if event["conversation_type"] == "group" else "friend" if event["direction"] == "sent" else self.fixture.account
            self.assertEqual(expected, event["recipient_id"])
            self.assertNotIn("path", event)

    def test_image_sent_as_file_retains_file_event(self):
        self.fixture.add(kind="file", title="photo.png", content=png())
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("file", event["kind"])
        self.assertEqual(".png", resource["extension"])
        self.assertNotIn("decoder", resource)

    def test_identical_content_distinct_events(self):
        for chat in ("friend", "room@chatroom"):
            self.fixture.add(chat=chat, content=b"same")
        result = self.fixture.read()
        self.assertEqual(2, len({event["message_id"] for event, _ in result["items"]}))

    def test_preview_is_not_full_success(self):
        self.fixture.add(kind="photo", quality="preview")
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("preview_only", event["status"])
        self.assertEqual("preview", resource["quality"])

    def test_download_incomplete_rejects_existing_cache(self):
        self.fixture.add(kind="photo", resource_status=0)
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("pending", event["status"])
        self.assertIsNone(resource)

    def test_file_missing_retains_event(self):
        self.fixture.add().unlink()
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("missing", event["status"])
        self.assertIsNone(resource)

    def test_supported_and_unsupported_versions(self):
        self.fixture.add()
        for version in ("4.2.0.53", "4.2.1.56", "4.2.1.57", "4.2.2.99"):
            with self.subTest(version=version):
                result = self.fixture.read(version=version)
                self.assertEqual(len(result["items"]), 1)
        for bad_version in ("3.9.10.27", "0.0.0.0", "invalid", ""):
            with self.subTest(bad_version=bad_version):
                with self.assertRaisesRegex(BackupError, "UNSUPPORTED_VERSION"):
                    self.fixture.read(version=bad_version)

    def test_wrong_account_root(self):
        with self.assertRaisesRegex(BackupError, "ACCOUNT_MISMATCH"):
            read_attachments([], "another", self.fixture.root, self.fixture.resource, self.fixture.hardlink)

    def test_missing_resource_snapshot_explicit(self):
        with self.assertRaisesRegex(BackupError, "ATTACHMENT_RESOURCE_SNAPSHOT_UNAVAILABLE"):
            read_attachments([], self.fixture.account, self.fixture.root, None, self.fixture.hardlink)

    def test_identical_resource_index_duplicates_collapse(self):
        self.fixture.add()
        with sqlite3.connect(self.fixture.resource) as c:
            c.execute("INSERT INTO MessageResourceInfo SELECT * FROM MessageResourceInfo")
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("discovered", event["status"])
        self.assertIsNotNone(resource)

    def test_equivalent_resource_rows_with_distinct_index_ids_collapse(self):
        self.fixture.add(kind="photo")
        with sqlite3.connect(self.fixture.resource) as c:
            c.execute("INSERT INTO MessageResourceInfo SELECT message_id+100,chat_id,sender_id,message_local_id+100,message_svr_id,message_local_type,message_create_time,packed_info FROM MessageResourceInfo")
            c.execute("INSERT INTO MessageResourceDetail SELECT message_id+100,type,size,status,data_index FROM MessageResourceDetail")
        self.assertIsNotNone(self.fixture.read()["items"][0][1])

    def test_identical_resource_detail_duplicates_collapse(self):
        self.fixture.add(kind="photo")
        with sqlite3.connect(self.fixture.resource) as c:
            c.execute("INSERT INTO MessageResourceDetail SELECT * FROM MessageResourceDetail")
        self.assertIsNotNone(self.fixture.read()["items"][0][1])

    def test_conflicting_resource_semantics_reject_both_orders(self):
        self.fixture.add(kind="photo")
        with sqlite3.connect(self.fixture.resource) as c:
            c.execute("INSERT INTO MessageResourceInfo SELECT message_id+100,chat_id,sender_id,message_local_id,message_svr_id,message_local_type,message_create_time,packed_info FROM MessageResourceInfo")
            c.execute("INSERT INTO MessageResourceDetail SELECT message_id+100,type,size,status,data_index FROM MessageResourceDetail")
            for column,value in (("size",1),("status",0),("type",65537),("data_index","1")):
                original=c.execute('SELECT '+column+' FROM MessageResourceDetail WHERE message_id=101').fetchone()[0]
                c.execute('UPDATE MessageResourceDetail SET '+column+'=? WHERE message_id=101',(value,))
                c.commit()
                for reverse in (False,True):
                    with self.subTest(column=column,reverse=reverse):
                        if reverse:
                            rows=c.execute("SELECT * FROM MessageResourceInfo ORDER BY rowid DESC").fetchall()
                            c.execute("DELETE FROM MessageResourceInfo")
                            c.executemany("INSERT INTO MessageResourceInfo VALUES(?,?,?,?,?,?,?,?)",rows)
                            c.commit()
                        event,resource=self.fixture.read()["items"][0]
                        self.assertEqual("ambiguous",event["status"])
                        self.assertIsNone(resource)
                c.execute('UPDATE MessageResourceDetail SET '+column+'=? WHERE message_id=101',(original,))
                c.commit()
            c.execute("UPDATE MessageResourceInfo SET packed_info=? WHERE message_id=101",(b'\x12\x22\x0a\x20'+b'0'*32,))
        self.assertIsNone(self.fixture.read()["items"][0][1])

    def test_unsafe_source_filename_rejected(self):
        self.fixture.add()
        with sqlite3.connect(self.fixture.hardlink) as c:
            c.execute("UPDATE file_hardlink_info_v4 SET file_name='../outside.txt'")
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("UNSAFE_PATH", event["error_code"])
        self.assertIsNone(resource)

    def test_wrong_sender_resource_rejected(self):
        self.fixture.add()
        with sqlite3.connect(self.fixture.resource) as c:
            c.execute("UPDATE MessageResourceInfo SET sender_id=1")
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("ambiguous", event["status"])
        self.assertIsNone(resource)

    def test_resource_fingerprint_not_arbitrary_hex(self):
        self.assertIsNone(resource_digest(b"wrong" + b"a" * 32))
        self.assertIsNone(resource_digest(b"\x12\x22\x0a\x20" + b"g" * 32))
        self.assertEqual("a" * 32, resource_digest(b"\x12\x22\x0a\x20" + b"a" * 32))

    def test_link_and_quote_not_file(self):
        self.assertIsNone(parse_attachment("<msg><appmsg><type>57</type><title>reply</title></appmsg></msg>", 49 + (57 << 32)))
        self.assertIsNone(parse_attachment("<!DOCTYPE msg><msg><img/></msg>", 3))

    def test_local_epoch_changes_identity(self):
        self.fixture.add(server=0)
        first = self.fixture.read()["items"][0][0]
        other = read_attachments([self.fixture.message], self.fixture.account, self.fixture.root, self.fixture.resource,
                                 self.fixture.hardlink, shard_epochs={"message_0.db": "b" * 64}, image_material=self.fixture.material)["items"][0][0]
        self.assertNotEqual(first["identity_scope"], other["identity_scope"])

    def test_conflict_stays_latched_after_third_duplicate(self):
        self.fixture.add(server=100)
        table = "Msg_" + hashlib.md5(b"friend").hexdigest()
        with sqlite3.connect(self.fixture.message) as c:
            original = c.execute('SELECT * FROM "' + table + '"').fetchone()
            changed = list(original)
            changed[5] = changed[5].replace("report.txt", "other.txt")
            c.execute('INSERT INTO "' + table + '" VALUES(?,?,?,?,?,?,?)', changed)
            c.execute('INSERT INTO "' + table + '" VALUES(?,?,?,?,?,?,?)', original)
        result = self.fixture.read()
        self.assertEqual(1, len(result["items"]))
        event, resource = result["items"][0]
        self.assertEqual("MESSAGE_IDENTITY_CONFLICT", event["error_code"])
        self.assertIsNone(resource)

    def test_conflict_latched_across_shard_order(self):
        self.fixture.add(server=100)
        other = self.parent / "message_1.db"
        shutil.copyfile(self.fixture.message, other)
        table = "Msg_" + hashlib.md5(b"friend").hexdigest()
        with sqlite3.connect(other) as c:
            c.execute('UPDATE "' + table + '" SET message_content=replace(message_content,?,?)', ("report.txt", "changed.txt"))
        for paths in ([self.fixture.message, other, self.fixture.message], [other, self.fixture.message, other]):
            with self.subTest(order=paths[0].name):
                result = read_attachments(paths, self.fixture.account, self.fixture.root, self.fixture.resource,
                                          self.fixture.hardlink, image_material=self.fixture.material)
                self.assertEqual(1, len(result["items"]))
                self.assertEqual("MESSAGE_IDENTITY_CONFLICT", result["items"][0][0]["error_code"])
                self.assertIsNone(result["items"][0][1])

    def test_duplicate_image_identical_copies_safe(self):
        path = self.fixture.add(kind="photo")
        other = path.parent.parent.parent / "2026-10/Img" / path.name
        other.parent.mkdir(parents=True)
        other.write_bytes(path.read_bytes())
        self.assertIsNotNone(self.fixture.read()["items"][0][1])

    def test_duplicate_image_different_bytes_ambiguous(self):
        path = self.fixture.add(kind="photo")
        other = path.parent.parent.parent / "2026-10/Img" / path.name
        other.parent.mkdir(parents=True)
        data = bytearray(path.read_bytes())
        data[-1] ^= 1
        other.write_bytes(data)
        event, resource = self.fixture.read()["items"][0]
        self.assertEqual("ambiguous", event["status"])
        self.assertIsNone(resource)

    def test_source_link_rejected(self):
        path = self.fixture.add()
        outside = self.parent / "outside"
        path.replace(outside)
        try:
            path.symlink_to(outside)
        except OSError:
            self.skipTest("symlinks unavailable")
        self.assertIsNone(self.fixture.read()["items"][0][1])


class MediaAdapterTests(unittest.TestCase):
    def test_v2_round_trip(self):
        material = (b"0123456789abcdef", 123)
        for aes_size in (16, 31, 32, 48):
            data = png()
            result = io.BytesIO()
            decode_v2(io.BytesIO(cache(data, material, aes_size)), result, material)
            self.assertEqual(data, result.getvalue())

    def test_padding_corruption_rejected(self):
        material = (b"0123456789abcdef", 123)
        data = bytearray(cache(png(), material))
        data[62] ^= 1
        with self.assertRaisesRegex(BackupError, "IMAGE_DECODE_FAILED"):
            decode_v2(io.BytesIO(data), io.BytesIO(), material)

    def test_v2_header_overlap_rejected(self):
        with self.assertRaisesRegex(BackupError, "IMAGE_CACHE_INCOMPLETE"):
            _v2_layout(V2_MAGIC + struct.pack("<II", 1024, 100) + b"\0", 200)

    def test_v2_cancel(self):
        with self.assertRaisesRegex(BackupError, "CANCELLED"):
            decode_v2(io.BytesIO(), io.BytesIO(), None, lambda: True)

    def test_png_crc_and_decode_validation(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "image.partial"
            path.write_bytes(png())
            self.assertTrue(validate_image(path))
            data = bytearray(path.read_bytes())
            data[-1] ^= 1
            path.write_bytes(data)
            self.assertFalse(validate_image(path))

    def test_png_truncation(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "image.png"
            path.write_bytes(png()[:-7])
            self.assertFalse(validate_image(path))

    def test_derive_requires_authenticated_account_and_three_templates(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp) / "account_a"
            root.mkdir()
            with self.assertRaisesRegex(BackupError, "ACCOUNT_MISMATCH"):
                derive_image_material("account_b", root, [])
            self.assertIsNone(derive_image_material("account_a", root, []))

    def test_wxgf_rejects_unknown_layout_and_huge_dimensions(self):
        for variant, width, height in ((17, 100, 100), (19, 65535, 65535)):
            value = bytearray(40)
            value[:4] = b"wxgf"
            value[4] = variant
            struct.pack_into(">HH", value, 7, width, height)
            with self.assertRaises(BackupError):
                wxgf_layout(bytes(value))

    def test_wxgf_alpha_requires_two_full_planes(self):
        value = bytearray(40)
        value[:4] = b"wxgf"
        value[4] = 18
        struct.pack_into(">HH", value, 7, 100, 100)
        plane = b"".join(b"\0\0\0\1" + bytes([kind << 1, 1, 0x80]) for kind in (32, 33, 34, 19))
        with self.assertRaises(BackupError):
            wxgf_layout(bytes(value) + plane)
        width, height, planes = wxgf_layout(bytes(value) + plane * 2)
        self.assertEqual((100, 100, 2), (width, height, len(planes)))


class WxgfConversionTests(unittest.TestCase):
    def test_wxgf_size_limit_before_decoding_or_buffering(self):
        with patch("wxgf_decoder.decode_v2") as decoder:
            with self.assertRaisesRegex(BackupError, "WXGF_SIZE_UNSUPPORTED"):
                wxgf_photo_decoder(None, None, MAX_WXGF + 1)
            for value in (True, 0, -1, None):
                with self.assertRaisesRegex(BackupError, "IMAGE_CACHE_INCOMPLETE"):
                    wxgf_photo_decoder(None, None, value)
            decoder.assert_not_called()

    def test_wxgf_buffer_cannot_exceed_declared_size(self):
        def overrun(source, target, material, cancel):
            target.write(b"x" * 32)
            target.write(b"x")
        with patch("wxgf_decoder.decode_v2", side_effect=overrun), patch("wxgf_decoder.convert_wxgf") as converter:
            decode = wxgf_photo_decoder(None, None, 32)
            with self.assertRaisesRegex(BackupError, "IMAGE_CACHE_INCOMPLETE"):
                decode(io.BytesIO(), io.BytesIO())
            converter.assert_not_called()

    @staticmethod
    def wrapped(variant=19, width=127, height=127, extra=b""):
        header = bytearray(40)
        header[:4] = b"wxgf"
        header[4] = variant
        struct.pack_into(">HH", header, 7, width, height)
        fixtures = Path(__file__).parent / "fixtures"
        color = (fixtures / "synthetic-color.hevc").read_bytes()
        alpha = (fixtures / "synthetic-alpha.hevc").read_bytes()
        return bytes(header) + (alpha if variant == 18 else b"") + color + extra

    def test_multiframe_rejected_before_converter(self):
        # A second first-slice VCL NAL is another picture, even without a
        # repeated VPS. The old first-frame conversion would truncate this.
        with self.assertRaisesRegex(BackupError, "WXGF_MULTIFRAME_UNSUPPORTED"):
            wxgf_layout(self.wrapped(extra=b"\0\0\0\1\x02\x01\x80"))

    def test_multiple_png_output_rejected(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "frames.png"
            path.write_bytes(png() + png())
            self.assertFalse(_single_png(path))
            path.write_bytes(png())
            self.assertTrue(_single_png(path))

    def test_real_synthetic_conversion_both_variants_and_cleanup(self):
        executable = default_ffmpeg_path()
        if executable is None:
            self.skipTest("prepared FFmpeg runtime unavailable")
        for variant in (18, 19):
            with self.subTest(variant=variant), tempfile.TemporaryDirectory() as temp:
                output = io.BytesIO()
                convert_wxgf(self.wrapped(variant), output, executable, work_parent=temp)
                value = output.getvalue()
                self.assertEqual((127, 127), struct.unpack_from(">II", value, 16))
                self.assertEqual(6 if variant == 18 else 2, value[25])
                self.assertEqual([], list(Path(temp).iterdir()))
                # Decode PNG scanlines in-process and verify synthetic color
                # and alpha. This does not depend on inspecting real photos.
                chunks, offset = [], 8
                while offset < len(value):
                    length, kind = struct.unpack_from(">I4s", value, offset)
                    if kind == b"IDAT":
                        chunks.append(value[offset + 8:offset + 8 + length])
                    offset += length + 12
                raw = zlib.decompress(b"".join(chunks))
                self.assertIn(raw[0], (0, 1, 2, 3, 4))
                self.assertGreater(raw[1], 200)
                self.assertLess(raw[2], 30)
                self.assertLess(raw[3], 30)
                if variant == 18:
                    self.assertTrue(110 <= raw[4] <= 145)

    def test_cancelled_conversion_cleans_temp(self):
        executable = default_ffmpeg_path()
        if executable is None:
            self.skipTest("prepared FFmpeg runtime unavailable")
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaisesRegex(BackupError, "CANCELLED"):
                convert_wxgf(self.wrapped(), io.BytesIO(), executable, lambda: True, temp)
            self.assertEqual([], list(Path(temp).iterdir()))


if __name__ == "__main__":
    unittest.main()
