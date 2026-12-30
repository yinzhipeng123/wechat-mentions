"""Opt-in packaged-worker lifecycle check; emits anonymous state/counts only.

This invokes the real local reader and never prints records, identities, paths,
keys, process memory, or stderr. It does not alter WeChat's login state or kill
processes. Run manually; unittest discovery does not execute this file.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import queue
import subprocess
import sys
import threading
import time


VERIFIED_VERSIONS = ("4.2.0.53", "4.2.1.56", "4.2.1.57")


def verified_config(root: Path) -> dict:
    # Repeat the desktop launcher's PID/module/version/path checks in the same
    # local session, keeping the resulting configuration entirely in memory.
    command = r"""
$versionRegex = '^(?:[4-9]|[1-9][0-9]+)\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$'
$folderVersionRegex = '^[0-9]+(?:\.[0-9]+){2,3}$'
$items = @(Get-Process -Name Weixin -ErrorAction SilentlyContinue | ForEach-Object {
    try {
        $exe = $_.MainModule.FileName
        if ([IO.Path]::GetFileName($exe) -ine 'Weixin.exe') { return }
        $installation = [IO.Path]::GetDirectoryName($exe).TrimEnd('\') + '\'
        foreach ($module in $_.Modules) {
            if ($module.ModuleName -ine 'Weixin.dll') { continue }
            $dll = $module.FileName
            $fileVersion = ([Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion + '').Trim()
            $folderName = ([IO.DirectoryInfo]([IO.Path]::GetDirectoryName($dll))).Name
            $version = if ($fileVersion -match $versionRegex) { $fileVersion } elseif ($folderName -match $versionRegex) { $folderName } else { $null }
            if (-not $version) { continue }
            if (($folderName -match $folderVersionRegex) -and ($folderName -cne $version)) { continue }
            if (-not $dll.StartsWith($installation, [StringComparison]::OrdinalIgnoreCase)) { continue }
            [pscustomobject]@{ pid = $_.Id; dll = $dll; Started = $_.StartTime.ToUniversalTime().Ticks; version = $version }
            break
        }
    } catch { }
})
$ordered = @($items | Sort-Object Started -Descending)
if ($ordered.Count -eq 0) {
    ConvertTo-Json -Compress -InputObject @()
} else {
    $selectedVersion = $ordered[0].version
    $matched = @($ordered | Where-Object { $_.version -eq $selectedVersion } | Select-Object -First 4 pid, dll, Started)
    ConvertTo-Json -Compress -InputObject ([pscustomobject]@{ version = $selectedVersion; processes = $matched })
}
"""
    completed = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
        capture_output=True, text=True, encoding="utf-8", errors="replace",
        creationflags=subprocess.CREATE_NO_WINDOW, check=False,
    )
    if completed.returncode:
        raise RuntimeError("PROCESS_VERIFICATION_FAILED")
    parsed = json.loads(completed.stdout)
    if not isinstance(parsed, dict) or not parsed.get("processes"):
        raise RuntimeError("NO_VERIFIED_PROCESS")
    if not (root / "all_users" / "config" / "global_config").is_file():
        raise RuntimeError("DATA_ROOT_UNAVAILABLE")
    return {"root": str(root.resolve()), "version": parsed["version"], "processes": parsed["processes"]}


def work_directories(parent: Path) -> set[Path]:
    return {path for path in parent.glob("read-*") if path.is_dir()}


def plaintext_present(directories: set[Path]) -> bool:
    for directory in directories:
        for path in directory.glob("*.db"):
            try:
                if path.stat().st_size >= 4096:
                    return True
            except FileNotFoundError:
                pass
    return False


def run_case(executable: Path, root: Path, mode: str) -> bool:
    config = verified_config(root)
    work_parent = Path(os.environ["LOCALAPPDATA"]) / "WechatMentions" / "work"
    baseline = work_directories(work_parent)
    started = time.monotonic()
    process = subprocess.Popen(
        [str(executable)], cwd=executable.parent, stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True,
        encoding="utf-8", errors="strict", creationflags=subprocess.CREATE_NO_WINDOW,
    )
    events = queue.Queue()

    def read_events():
        try:
            for line in process.stdout:
                message = json.loads(line)
                kind = message.get("type")
                # Only fixed protocol fields are retained. In particular a
                # result's full data payload never enters the event queue.
                if kind == "progress":
                    events.put((kind, message.get("stage")))
                elif kind in ("cancelled", "error"):
                    events.put((kind, message.get("code")))
                elif kind == "result":
                    events.put(("result-suppressed", None))
                del message
        except (ValueError, OSError):
            events.put(("error", "PROTOCOL_FAILED"))
        finally:
            events.put(("closed", None))

    thread = threading.Thread(target=read_events, daemon=True)
    thread.start()
    process.stdin.write(json.dumps(config) + "\n")
    process.stdin.flush()
    del config
    snapshot_seen = False
    saw_plaintext = False
    cancel_sent = False
    cancel_code = None
    suppressed_result = False
    created = set()
    last_stage = None
    # The reader has its own bounded probe. This is a soft cancellation deadline;
    # even on an unexpected delay we never use terminate/kill.
    deadline = started + 900
    while True:
        try:
            kind, value = events.get(timeout=0.1)
        except queue.Empty:
            kind, value = None, None
        if kind == "progress":
            last_stage = value
            if value == "snapshot":
                snapshot_seen = True
        elif kind == "cancelled":
            cancel_code = value
        elif kind == "result-suppressed":
            suppressed_result = True
        elif kind == "error":
            cancel_code = value
        created.update(work_directories(work_parent) - baseline)
        if snapshot_seen and not cancel_sent:
            # Observe only existence/size, never open plaintext. Waiting for a
            # page makes this a cleanup check, not just a pre-snapshot cancel.
            limit = time.monotonic() + 5
            while process.poll() is None and time.monotonic() < limit:
                created.update(work_directories(work_parent) - baseline)
                saw_plaintext = plaintext_present(created)
                if saw_plaintext:
                    break
                time.sleep(0.02)
            if mode == "cancel":
                process.stdin.write("cancel\n")
                process.stdin.flush()
            else:
                process.stdin.close()
            cancel_sent = True
        if not cancel_sent and time.monotonic() > deadline:
            process.stdin.write("cancel\n")
            process.stdin.flush()
            cancel_sent = True
        if kind == "closed":
            break
    exit_code = process.wait()
    thread.join()
    if not process.stdin.closed:
        process.stdin.close()
    process.stdout.close()
    remaining = {path for path in created if path.exists()}
    remaining.update(work_directories(work_parent) - baseline)
    passed = (snapshot_seen and saw_plaintext and cancel_sent and
              cancel_code == "CANCELLED" and exit_code == 3 and
              not suppressed_result and not remaining)
    print(json.dumps({
        "mode": mode, "stage": last_stage, "cancelCode": cancel_code,
        "exitCode": exit_code, "elapsedSeconds": round(time.monotonic() - started, 2),
        "plaintextObserved": saw_plaintext, "newWorkDirectories": len(created),
        "remainingWorkDirectories": len(remaining), "resultSuppressed": suppressed_result,
        "passed": passed,
    }), flush=True)
    return passed


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("cancel", "eof", "both"), default="both")
    parser.add_argument("--root", type=Path, default=Path("D:/xwechat_files"))
    parser.add_argument("--release", type=Path, default=Path(__file__).resolve().parents[1] / "dist/WechatMentions-0.4.0")
    args = parser.parse_args()
    executable = args.release / "reader/WechatMentions.Reader.exe"
    if not executable.is_file():
        raise RuntimeError("HELPER_MISSING")
    modes = ("cancel", "eof") if args.mode == "both" else (args.mode,)
    results = [run_case(executable, args.root, mode) for mode in modes]
    return 0 if all(results) else 1


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        # Never print exception text; it may contain an environment/source path.
        print(json.dumps({"errorType": type(error).__name__, "passed": False}), flush=True)
        raise SystemExit(1)
