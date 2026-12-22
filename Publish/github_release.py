"""Stage and verify BiliTouch Windows installers and experimental Linux archives."""
import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import ssl
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request

REPOSITORY = "zhongsanZN/BiliTouch"
BASE = "https://api.github.com/repos/" + REPOSITORY


def main():
    parser = argparse.ArgumentParser(description="Stage or publish BiliTouch x64 and ARM64 packages")
    parser.add_argument("--version", required=True)
    parser.add_argument("--setup", type=Path, required=True, help="Path to BiliTouch-<version>-setup.exe (x64)")
    parser.add_argument("--setup-arm64", type=Path, default=None, help="Path to BiliTouch-<version>-setup-arm64.exe (ARM64); defaults to sibling of --setup")
    parser.add_argument("--include-portable", action="store_true", help="Also upload x64 and ARM64 portable zip builds")
    parser.add_argument("--portable", type=Path, default=None, help="Path to BiliTouch-<version>-portable.zip (x64)")
    parser.add_argument("--portable-arm64", type=Path, default=None, help="Path to BiliTouch-<version>-portable-arm64.zip (ARM64)")
    parser.add_argument("--notes", type=Path, required=True)
    parser.add_argument("--linux-dir", type=Path, help="Directory containing manifest-all.json and both Linux archives")
    parser.add_argument("--draft", action="store_true", help="Verify uploads without publishing the release")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:[-.][A-Za-z0-9.-]+)?", args.version):
        parser.error("Invalid version")
    expected_x64 = f"BiliTouch-{args.version}-setup.exe"
    expected_arm64 = f"BiliTouch-{args.version}-setup-arm64.exe"
    if args.setup.name != expected_x64 or not args.setup.is_file():
        parser.error(f"x64 installer must be named {expected_x64}")
    setup_arm64 = args.setup_arm64 or args.setup.with_name(expected_arm64)
    if setup_arm64.name != expected_arm64 or not setup_arm64.is_file():
        parser.error(f"ARM64 installer must be named {expected_arm64} and exist at {setup_arm64}")

    upload_plan = [
        (expected_x64, args.setup),
        (expected_arm64, setup_arm64),
    ]
    if args.include_portable or args.portable or args.portable_arm64:
        expected_port_x64 = f"BiliTouch-{args.version}-portable.zip"
        expected_port_arm64 = f"BiliTouch-{args.version}-portable-arm64.zip"
        port_x64 = args.portable or args.setup.with_name(expected_port_x64)
        port_arm64 = args.portable_arm64 or args.setup.with_name(expected_port_arm64)
        if port_x64.name != expected_port_x64 or not port_x64.is_file():
            parser.error(f"x64 portable zip must be named {expected_port_x64} and exist at {port_x64}")
        if port_arm64.name != expected_port_arm64 or not port_arm64.is_file():
            parser.error(f"ARM64 portable zip must be named {expected_port_arm64} and exist at {port_arm64}")
        upload_plan.append((expected_port_x64, port_x64))
        upload_plan.append((expected_port_arm64, port_arm64))
    notes = args.notes.read_text(encoding="utf-8-sig").strip()
    is_recommended = "推荐更新" in notes
    release_title = f"BiliTouch {args.version} · 推荐更新" if is_recommended else f"BiliTouch {args.version}"
    root = Path(__file__).resolve().parents[1]
    remote = subprocess.check_output(["git", "remote", "get-url", "--push", "origin"], cwd=root, text=True).strip()
    if remote != f"https://github.com/{REPOSITORY}.git":
        raise RuntimeError("Refusing to publish to an unexpected repository")
    tag = "v" + args.version
    subprocess.run(["git", "rev-parse", "--verify", "refs/tags/" + tag], cwd=root, check=True, capture_output=True)
    has_source = (
        subprocess.run(["git", "cat-file", "-e", f"{tag}:BiliTouch.WinUI/BiliTouch.WinUI.csproj"],
                       cwd=root, capture_output=True).returncode == 0
        or subprocess.run(["git", "cat-file", "-e", f"{tag}:BiliTouch/BiliTouch.csproj"],
                          cwd=root, capture_output=True).returncode == 0
    )
    commit = subprocess.check_output(["git", "rev-parse", f"refs/tags/{tag}^{{commit}}"], cwd=root, text=True).strip()
    if args.linux_dir:
        manifest = json.loads((args.linux_dir / "manifest-all.json").read_text(encoding="utf-8"))
        if manifest.get("version") != args.version or any(manifest.get(k) != commit for k in ("win", "source", "linux")):
            parser.error("The Windows source, Linux project and release tag must refer to the same commit")
        for arch in ("x64", "arm64"):
            name = f"BiliTouch-{args.version}-linux-{arch}.tar.gz"
            path = args.linux_dir / name
            with path.open("rb") as f:
                if hashlib.file_digest(f, "sha256").hexdigest() != manifest["files"].get(name):
                    parser.error("Linux archive checksum mismatch: " + name)
            upload_plan.append((name, path))
    elif subprocess.run(["git", "cat-file", "-e", f"{tag}:BiliTouch.Linux.Uno/BiliTouch.Linux.Uno.csproj"],
                        cwd=root, capture_output=True).returncode == 0:
        parser.error("This version includes Linux. Supply --linux-dir with both builds.")
    credential = subprocess.run(["git", "credential", "fill"], input="protocol=https\nhost=github.com\n\n", cwd=root,
                                text=True, capture_output=True, check=True, env={**os.environ, "GIT_TERMINAL_PROMPT": "0", "GCM_INTERACTIVE": "Never"})
    fields = dict(line.split("=", 1) for line in credential.stdout.splitlines() if "=" in line)
    headers = {"Authorization": "Bearer " + fields["password"], "User-Agent": "BiliTouch-Release",
               "Accept": "application/vnd.github+json"}

    def request(url, data=None, method=None, content="application/json"):
        if urllib.parse.urlsplit(url).hostname not in {"api.github.com", "uploads.github.com"}:
            raise RuntimeError("Unexpected release endpoint")
        if isinstance(data, dict):
            data = json.dumps(data, ensure_ascii=False).encode()
        req = urllib.request.Request(url, data=data, method=method, headers={**headers, "Content-Type": content})
        with urllib.request.urlopen(req, timeout=180) as response:
            body = response.read()
            return json.loads(body) if body else None

    def stream_upload(upload_url_base, asset_name, file_path, release_id):
        target = upload_url_base + "?name=" + urllib.parse.quote(asset_name)
        parsed = urllib.parse.urlsplit(target)
        if parsed.hostname != "uploads.github.com":
            raise RuntimeError("Unexpected release upload endpoint")
        size = file_path.stat().st_size
        req_path = parsed.path + ("?" + parsed.query if parsed.query else "")
        for attempt in range(1, 4):
            print(f"[upload] {asset_name} ({size / 1048576:.1f} MB), attempt {attempt}/3 ...", flush=True)
            conn = http.client.HTTPSConnection(parsed.hostname, 443, timeout=90, context=ssl.create_default_context())
            try:
                conn.putrequest("POST", req_path)
                for k, v in headers.items():
                    conn.putheader(k, v)
                conn.putheader("Content-Type", "application/octet-stream")
                conn.putheader("Content-Length", str(size))
                conn.endheaders()
                sent = 0
                next_report = 25 * 1024 * 1024
                t0 = time.monotonic()
                with file_path.open("rb") as fh:
                    while True:
                        chunk = fh.read(256 * 1024)
                        if not chunk:
                            break
                        conn.send(chunk)
                        sent += len(chunk)
                        if sent >= next_report or sent == size:
                            elapsed = max(0.001, time.monotonic() - t0)
                            print(f"  {asset_name}: {sent / 1048576:.1f}/{size / 1048576:.1f} MB ({(sent / 1048576) / elapsed:.2f} MB/s)", flush=True)
                            next_report += 25 * 1024 * 1024
                resp = conn.getresponse()
                body = resp.read()
                if 200 <= resp.status < 300:
                    print(f"[ok] {asset_name} uploaded (HTTP {resp.status})", flush=True)
                    return json.loads(body) if body else None
                raise RuntimeError(f"Upload {asset_name} failed: HTTP {resp.status}: {body[:300]!r}")
            except Exception as exc:
                print(f"[warn] {asset_name} attempt {attempt} failed: {exc}", flush=True)
                try:
                    cur_assets = request(f"{BASE}/releases/{release_id}/assets")
                    for a in cur_assets:
                        if a["name"] == asset_name and a.get("state") == "uploaded":
                            if a.get("digest") == expected_digests[asset_name] and a["size"] == size:
                                return a
                        if a["name"] == asset_name and a.get("state") == "starter":
                            request(f"{BASE}/releases/assets/{a['id']}", method="DELETE")
                except Exception:
                    pass
                if attempt == 3:
                    raise
                time.sleep(5)
            finally:
                conn.close()

    if not args.draft:
        ref = request(BASE + "/git/ref/tags/" + urllib.parse.quote(tag))["object"]
        if ref["type"] == "tag":
            ref = request(ref["url"])["object"]
        if ref["type"] != "commit" or ref["sha"] != commit:
            raise RuntimeError("Remote tag does not match the local release commit")
    try:
        release = request(BASE + "/releases/tags/" + urllib.parse.quote(tag))
    except urllib.error.HTTPError as error:
        if error.code != 404:
            raise
        recent = request(BASE + "/releases?per_page=10")
        release = next((r for r in recent if r.get("tag_name") == tag and r.get("draft")), None)
        if release is None:
            # A draft edited without tag_name may have been renamed to untagged-... .
            # Do not create a second release or attach these files to an unrelated draft.
            candidates = [r for r in recent if r.get("draft") and r.get("name") == release_title
                          and r.get("target_commitish") == commit and r.get("tag_name", "").startswith("untagged-")]
            if candidates:
                raise RuntimeError(f"Restore {tag} on existing draft {candidates[0]['id']} before retrying")
            release = request(BASE + "/releases", {"tag_name": tag, "target_commitish": commit,
                                                   "name": release_title, "body": notes, "draft": True})

    if not release["draft"]:
        raise RuntimeError("Refusing to modify a public release")
    if release["target_commitish"] != commit:
        raise RuntimeError("Draft targets a different commit")
    expected_names = [name for name, _ in upload_plan]
    unexpected = set(asset["name"] for asset in release["assets"]) - set(expected_names)
    if unexpected:
        raise RuntimeError(f"Unexpected assets, kept unchanged: {sorted(unexpected)}")
    expected_digests = {}
    expected_sizes = {}
    upload_base = release["upload_url"].split("{")[0]
    for name, path in upload_plan:
        h = hashlib.sha256()
        with path.open("rb") as fh:
            for chunk in iter(lambda: fh.read(1024 * 1024), b""):
                h.update(chunk)
        digest = "sha256:" + h.hexdigest()
        size = path.stat().st_size
        expected_digests[name] = digest
        expected_sizes[name] = size
        existing = next((asset for asset in release["assets"] if asset["name"] == name), None)
        if existing:
            if existing.get("state") == "starter":
                request(BASE + "/releases/assets/" + str(existing["id"]), method="DELETE")
                stream_upload(upload_base, name, path, release["id"])
            elif existing.get("digest") != digest:
                raise RuntimeError(f"Existing installer {name} differs; publish a new version")
            else:
                print(f"[skip] {name} already uploaded and SHA-256 verified", flush=True)
        else:
            stream_upload(upload_base, name, path, release["id"])

    assets = request(release["assets_url"])
    for name, _ in upload_plan:
        installer = next((asset for asset in assets if asset["name"] == name), None)
        if not installer or installer["size"] != expected_sizes[name] or installer.get("digest") != expected_digests[name]:
            raise RuntimeError(f"Uploaded installer verification failed: {name}")
    if sorted(a["name"] for a in assets) != sorted(expected_names):
        raise RuntimeError("Release contents changed during verification. No assets removed.")

    # 客户端内置更新弹窗会直接展示 Release 的 body 文本；
    # 正式版本直接使用干净排版的发布说明正文，不拼接裸 Markdown 下载链接或截图语法，确保推送到客户端美观易读。
    if has_source:
        body = notes
    else:
        download_x64 = f"https://github.com/{REPOSITORY}/releases/download/{tag}/{expected_x64}"
        download_arm64 = f"https://github.com/{REPOSITORY}/releases/download/{tag}/{expected_arm64}"
        body = (
            f"[下载安装包（x64 · Intel/AMD）]({download_x64}) · "
            f"[下载安装包（ARM64 · Surface 等 ARM 设备）]({download_arm64}) · "
            f"[历史构建归档](https://github.com/{REPOSITORY}/tree/{tag})\n\n"
            "此版本保留原始安装器；该标签仅包含归档记录，没有可确认匹配的应用源码快照。当前完整源码见 main 分支及最新正式版标签。\n\n"
            + notes
        )
    # Keep tag_name explicit. For an unpublished local tag GitHub may otherwise
    # assign an untagged-* placeholder, breaking resumable verified uploads.
    update = {"tag_name": tag, "target_commitish": commit, "name": release_title,
              "body": body, "draft": args.draft, "prerelease": False}
    if not args.draft:
        update["make_latest"] = "true" if has_source else "false"
    # A no-op PATCH also rotates the private URL for drafts without a remote tag.
    def same_field(key, value):
        if key == "body":
            return (release.get(key) or "").replace("\r\n", "\n") == value
        return release.get(key) == value

    if not args.draft or not all(same_field(k, v) for k, v in update.items()):
        release = request(release["url"], update, "PATCH")
    if release["draft"] != args.draft or release["tag_name"] != tag:
        raise RuntimeError("Unexpected GitHub release state or tag")
    remaining = request(release["assets_url"])
    if sorted(asset["name"] for asset in remaining) != sorted(expected_names):
        raise RuntimeError(f"Release assets mismatch: expected {expected_names}")
    print("Draft" if release["draft"] else "Published", release["id"], release["html_url"])


if __name__ == "__main__":
    main()
