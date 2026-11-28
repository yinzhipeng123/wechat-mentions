"""Opt-in bounded packaged backup acceptance; anonymous metrics only.

Default invocation is a plan only. --run-live is required for real source reads.
Each selected account uses forceFullScan/maxItems; the worker performs source
metadata discovery but copies at most the requested event count. Successful
authorized backups remain in the configured backup folder. No process is killed.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import queue
import re
import struct
import subprocess
import sys
import tempfile
import threading
import time
import zlib

from manual_worker_lifecycle import verified_config, work_directories


STAGES = {"snapshot", "backup", "attachments", "reading", "scan", "probe", "validating"}
MAX_RECORDS = 5000
MAX_VERIFY_BYTES = 64 * 1024 * 1024


class SmokeError(Exception):
    pass


def require(value, code):
    if not value:
        raise SmokeError(code)


def safe_code(value):
    return value if isinstance(value, str) and re.fullmatch(r"[A-Z_]{1,64}", value) else "SMOKE_FAILED"


def emit(**values):
    print(json.dumps(values, sort_keys=True), flush=True)


def run_worker(executable, request, cancel_stage=None):
    """Keep stdin open through completion; cancellation always waits for cleanup."""
    work = Path(os.environ["LOCALAPPDATA"]) / "WechatMentions" / "work"
    baseline = work_directories(work)
    created = set()
    started = time.monotonic()
    events = queue.Queue()
    process = subprocess.Popen(
        [str(executable)], cwd=executable.parent, stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True,
        encoding="utf-8", errors="strict", creationflags=subprocess.CREATE_NO_WINDOW,
    )

    def consume():
        try:
            for line in process.stdout:
                try:
                    message = json.loads(line)
                    require(isinstance(message, dict), "PROTOCOL_FAILED")
                    events.put(message)
                except (ValueError, SmokeError):
                    events.put({"type": "error", "code": "PROTOCOL_FAILED"})
        except (OSError, UnicodeError):
            events.put({"type": "error", "code": "PROTOCOL_FAILED"})
        finally:
            events.put({"type": "closed"})

    reader = threading.Thread(target=consume, daemon=True)
    reader.start()
    cancel_sent = False
    interrupted = False
    result = None
    error_code = None
    stage = None
    max_progress = 0
    last_report = started

    def cancel():
        nonlocal cancel_sent
        if not cancel_sent:
            try:
                process.stdin.write("cancel\n")
                process.stdin.flush()
            except (OSError, ValueError):
                pass
            cancel_sent = True

    try:
        process.stdin.write(json.dumps(request) + "\n")
        process.stdin.flush()
        closed = False
        while not closed:
            try:
                try:
                    message = events.get(timeout=0.1)
                except queue.Empty:
                    message = {}
                kind = message.get("type")
                if kind == "progress":
                    raw_stage = message.get("stage")
                    stage = raw_stage if raw_stage in STAGES else "other"
                    if stage == "backup":
                        current = message.get("current")
                        if isinstance(current, int) and not isinstance(current, bool):
                            max_progress = max(max_progress, current)
                    if stage == cancel_stage:
                        cancel()
                elif kind in ("error", "cancelled"):
                    error_code = safe_code(message.get("code"))
                    cancel()
                elif kind == request["action"]:
                    result = message
                elif kind == "closed":
                    closed = True
                created.update(work_directories(work) - baseline)
                now = time.monotonic()
                if now - started > 900:
                    error_code = "SMOKE_TIMEOUT"
                    cancel()
                if now - last_report >= 30:
                    emit(stage=stage or "waiting", elapsedSeconds=round(now - started, 1), cancellationSent=cancel_sent)
                    last_report = now
            except KeyboardInterrupt:
                interrupted = True
                error_code = "CANCELLED"
                cancel()
        exit_code = process.wait()
    finally:
        if process.poll() is None:
            cancel()
        try:
            process.stdin.close()
        except OSError:
            pass
        # The consumer continues draining stdout while cleanup completes. Never
        # release the source to another scan until the owned worker has exited.
        process.wait()
        reader.join()
        process.stdout.close()
    remaining = {path for path in created if path.exists()} | (work_directories(work) - baseline)
    metrics = dict(elapsedSeconds=round(time.monotonic() - started, 2),
                   newWorkDirectories=len(created), remainingWorkDirectories=len(remaining),
                   helperExited=True, cancellationSent=cancel_sent, backupProgress=max_progress)
    require(not remaining, "CLEANUP_INCOMPLETE")
    if cancel_stage is not None or interrupted:
        require(cancel_sent and error_code == "CANCELLED" and exit_code == 3 and result is None, "CANCELLATION_UNVERIFIED")
        return None, metrics
    require(error_code is None, error_code or "WORKER_FAILED")
    require(exit_code == 0 and result is not None, "WORKER_FAILED")
    return result, metrics


def completed_records(executable, root, account):
    result = {}
    page = 1
    while True:
        response, _ = run_worker(executable, {
            "action": "backup_query", "backupRoot": str(root), "accountId": account,
            "filters": {"status": "backed_up"}, "page": page, "pageSize": 500,
        })
        data = response.get("page") or {}
        require(isinstance(data.get("total"), int) and data["total"] <= MAX_RECORDS, "EXISTING_SAMPLE_TOO_LARGE")
        require(not data.get("failures"), "MANIFEST_UNAVAILABLE")
        for row in data.get("records", []):
            require(row.get("account_id") == account, "BACKUP_ACCOUNT_LEAK")
            require(row.get("status") == "backed_up", "BACKUP_QUERY_INVALID")
            result[row["event_id"]] = row
        if page >= data.get("pages", 0):
            break
        page += 1
    return result


def checked_copy(root, row):
    root = root.resolve(strict=True)
    folder = Path(row.get("account_folder", ""))
    relative = Path(row.get("relative_path", ""))
    require(str(folder) not in ("", ".") and len(folder.parts) == 1 and not folder.is_absolute(), "BACKUP_PATH_INVALID")
    require(str(relative) not in ("", ".") and not relative.is_absolute() and ".." not in relative.parts, "BACKUP_PATH_INVALID")
    path = root / folder / relative
    for item in (path, *path.parents):
        info = item.lstat()
        require(not getattr(info, "st_file_attributes", 0) & 0x400 and not item.is_symlink(), "BACKUP_PATH_UNSAFE")
        if item == root:
            break
    require(path.resolve(strict=True).is_relative_to(root), "BACKUP_PATH_UNSAFE")
    return path


def verify_copy(root, row):
    path = checked_copy(root, row)
    before = path.stat()
    require(before.st_size == row.get("size"), "BACKUP_SIZE_MISMATCH")
    if before.st_size > MAX_VERIFY_BYTES:
        return None
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(block)
    require(digest.hexdigest() == row.get("sha256"), "BACKUP_HASH_MISMATCH")
    after = path.stat()
    require((before.st_size, before.st_mtime_ns) == (after.st_size, after.st_mtime_ns), "BACKUP_CHANGED_DURING_CHECK")
    return path


def independent_photo_decode(paths):
    if not paths:
        return 0, 0
    # Windows GDI+ is independent of both the frozen adapter and bundled FFmpeg.
    # Feed backup paths on stdin, suppress all details, never launch attachments.
    command = r"""
