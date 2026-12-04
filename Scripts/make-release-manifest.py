#!/usr/bin/env python3
"""Write the update manifest next to the three release archives."""

import argparse
import hashlib
import json
import re
from pathlib import Path


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    version = (Path(__file__).resolve().parents[1] / "VERSION").read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version):
        parser.error("VERSION must contain a numeric major.minor.patch version")

    filenames = {
        "macos": "Branchline.dmg",
        "win-x64": "Branchline-Windows-x64.zip",
        "win-arm64": "Branchline-Windows-arm64.zip",
    }
    assets = {}
    for platform, name in filenames.items():
        archive = args.directory / name
        if not archive.is_file() or archive.stat().st_size == 0:
            parser.error(f"missing or empty archive: {archive}")
        with archive.open("rb") as stream:
            assets[platform] = {"name": name, "sha256": hashlib.file_digest(stream, "sha256").hexdigest()}

    manifest = json.dumps({"version": version, "assets": assets}, indent=2)
    (args.directory / "Branchline-update.json").write_text(manifest + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
