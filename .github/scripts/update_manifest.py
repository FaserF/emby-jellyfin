#!/usr/bin/env python3
"""
Updates Jellyfin plugin manifest.json with release details, MD5 checksum, and changelog.

Usage:
    python update_manifest.py --zip-path emby.zip --version 1.0.1.0 --changelog-file release_summary.txt
"""

import argparse
import datetime
import hashlib
import json
import os
import re
import sys


def format_jellyfin_changelog(raw_md: str, fallback: str) -> str:
    bullets = []
    for line in raw_md.splitlines():
        s = line.strip()
        if not s or s.startswith("#") or s.startswith(">") or s.startswith("![") or s.startswith("**Affected"):
            continue
        if s.startswith("- ") or s.startswith("* "):
            item = s[2:].strip()
            item = re.sub(r"\s*\(\[[0-9a-f]{7,}\]\([^)]+\)\)", "", item)
            item = re.sub(r"\[([^\]]+)\]\([^)]+\)", r"\1", item)
            item = re.sub(r"\*\*([^:*]+):\*\*\s*", r"\1: ", item)
            low = item.lower()
            if any(k in low for k in ("dependency dashboard", "update dependency", "update actions/", "deps:", "ci:", "chore(release)")):
                continue
            bullets.append(f"- {item}")
    return "\n".join(bullets[:12]) if bullets else fallback


def compute_md5(file_path: str) -> str:
    hash_md5 = hashlib.md5()
    with open(file_path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            hash_md5.update(chunk)
    return hash_md5.hexdigest()


def main():
    parser = argparse.ArgumentParser(description="Update Jellyfin manifest.json")
    parser.add_argument(
        "--manifest-path", default="manifest.json", help="Path to manifest.json"
    )
    parser.add_argument("--zip-path", required=True, help="Path to compiled emby.zip")
    parser.add_argument(
        "--version", required=True, help="New release version (e.g. 1.0.1.0)"
    )
    parser.add_argument(
        "--changelog-file", help="Path to markdown/text changelog summary"
    )
    parser.add_argument(
        "--repo", default="FaserF/emby-jellyfin", help="GitHub repo (owner/repo)"
    )
    args = parser.parse_args()

    if not os.path.exists(args.zip_path):
        print(f"Error: {args.zip_path} not found", file=sys.stderr)
        sys.exit(1)

    checksum = compute_md5(args.zip_path)
    print(f"Calculated MD5 for {args.zip_path}: {checksum}")

    changelog = f"Release {args.version}"
    if args.changelog_file and os.path.exists(args.changelog_file):
        with open(args.changelog_file, encoding="utf-8") as f:
            changelog = format_jellyfin_changelog(f.read(), changelog)

    with open(args.manifest_path, encoding="utf-8") as f:
        manifest = json.load(f)

    now_iso = datetime.datetime.now(datetime.UTC).strftime("%Y-%m-%dT%H:%M:%SZ")
    source_url = (
        f"https://github.com/{args.repo}/releases/download/v{args.version}/emby.zip"
    )

    # Supported target ABIs (Jellyfin 12.0 and 10.10)
    target_abis = ["12.0.0.0", "10.10.0.0"]

    for plugin in manifest:
        if plugin.get("guid", "").lower() == "b4c8e3a2-9f1d-4a7e-8b2c-6d5e4f3a2b1c":
            existing_versions = plugin.get("versions", [])
            updated_versions = [
                v for v in existing_versions if v.get("version") != args.version
            ]

            for abi in target_abis:
                updated_versions.insert(
                    0,
                    {
                        "version": args.version,
                        "changelog": changelog,
                        "targetAbi": abi,
                        "sourceUrl": source_url,
                        "checksum": checksum,
                        "timestamp": now_iso,
                    },
                )

            plugin["name"] = "Media Federation & Bridge"
            plugin["versions"] = updated_versions

    with open(args.manifest_path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2, ensure_ascii=False)
        f.write("\n")

    meta_path = os.path.join(os.path.dirname(os.path.abspath(args.manifest_path)), "meta.json")
    if os.path.exists(meta_path):
        with open(meta_path, encoding="utf-8") as f:
            meta = json.load(f)
        meta["name"] = "Media Federation & Bridge"
        meta["version"] = args.version
        meta["changelog"] = changelog
        meta["timestamp"] = now_iso
        with open(meta_path, "w", encoding="utf-8") as f:
            json.dump(meta, f, indent=2, ensure_ascii=False)
            f.write("\n")

    print(f"Successfully updated {args.manifest_path} for version {args.version}")


if __name__ == "__main__":
    main()