Add-Type -AssemblyName System.Drawing
$items = [Console]::In.ReadToEnd() | ConvertFrom-Json
$passed = 0
$unsupported = 0
foreach ($item in $items) {
    $image = $null
    $copy = $null
    $graphics = $null
    try {
        $image = [Drawing.Image]::FromFile([string]$item)
        if (([long]$image.Width * $image.Height) -gt 40000000) { throw 'bounded' }
        $copy = New-Object Drawing.Bitmap $image.Width, $image.Height
        $graphics = [Drawing.Graphics]::FromImage($copy)
        $graphics.DrawImage($image, 0, 0, $image.Width, $image.Height)
        $passed++
    } catch { $unsupported++ }
    finally {
        if ($graphics) { $graphics.Dispose() }
        if ($copy) { $copy.Dispose() }
        if ($image) { $image.Dispose() }
    }
}
ConvertTo-Json -Compress @{ passed=$passed; unsupported=$unsupported }
"""
    process = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
        input=json.dumps([str(path) for path in paths]), capture_output=True, text=True,
        encoding="utf-8", errors="replace", creationflags=subprocess.CREATE_NO_WINDOW, check=False,
    )
    require(process.returncode == 0, "INDEPENDENT_DECODER_FAILED")
    data = json.loads(process.stdout)
    require(data["passed"] + data["unsupported"] == len(paths), "INDEPENDENT_DECODER_FAILED")
    return data["passed"], data["unsupported"]


def packaged_ffmpeg_decode(executable, paths):
    require(executable.is_file(), "PACKAGED_FFMPEG_MISSING")
    passed = 0
    for path in paths:
        with path.open("rb") as source:
            process = subprocess.run(
                [str(executable), "-nostdin", "-hide_banner", "-v", "error", "-i", "pipe:0", "-f", "null", "-"],
                stdin=source, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                creationflags=subprocess.CREATE_NO_WINDOW, check=False,
            )
        require(process.returncode == 0, "PACKAGED_FFMPEG_DECODE_FAILED")
        passed += 1
    return passed


def frozen_modules(executable):
    viewer = Path(sys.executable).parent / "pyi-archive_viewer.exe"
    if not viewer.is_file():
        return None
    process = subprocess.run([str(viewer), "-l", "-r", str(executable)], capture_output=True,
                             creationflags=subprocess.CREATE_NO_WINDOW, check=False)
    require(process.returncode == 0, "FROZEN_ARCHIVE_INSPECTION_FAILED")
    return all(name in process.stdout for name in (b"attachment_reader", b"image_validation", b"wxgf_decoder", b"backup_engine", b"backup_store"))


def validate_limited_summary(summary, account, limit):
    require(isinstance(summary, dict) and summary.get("accountId") == account, "BACKUP_ACCOUNT_BINDING_FAILED")
    processed, available = summary.get("scanned"), summary.get("totalAvailable")
    require(isinstance(processed, int) and isinstance(available, int) and 0 <= processed <= limit and processed <= available, "SCAN_LIMIT_INVALID")
    require(summary.get("limitedScan") == (available > limit), "SCAN_LIMIT_FLAG_INVALID")
    require(processed == min(limit, available), "SCAN_LIMIT_COUNT_INVALID")
    require(not summary.get("usedCache"), "FORCED_SCAN_USED_CACHE")
    if summary.get("limitedScan"):
        require(summary.get("sourceComplete") is False, "LIMITED_SCAN_MARKED_COMPLETE")
    return processed, available


def run_live(args):
    executable = (args.release / "reader" / "WechatMentions.Reader.exe").resolve(strict=True)
    module_check = frozen_modules(executable)
    require(module_check is not False, "FROZEN_MODULE_MISSING")
    emit(frozenAttachmentModules="verified" if module_check else "UNVERIFIED_VIEWER_UNAVAILABLE")
    config = verified_config(args.root)
    catalog, _ = run_worker(executable, {"action": "accounts", "root": config["root"]})
    accounts = catalog.get("accounts") or []
    require(len(accounts) >= 2, "TWO_ACCOUNTS_REQUIRED")
    selected = list(enumerate(accounts, 1)) if args.account_index == "all" else [(int(args.account_index), accounts[int(args.account_index) - 1])]
    for index, account in selected:
        identity = account["id"]
        before = completed_records(executable, args.backup_root, identity)
        request = dict(config, action="backup_scan", accountId=identity,
                       backupRoot=str(args.backup_root), forceFullScan=True, maxItems=args.max_items)
        response, metrics = run_worker(executable, request, args.cancel_stage)
        if args.cancel_stage:
            emit(accountIndex=index, limited=True, cancelledAt=args.cancel_stage, passed=True, **metrics)
            continue
        summary = response.get("summary")
        processed, available = validate_limited_summary(summary, identity, args.max_items)
        # Preserve the bounded worker's anonymous result even if a subsequent
        # independent decoder exposes a verification or test-harness problem.
        emit(accountIndex=index, limited=bool(summary["limitedScan"]), limit=args.max_items,
             processed=processed, available=available, scanPassed=True, **metrics)
        after = completed_records(executable, args.backup_root, identity)
        new = [row for key, row in after.items() if key not in before or
               (row.get("sha256"), row.get("relative_path")) != (before[key].get("sha256"), before[key].get("relative_path"))]
        require(len(new) <= args.max_items, "COPY_LIMIT_EXCEEDED")
        verified_files = verified_photos = skipped = 0
        photos = []
        for row in new:
            path = verify_copy(args.backup_root, row)
            if path is None:
                skipped += 1
            elif row.get("kind") == "photo":
                verified_photos += 1
                photos.append(path)
            else:
                verified_files += 1
        existing_photos = []
        if not photos:
            for row in after.values():
                if row.get("kind") == "photo":
                    path = verify_copy(args.backup_root, row)
                    if path is not None:
                        existing_photos.append(path)
                if len(existing_photos) >= 8:
                    break
        decoded, unsupported = independent_photo_decode(photos or existing_photos)
        ffmpeg = packaged_ffmpeg_decode(executable.parent / "ffmpeg" / "ffmpeg.exe", photos or existing_photos)
        emit(accountIndex=index, limited=bool(summary["limitedScan"]), limit=args.max_items,
             processed=processed, available=available, newSuccessfulCopies=len(new),
             newFileHashesVerified=verified_files, newPhotoHashesVerified=verified_photos,
             oversizedVerificationSkipped=skipped, independentPhotosDecoded=decoded,
             independentPhotosUnsupported=unsupported, packagedFfmpegPhotosDecoded=ffmpeg,
             existingPhotoFallback=len(existing_photos),
             frozenCopyPhotoSample="verified" if verified_photos else "UNVERIFIED_NO_NEW_PHOTO",
             successfulBackupsRetained=True, passed=True, **metrics)
    return 0


def self_test():
    count = 0
    valid = {"accountId": "synthetic", "scanned": 2, "totalAvailable": 5, "limitedScan": True, "sourceComplete": False, "usedCache": False}
    require(validate_limited_summary(valid, "synthetic", 2) == (2, 5), "SELF_TEST_FAILED")
    count += 1
    for change in ({"scanned": 3}, {"limitedScan": False}, {"sourceComplete": True}, {"accountId": "other"}, {"usedCache": True}):
        try:
            validate_limited_summary(dict(valid, **change), "synthetic", 2)
            raise AssertionError()
        except SmokeError:
            count += 1
    with tempfile.TemporaryDirectory(prefix="WechatMentionsPackagedSmoke-") as temporary:
        root = Path(temporary)
        folder = root / "synthetic"
        folder.mkdir()
        path = folder / "synthetic.png"
        def chunk(kind, body):
            return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
        body = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(b"\x00\x20\x40\x60")) + chunk(b"IEND", b"")
        path.write_bytes(body)
        row = {"account_folder": "synthetic", "relative_path": "synthetic.png", "size": len(body), "sha256": hashlib.sha256(body).hexdigest()}
        require(verify_copy(root, row) == path, "SELF_TEST_FAILED")
        count += 1
        require(independent_photo_decode([path]) == (1, 0), "SELF_TEST_FAILED")
        count += 1
        require(independent_photo_decode([path, path]) == (2, 0), "SELF_TEST_FAILED")
        count += 1
        path.write_bytes(body[:-1] + b"x")
        try:
            verify_copy(root, row)
            raise AssertionError()
        except SmokeError:
            count += 1
        try:
            checked_copy(root, dict(row, relative_path="../outside"))
            raise AssertionError()
        except SmokeError:
            count += 1
    emit(selfTestAssertions=count, realDataRead=False, passed=True)
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-live", action="store_true")
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--release", type=Path, default=Path(__file__).resolve().parents[1] / "dist" / "WechatMentions-0.4.0")
    parser.add_argument("--root", type=Path, default=Path("D:/xwechat_files"))
    parser.add_argument("--backup-root", type=Path, default=Path("D:/WeChatMentionsBackup"))
    parser.add_argument("--max-items", type=int, choices=range(1, 101), default=50)
    parser.add_argument("--account-index", choices=("1", "2", "all"), default="all")
    parser.add_argument("--cancel-stage", choices=("snapshot", "attachments"))
    args = parser.parse_args()
    if args.self_test:
        require(not args.run_live, "INCOMPATIBLE_OPTIONS")
        return self_test()
    if not args.run_live:
        emit(planOnly=True, realDataRead=False, maxItemsPerAccount=args.max_items,
             metadataDiscovery="full", copyScope="strictly_limited", accounts=args.account_index,
             cancellationStage=args.cancel_stage, successfulBackupsRetained=True)
        return 0
    return run_live(args)


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        emit(code=safe_code(str(error)) if isinstance(error, SmokeError) else "SMOKE_FAILED", passed=False)
        raise SystemExit(1)
