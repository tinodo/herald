#!/usr/bin/env python3
"""Build one deterministic Herald contract release candidate."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import zipfile
from pathlib import Path
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
MANIFEST_PATH = "contracts/feed/bundle-manifest.json"


def canonical_bytes(value: Any) -> bytes:
    return json.dumps(
        value,
        ensure_ascii=True,
        allow_nan=False,
        separators=(",", ":"),
        sort_keys=True,
    ).encode("utf-8")


def normalized_bytes(raw: bytes) -> bytes:
    return raw.replace(b"\r\n", b"\n").replace(b"\r", b"\n")


def source_bytes(relative: str, source_ref: str | None) -> bytes:
    if source_ref is None:
        return (ROOT / Path(*relative.split("/"))).read_bytes()
    completed = subprocess.run(
        [
            "git",
            "-C",
            str(ROOT),
            "show",
            f"{source_ref}:{relative}",
        ],
        check=False,
        capture_output=True,
    )
    if completed.returncode != 0:
        detail = completed.stderr.decode(
            "utf-8", errors="replace"
        ).strip()
        raise ValueError(
            f"cannot read {relative} from {source_ref}: {detail}"
        )
    return completed.stdout


def load_manifest(source_ref: str | None) -> dict[str, Any]:
    value = json.loads(
        source_bytes(MANIFEST_PATH, source_ref).decode("utf-8")
    )
    if not isinstance(value, dict):
        raise ValueError("bundle manifest is not an object")
    return value


def package_contract(
    *,
    commit: str,
    expected_bundle_sha256: str,
    output: Path,
    source_ref: str | None = None,
    tag: str | None = None,
) -> dict[str, str]:
    if re.fullmatch(r"[0-9a-f]{40}", commit) is None:
        raise ValueError("commit must be a lowercase 40-character SHA")
    if re.fullmatch(r"[0-9a-f]{64}", expected_bundle_sha256) is None:
        raise ValueError("bundle digest must be lowercase SHA-256")
    if tag is not None and re.fullmatch(
        r"v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?",
        tag,
    ) is None:
        raise ValueError("tag must be a semantic version with v prefix")
    manifest = load_manifest(source_ref)
    if manifest.get("bundleSha256") != expected_bundle_sha256:
        raise ValueError("expected bundle digest differs from the manifest")
    files = manifest.get("files")
    if not isinstance(files, list):
        raise ValueError("bundle manifest files are not an array")
    normalized_entries: list[dict[str, str]] = []
    archive_paths = [
        entry["path"]
        for entry in files
        if isinstance(entry, dict) and isinstance(entry.get("path"), str)
    ]
    for entry in files:
        if (
            not isinstance(entry, dict)
            or set(entry) != {"path", "sha256"}
            or not isinstance(entry["path"], str)
            or not isinstance(entry["sha256"], str)
        ):
            raise ValueError("bundle manifest entry is invalid")
        relative = entry["path"]
        if (
            not relative.startswith("contracts/feed/")
            and not relative.startswith("registry/schema/")
            and not relative.startswith("docs/contracts/")
        ):
            raise ValueError(f"bundle path is outside the pinned set: {relative}")
        digest = hashlib.sha256(
            normalized_bytes(source_bytes(relative, source_ref))
        ).hexdigest()
        if digest != entry["sha256"]:
            raise ValueError(f"bundle file digest differs: {relative}")
        normalized_entries.append(
            {"path": relative, "sha256": entry["sha256"]}
        )
    payload = {
        "bundle": manifest.get("bundle"),
        "files": normalized_entries,
        "majorVersion": manifest.get("majorVersion"),
        "schemaVersion": manifest.get("schemaVersion"),
    }
    aggregate = hashlib.sha256(
        canonical_bytes(payload)
    ).hexdigest()
    if aggregate != expected_bundle_sha256:
        raise ValueError("bundle aggregate digest differs")
    archive_paths.append(MANIFEST_PATH)
    output.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(
        output,
        "w",
        compression=zipfile.ZIP_DEFLATED,
        compresslevel=9,
    ) as archive:
        for relative in sorted(archive_paths):
            raw = normalized_bytes(source_bytes(relative, source_ref))
            info = zipfile.ZipInfo(
                relative, date_time=(1980, 1, 1, 0, 0, 0)
            )
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o100644 << 16
            archive.writestr(info, raw)
    digest = hashlib.sha256(output.read_bytes()).hexdigest()
    provenance = {
        "artifact": output.name,
        "artifactSha256": digest,
        "bundleSha256": expected_bundle_sha256,
        "sourceCommit": commit,
        "schemaVersion": 1,
    }
    if tag is not None:
        provenance["tagProposal"] = tag
    output.with_suffix(".sha256").write_text(
        digest + "  " + output.name + "\n",
        encoding="utf-8",
    )
    output.with_suffix(".provenance.json").write_text(
        json.dumps(
            provenance,
            ensure_ascii=True,
            allow_nan=False,
            indent=2,
            sort_keys=True,
        )
        + "\n",
        encoding="utf-8",
    )
    return {
        "artifactSha256": digest,
        "bundleSha256": expected_bundle_sha256,
        "sourceCommit": commit,
        **({"tagProposal": tag} if tag is not None else {}),
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--commit", required=True)
    parser.add_argument("--bundle-sha256", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--source-ref")
    parser.add_argument("--tag")
    arguments = parser.parse_args()
    try:
        result = package_contract(
            commit=arguments.commit,
            expected_bundle_sha256=arguments.bundle_sha256,
            output=arguments.output,
            source_ref=arguments.source_ref,
            tag=arguments.tag,
        )
    except (OSError, ValueError, KeyError, json.JSONDecodeError) as error:
        print(f"contract package error: {error}")
        return 1
    print(canonical_bytes(result).decode("utf-8"))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
