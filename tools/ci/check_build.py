#!/usr/bin/env python3
"""Verify the Herald WP-005 build and workflow trust boundaries."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Iterable


POLICY_ROOT = Path(__file__).resolve().parents[2]
ROOT = Path(
    os.environ.get("HERALD_WORKSPACE", POLICY_ROOT)
).resolve()
PROJECTS = (
    ROOT / "src/Archive/Archive.csproj",
    ROOT / "src/Console/Console.csproj",
    ROOT / "src/FeedController/FeedController.csproj",
    ROOT / "src/Sanitizer/Sanitizer.csproj",
)
LOCKS = (
    ROOT / "src/Archive/packages.lock.json",
    ROOT / "src/Console/packages.lock.json",
    ROOT / "src/FeedController/packages.lock.json",
    ROOT / "src/Sanitizer/packages.lock.json",
    ROOT / "tests/build/Herald.Build.Tests/packages.lock.json",
)
EXPECTED_PACKAGES = {
    "Microsoft.Azure.Functions.Worker": "2.52.0",
    "Microsoft.Azure.Functions.Worker.Extensions.EventGrid": "3.6.0",
    "Microsoft.Azure.Functions.Worker.Extensions.Storage.Queues": "5.5.6",
    "Microsoft.Azure.Functions.Worker.Sdk": "2.1.0",
    "Microsoft.Extensions.Hosting": "11.0.1",
    "Microsoft.NET.Test.Sdk": "18.13.0",
    "coverlet.collector": "10.1.1",
    "xunit": "2.9.3",
    "xunit.runner.visualstudio": "4.0.2",
}
EXPECTED_PREVIEW_WORKFLOW_SHA256 = (
    "bfba12a619a6f34032d86d1ae73d913e8a391181"
    "713a7be7d4ebdf1cc33d5163"
)
EXPECTED_VALIDATE_WORKFLOW_SHA256 = (
    "aacc91c2fb6ea41b97601d78b95824265f749713"
    "711699cfd5de6b65a2e50c05"
)
EXPECTED_DOCS_WORKFLOW_SHA256 = (
    "cf8328392268a0f491de730f1eef9134d6b84ce9"
    "b26aec7c84a5687ecaf01bd7"
)
EXPECTED_WORKFLOWS = {
    "preview.yml",
    "validate.yml",
    "release.yml",
    "docs.yml",
}
FORBIDDEN_TEXT = (
    re.compile(
        r"(?i)(?:accountkey|sharedaccesssignature|"
        r"clientsecret|clientcertificate|connectionstring)"
    ),
    re.compile(
        r"(?<![0-9a-f])"
        r"[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-"
        r"[89ab][0-9a-f]{3}-[0-9a-f]{12}"
        r"(?![0-9a-f])"
    ),
    re.compile(r"/subscriptions/[0-9a-f]{8,}", re.IGNORECASE),
    re.compile(r"(?i)azure/" + r"login@"),
)
FORBIDDEN_PUBLIC_PATHS = (
    ".azure",
    ".github/workflows/deploy.yml",
    "iac/" + "pro" + "of",
    "tools/" + "pro" + "of",
    "tests/" + "pro" + "of",
    "tests/build/test_flex_" + "pro" + "of.py",
)
ALLOWED_CHANGE_PREFIXES = (
    "src/FeedController/",
    "src/Sanitizer/",
    "src/Archive/",
    "src/Console/",
    ".github/workflows/",
    "tools/ci/",
    ".github/ISSUE_TEMPLATE/",
    "tools/hygiene/",
    "tools/github/",
    "docs/security/",
    "docs/site/",
    "tools/docs/",
    "tests/hygiene/",
    "tests/workflows/",
    "tests/docs/",
    "tests/github/",
    "tests/build/",
)
ALLOWED_CHANGE_FILES = {
    ".github/CODEOWNERS",
    ".github/dependabot.yml",
    ".github/PULL_REQUEST_TEMPLATE.md",
    "CONTRIBUTING.md",
    "global.json",
    "Directory.Build.props",
    "Directory.Packages.props",
    "Herald.sln",
    "Herald.slnx",
    "packages.lock.json",
    "README.md",
}
PROTECTED_POLICY_PATHS = {
    ".github/workflows/preview.yml",
    ".github/workflows/validate.yml",
    ".github/workflows/release.yml",
    ".github/workflows/docs.yml",
    "tools/ci/check_build.py",
    "tools/ci/check_preview.py",
    "tools/ci/check_open_prs.py",
    "tools/ci/test_check_open_prs.py",
    "tools/ci/requirements.txt",
}
PROTECTED_POLICY_PREFIXES = (
    "tools/ci/",
    "tools/github/",
    "tools/hygiene/",
)


def public_text_problems(path: Path, text: str) -> list[str]:
    return [
        f"{path}: prohibited pattern {pattern.pattern}"
        for pattern in FORBIDDEN_TEXT
        if pattern.search(text) is not None
    ]


def validate_public_surface() -> list[str]:
    problems: list[str] = []
    for relative in FORBIDDEN_PUBLIC_PATHS:
        if (ROOT / relative).exists():
            problems.append(f"{relative}: forbidden public repository path")
    return problems


def validate_project(path: Path) -> list[str]:
    problems: list[str] = []
    try:
        project = ET.parse(path).getroot()
    except ET.ParseError as error:
        return [f"{path}: invalid project XML: {error}"]
    values = {
        element.tag: (element.text or "").strip()
        for element in project.iter()
        if element.tag
        not in {
            "Project",
            "PropertyGroup",
            "ItemGroup",
            "PackageReference",
        }
    }
    shared = ET.parse(ROOT / "Directory.Build.props").getroot()
    shared_values = {
        element.tag: (element.text or "").strip()
        for element in shared.iter()
    }
    if (
        values.get("TargetFramework")
        or shared_values.get("TargetFramework")
    ) != "net10.0":
        problems.append(f"{path}: target framework is not net10.0")
    if values.get("AzureFunctionsVersion") != "v4":
        problems.append(f"{path}: Azure Functions version is not v4")
    if values.get("FunctionsWorkerRuntime") != "dotnet-isolated":
        problems.append(f"{path}: worker is not dotnet-isolated")
    packages = {
        reference.attrib.get("Include")
        for reference in project.iter("PackageReference")
    }
    required = {
        "Microsoft.Azure.Functions.Worker",
        "Microsoft.Azure.Functions.Worker.Sdk",
        "Microsoft.Azure.Functions.Worker.Extensions.Storage.Queues",
    }
    if not required.issubset(packages):
        problems.append(f"{path}: required worker package is missing")
    problems.extend(
        public_text_problems(path, path.read_text(encoding="utf-8"))
    )
    return problems


def validate_package_pins() -> list[str]:
    problems: list[str] = []
    path = ROOT / "Directory.Packages.props"
    try:
        root = ET.parse(path).getroot()
    except ET.ParseError as error:
        return [f"{path}: invalid package XML: {error}"]
    versions = {
        item.attrib["Include"]: item.attrib["Version"]
        for item in root.iter("PackageVersion")
        if "Include" in item.attrib and "Version" in item.attrib
    }
    if versions != EXPECTED_PACKAGES:
        problems.append(
            f"{path}: central package versions differ from the reviewed set"
        )
    for lock_path in LOCKS:
        if not lock_path.is_file():
            problems.append(f"{lock_path}: package lock is missing")
            continue
        try:
            lock = json.loads(lock_path.read_text(encoding="utf-8"))
        except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
            problems.append(f"{lock_path}: invalid lock JSON: {error}")
            continue
        for framework in lock.get("dependencies", {}).values():
            for package, details in framework.items():
                if not isinstance(details, dict):
                    problems.append(
                        f"{lock_path}: {package} is not an object"
                    )
                    continue
                if (
                    details.get("type") != "Project"
                    and not details.get("contentHash")
                ):
                    problems.append(
                        f"{lock_path}: {package} has no contentHash"
                    )
    return problems


def validate_pr_workflow(text: str) -> list[str]:
    problems: list[str] = []
    if hashlib.sha256(text.encode("utf-8")).hexdigest() != (
        EXPECTED_PREVIEW_WORKFLOW_SHA256
    ):
        problems.append(
            "preview workflow differs from the pinned reviewed bytes"
        )
    if re.search(r"(?m)^\s*pull_request:\s*$", text) is None:
        problems.append("preview workflow has no pull_request trigger")
    if "pull_request_target:" in text:
        problems.append("preview workflow uses pull_request_target")
    if re.search(r"(?im)id-token\s*:\s*write", text):
        problems.append("pull-request validation grants id-token: write")
    if re.search(r"(?m)^\s*environment\s*:", text):
        problems.append("pull-request validation enters an environment")
    if re.search(r"(?i)secrets\.[A-Za-z0-9_-]+", text):
        problems.append("pull-request validation references a secret")
    if "persist-credentials: false" not in text:
        problems.append(
            "pull-request validation persists checkout credentials"
        )
    if re.search(r"(?m)^\s{2}preview:\s*$", text) is None:
        problems.append("preview workflow has no preview job")
    return problems


def validate_trusted_workflow(text: str) -> list[str]:
    problems: list[str] = []
    if hashlib.sha256(text.encode("utf-8")).hexdigest() != (
        EXPECTED_VALIDATE_WORKFLOW_SHA256
    ):
        problems.append(
            "validation workflow differs from the pinned reviewed bytes"
        )
    required = (
        "  push:",
        "  schedule:",
        "  workflow_run:",
        "  statuses: write",
        "POLICY_SHA: ${{ github.sha }}",
        "POLICY_ROOT: ${{ github.workspace }}/policy",
        "ref: ${{ github.sha }}",
        "tools.ci.check_open_prs",
        "name: checks",
    )
    for fragment in required:
        if fragment not in text:
            problems.append(
                f"trusted validation workflow is missing {fragment}"
            )
    for forbidden in (
        "pull_request_target:",
        "github.event.pull_request.head.sha",
        "github.event.workflow_run.head_sha",
        "gh pr checkout",
    ):
        if forbidden in text:
            problems.append(
                f"trusted validation uses untrusted input {forbidden}"
            )
    if (
        "contents: read" not in text
        or "pull-requests: read" not in text
        or "actions: read" not in text
        or "persist-credentials: false" not in text
    ):
        problems.append(
            "trusted validation permissions or checkout differ"
        )
    return problems


def validate_docs_workflow(text: str) -> list[str]:
    problems: list[str] = []
    if hashlib.sha256(text.encode("utf-8")).hexdigest() != (
        EXPECTED_DOCS_WORKFLOW_SHA256
    ):
        problems.append(
            "documentation workflow differs from the pinned reviewed bytes"
        )
    required = (
        "  push:",
        "      - main",
        "  workflow_dispatch:",
        "  group: pages",
        "  cancel-in-progress: false",
        "      pages: write",
        "      id-token: write",
        "    environment: github-pages",
        "python -B -m unittest discover -q -s tests/docs -p 'test_*.py'",
        "actions/configure-pages@"
        "45bfe0192ca1faeb007ade9deae92b16b8254a0d",
        "actions/upload-pages-artifact@"
        "184611a949513b20f61dfa428290541c8711cfdf",
        "          path: docs/site",
        "actions/deploy-pages@"
        "368f82528645a54fb793d4d04e342629a3f51346",
        "persist-credentials: false",
    )
    for fragment in required:
        if fragment not in text:
            problems.append(
                f"documentation workflow is missing {fragment}"
            )
    for forbidden in (
        "pull_request:",
        "pull_request_target:",
        "secrets.",
        "azure/" + "login@",
        "deployment-token",
        "az staticwebapp",
    ):
        if forbidden in text:
            problems.append(
                f"documentation workflow uses forbidden boundary {forbidden}"
            )
    if text.count("id-token: write") != 1:
        problems.append(
            "documentation workflow does not isolate one Pages identity grant"
        )
    return problems


def guard_verification_script(text: str) -> list[tuple[int, str]]:
    lines = text.splitlines()
    jobs = [
        index
        for index, line in enumerate(lines)
        if line == "jobs:"
    ]
    if len(jobs) != 1:
        return []
    jobs_start = jobs[0]
    jobs_end = len(lines)
    for index in range(jobs_start + 1, len(lines)):
        if lines[index].strip() and not lines[index].startswith(" "):
            jobs_end = index
            break
    guards = [
        index
        for index in range(jobs_start + 1, jobs_end)
        if lines[index] == "  guard:"
    ]
    if len(guards) != 1:
        return []
    guard_start = guards[0]
    guard_end = jobs_end
    for index in range(guard_start + 1, jobs_end):
        if lines[index].strip() and len(lines[index]) - len(lines[index].lstrip()) <= 2:
            guard_end = index
            break
    guard = lines[guard_start + 1 : guard_end]
    binding = "${{ steps.verify.outputs.authorized }}"
    if guard.count(f"      authorized: {binding}") != 1:
        return []
    steps = [
        (index, line)
        for index, line in enumerate(guard)
        if line.startswith("    steps:")
    ]
    if len(steps) != 1 or steps[0][1] != "    steps:":
        return []
    steps_start = steps[0][0]
    entries: list[list[str]] = []
    entry: list[str] | None = None
    for line in guard[steps_start + 1 :]:
        if line.startswith("      - name: "):
            if entry is not None:
                entries.append(entry)
            entry = [line]
            continue
        if entry is not None:
            if line.strip() and len(line) - len(line.lstrip()) <= 4:
                break
            entry.append(line)
    if entry is not None:
        entries.append(entry)
    verify_steps = [
        entry
        for entry in entries
        if "        id: verify" in entry
    ]
    if len(verify_steps) != 1:
        return []
    verify = verify_steps[0]
    if any(
        line.strip().startswith("if:")
        or line.strip().startswith("continue-on-error:")
        for line in verify
    ):
        return []
    if verify[0] != "      - name: Verify commit and artifact digests":
        return []
    run_indexes = [
        index
        for index, line in enumerate(verify)
        if line == "        run: |"
    ]
    if len(run_indexes) != 1:
        return []
    run_index = run_indexes[0]
    pipe_indent = 8
    script: list[tuple[int, str]] = []
    for line in verify[run_index + 1 :]:
        if line.strip():
            indent = len(line) - len(line.lstrip())
            if indent <= pipe_indent:
                break
        else:
            script.append((0, ""))
            continue
        script.append((indent, line.strip()))
    nonblank_indents = [
        indent for indent, content in script if content
    ]
    if not nonblank_indents:
        return []
    minimum = min(nonblank_indents)
    return [
        (indent - minimum, content)
        for indent, content in script
        if content and not content.startswith("#")
    ]


def validate_release_workflow(text: str) -> list[str]:
    problems: list[str] = []
    if re.search(r"(?m)^\s*workflow_dispatch:\s*$", text) is None:
        problems.append("release workflow has no manual-only trigger")
    if re.search(
        r"(?m)^\s*(?:pull_request|push|schedule):\s*$", text
    ):
        problems.append("release workflow has an automatic trigger")
    if "environment: release" not in text:
        problems.append("release workflow has no release environment")
    for required in ("tag", "commit", "bundle_sha256"):
        if required not in text:
            problems.append(
                f"release workflow is missing {required}"
            )
    if "gh release" in text or "softprops/action-gh-release" in text:
        problems.append("release workflow publishes in WP-005")
    if "persist-credentials: false" not in text:
        problems.append(
            "release workflow persists checkout credentials"
        )
    if (
        "refs/heads/main" not in text
        or "merge-base --is-ancestor" not in text
    ):
        problems.append(
            "release workflow does not bind the commit to trusted main"
        )
    packaging = re.search(
        r"(?s)- name: Build deterministic contract artifact"
        r"(?P<body>.*?)(?=- name: Upload protected candidate)",
        text,
    )
    if (
        packaging is not None
        and "--tag \"$EXPECTED_TAG\"" in packaging.group("body")
        and "EXPECTED_TAG:" not in packaging.group("body")
    ):
        problems.append(
            "release packaging step has no expected tag binding"
        )
    return problems


def validate_workflows() -> list[str]:
    problems: list[str] = []
    specifications = (
        ("preview.yml", validate_pr_workflow),
        ("validate.yml", validate_trusted_workflow),
        ("release.yml", validate_release_workflow),
        ("docs.yml", validate_docs_workflow),
    )
    workflow_root = ROOT / ".github/workflows"
    names = (
        {
            path.name
            for path in workflow_root.glob("*.yml")
            if path.is_file()
        }
        | {
            path.name
            for path in workflow_root.glob("*.yaml")
            if path.is_file()
        }
        if workflow_root.is_dir()
        else set()
    )
    if names != EXPECTED_WORKFLOWS:
        problems.append(
            "workflow inventory differs from the reviewed set: "
            + ", ".join(sorted(names))
        )
    for filename, validator in specifications:
        path = ROOT / ".github/workflows" / filename
        if not path.is_file():
            problems.append(f"{path}: workflow is missing")
            continue
        text = path.read_text(encoding="utf-8")
        problems.extend(validator(text))
        for match in re.finditer(
            r"(?m)^\s*uses:\s*[^@\s]+@(\S+)\s*$", text
        ):
            if re.fullmatch(r"[0-9a-f]{40}", match.group(1)) is None:
                problems.append(
                    f"{path}: action is not pinned to a full commit SHA"
                )
        problems.extend(public_text_problems(path, text))
    return problems


def validate_no_runtime_configuration() -> list[str]:
    problems: list[str] = []
    for project in PROJECTS:
        directory = project.parent
        if (directory / "local.settings.json").exists():
            problems.append(
                f"{directory}: committed local settings are forbidden"
            )
        for path in directory.rglob("*.cs"):
            problems.extend(
                public_text_problems(
                    path, path.read_text(encoding="utf-8")
                )
            )
        for path in directory.rglob("*.json"):
            problems.extend(
                public_text_problems(
                    path, path.read_text(encoding="utf-8")
                )
            )
    return problems


def validate_changed_paths(
    base: str | None, head: str
) -> list[str]:
    if base is None:
        return []
    completed = subprocess.run(
        [
            "git",
            "-C",
            str(ROOT),
            "diff",
            "--name-only",
            f"{base}..{head}",
        ],
        check=False,
        capture_output=True,
        text=True,
    )
    if completed.returncode != 0:
        return [f"cannot enumerate changed paths: {completed.stderr.strip()}"]
    problems: list[str] = []
    for relative in completed.stdout.splitlines():
        if change_path_allowed(relative):
            continue
        problems.append(f"{relative}: outside reviewed allowed paths")
    return problems


def change_path_allowed(relative: str) -> bool:
    return relative in ALLOWED_CHANGE_FILES or any(
        relative.startswith(prefix)
        for prefix in ALLOWED_CHANGE_PREFIXES
    )


def validate_policy_scope(
    base: str | None,
    head: str,
) -> list[str]:
    if base is None:
        return []
    completed = subprocess.run(
        [
            "git",
            "-C",
            str(ROOT),
            "diff",
            "--no-renames",
            "--name-only",
            "-z",
            f"{base}..{head}",
        ],
        check=False,
        capture_output=True,
        text=True,
    )
    if completed.returncode != 0:
        return [
            "cannot enumerate protected policy paths: "
            + completed.stderr.strip()
        ]
    changed = {
        path
        for path in completed.stdout.split("\0")
        if path
    }
    modified = sorted(
        path
        for path in changed
        if path in PROTECTED_POLICY_PATHS
        or any(
            path.startswith(prefix)
            for prefix in PROTECTED_POLICY_PREFIXES
        )
    )
    if modified:
        return [
            "PR changes protected trusted policy path(s): "
            + ", ".join(modified)
        ]
    return []


def validate_repository_hygiene(
    checker: Path | None = None,
) -> list[str]:
    path = checker or ROOT / "tools/hygiene/check.py"
    if not path.is_file():
        return []
    completed = subprocess.run(
        [sys.executable, "-B", str(path), "--ci"],
        cwd=ROOT,
        check=False,
        capture_output=True,
        text=True,
    )
    if completed.returncode != 0:
        return ["repository hygiene checks failed"]
    return []


def validate_policy_only() -> list[str]:
    problems = validate_public_surface()
    problems.extend(validate_workflows())
    requirements = POLICY_ROOT / "tools/ci/requirements.txt"
    try:
        if requirements.read_text(
            encoding="utf-8"
        ).splitlines() != ["PyYAML==6.0.3"]:
            problems.append("trusted policy parser pin differs")
    except OSError as error:
        problems.append(f"{requirements}: parser pin is unavailable: {error}")
    for relative in (
        "tools/ci/check_build.py",
        "tools/ci/check_preview.py",
        "tools/ci/check_open_prs.py",
    ):
        path = POLICY_ROOT / relative
        if not path.is_file() or path.is_symlink():
            problems.append(f"{relative}: trusted policy is missing or linked")
            continue
        completed = subprocess.run(
            [sys.executable, "-m", "py_compile", str(path)],
            cwd=POLICY_ROOT,
            check=False,
            capture_output=True,
            text=True,
        )
        if completed.returncode != 0:
            problems.append(f"{relative}: trusted policy does not compile")
    tests = subprocess.run(
        [
            sys.executable,
            "-B",
            str(POLICY_ROOT / "tools/ci/test_check_open_prs.py"),
        ],
        cwd=POLICY_ROOT,
        check=False,
        capture_output=True,
        text=True,
    )
    if tests.returncode != 0:
        problems.append(
            "trusted policy tests failed: "
            + (tests.stderr or tests.stdout).strip()
        )
    return problems


def run_checks(
    *,
    base: str | None = None,
    head: str = "HEAD",
    data_only: bool = False,
    policy_only: bool = False,
) -> list[str]:
    if policy_only:
        return validate_policy_only()
    problems: list[str] = []
    if data_only:
        problems.extend(validate_policy_scope(base, head))
    problems.extend(validate_public_surface())
    for project in PROJECTS:
        problems.extend(validate_project(project))
    problems.extend(validate_package_pins())
    problems.extend(validate_workflows())
    problems.extend(validate_no_runtime_configuration())
    problems.extend(validate_changed_paths(base, head))
    if not data_only:
        problems.extend(validate_repository_hygiene())
    return problems


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base")
    parser.add_argument("--head", default="HEAD")
    parser.add_argument("--data-only", action="store_true")
    parser.add_argument("--policy-only", action="store_true")
    arguments = parser.parse_args()
    problems = run_checks(
        base=arguments.base,
        head=arguments.head,
        data_only=arguments.data_only,
        policy_only=arguments.policy_only,
    )
    if problems:
        for problem in problems:
            print(f"FAIL: {problem}")
        return 1
    print("Herald build boundary: pass")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
