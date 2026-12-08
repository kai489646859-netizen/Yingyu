#!/usr/bin/env python3
"""One-off maintenance: rewrite the old GitHub owner in CNB release descriptions.

Only release bodies containing the old owner are PATCHed; asset files, tags,
prerelease flags and make_latest state are never touched.
"""
import json
import os
import urllib.error
import urllib.request

CNB = "yingyu-player/downloads"
API = f"https://api.cnb.cool/{CNB}/-/releases"
OLD = "kai489646859-netizen/Yingyu"
NEW = "YKT4896/Yingyu"
PAGE_SIZE = 100


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def cnb_request(path, method="GET", data=None):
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
            raw = response.read()
            return json.loads(raw) if raw.strip() else None
    except urllib.error.HTTPError as error:
        raise RuntimeError(f"CNB {method} {path} returned HTTP {error.code}") from None


def main():
    if not os.environ.get("CNB_TOKEN"):
        raise RuntimeError("CNB_TOKEN is required")
    releases = []
    page = 1
    while True:
        batch = cnb_request(f"?page={page}&page_size={PAGE_SIZE}")
        if not batch:
            break
        releases.extend(batch)
        print(f"listed page {page}: {len(batch)} releases")
        if len(batch) < PAGE_SIZE:
            break
        page += 1
    print(f"total releases: {len(releases)}")

    changed = 0
    for release in releases:
        body = release.get("body") or ""
        if OLD not in body:
            continue
        rid = str(release["id"])
        tag = release.get("tag_name") or "?"
        new_body = body.replace(OLD, NEW)
        count = body.count(OLD)
        cnb_request("/" + rid, "PATCH", {"body": new_body})
        print(f"updated {tag} (id={rid}): {count} reference(s) replaced")
        changed += 1
    print(f"done: {changed} release(s) updated, {len(releases) - changed} untouched")


if __name__ == "__main__":
    main()
