"""Sync one GitHub Release and its assets to Gitee via Gitee OpenAPI v5.

Reads configuration from environment variables only; never prints tokens.
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import urllib.error
import urllib.parse
import urllib.request


GITEE_API = "https://gitee.com/api/v5"
GITHUB_API = "https://api.github.com"


def _request_json(method: str, url: str, headers: dict[str, str], payload: dict | None = None):
    data = None
    req_headers = dict(headers)
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req_headers["Content-Type"] = "application/json; charset=utf-8"
    request = urllib.request.Request(url, data=data, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            raw = response.read()
            return response.status, json.loads(raw.decode("utf-8")) if raw else None
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")[:500]
        return exc.code, body


def _gitee_headers(token: str) -> dict[str, str]:
    return {
        "Authorization": f"Bearer {token}",
        "Accept": "application/json",
        "User-Agent": "wechat-mentions-sync",
    }


def _github_headers(token: str) -> dict[str, str]:
    headers = {
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "wechat-mentions-sync",
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    return headers


def fetch_github_release(repo: str, tag: str, token: str) -> dict:
    encoded = urllib.parse.quote(tag, safe="")
    url = f"{GITHUB_API}/repos/{repo}/releases/tags/{encoded}"
    status, data = _request_json("GET", url, _github_headers(token))
    if status != 200 or not isinstance(data, dict):
        raise RuntimeError(f"Failed to fetch GitHub release {tag}: HTTP {status}")
    return data


def ensure_gitee_release(owner: str, repo: str, token: str, release: dict) -> int:
    tag = release["tag_name"]
    name = release.get("name") or tag
    body = release.get("body") or f"Release {tag}"
    prerelease = bool(release.get("prerelease", False))
    target = release.get("target_commitish") or "main"
    headers = _gitee_headers(token)
    encoded_tag = urllib.parse.quote(tag, safe="")
    tag_url = f"{GITEE_API}/repos/{owner}/{repo}/releases/tags/{encoded_tag}"
    status, existing = _request_json("GET", tag_url, headers)
    if status == 200 and isinstance(existing, dict) and existing.get("id"):
        release_id = int(existing["id"])
        patch_url = f"{GITEE_API}/repos/{owner}/{repo}/releases/{release_id}"
        patch_status, patch_data = _request_json(
            "PATCH",
            patch_url,
            headers,
            {"access_token": token, "tag_name": tag, "name": name, "body": body, "prerelease": prerelease},
        )
        if patch_status not in (200, 201):
            raise RuntimeError(f"Failed to update Gitee release {tag}: HTTP {patch_status} {patch_data}")
        print(f"Updated existing Gitee release {tag} (id={release_id})")
        return release_id
    if status not in (200, 404):
        raise RuntimeError(f"Failed to query Gitee release {tag}: HTTP {status} {existing}")

    create_url = f"{GITEE_API}/repos/{owner}/{repo}/releases"
    create_status, created = _request_json(
        "POST",
        create_url,
        headers,
        {
            "access_token": token,
            "tag_name": tag,
            "target_commitish": target,
            "name": name,
            "body": body,
            "prerelease": prerelease,
        },
    )
    if create_status not in (200, 201) or not isinstance(created, dict) or not created.get("id"):
        raise RuntimeError(f"Failed to create Gitee release {tag}: HTTP {create_status} {created}")
    release_id = int(created["id"])
    print(f"Created Gitee release {tag} (id={release_id})")
    return release_id


def list_gitee_attachments(owner: str, repo: str, release_id: int, token: str) -> list[dict]:
    url = f"{GITEE_API}/repos/{owner}/{repo}/releases/{release_id}/attach_files?page=1&per_page=100"
    status, data = _request_json("GET", url, _gitee_headers(token))
    if status != 200 or not isinstance(data, list):
        raise RuntimeError(f"Failed to list Gitee release attachments: HTTP {status} {data}")
    return data


def delete_gitee_attachment(owner: str, repo: str, release_id: int, attach_id: int, token: str) -> None:
    url = f"{GITEE_API}/repos/{owner}/{repo}/releases/{release_id}/attach_files/{attach_id}"
    status, data = _request_json("DELETE", url, _gitee_headers(token))
    if status not in (200, 204):
        raise RuntimeError(f"Failed to delete Gitee attachment {attach_id}: HTTP {status} {data}")


def download_github_asset(asset: dict, destination: Path, github_token: str) -> None:
    url = asset.get("url") or asset.get("browser_download_url")
    cmd = ["curl", "-fsSL", "--retry", "3", "--retry-delay", "5", "-o", str(destination)]
    if asset.get("url"):
        cmd += ["-H", "Accept: application/octet-stream"]
        if github_token:
            cmd += ["-H", f"Authorization: Bearer {github_token}"]
    cmd.append(url)
    subprocess.run(cmd, check=True)


def upload_gitee_asset(owner: str, repo: str, release_id: int, path: Path, token: str) -> None:
    url = f"{GITEE_API}/repos/{owner}/{repo}/releases/{release_id}/attach_files"
    cmd = [
        "curl",
        "-fsS",
        "--retry",
        "3",
        "--retry-delay",
        "5",
        "-X",
        "POST",
        "-H",
        f"Authorization: Bearer {token}",
        "-F",
        f"access_token={token}",
        "-F",
        f"file=@{path}",
        url,
    ]
    result = subprocess.run(cmd, capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"Failed to upload {path.name} to Gitee: exit={result.returncode} {result.stderr[:300]}")


def sync_assets(owner: str, repo: str, release_id: int, assets: list[dict], gitee_token: str, github_token: str) -> None:
    existing = list_gitee_attachments(owner, repo, release_id, gitee_token)
    by_name: dict[str, list[dict]] = {}
    for item in existing:
        if isinstance(item, dict) and item.get("name"):
            by_name.setdefault(item["name"], []).append(item)

    with tempfile.TemporaryDirectory(prefix="gitee-release-sync-") as tmp:
        tmpdir = Path(tmp)
        for asset in assets:
            name = asset["name"]
            expected_size = int(asset.get("size") or 0)
            matches = by_name.get(name, [])
            if len(matches) == 1 and int(matches[0].get("size") or -1) == expected_size:
                print(f"Skipping unchanged asset {name} ({expected_size} bytes)")
                continue
            for old in matches:
                if old.get("id") is not None:
                    print(f"Removing outdated Gitee asset {name} (id={old['id']})")
                    delete_gitee_attachment(owner, repo, release_id, int(old["id"]), gitee_token)
            local_file = tmpdir / Path(name).name
            print(f"Downloading GitHub asset {name} ({expected_size} bytes)...")
            download_github_asset(asset, local_file, github_token)
            actual_size = local_file.stat().st_size
            if expected_size and actual_size != expected_size:
                raise RuntimeError(f"Downloaded size mismatch for {name}: got {actual_size}, expected {expected_size}")
            print(f"Uploading {name} to Gitee release {release_id}...")
            upload_gitee_asset(owner, repo, release_id, local_file, gitee_token)
            print(f"Uploaded {name}")


def main() -> int:
    github_repo = os.environ["GITHUB_REPOSITORY"]
    gitee_owner = os.environ.get("GITEE_OWNER", "yinzhipeng123")
    gitee_repo = os.environ.get("GITEE_REPO", "wechat-mentions")
    gitee_token = os.environ.get("GITEE_TOKEN", "").strip()
    github_token = os.environ.get("GITHUB_TOKEN", "").strip()
    tag = os.environ.get("RELEASE_TAG", "").strip()

    if not gitee_token:
        print("::warning::GITEE_TOKEN secret is not configured; skipping Gitee release sync.")
        return 0
    if not tag:
        print("No release tag specified; nothing to sync.")
        return 0

    release = fetch_github_release(github_repo, tag, github_token)
    if release.get("draft"):
        print(f"Skipping draft GitHub release {tag}.")
        return 0

    release_id = ensure_gitee_release(gitee_owner, gitee_repo, gitee_token, release)
    sync_assets(gitee_owner, gitee_repo, release_id, release.get("assets") or [], gitee_token, github_token)
    print(f"Release {tag} sync to Gitee completed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
