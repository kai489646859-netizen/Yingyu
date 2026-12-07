#!/usr/bin/env python3
"""Mirror published Yingyu installers and their platform-specific signed manifests."""

import base64
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import urllib.error
import urllib.request


GITHUB = "kai489646859-netizen/Yingyu"
CNB = "yingyu-player/downloads"
API = f"https://api.cnb.cool/{CNB}/-/releases"
DOWNLOAD = f"https://cnb.cool/{CNB}/-/releases/download"


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def cnb_request(path, method="GET", data=None, allow_missing=False):
    request = urllib.request.Request(
        API + path,
        data=None if data is None else json.dumps(data).encode(),
        method=method,
        headers={
            "Accept": "application/vnd.cnb.api+json",
            "Authorization": "Bearer " + os.environ["CNB_TOKEN"],
            "Content-Type": "application/json",
        },
    )
    try:
        with urllib.request.build_opener(NoRedirect()).open(request, timeout=30) as response:
            body = response.read()
            return json.loads(body) if body.strip() else None
    except urllib.error.HTTPError as error:
        if allow_missing and error.code == 404:
            return None
        raise RuntimeError(f"CNB {method} returned HTTP {error.code}") from None


def github_release(path):
    return json.loads(subprocess.check_output(["gh", "api", f"repos/{GITHUB}/releases/{path}"]))


