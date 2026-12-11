#!/usr/bin/env python3
from __future__ import annotations

import copy
import json
import subprocess
import sys
import tempfile
import unittest
import uuid
from datetime import datetime, timezone
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools" / "contract"))
import check_contract as contract  # noqa: E402


def synthetic_uuid(value: int) -> str:
    return str(uuid.UUID(int=value))


class ContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.subscription_id = synthetic_uuid(1)
        self.resource_id = (
            f"/subscriptions/{self.subscription_id}/resourceGroups/"
            "augur-rg/providers/Microsoft.Storage/storageAccounts/state"
        )

    def resource_event(self, event_type: str = "changed") -> dict[str, object]:
        observed_at = "2026-01-02T03:04:05Z"
        return {
            "specversion": "1.0",
            "id": f"resource-{event_type}-0001",
            "source": (
                "urn:herald:subscription:"
                + self.subscription_id
            ),
            "type": f"feed.resource.{event_type}.v2",
            "subject": self.resource_id,
            "time": observed_at,
            "datacontenttype": "application/json",
            "data": {
                "subscriptionId": self.subscription_id,
                "resourceType": (
                    "Microsoft.Storage/storageAccounts"
                ),
                "operation": (
                    "delete" if event_type == "deleted" else "write"
                ),
                "outcome": "Succeeded",
                "occurredAt": "2026-01-02T03:03:55Z",
                "observedAt": observed_at,
            },
        }

    def connected_event(self) -> dict[str, object]:
        connected_at = "2026-01-02T03:04:05Z"
        return {
            "specversion": "1.0",
            "id": (
                "subscription-"
                + contract.connection_event_id(
                    self.subscription_id, 7, connected_at
                )
            ),
            "source": (
                "urn:herald:subscription:"
                + self.subscription_id
            ),
            "type": "feed.subscription.connected.v2",
            "time": connected_at,
            "datacontenttype": "application/json",
            "data": {
                "subscriptionId": self.subscription_id,
                "connectionGeneration": 7,
                "connectedAt": connected_at,
            },
        }

    def registry_entry(self) -> dict[str, object]:
        return {
            "schemaVersion": 1,
            "entryId": "augur-archive",
            "consumerId": "augur",
            "revision": 2,
            "reviewedAt": "2026-01-01T00:00:00Z",
            "reviewExpiresAt": "2026-12-31T00:00:00Z",
            "scope": {
                "subscriptionId": self.subscription_id,
                "resourceGroups": ["augur-rg"],
                "resourceTypes": [
                    "Microsoft.Storage/storageAccounts"
                ],
                "operations": ["write", "delete"],
                "eventTypes": [
                    "feed.resource.changed.v2",
                    "feed.resource.deleted.v2",
                ],
            },
            "destination": {
                "type": "storage_queue",
                "resourceId": (
                    f"/subscriptions/{self.subscription_id}/"
                    "resourceGroups/augur-rg/providers/"
                    "Microsoft.Storage/storageAccounts/state/"
                    "queueServices/default/queues/augur-events"
                ),
            },
            "deliveryIdentityRef": "augur-archive-delivery",
            "retry": {
                "maxAttempts": 5,
                "initialBackoffSeconds": 30,
            },
            "enabled": True,
        }

    def replay_command(self) -> dict[str, object]:
        return {
            "schemaVersion": 1,
            "command": "replay",
            "replayId": "replay-0001",
            "consumerId": "augur",
            "registryEntryId": "augur-archive",
            "registryRevision": 2,
            "requestedBy": "command:replay-approved",
            "requestedAt": "2026-01-10T00:00:00Z",
            "fromInclusive": "2026-01-01T00:00:00Z",
            "toExclusive": "2026-01-10T00:00:00Z",
            "scope": {
                "subscriptionId": self.subscription_id,
                "resourceGroups": ["augur-rg"],
                "resourceTypes": [
                    "Microsoft.Storage/storageAccounts"
                ],
                "eventTypes": [
                    "feed.resource.changed.v2"
                ],
            },
        }

    def assert_invalid(
        self, value: dict[str, object], validator
    ) -> None:
        with self.assertRaises(contract.ContractError):
            validator(value)

    def test_event_types_and_source_id_are_distinct(self) -> None:
        for event in (
            self.resource_event("changed"),
            self.resource_event("deleted"),
            self.connected_event(),
        ):
            self.assertEqual(contract.validate_event(event), event)

        resource_control = self.connected_event()
        resource_control["data"]["resourceId"] = self.resource_id
        self.assert_invalid(resource_control, contract.validate_event)
        resource_control = self.connected_event()
        resource_control["subject"] = self.resource_id
        resource_control["data"]["operation"] = "write"
        self.assert_invalid(
            resource_control, contract.sanitize_event
        )
        data_subject_control = self.connected_event()
        data_subject_control["data"]["subject"] = self.resource_id
        self.assert_invalid(
            data_subject_control, contract.sanitize_event
        )

        wrong_major = self.resource_event()
        wrong_major["type"] = "feed.resource.changed.v1"
        self.assert_invalid(wrong_major, contract.validate_event)

        first = self.resource_event()
        second = copy.deepcopy(first)
        second["source"] = (
            "urn:herald:subscription:"
            + synthetic_uuid(2)
        )
        second["data"]["subscriptionId"] = synthetic_uuid(2)
        second["subject"] = second["subject"].replace(
            self.subscription_id, synthetic_uuid(2)
        )
        self.assertNotEqual(
            contract.event_dedup_key(first),
            contract.event_dedup_key(second),
        )

        changed = self.resource_event()
        changed["data"]["operation"] = "delete"
        self.assert_invalid(changed, contract.validate_event)
        deleted = self.resource_event("deleted")
        deleted["data"]["operation"] = "write"
        self.assert_invalid(deleted, contract.validate_event)

    def test_event_relationships_and_size_are_strict(self) -> None:
        mutations = (
            ("source", lambda event: event.__setitem__("source", "urn:herald:subscription:" + synthetic_uuid(2))),
            ("subject", lambda event: event.__setitem__("subject", "/subscriptions/not-a-scope")),
            ("data-subscription", lambda event: event["data"].__setitem__("subscriptionId", synthetic_uuid(2))),
            ("resource-type", lambda event: event["data"].__setitem__("resourceType", "Microsoft.Compute/virtualMachines")),
            ("observed", lambda event: event["data"].__setitem__("observedAt", "2026-01-02T03:00:00Z")),
            ("time", lambda event: event.__setitem__("time", "2026-01-02T03:04:06Z")),
            ("id", lambda event: event.__setitem__("id", "")),
            (
                "uppercase-source",
                lambda event: event.__setitem__(
                    "source",
                    event["source"].upper(),
                ),
            ),
            (
                "fractional-time",
                lambda event: event.__setitem__(
                    "time", "2026-01-02T03:04:05.000Z"
                ),
            ),
            (
                "basic-time",
                lambda event: event.__setitem__(
                    "time", "20260102T030405Z"
                ),
            ),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                event = self.resource_event()
                mutate(event)
                self.assert_invalid(event, contract.validate_event)

        oversized = self.resource_event()
        oversized["data"]["oversized"] = "x" * contract.MAX_EVENT_BYTES
        with self.assertRaises(contract.ContractError):
            contract.sanitize_event(oversized)

        connected = self.connected_event()
        connected["id"] = "subscription-incorrect"
        self.assert_invalid(connected, contract.validate_event)
        connected["data"]["connectionGeneration"] = 0
        self.assert_invalid(connected, contract.validate_event)

        for bad_type in (None, [], {}, 1, True):
            with self.subTest(bad_type=bad_type):
                event = self.resource_event()
                event["type"] = bad_type
                self.assert_invalid(event, contract.validate_event)
        for bad_operation in (None, [], {}, 1, True):
            with self.subTest(bad_operation=bad_operation):
                event = self.resource_event()
                event["data"]["operation"] = bad_operation
                self.assert_invalid(event, contract.validate_event)

    def test_publish_output_drops_bounded_untrusted_fields(
        self,
    ) -> None:
        event = self.resource_event()
        event["authorization"] = "raw-identity-claim"
        event["traceid"] = "trace-0001"
        event["data"]["identity"] = {
            "claims": ["untrusted"]
        }
        event["data"]["sourcePayload"] = {
            "arbitrary": "not-published"
        }
        published = contract.sanitize_event(event)
        self.assertEqual(contract.validate_event(published), published)
        self.assertNotIn("authorization", published)
        self.assertNotIn("traceid", published)
        self.assertNotIn("identity", published["data"])
        self.assertNotIn("sourcePayload", published["data"])

        missing = copy.deepcopy(event)
        missing["data"].pop("resourceType")
        self.assert_invalid(missing, contract.sanitize_event)
        noncanonical_context = copy.deepcopy(event)
        noncanonical_context["dataschema"] = (
            "urn:herald:contract:resource:2"
        )
        self.assert_invalid(
            noncanonical_context, contract.sanitize_event
        )

        too_many = copy.deepcopy(event)
        for index in range(contract.MAX_UNKNOWN_FIELDS + 1):
            too_many[f"trace{index}"] = str(index)
        self.assert_invalid(too_many, contract.sanitize_event)

        oversized_extension = copy.deepcopy(event)
        oversized_extension["trace"] = (
            "x" * (contract.MAX_UNKNOWN_VALUE_BYTES + 1)
        )
        self.assert_invalid(
            oversized_extension, contract.sanitize_event
        )

    def test_registry_and_replay_are_scoped_and_bounded(
        self,
    ) -> None:
        registry = self.registry_entry()
        replay = self.replay_command()
        self.assertEqual(
            contract.validate_registry(registry), registry
        )
        self.assertEqual(
            contract.validate_replay(replay, registry), replay
        )
        contradictory_grant = copy.deepcopy(registry)
        contradictory_grant["scope"]["eventTypes"] = [
            "feed.resource.deleted.v2"
        ]
        contradictory_grant["scope"]["operations"] = ["write"]
        self.assert_invalid(
            contradictory_grant, contract.validate_registry
        )
        for invalid_resource_type in (
            "A/b",
            "Microsoft..Storage/x",
            "Microsoft.Storage/9x",
            "Microsoft.Storage/x-",
        ):
            with self.subTest(
                invalid_resource_type=invalid_resource_type
            ):
                malformed = copy.deepcopy(registry)
                malformed["scope"][
                    "resourceTypes"
                ] = [invalid_resource_type]
                self.assert_invalid(
                    malformed, contract.validate_registry
                )

        for field in (
            "credential",
            "connectionString",
            "sharedAccessSignature",
        ):
            with self.subTest(field=field):
                value = copy.deepcopy(registry)
                value["destination"][field] = "raw"
                self.assert_invalid(value, contract.validate_registry)
        credential_identity = copy.deepcopy(registry)
        credential_identity["deliveryIdentityRef"] = (
            "RootManageSharedAccessKey"
        )
        self.assert_invalid(
            credential_identity, contract.validate_registry
        )
        for invalid_resource_id in (
            registry["destination"]["resourceId"]
            + "?sv=2024&sig=raw",
            (
                f"/subscriptions/{self.subscription_id}/"
                "resourceGroups/augur-rg/providers/"
                "Microsoft.Compute/virtualMachines/vm1/providers/"
                "Microsoft.Storage/storageAccounts/state/"
                "queueServices/default/queues/events"
            ),
            (
                f"/subscriptions/{self.subscription_id}/"
                "resourceGroups/augur-rg/providers/"
                "Microsoft.Storage/queueServices/default/queues/events"
            ),
        ):
            with self.subTest(
                invalid_resource_id=invalid_resource_id
            ):
                malformed = copy.deepcopy(registry)
                malformed["destination"][
                    "resourceId"
                ] = invalid_resource_id
                self.assert_invalid(
                    malformed, contract.validate_registry
                )

        cross_consumer = copy.deepcopy(replay)
        cross_consumer["consumerId"] = "herald-other"
        with self.assertRaises(contract.ContractError):
            contract.validate_replay(cross_consumer, registry)

        cross_subscription = copy.deepcopy(replay)
        cross_subscription["scope"]["subscriptionId"] = (
            synthetic_uuid(2)
        )
        with self.assertRaises(contract.ContractError):
            contract.validate_replay(cross_subscription, registry)

        old_replay = copy.deepcopy(replay)
        old_replay["fromInclusive"] = "2025-12-01T00:00:00Z"
        with self.assertRaises(contract.ContractError):
            contract.validate_replay(old_replay, registry)
        exact_window = copy.deepcopy(replay)
        exact_window["toExclusive"] = "2026-01-15T00:00:00Z"
        exact_window["requestedAt"] = "2026-01-15T00:00:00Z"
        with self.assertRaises(contract.ContractError):
            contract.validate_replay(exact_window, registry)

        future_replay = copy.deepcopy(replay)
        future_replay["toExclusive"] = "2026-01-11T00:00:00Z"
        with self.assertRaises(contract.ContractError):
            contract.validate_replay(future_replay, registry)
        stale_registry_revision = copy.deepcopy(replay)
        stale_registry_revision["registryRevision"] = 1
        with self.assertRaises(contract.ContractError):
            contract.validate_replay(
                stale_registry_revision, registry
            )

        expired = copy.deepcopy(registry)
        with self.assertRaises(contract.ContractError):
            contract.validate_registry(
                expired,
                as_of=datetime(
                    2027, 1, 1, tzinfo=timezone.utc
                ),
            )
        future_review = copy.deepcopy(registry)
        future_review["reviewedAt"] = "2027-01-01T00:00:00Z"
        with self.assertRaises(contract.ContractError):
            contract.validate_registry(
                future_review,
                as_of=datetime(
                    2026, 6, 1, tzinfo=timezone.utc
                ),
            )
        expiring_at_command = copy.deepcopy(registry)
        with self.assertRaises(contract.ContractError):
            contract.validate_registry(
                expiring_at_command,
                as_of=datetime(
                    2026, 12, 31, tzinfo=timezone.utc
                ),
            )
        for bad_schema in (True, 1.0, [], {}):
            with self.subTest(bad_schema=bad_schema):
                malformed = copy.deepcopy(registry)
                malformed["schemaVersion"] = bad_schema
                self.assert_invalid(
                    malformed, contract.validate_registry
                )

    def test_bundle_manifest_is_portable_and_tamper_evident(
        self,
    ) -> None:
        manifest = contract.build_bundle_manifest(ROOT)
        contract.verify_bundle_manifest(
            ROOT, manifest_path=None, manifest=manifest
        )
        with tempfile.TemporaryDirectory() as temporary:
            temporary_root = Path(temporary)
            copied_manifest = copy.deepcopy(manifest)
            for entry in copied_manifest["files"]:
                source = ROOT / entry["path"]
                destination = temporary_root / entry["path"]
                destination.parent.mkdir(
                    parents=True, exist_ok=True
                )
                destination.write_bytes(source.read_bytes())
            target = (
                temporary_root
                / copied_manifest["files"][0]["path"]
            )
            target.write_bytes(
                contract.normalized_bundle_bytes(
                    target.read_bytes()
                ).replace(b"\n", b"\r\n")
            )
            contract.verify_bundle_manifest(
                temporary_root,
                manifest_path=None,
                manifest=copied_manifest,
            )
            target.write_bytes(target.read_bytes() + b"tamper\n")
            with self.assertRaises(contract.ContractError):
                contract.verify_bundle_manifest(
                    temporary_root,
                    manifest_path=None,
                    manifest=copied_manifest,
                )

        serialized = contract.canonical_json_bytes(manifest)
        self.assertEqual(
            serialized,
            contract.canonical_json_bytes(
                json.loads(serialized)
            ),
        )
        reversed_manifest = copy.deepcopy(manifest)
        reversed_manifest["files"] = list(
            reversed(reversed_manifest["files"])
        )
        with self.assertRaises(contract.ContractError):
            contract.verify_bundle_manifest(
                ROOT,
                manifest_path=None,
                manifest=reversed_manifest,
            )
        for field, bad_value in (
            ("schemaVersion", True),
            ("majorVersion", 2.0),
        ):
            with self.subTest(field=field):
                malformed_manifest = copy.deepcopy(manifest)
                malformed_manifest[field] = bad_value
                payload = contract._manifest_payload(
                    malformed_manifest["files"]
                )
                payload[field] = bad_value
                malformed_manifest["bundleSha256"] = (
                    contract.hashlib.sha256(
                        contract.canonical_json_bytes(payload)
                    ).hexdigest()
                )
                with self.assertRaises(contract.ContractError):
                    contract.verify_bundle_manifest(
                        ROOT,
                        manifest_path=None,
                        manifest=malformed_manifest,
                    )
        malformed_digest = copy.deepcopy(manifest)
        malformed_digest["files"][0]["sha256"] = None
        with self.assertRaises(contract.ContractError):
            contract.verify_bundle_manifest(
                ROOT,
                manifest_path=None,
                manifest=malformed_digest,
            )

    def test_published_schemas_are_strict_and_major_versioned(
        self,
    ) -> None:
        expected_types = {
            "resource-changed-v2.schema.json": (
                "feed.resource.changed.v2"
            ),
            "resource-deleted-v2.schema.json": (
                "feed.resource.deleted.v2"
            ),
            "subscription-connected-v2.schema.json": (
                "feed.subscription.connected.v2"
            ),
        }
        for name, expected_type in expected_types.items():
            with self.subTest(name=name):
                schema = contract.load_json(
                    ROOT / "contracts" / "feed" / name
                )
                self.assertEqual(
                    schema["properties"]["type"]["const"],
                    expected_type,
                )
                self.assertFalse(
                    schema["additionalProperties"]
                )
                self.assertFalse(
                    schema["properties"]["data"][
                        "additionalProperties"
                    ]
                )
        registry_schema = contract.load_json(
            ROOT
            / "registry"
            / "schema"
            / "subscriber-registry.schema.json"
        )
        replay_schema = contract.load_json(
            ROOT
            / "registry"
            / "schema"
            / "replay-command.schema.json"
        )
        self.assertFalse(registry_schema["additionalProperties"])
        self.assertFalse(replay_schema["additionalProperties"])

    def test_cli_verifies_the_committed_bundle(self) -> None:
        result = subprocess.run(
            [
                sys.executable,
                "-B",
                str(ROOT / "tools" / "contract" / "check_contract.py"),
                "verify-bundle",
                "--manifest",
                "contracts/feed/bundle-manifest.json",
            ],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(
            result.returncode,
            0,
            result.stdout + result.stderr,
        )
        portable = subprocess.run(
            [
                sys.executable,
                "-B",
                str(
                    ROOT
                    / "contracts"
                    / "feed"
                    / "verify_bundle.py"
                ),
            ],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(
            portable.returncode,
            0,
            portable.stdout + portable.stderr,
        )


if __name__ == "__main__":
    unittest.main()
