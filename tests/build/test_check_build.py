from __future__ import annotations

import hashlib
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT))

from tools.ci.check_build import (  # noqa: E402
    change_path_allowed,
    run_checks,
    validate_docs_workflow,
    validate_policy_scope,
    validate_repository_hygiene,
    validate_pr_workflow,
    validate_release_workflow,
    validate_trusted_workflow,
)
from tools.ci.package_contract import package_contract  # noqa: E402


class BuildBoundaryTests(unittest.TestCase):
    def test_checked_in_scaffold_is_valid(self) -> None:
        self.assertEqual(run_checks(), [])
        self.assertEqual(run_checks(policy_only=True), [])

    def test_wp008_paths_are_admitted_only_when_reviewed(
        self,
    ) -> None:
        allowed = (
            ".github/CODEOWNERS",
            ".github/dependabot.yml",
            ".github/ISSUE_TEMPLATE/bug_report.md",
            ".github/PULL_REQUEST_TEMPLATE.md",
            "CONTRIBUTING.md",
            "tools/hygiene/check.py",
            "tools/github/verify.py",
            "src/Console/Program.cs",
            "docs/security/overview.md",
            "docs/site/index.html",
            "README.md",
            "tests/hygiene/test_check.py",
            "tests/workflows/test_lint.py",
            "tests/docs/test_site.py",
            "tests/github/test_verify.py",
        )
        self.assertTrue(
            all(change_path_allowed(path) for path in allowed)
        )
        self.assertFalse(change_path_allowed("config/private.json"))

    def test_documentation_workflow_is_pinned_to_public_site_boundary(
        self,
    ) -> None:
        docs = (
            ROOT / ".github/workflows/docs.yml"
        ).read_text(encoding="utf-8")
        self.assertEqual(validate_docs_workflow(docs), [])
        automatic_pull_request = docs.replace(
            "  workflow_dispatch:",
            "  pull_request:\n  workflow_dispatch:",
        )
        self.assertTrue(
            any(
                "forbidden boundary pull_request:" in problem
                for problem in validate_docs_workflow(
                    automatic_pull_request
                )
            )
        )
        redirected = docs.replace("path: docs/site", "path: docs/private")
        self.assertTrue(
            any(
                "path: docs/site" in problem
                for problem in validate_docs_workflow(redirected)
            )
        )
        leaked = docs + "\n  token: ${{ secrets.SWA_TOKEN }}\n"
        self.assertTrue(
            any(
                "forbidden boundary secrets." in problem
                for problem in validate_docs_workflow(leaked)
            )
        )

    def test_repository_hygiene_hook_fails_closed(
        self,
    ) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            checker = Path(temporary) / "check.py"
            checker.write_text("raise SystemExit(0)\n", encoding="utf-8")
            self.assertEqual(validate_repository_hygiene(checker), [])
            checker.write_text("raise SystemExit(1)\n", encoding="utf-8")
            self.assertEqual(
                validate_repository_hygiene(checker),
                ["repository hygiene checks failed"],
            )
        with patch(
            "tools.ci.check_build.validate_repository_hygiene",
            side_effect=AssertionError(
                "data-only validation executed a source checker"
            ),
        ):
            self.assertEqual(run_checks(data_only=True), [])

    def test_pr_workflow_rejects_secret_identity_and_target(
        self,
    ) -> None:
        preview = (
            ROOT / ".github/workflows/preview.yml"
        ).read_text(encoding="utf-8")
        self.assertEqual(validate_pr_workflow(preview), [])
        target = preview + "\n  pull_request_target:\n"
        self.assertIn(
            "preview workflow uses pull_request_target",
            validate_pr_workflow(target),
        )
        identity = preview + "\npermissions:\n  id-token: write\n"
        self.assertIn(
            "pull-request validation grants id-token: write",
            validate_pr_workflow(identity),
        )
        secret = preview + "\n  seeded: ${{ secrets.FAKE_TOKEN }}\n"
        self.assertIn(
            "pull-request validation references a secret",
            validate_pr_workflow(secret),
        )

        trusted = (
            ROOT / ".github/workflows/validate.yml"
        ).read_text(encoding="utf-8")
        self.assertEqual(validate_trusted_workflow(trusted), [])
        without_status_permission = trusted.replace(
            "  statuses: write\n",
            "",
            1,
        )
        self.assertIn(
            "trusted validation workflow is missing   statuses: write",
            validate_trusted_workflow(without_status_permission),
        )
        untrusted_head = trusted + (
            "\n  ref: ${{ github.event.workflow_run.head_sha }}\n"
        )
        self.assertIn(
            "trusted validation uses untrusted input "
            "github.event.workflow_run.head_sha",
            validate_trusted_workflow(untrusted_head),
        )

    def test_policy_scope_rejects_policy_mutations(
        self,
    ) -> None:
        with patch(
            "tools.ci.check_build.subprocess.run",
            return_value=SimpleNamespace(
                returncode=0,
                stdout="tools/ci/check_build.py\0tools/ci/renamed.py\0",
                stderr="",
            ),
        ) as git_diff:
            self.assertTrue(
                validate_policy_scope("a" * 40, "b" * 40)
            )
            self.assertIn(
                "--no-renames",
                git_diff.call_args.args[0],
            )
        with patch(
            "tools.ci.check_build.subprocess.run",
            return_value=SimpleNamespace(
                returncode=0,
                stdout="tools/ci/urllib/__init__.py\0",
                stderr="",
            ),
        ):
            self.assertTrue(
                validate_policy_scope("a" * 40, "b" * 40)
            )
        with patch(
            "tools.ci.check_build.subprocess.run",
            return_value=SimpleNamespace(
                returncode=0,
                stdout="src/Archive/Program.cs\0",
                stderr="",
            ),
        ):
            self.assertEqual(
                validate_policy_scope("a" * 40, "b" * 40),
                [],
            )

    def test_release_workflow_rejects_publication(self) -> None:
        valid = (
            ROOT / ".github/workflows/release.yml"
        ).read_text(encoding="utf-8")
        self.assertEqual(validate_release_workflow(valid), [])
        automatic = valid.replace(
            "workflow_dispatch:", "workflow_dispatch:\n  push:"
        )
        self.assertIn(
            "release workflow has an automatic trigger",
            validate_release_workflow(automatic),
        )
        publication = valid + (
            "\n      - run: gh release create v1.0.0\n"
        )
        self.assertIn(
            "release workflow publishes in WP-005",
            validate_release_workflow(publication),
        )
        packaging = re.search(
            r"(?s)- name: Build deterministic contract artifact"
            r".*?(?=- name: Upload protected candidate)",
            valid,
        )
        self.assertIsNotNone(packaging)
        assert packaging is not None
        seed = valid.replace(
            packaging.group(0),
            packaging.group(0).replace(
                "          EXPECTED_TAG: ${{ inputs.tag }}\n",
                "",
            ),
        )
        self.assertIn(
            "release packaging step has no expected tag binding",
            validate_release_workflow(seed),
        )

    def test_contract_package_is_deterministic(self) -> None:
        commit = subprocess.run(
            ["git", "-C", str(ROOT), "rev-parse", "HEAD"],
            check=True,
            capture_output=True,
            text=True,
        ).stdout.strip()
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            first = root / "first.zip"
            second = root / "second.zip"
            package_contract(
                commit=commit,
                expected_bundle_sha256=(
                    "b0ddb57dde8d3eb0888cdd0b2029e28e2788"
                    "fa06c201f13643d08d1489a75c24"
                ),
                output=first,
                source_ref="HEAD",
                tag="v1.2.3",
            )
            package_contract(
                commit=commit,
                expected_bundle_sha256=(
                    "b0ddb57dde8d3eb0888cdd0b2029e28e2788"
                    "fa06c201f13643d08d1489a75c24"
                ),
                output=second,
                source_ref="HEAD",
                tag="v1.2.3",
            )
            self.assertEqual(
                hashlib.sha256(first.read_bytes()).digest(),
                hashlib.sha256(second.read_bytes()).digest(),
            )
            self.assertTrue(first.with_suffix(".provenance.json").is_file())
            self.assertIn(
                '"tagProposal": "v1.2.3"',
                first.with_suffix(".provenance.json").read_text(
                    encoding="utf-8"
                ),
            )


if __name__ == "__main__":
    unittest.main()