def digest(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def announcement(body, platform):
    sections = re.split(r"(?m)^##\s+", body)
    section = next((value for value in sections[1:]
                    if value.split("\n", 1)[0].strip().lower().startswith(platform)), "")
    return (f"## {section}".encode()[:8000].decode(errors="ignore").rstrip() if section else "")


def sign_manifest(platform, channel, version, package, notes, key, target):
    text = json.dumps({
        "platform": platform,
        "channel": channel,
        "version": version,
        "size": package.stat().st_size,
        "sha256": digest(package),
        "notes": notes,
    }, ensure_ascii=False, separators=(",", ":")).encode()
    signature = subprocess.check_output(["openssl", "dgst", "-sha256", "-sign", str(key)], input=text)
    target.write_text(json.dumps({
        "payload": base64.b64encode(text).decode(),
        "signature": base64.b64encode(signature).decode(),
    }, separators=(",", ":")), encoding="utf-8")


def verify_cnb(tag, source, download_dir):
    target = download_dir / source.name
    subprocess.run([
        "curl", "--fail", "--silent", "--show-error", "--location", "--proto", "=https",
        "--proto-redir", "=https", "--connect-timeout", "15", "--max-time", "240",
        "--output", str(target), f"{DOWNLOAD}/{tag}/{source.name}",
    ], check=True)
    if target.stat().st_size != source.stat().st_size or digest(target) != digest(source):
        raise RuntimeError(f"CNB asset differs from its source: {source.name}")
    target.unlink()


def upload_cnb(tag, files, directory):
    if files:
        result = subprocess.run([
            "docker", "run", "--rm", "-e", "CNB_TOKEN",
            "-e", "CNB_API_ENDPOINT=https://api.cnb.cool",
            "-e", "CNB_WEB_ENDPOINT=https://cnb.cool", "-e", f"CNB_REPO_SLUG={CNB}",
            "-e", f"PLUGIN_TAG={tag}", "-e", "PLUGIN_TTL=0",
            "-e", "PLUGIN_ATTACHMENTS=" + ",".join(item.name for item in files),
            "-v", f"{directory}:/workspace:ro", "-w", "/workspace",
            "cnbcool/attachments:latest",
        ], capture_output=True, text=True)
        for line in (result.stdout or "").splitlines():
            if not line.lstrip().startswith("##["):
                print(line)
        if result.stderr:
            print(result.stderr, end="")
        if result.returncode != 0:
            raise RuntimeError(f"CNB attachment upload failed with exit code {result.returncode}")


def release_packages(version, assets):
    filenames = {"android": f"Yingyu-{version}.apk", "windows": f"Yingyu-Setup-x64-{version}.exe"}
    published = {asset["name"]: asset for asset in assets}
    packages = {}
    for platform, name in filenames.items():
        if name not in published:
            continue
        asset = published[name]
        if asset["state"] != "uploaded" or not re.fullmatch(r"sha256:[0-9a-f]{64}", asset.get("digest") or ""):
            raise RuntimeError(f"GitHub asset is not uploaded with a SHA-256 digest: {name}")
        packages[platform] = asset
    if not packages:
        raise RuntimeError(f"No Android or Windows installer found for {version}")
    return packages


def main():
    tag = os.environ["RELEASE_TAG"]
    is_formal = bool(re.fullmatch(r"(?:android|windows)-formal-v[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}", tag))
    is_beta = bool(re.fullmatch(r"(?:android|windows)-beta\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.(0|[1-9][0-9]*)", tag))
    if not is_formal and not is_beta:
        raise ValueError("Expected an Android/Windows formal or beta release tag")
    if not os.environ.get("CNB_TOKEN") or not os.environ.get("UPDATE_SIGNING_KEY"):
        raise RuntimeError("Configure the two release secrets before running this workflow")
    release = github_release(f"tags/{tag}")
    if release["draft"] or not release["published_at"]:
        raise RuntimeError("GitHub has not published this release")
    if is_formal:
        if release["prerelease"]:
            raise RuntimeError("Formal release tag must not be a prerelease")
        if github_release("latest")["id"] != release["id"]:
            raise RuntimeError("Only the current public GitHub latest release can be promoted")
        channel = "formal"
        version = tag.split("-formal-v", 1)[1]
    else:
        if not release["prerelease"]:
            raise RuntimeError("Beta release tag must be marked as a prerelease")
        channel = "beta"
        version = tag.split("-", 1)[1]
    installers = release_packages(version, release["assets"])
    if len(installers) == 1 and os.environ.get("GITHUB_EVENT_NAME") == "release":
        print(f"{tag} contains one platform; use workflow_dispatch for the separate CNB upload")
        return
    with tempfile.TemporaryDirectory(prefix="yingyu-cnb-") as work:
        directory = Path(work)
        packages = directory / "packages"
        packages.mkdir()
        checks = directory / "checks"
        checks.mkdir()
        key = directory / "signing-key.pem"
        key.touch(mode=0o600)
        key.write_text(os.environ.pop("UPDATE_SIGNING_KEY").strip() + "\n", encoding="ascii")
        output = []
        for platform, asset in installers.items():
            name = asset["name"]
            subprocess.run(["gh", "release", "download", tag, "-R", GITHUB, "-p", name, "-D", str(packages)], check=True)
            installer = packages / name
            if installer.stat().st_size != asset["size"] or digest(installer) != asset["digest"][7:]:
                raise RuntimeError(f"GitHub asset failed verification: {name}")
            target = packages / f"yingyu-{platform}-update-v1.json"
            sign_manifest(platform, channel, version, installer, announcement(release["body"] or "", platform), key, target)
            output.extend((installer, target))
        key.unlink()
        mirror = cnb_request(f"/tags/{tag}", allow_missing=True)
        if mirror is None:
            mirror = cnb_request("", "POST", {
                "tag_name": tag, "target_commitish": "main", "name": f"Yingyu {version}",
                "body": f"Official Yingyu download mirror. [GitHub release](https://github.com/{GITHUB}/releases/tag/{tag})",
                "prerelease": True, "make_latest": "false",
            })
        existing = {asset["name"] for asset in (mirror.get("assets") or [])}
        to_upload = []
        for item in output:
            if item.suffix == ".json" or item.name not in existing:
                to_upload.append(item)
            else:
                try:
                    verify_cnb(tag, item, checks)
                except RuntimeError:
                    to_upload.append(item)
        upload_cnb(tag, to_upload, packages)
        for item in to_upload:
            verify_cnb(tag, item, checks)
        if is_formal:
            if github_release("latest")["id"] != release["id"]:
                raise RuntimeError("A newer GitHub release was published while mirroring")
            cnb_request("/" + mirror["id"], "PATCH", {"prerelease": False, "make_latest": "true"})
        else:
            cnb_request("/" + mirror["id"], "PATCH", {"prerelease": True, "make_latest": "false"})
    print(f"Verified and mirrored {tag} ({channel}) to the CNB mirror")


if __name__ == "__main__":
    main()
