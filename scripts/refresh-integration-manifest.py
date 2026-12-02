"""Reconcile canonical staged Git blobs; never inventory untracked local assets.

Stage intended source changes first, then run with --inherit <exact source SHA>
for each integrated PR. --check is read-only and checks the complete staged tree.
Historical manifest blobs remain accessible through the recorded source commits.
"""
import argparse
import hashlib
import json
import subprocess
from pathlib import Path


def git(*args):
    return subprocess.check_output(["git", *args])


def without_archive_references(value):
    if isinstance(value, dict):
        return {key: without_archive_references(item) for key, item in value.items()
                if not (isinstance(item, str) and item.startswith("docs/archive/"))}
    if isinstance(value, list):
        return [without_archive_references(item) for item in value
                if not (isinstance(item, str) and item.startswith("docs/archive/"))]
    return value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--inherit", action="append", default=[])
    parser.add_argument("--work-package", help="Current work package identity; otherwise preserve the existing manifest identity")
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    path = Path("docs/manifest.json")
    manifest_bytes = git("show", ":docs/manifest.json") if args.check else path.read_bytes()
    current = json.loads(manifest_bytes.decode("utf-8-sig"))
    work_package = args.work_package or current.get("work_package")
    if not work_package or not work_package.startswith("WP-IPC-"):
        raise SystemExit("An explicit WP-IPC work package identity is required")
    previous_order = {row["path"]: index for index, row in enumerate(current["files"])}
    rows = {row["path"]: row for row in current["files"]}
    identities = []
    for ref in args.inherit:
        sha = git("rev-parse", "--verify", ref + "^{commit}").decode().strip()
        raw = git("show", sha + ":docs/manifest.json")
        inherited = json.loads(raw)
        identities.append({"commit": sha, "manifest_sha256": hashlib.sha256(raw).hexdigest(),
                           "work_package": inherited.get("work_package")})
        for key, value in inherited.items():
            if key != "files":
                current.setdefault(key, value)
        for row in inherited["files"]:
            rows.setdefault(row["path"], row)
    entries = []
    for raw in git("ls-files", "--stage", "-z").split(b"\0"):
        if not raw:
            continue
        info, name = raw.split(b"\t", 1)
        mode, oid, stage = info.decode().split()
        if stage != "0":
            raise SystemExit("Resolve all conflicts before refreshing manifest")
        if mode not in ("100644", "100755"):
            raise SystemExit("Unsupported tracked mode: " + mode)
        name = name.decode("utf-8")
        if name not in ("docs/manifest.json", "docs/manifest.sha256"):
            entries.append((name, oid))
    result, cache = [], {}
    with subprocess.Popen(["git", "cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as batch:
        for name, oid in entries:
            if oid not in cache:
                batch.stdin.write((oid + "\n").encode())
                batch.stdin.flush()
                header = batch.stdout.readline().split()
                if len(header) != 3 or header[1] != b"blob":
                    raise SystemExit("Missing canonical blob: " + name)
                size = int(header[2])
                digest = hashlib.sha256()
                remaining = size
                while remaining:
                    data = batch.stdout.read(min(remaining, 1024 * 1024))
                    if not data:
                        raise SystemExit("Truncated blob: " + name)
                    digest.update(data)
                    remaining -= len(data)
                if batch.stdout.read(1) != b"\n":
                    raise SystemExit("Invalid blob boundary: " + name)
                cache[oid] = (digest.hexdigest(), size)
            sha256, size = cache[oid]
            previous = rows.get(name)
            if args.check:
                if previous is None or previous.get("sha256") != sha256 or previous.get("size_bytes", previous.get("size")) != size:
                    raise SystemExit("Manifest differs from staged canonical blob: " + name)
                continue
            row = dict(previous or {"path": name, "version": work_package.removeprefix("WP-IPC-").lower(),
                "status": "current_source_or_synthetic_evidence", "purpose": "Integrated source and bounded verification",
                "source": work_package + "; original evidence retains its own SourceCommit"})
            row.update(sha256=sha256, size_bytes=size, git_blob=oid, storage_scope="public_repository")
            result.append(row)
        batch.stdin.close()
    if args.check:
        if set(rows) != {name for name, _ in entries}:
            raise SystemExit("Manifest path inventory differs from staged tree")
        expected = hashlib.sha256(manifest_bytes).hexdigest() + "  manifest.json"
        if git("show", ":docs/manifest.sha256").decode("ascii").strip() != expected:
            raise SystemExit("Manifest checksum differs")
        print("PASS canonical staged manifest: " + str(len(entries)) + " files")
        return
    result.sort(key=lambda row: (previous_order.get(row["path"], len(previous_order)), row["path"]))
    current.pop("current_implementation_work_package", None)
    current.update(work_package=work_package, files=result)
    if identities:
        current["integration_sources"] = identities
    path.write_text(json.dumps(without_archive_references(current), ensure_ascii=False, indent=2) + "\n",
                    encoding="utf-8", newline="\n")
    Path("docs/manifest.sha256").write_text(hashlib.sha256(path.read_bytes()).hexdigest() + "  manifest.json\n", encoding="ascii")
    print("Refreshed canonical manifest: " + str(len(result)) + " files")


if __name__ == "__main__":
    main()
