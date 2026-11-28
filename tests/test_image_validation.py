import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from backup_store import BackupError
from image_validation import strict_decode_image
from wxgf_decoder import default_ffmpeg_path


class StrictImageValidationTests(unittest.TestCase):
    def test_missing_runtime_is_not_success(self):
        with patch("wxgf_decoder.default_ffmpeg_path", return_value=None):
            self.assertFalse(strict_decode_image("unread-input.jpg"))

    def test_cancel_propagates(self):
        with self.assertRaises(BackupError) as caught:
            strict_decode_image("unread-input.jpg", cancel=lambda: True)
        self.assertEqual(caught.exception.code, "CANCELLED")


@unittest.skipIf(default_ffmpeg_path() is None, "bundled FFmpeg runtime unavailable")
class StrictImageRuntimeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.TemporaryDirectory(prefix="synthetic-image-validation-")
        cls.root = Path(cls.folder.name)
        cls.executable = default_ffmpeg_path()
        cls.paths = {}
        for fmt, codec, frames in (("jpeg", "mjpeg", "1"), ("png", "png", "1"), ("gif", "gif", "3"), ("apng", "apng", "3")):
            cls.paths[fmt] = cls.root / ("synthetic." + fmt)
            result = subprocess.run([str(cls.executable), "-hide_banner", "-loglevel", "error",
                                     "-f", "lavfi", "-i", "testsrc2=s=128x128:r=3",
                                     "-frames:v", frames, "-threads", "1", "-c:v", codec,
                                     "-f", fmt if fmt in ("gif", "apng") else "image2pipe",
                                     str(cls.paths[fmt]) if fmt == "apng" else "pipe:1"],
                                    stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                    timeout=15, creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
            if result.returncode or (fmt != "apng" and not result.stdout):
                raise AssertionError("synthetic image encoding failed: " + fmt)
            if fmt != "apng":
                cls.paths[fmt].write_bytes(result.stdout)

    @classmethod
    def tearDownClass(cls):
        cls.folder.cleanup()

    def test_all_supported_formats_decode(self):
        for fmt, path in self.paths.items():
            with self.subTest(format=fmt):
                self.assertTrue(strict_decode_image(path, self.executable))

    def test_animations_decode_all_frames(self):
        import wxgf_decoder
        original = wxgf_decoder._run
        frames = []
        def capture(executable, arguments, data, target, cancel):
            self.assertNotIn("-frames:v", arguments)
            original(executable, arguments, data, target, cancel)
            frames.append(target.frames)
        with patch("wxgf_decoder._run", side_effect=capture):
            self.assertTrue(strict_decode_image(self.paths["gif"], self.executable))
            self.assertTrue(strict_decode_image(self.paths["apng"], self.executable))
        self.assertEqual(frames, [3, 3])

    def test_truncated_and_equal_length_corrupt_jpeg_fail(self):
        good = self.paths["jpeg"].read_bytes()
        boundary = good.index(b"\xff\xda") + 100
        variants = (good[:boundary] + b"\xff\xd9",
                    good[:boundary] + b"\0" * (len(good) - boundary - 2) + b"\xff\xd9")
        self.assertEqual(len(variants[1]), len(good))
        for index, data in enumerate(variants):
            path = self.root / ("corrupt-" + str(index) + ".jpg")
            path.write_bytes(data)
            self.assertFalse(strict_decode_image(path, self.executable))

    def test_jpeg_metadata_trailer_keeps_complete_codestream(self):
        raw = self.paths["jpeg"].read_bytes()
        path = self.root / "trailing-metadata.jpg"
        path.write_bytes(raw + b"synthetic-wechat-metadata-\xff\xd9")
        self.assertTrue(strict_decode_image(path, self.executable))

    def test_jpeg_fake_eoi_in_app_segment_is_not_complete(self):
        path = self.root / "fake-eoi.jpg"
        # APP0 has a marker-looking EOI in its payload, but no SOS/real EOI.
        path.write_bytes(b"\xff\xd8\xff\xe0\x00\x06\xff\xd9ab")
        self.assertFalse(strict_decode_image(path, self.executable))

    def test_truncated_png_and_gif_fail(self):
        for fmt in ("png", "gif"):
            with self.subTest(format=fmt):
                raw = self.paths[fmt].read_bytes()
                path = self.root / ("truncated." + fmt)
                path.write_bytes(raw[:len(raw) // 2])
                self.assertFalse(strict_decode_image(path, self.executable))

    def test_gif_trailing_frame_cannot_hide_after_first(self):
        raw = self.paths["gif"].read_bytes()
        path = self.root / "missing-trailer.gif"
        path.write_bytes(raw[:-1])
        self.assertFalse(strict_decode_image(path, self.executable))

    def test_header_only_receipt_is_not_success(self):
        def no_frames(executable, arguments, data, target, cancel):
            target.write(b"#format: frame checksums\n#hash: SHA256\n")
        with patch("wxgf_decoder._run", side_effect=no_frames):
            self.assertFalse(strict_decode_image(self.paths["png"], self.executable))


if __name__ == "__main__":
    unittest.main()
