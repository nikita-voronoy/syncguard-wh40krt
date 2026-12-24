"""Small GitHub client for SyncGuard releases. Only binary downloads may follow redirects."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import urllib.error
import urllib.parse
import urllib.request

from release_candidate import REPO, UPDATE, number, require, sha256


def credentials():
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if not token and shutil.which("gh"):
        token = subprocess.check_output(["gh", "auth", "token", "--hostname", "github.com"], text=True).strip()
    require(token, "Use gh auth login or set GH_TOKEN for this repository (Contents and Actions: write)")
    return token


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


class GitHub:
    def __init__(self, token):
        self._token = token
        self._client = urllib.request.build_opener(NoRedirect)

    def request(self, path, method="GET", *, obj=None, upload=None, download=False, optional=False):
        host = "uploads.github.com" if upload is not None else "api.github.com"
        url = f"https://{host}/repos/{REPO}/{path}"
        headers = {"Authorization": "Bearer " + self._token, "X-GitHub-Api-Version": "2026-03-10",
                   "Accept": "application/octet-stream" if download else "application/vnd.github+json",
                   "Content-Type": "application/octet-stream" if upload is not None else "application/json",
                   "User-Agent": "SyncGuard-release"}
        data = json.dumps(obj).encode() if obj is not None else upload
        req = urllib.request.Request(url, headers=headers, data=data, method=method)
        try:
            response = self._client.open(req, timeout=60)
        except urllib.error.HTTPError as error:
            with error:
                if optional and error.code == 404:
                    return None
                if not download or error.code != 302:
                    raise ValueError(f"GitHub {method} {path} returned HTTP {error.code}") from None
                location = error.headers.get("Location", "")
            # The asset CDN must never receive the repository token.
            dest = urllib.parse.urlsplit(location)
            require(dest.scheme == "https" and (dest.hostname or "").endswith(".githubusercontent.com"),
                    "Unexpected asset redirect")
            response = self._client.open(urllib.request.Request(location), timeout=60)
        with response:
            limit = 24 * 1024 * 1024
            body = response.read(limit + 1)
            require(len(body) <= limit, "Oversized GitHub response")
            return body if download else (json.loads(body) if body else None)

    def check_reservation_rules(self, version):
        number(version)
        rules = self.request("rules/branches/rc%2F" + version)
        require({"creation", "update", "deletion", "non_fast_forward"} <= {rule["type"] for rule in rules},
                "Missing rc/* protections. See docs/publishing.md before signing.")

    def latest(self):
        tag = self.request("releases/latest")["tag_name"]
        require(tag.startswith("v"), "Unexpected latest release")
        number(tag[1:])
        return tag[1:]

    def candidate(self, version):
        number(version)
        def tip(name):
            item = self.request("git/ref/heads/rc/" + name, optional=True)
            return item["object"]["sha"] if item else None
        require(tip("abandoned-" + version) is None, "Release has been retired")
        return tip(version)

    def tag(self, version):
        # A missing ref gives 404, unlike the commits endpoint which can also return 422.
        item = self.request("git/ref/tags/v" + version, optional=True)
        if not item:
            return None
        obj = item["object"]
        if obj["type"] == "tag":
            obj = self.request("git/tags/" + obj["sha"])["object"]
        require(obj["type"] == "commit", "Tag does not identify a commit")
        return obj["sha"]

    def get(self, release_id):
        return self.request("releases/" + str(int(release_id)))

    def draft(self, version, candidate, notes):
        tag = "v" + version
        page = 1
        while True:
            items = self.request(f"releases?per_page=100&page={page}")
            matches = [r for r in items if r["tag_name"] == tag]
            if matches:
                require(len(matches) == 1, "Multiple releases for this version")
                item = matches[0]
                require(item["draft"] and item["target_commitish"] == candidate,
                        "An unrelated or published release already uses this tag")
                return item
            if len(items) < 100:
                break
            page += 1
        return self.request("releases", "POST", obj={"tag_name": tag, "target_commitish": candidate,
                            "draft": True, "name": "SyncGuard " + version, "body": notes, "prerelease": False})

    def read(self, asset):
        return self.request(f"releases/assets/{int(asset['id'])}", download=True)

    def put(self, release_id, name, data):
        # Never clobber an occupied asset name. A timeout may have completed the upload.
        release = self.get(release_id)
        require(release["draft"], "Cannot update a published release")
        current = assets(release).get(name)
        if current:
            if current["state"] == "starter" and current["size"] == 0:
                # GitHub documents a zero-length placeholder after a failed upload.
                self.request(f"releases/assets/{int(current['id'])}", "DELETE")
            else:
                verify_asset(self, current, data)
                return
        path = f"releases/{int(release_id)}/assets?name=" + urllib.parse.quote(name, safe="")
        verify_asset(self, self.request(path, "POST", upload=data), data)

    def dispatch(self, candidate, release_id, digest):
        inputs = {"candidate": candidate, "draft_id": str(release_id), "update_sha256": digest}
        result = self.request("actions/workflows/release.yml/dispatches", "POST",
                              obj={"ref": "main", "inputs": inputs})
        return (result or {}).get("html_url", f"https://github.com/{REPO}/actions/workflows/release.yml")

    def publish(self, release_id, candidate, version, notes):
        self.request(f"releases/{int(release_id)}", "PATCH",
                     obj={"draft": False, "prerelease": False, "make_latest": "true",
                          "target_commitish": candidate, "tag_name": "v" + version,
                          "name": "SyncGuard " + version, "body": notes})


def assets(release):
    result = {a["name"]: a for a in release["assets"]}
    require(len(result) == len(release["assets"]), "Duplicate release assets")
    return result


def verify_asset(api, asset, data):
    require(asset["state"] == "uploaded" and asset["size"] == len(data)
            and api.read(asset) == data, "Mismatched release asset: " + asset["name"])


def check_target(api, item, candidate, version):
    require(item["tag_name"] == "v" + version and not item["prerelease"], "Unexpected draft version")
    require(item["target_commitish"] == candidate, "Release targets a different commit")
    tag = api.tag(version)
    require(tag == candidate or (item["draft"] and tag is None), "Release tag points to a different commit")
    names = {"SyncGuard-" + version + ext for ext in (".zip", "-Setup.exe")} | {UPDATE, "SHA256SUMS.txt"}
    require(set(assets(item)) <= names, "Unexpected assets in release")
    return names


def download_update(api, item, digest):
    asset = assets(item).get(UPDATE)
    require(asset and asset["state"] == "uploaded" and 0 < asset["size"] <= 4 * 1024 * 1024,
            "The signed update is missing or too large")
    data = api.read(asset)
    require(sha256(data) == digest and len(data) == asset["size"], "Signed update digest mismatch")
    return data
