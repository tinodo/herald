#!/usr/bin/env python3
"""Validate and package Herald's versioned feed contract offline."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Iterable


ROOT = Path(__file__).resolve().parents[2]
MAX_EVENT_BYTES = 64 * 1024
MAX_UNKNOWN_FIELDS = 8
MAX_UNKNOWN_VALUE_BYTES = 4096
MAX_FILTER_VALUES = 25
MAX_REPLAY_DAYS = 14
UUID_PATTERN = re.compile(
    r"^[0-9a-f]{8}-"
    r"[0-9a-f]{4}-"
    r"[0-9a-f]{4}-"
    r"[0-9a-f]{4}-"
    r"[0-9a-f]{12}$"
)
SOURCE_PATTERN = re.compile(
    r"^urn:herald:subscription:"
    r"([0-9a-f]{8}-[0-9a-f]{4}-"
    r"[0-9a-f]{4}-[0-9a-f]{4}-"
    r"[0-9a-f]{12})$"
)
SYMBOL_PATTERN = re.compile(
    r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$"
)
CLOUD_EVENT_ID_PATTERN = re.compile(
    r"^[A-Za-z0-9][A-Za-z0-9._:-]{0,199}$"
)
ARM_PROVIDER_PATTERN = re.compile(
    r"^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*"
    r"(?:\.[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*)+$"
)
ARM_TYPE_PATTERN = re.compile(
    r"^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*$"
)
ARM_NAME_PATTERN = re.compile(
    r"^[A-Za-z0-9][A-Za-z0-9._()-]*$"
)
RESOURCE_TYPE_PATTERN = re.compile(
    r"^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*"
    r"(?:\.[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*)+/"
    r"(?:(?![Pp][Rr][Oo][Vv][Ii][Dd][Ee][Rr][Ss](?:/|$))"
    r"[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*)"
    r"(?:/(?:(?![Pp][Rr][Oo][Vv][Ii][Dd][Ee][Rr][Ss](?:/|$))"
    r"[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*))*$"
)
EVENT_TYPES = {
    "feed.resource.changed.v2",
    "feed.resource.deleted.v2",
    "feed.subscription.connected.v2",
}
RESOURCE_EVENT_TYPES = {
    "feed.resource.changed.v2",
    "feed.resource.deleted.v2",
}
DESTINATION_TYPES = {
    "storage_queue",
    "service_bus_queue",
    "service_bus_topic",
    "event_hub",
}
OPERATIONS = {"write", "action", "delete"}
BUNDLE_FILES = (
    "contracts/feed/resource-changed-v2.schema.json",
    "contracts/feed/resource-deleted-v2.schema.json",
    "contracts/feed/subscription-connected-v2.schema.json",
    "contracts/feed/verify_bundle.py",
    "registry/schema/subscriber-registry.schema.json",
    "registry/schema/replay-command.schema.json",
    "docs/contracts/README.md",
)


class ContractError(ValueError):
    pass


def canonical_json_bytes(value: Any) -> bytes:
    try:
        return json.dumps(
            value,
            ensure_ascii=True,
            allow_nan=False,
            sort_keys=True,
            separators=(",", ":"),
        ).encode("utf-8")
    except (RecursionError, TypeError, ValueError) as error:
        raise ContractError(f"Value cannot be encoded as canonical JSON: {error}") from error


def normalized_bundle_bytes(raw: bytes) -> bytes:
    return raw.replace(b"\r\n", b"\n").replace(b"\r", b"\n")


def load_json_bytes(raw: bytes, path: Path) -> Any:
    try:
        text = raw.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ContractError(f"{path}: expected UTF-8 JSON") from error

    def reject_duplicate_keys(
        pairs: list[tuple[str, Any]]
    ) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, child in pairs:
            if key in result:
                raise ContractError(
                    f"{path}: duplicate JSON key {key!r}"
                )
            result[key] = child
        return result

    try:
        return json.loads(
            text,
            object_pairs_hook=reject_duplicate_keys,
            parse_constant=lambda value: (_ for _ in ()).throw(
                ContractError(f"{path}: invalid JSON constant {value}")
            ),
        )
    except (json.JSONDecodeError, RecursionError, ValueError) as error:
        raise ContractError(
            f"{path}: invalid JSON"
        ) from error


def load_json(path: Path) -> Any:
    try:
        return load_json_bytes(path.read_bytes(), path)
    except OSError as error:
        raise ContractError(f"Cannot read {path}: {error}") from error


def require_object(value: Any, where: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        raise ContractError(f"{where}: expected an object")
    return value


def require_exact_keys(
    value: dict[str, Any], expected: set[str], where: str
) -> None:
    if set(value) != expected:
        missing = sorted(expected - set(value))
        extra = sorted(set(value) - expected)
        raise ContractError(
            f"{where}: fields differ (missing={missing!r}, "
            f"extra={extra!r})"
        )


def require_string(
    value: Any,
    where: str,
    *,
    minimum: int = 1,
    maximum: int = 256,
    pattern: re.Pattern[str] | None = None,
) -> str:
    if (
        not isinstance(value, str)
        or not minimum <= len(value) <= maximum
        or value != value.strip()
        or any(ord(character) < 0x20 or ord(character) > 0x7E for character in value)
    ):
        raise ContractError(
            f"{where}: expected a trimmed printable ASCII string "
            f"of length {minimum}..{maximum}"
        )
    if pattern is not None and pattern.fullmatch(value) is None:
        raise ContractError(f"{where}: value does not match its contract")
    return value


def parse_uuid(value: Any, where: str) -> str:
    text = require_string(
        value, where, minimum=36, maximum=36, pattern=UUID_PATTERN
    )
    try:
        parsed = uuid.UUID(text)
    except ValueError as error:
        raise ContractError(f"{where}: expected a UUID") from error
    canonical = str(parsed)
    if text != canonical:
        raise ContractError(
            f"{where}: expected a lowercase canonical UUID"
        )
    return canonical


def parse_utc_time(value: Any, where: str) -> datetime:
    text = require_string(value, where, maximum=40)
    if re.fullmatch(
        r"[0-9]{4}-[0-9]{2}-[0-9]{2}T"
        r"[0-9]{2}:[0-9]{2}:[0-9]{2}"
        r"Z",
        text,
    ) is None:
        raise ContractError(f"{where}: expected an explicit UTC Z time")
    try:
        parsed = datetime.fromisoformat(text[:-1] + "+00:00")
    except ValueError as error:
        raise ContractError(f"{where}: invalid RFC 3339 time") from error
    if parsed.tzinfo is None or parsed.utcoffset() != timedelta(0):
        raise ContractError(f"{where}: expected UTC")
    return parsed


def require_unique_strings(
    value: Any,
    where: str,
    *,
    maximum: int = MAX_FILTER_VALUES,
) -> list[str]:
    if not isinstance(value, list) or not 1 <= len(value) <= maximum:
        raise ContractError(
            f"{where}: expected 1..{maximum} values"
        )
    strings = [
        require_string(item, f"{where}[{index}]", maximum=256)
        for index, item in enumerate(value)
    ]
    folded = [item.casefold() for item in strings]
    if len(folded) != len(set(folded)):
        raise ContractError(f"{where}: values must be unique")
    return strings


def parse_source(value: Any) -> str:
    source = require_string(value, "$.source", maximum=128)
    match = SOURCE_PATTERN.fullmatch(source)
    if match is None:
        raise ContractError(
            "$.source: expected urn:herald:subscription:<UUID>"
        )
    return parse_uuid(match.group(1), "$.source.subscriptionId")


def parse_arm_resource_id(
    value: Any,
    where: str,
    *,
    allow_nested_provider: bool = True,
) -> tuple[str, str]:
    resource_id = require_string(value, where, maximum=1024)
    parts = resource_id[1:].split("/")
    if (
        not resource_id.startswith("/")
        or len(parts) < 8
        or parts[0] != "subscriptions"
        or parts[2] != "resourceGroups"
        or parts[4] != "providers"
        or any(not part or part in {".", ".."} for part in parts)
        or any(
            not 0x20 <= ord(character) <= 0x7E
            for character in resource_id
        )
    ):
        raise ContractError(
            f"{where}: expected a canonical resource-group ARM ID"
        )
    subscription_id = parse_uuid(parts[1], f"{where}.subscriptionId")
    if re.fullmatch(
        r"[A-Za-z0-9][A-Za-z0-9._()-]{0,79}", parts[3]
    ) is None:
        raise ContractError(f"{where}: invalid resource-group name")
    provider_parts = parts[5:]
    if (
        len(provider_parts) < 3
        or ARM_PROVIDER_PATTERN.fullmatch(provider_parts[0]) is None
    ):
        raise ContractError(f"{where}: invalid provider path")
    type_parts: list[str] = []
    current_provider = provider_parts[0]
    index = 1
    pairs_in_provider = 0
    while index < len(provider_parts):
        if provider_parts[index].casefold() == "providers":
            if (
                not allow_nested_provider
                or pairs_in_provider == 0
                or index + 3 >= len(provider_parts)
                or ARM_PROVIDER_PATTERN.fullmatch(
                    provider_parts[index + 1]
                )
                is None
            ):
                raise ContractError(f"{where}: invalid nested provider")
            current_provider = provider_parts[index + 1]
            index += 2
            type_parts = []
            pairs_in_provider = 0
            continue
        if (
            index + 1 >= len(provider_parts)
            or provider_parts[index].casefold() == "providers"
            or ARM_TYPE_PATTERN.fullmatch(provider_parts[index])
            is None
            or ARM_NAME_PATTERN.fullmatch(provider_parts[index + 1])
            is None
        ):
            raise ContractError(f"{where}: invalid resource type/name pair")
        type_parts.append(provider_parts[index])
        index += 2
        pairs_in_provider += 1
    if pairs_in_provider == 0:
        raise ContractError(f"{where}: provider path has no resource")
    resource_type = f"{current_provider}/{'/'.join(type_parts)}"
    if RESOURCE_TYPE_PATTERN.fullmatch(resource_type) is None:
        raise ContractError(f"{where}: invalid resource type")
    return subscription_id, resource_type


def connection_event_id(
    subscription_id: str, generation: int, connected_at: str
) -> str:
    raw = (
        f"{subscription_id.casefold()}|{generation}|{connected_at}"
    ).encode("utf-8")
    return hashlib.sha256(raw).hexdigest()[:32]


def event_dedup_key(event: dict[str, Any]) -> str:
    validated = validate_event(event)
    return hashlib.sha256(
        canonical_json_bytes(
            [validated["source"], validated["id"]]
        )
    ).hexdigest()


def validate_event(value: Any) -> dict[str, Any]:
    event = require_object(value, "$")
    if len(canonical_json_bytes(event)) > MAX_EVENT_BYTES:
        raise ContractError("$.size: event exceeds 64 KiB")
    event_type = event.get("type")
    if (
        not isinstance(event_type, str)
        or event_type not in EVENT_TYPES
    ):
        raise ContractError("$.type: event type is not in the v2 contract")
    base = {
        "specversion",
        "id",
        "source",
        "type",
        "time",
        "datacontenttype",
        "data",
    }
    expected = base | ({"subject"} if event_type in RESOURCE_EVENT_TYPES else set())
    require_exact_keys(event, expected, "$")
    if event["specversion"] != "1.0":
        raise ContractError("$.specversion: only CloudEvents 1.0 is allowed")
    if event["datacontenttype"] != "application/json":
        raise ContractError(
            "$.datacontenttype: only application/json is allowed"
        )
    require_string(
        event["id"],
        "$.id",
        maximum=200,
        pattern=CLOUD_EVENT_ID_PATTERN,
    )
    source_subscription = parse_source(event["source"])
    parse_utc_time(event["time"], "$.time")
    data = require_object(event["data"], "$.data")
    if event_type in RESOURCE_EVENT_TYPES:
        require_exact_keys(
            data,
            {
                "subscriptionId",
                "resourceType",
                "operation",
                "outcome",
                "occurredAt",
                "observedAt",
            },
            "$.data",
        )
        data_subscription = parse_uuid(
            data["subscriptionId"], "$.data.subscriptionId"
        )
        subject_subscription, subject_type = parse_arm_resource_id(
            event["subject"], "$.subject",
            allow_nested_provider=False,
        )
        if source_subscription != data_subscription:
            raise ContractError(
                "$.source: source subscription differs from data"
            )
        if subject_subscription != data_subscription:
            raise ContractError(
                "$.subject: subject subscription differs from data"
            )
        resource_type = require_string(
            data["resourceType"],
            "$.data.resourceType",
            maximum=160,
            pattern=RESOURCE_TYPE_PATTERN,
        )
        if resource_type != subject_type:
            raise ContractError(
                "$.data.resourceType: does not match the subject"
            )
        operation = data["operation"]
        if event_type == "feed.resource.changed.v2":
            if not isinstance(operation, str) or operation not in {
                "write",
                "action",
            }:
                raise ContractError(
                    "$.data.operation: changed event needs write or action"
                )
        elif not isinstance(operation, str) or operation != "delete":
            raise ContractError(
                "$.data.operation: deleted event needs delete"
            )
        if data["outcome"] != "Succeeded":
            raise ContractError("$.data.outcome: only Succeeded is allowed")
        occurred = parse_utc_time(
            data["occurredAt"], "$.data.occurredAt"
        )
        observed = parse_utc_time(
            data["observedAt"], "$.data.observedAt"
        )
        if occurred > observed:
            raise ContractError(
                "$.data.occurredAt: cannot follow observedAt"
            )
        if parse_utc_time(event["time"], "$.time") != observed:
            raise ContractError(
                "$.time: must equal data.observedAt"
            )
    else:
        require_exact_keys(
            data,
            {
                "subscriptionId",
                "connectionGeneration",
                "connectedAt",
            },
            "$.data",
        )
        data_subscription = parse_uuid(
            data["subscriptionId"], "$.data.subscriptionId"
        )
        if data_subscription != source_subscription:
            raise ContractError(
                "$.source: source subscription differs from control data"
            )
        generation = data["connectionGeneration"]
        if type(generation) is not int or generation < 1:
            raise ContractError(
                "$.data.connectionGeneration: expected a positive integer"
            )
        connected_at = require_string(
            data["connectedAt"],
            "$.data.connectedAt",
            maximum=40,
        )
        parse_utc_time(connected_at, "$.data.connectedAt")
        if parse_utc_time(event["time"], "$.time") != parse_utc_time(
            connected_at, "$.data.connectedAt"
        ):
            raise ContractError(
                "$.time: must equal data.connectedAt"
            )
        expected_id = (
            "subscription-"
            + connection_event_id(
                data_subscription, generation, connected_at
            )
        )
        if event["id"] != expected_id:
            raise ContractError(
                "$.id: connection event id is not deterministic"
            )
    return event


def _bounded_unknown(value: Any, where: str, depth: int = 0) -> None:
    if len(canonical_json_bytes(value)) > MAX_UNKNOWN_VALUE_BYTES:
        raise ContractError(f"{where}: unknown value is too large")
    if depth > 4:
        raise ContractError(f"{where}: unknown value is too deeply nested")
    if isinstance(value, (dict, list)):
        if len(canonical_json_bytes(value)) > MAX_UNKNOWN_VALUE_BYTES:
            raise ContractError(f"{where}: unknown value is too large")
        if isinstance(value, dict):
            if any(
                not isinstance(key, str)
                or not key
                or len(key) > 80
                or any(
                    ord(character) < 0x20
                    or ord(character) > 0x7E
                    for character in key
                )
                for key in value
            ):
                raise ContractError(f"{where}: invalid unknown field name")
            for key, child in value.items():
                _bounded_unknown(child, f"{where}.{key}", depth + 1)
        else:
            for index, child in enumerate(value):
                _bounded_unknown(child, f"{where}[{index}]", depth + 1)
        return
    if value is not None and not isinstance(
        value, (str, bool, int, float)
    ):
        raise ContractError(f"{where}: unsupported unknown value")
    if isinstance(value, str) and (
        len(value) > MAX_UNKNOWN_VALUE_BYTES
        or any(
            ord(character) < 0x20 or ord(character) > 0x7E
            for character in value
        )
    ):
        raise ContractError(f"{where}: unknown string is out of bounds")


def sanitize_event(value: Any) -> dict[str, Any]:
    event = require_object(value, "$")
    if len(canonical_json_bytes(event)) > MAX_EVENT_BYTES:
        raise ContractError("$.size: event exceeds 64 KiB")
    event_type = event.get("type")
    if (
        not isinstance(event_type, str)
        or event_type not in EVENT_TYPES
    ):
        raise ContractError("$.type: event type is not in the v2 contract")
    envelope_keys = {
        "specversion",
        "id",
        "source",
        "type",
        "time",
        "datacontenttype",
        "data",
    }
    if event_type in RESOURCE_EVENT_TYPES:
        envelope_keys.add("subject")
    if "dataschema" in event or "data_base64" in event:
        raise ContractError(
            "$: non-canonical CloudEvent context field is not admitted"
        )
    unknown_envelope = set(event) - envelope_keys
    if len(unknown_envelope) > MAX_UNKNOWN_FIELDS:
        raise ContractError(
            "$: too many unknown CloudEvent extension fields"
        )
    for key in unknown_envelope:
        if not re.fullmatch(r"[a-z][a-z0-9]{0,31}", key):
            raise ContractError(
                "$: unknown CloudEvent extension name is invalid"
            )
        _bounded_unknown(event[key], f"$.{key}")
    data = require_object(event.get("data"), "$.data")
    data_keys = (
        {
            "subscriptionId",
            "resourceType",
            "operation",
            "outcome",
            "occurredAt",
            "observedAt",
        }
        if event_type in RESOURCE_EVENT_TYPES
        else {
            "subscriptionId",
            "connectionGeneration",
            "connectedAt",
        }
    )
    if (
        event_type == "feed.subscription.connected.v2"
        and (
            any(
                key.casefold()
                in {
                    "subject",
                    "resourceid",
                    "resourcetype",
                    "operation",
                    "outcome",
                    "occurredat",
                    "observedat",
                }
                for key in event
            )
            or any(
                key.casefold()
                in {
                    "resourceid",
                    "resourcetype",
                    "operation",
                    "outcome",
                    "occurredat",
                    "observedat",
                    "subject",
                }
                for key in data
            )
        )
    ):
        raise ContractError(
            "$: control event contains resource-specific fields"
        )
    unknown_data = set(data) - data_keys
    if len(unknown_data) > MAX_UNKNOWN_FIELDS:
        raise ContractError("$.data: too many unknown fields")
    for key in unknown_data:
        if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]{0,63}", key):
            raise ContractError("$.data: invalid unknown field name")
        _bounded_unknown(data[key], f"$.data.{key}")
    canonical = {
        key: event[key]
        for key in sorted(envelope_keys - {"data"})
        if key in event
    }
    canonical["data"] = {
        key: data[key]
        for key in sorted(data_keys)
        if key in data
    }
    return validate_event(canonical)


def _validate_scope(
    value: Any, where: str
) -> dict[str, Any]:
    scope = require_object(value, where)
    require_exact_keys(
        scope,
        {
            "subscriptionId",
            "resourceGroups",
            "resourceTypes",
            "operations",
            "eventTypes",
        },
        where,
    )
    parse_uuid(scope["subscriptionId"], f"{where}.subscriptionId")
    groups = require_unique_strings(
        scope["resourceGroups"], f"{where}.resourceGroups"
    )
    for group in groups:
        if re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._()-]{0,79}", group) is None:
            raise ContractError(
                f"{where}.resourceGroups: invalid resource-group name"
            )
    resource_types = require_unique_strings(
        scope["resourceTypes"],
        f"{where}.resourceTypes",
    )
    if any(len(item) > 160 for item in resource_types):
        raise ContractError(
            f"{where}.resourceTypes: type exceeds 160 characters"
        )
    if any(
        RESOURCE_TYPE_PATTERN.fullmatch(item) is None
        for item in resource_types
    ):
        raise ContractError(
            f"{where}.resourceTypes: invalid provider resource type"
        )
    operations = require_unique_strings(
        scope["operations"], f"{where}.operations"
    )
    if any(item not in OPERATIONS for item in operations):
        raise ContractError(f"{where}.operations: operation is not allowed")
    event_types = require_unique_strings(
        scope["eventTypes"], f"{where}.eventTypes"
    )
    if any(item not in EVENT_TYPES for item in event_types):
        raise ContractError(f"{where}.eventTypes: event type is not allowed")
    event_set = set(event_types)
    operation_set = set(operations)
    if event_set != {"feed.subscription.connected.v2"}:
        if (
            ("feed.resource.changed.v2" in event_set)
            != bool(operation_set & {"write", "action"})
            or ("feed.resource.deleted.v2" in event_set)
            != ("delete" in operation_set)
        ):
            raise ContractError(
                f"{where}: operations do not match selected event types"
            )
    return scope


def validate_registry(
    value: Any,
    *,
    as_of: datetime | None = None,
) -> dict[str, Any]:
    record = require_object(value, "$")
    require_exact_keys(
        record,
        {
            "schemaVersion",
            "entryId",
            "consumerId",
            "revision",
            "reviewedAt",
            "reviewExpiresAt",
            "scope",
            "destination",
            "deliveryIdentityRef",
            "retry",
            "enabled",
        },
        "$",
    )
    if (
        type(record["schemaVersion"]) is not int
        or record["schemaVersion"] != 1
    ):
        raise ContractError("$.schemaVersion: only version 1 is allowed")
    require_string(
        record["entryId"],
        "$.entryId",
        maximum=128,
        pattern=SYMBOL_PATTERN,
    )
    require_string(
        record["consumerId"],
        "$.consumerId",
        maximum=128,
        pattern=SYMBOL_PATTERN,
    )
    if type(record["revision"]) is not int or record["revision"] < 1:
        raise ContractError("$.revision: expected a positive integer")
    reviewed = parse_utc_time(record["reviewedAt"], "$.reviewedAt")
    expires = parse_utc_time(
        record["reviewExpiresAt"], "$.reviewExpiresAt"
    )
    if expires <= reviewed or expires - reviewed > timedelta(days=366):
        raise ContractError(
            "$.reviewExpiresAt: must follow review by at most 366 days"
        )
    if (
        as_of is not None
        and (expires <= as_of or as_of < reviewed)
    ):
        raise ContractError(
            "$.reviewExpiresAt: registry entry is expired for this command"
        )
    _validate_scope(record["scope"], "$.scope")
    destination = require_object(record["destination"], "$.destination")
    require_exact_keys(
        destination, {"type", "resourceId"}, "$.destination"
    )
    if (
        not isinstance(destination["type"], str)
        or destination["type"] not in DESTINATION_TYPES
    ):
        raise ContractError(
            "$.destination.type: destination type is not allowed"
        )
    _, destination_type = parse_arm_resource_id(
        destination["resourceId"],
        "$.destination.resourceId",
        allow_nested_provider=False,
    )
    expected_types = {
        "storage_queue": (
            "Microsoft.Storage/storageAccounts/queueServices/queues"
        ),
        "service_bus_queue": "Microsoft.ServiceBus/namespaces/queues",
        "service_bus_topic": "Microsoft.ServiceBus/namespaces/topics",
        "event_hub": "Microsoft.EventHub/namespaces/eventhubs",
    }
    if (
        destination_type
        != expected_types[destination["type"]]
    ):
        raise ContractError(
            "$.destination.resourceId: does not match destination type"
        )
    if destination["type"] == "storage_queue":
        destination_parts = destination["resourceId"].strip("/").split(
            "/"
        )
        if (
            len(destination_parts) < 4
            or destination_parts[-4] != "queueServices"
            or destination_parts[-3] != "default"
            or destination_parts[-2] != "queues"
        ):
            raise ContractError(
                "$.destination.resourceId: queue service must be default"
            )
    require_string(
        record["deliveryIdentityRef"],
        "$.deliveryIdentityRef",
        maximum=128,
        pattern=SYMBOL_PATTERN,
    )
    identity_marker = re.sub(
        r"[^a-z0-9]", "", record["deliveryIdentityRef"].casefold()
    )
    if any(
        marker in identity_marker
        for marker in (
            "secret",
            "token",
            "accountkey",
            "sharedkey",
            "sharedaccesskey",
            "sharedaccesssignature",
            "sas",
        )
    ):
        raise ContractError(
            "$.deliveryIdentityRef: credential-like references are forbidden"
        )
    retry = require_object(record["retry"], "$.retry")
    require_exact_keys(
        retry,
        {"maxAttempts", "initialBackoffSeconds"},
        "$.retry",
    )
    if (
        type(retry["maxAttempts"]) is not int
        or not 1 <= retry["maxAttempts"] <= 10
    ):
        raise ContractError("$.retry.maxAttempts: expected 1..10")
    if (
        type(retry["initialBackoffSeconds"]) is not int
        or not 1 <= retry["initialBackoffSeconds"] <= 3600
    ):
        raise ContractError(
            "$.retry.initialBackoffSeconds: expected 1..3600"
        )
    if type(record["enabled"]) is not bool:
        raise ContractError("$.enabled: expected a boolean")
    return record


def validate_replay(
    value: Any, registry: dict[str, Any]
) -> dict[str, Any]:
    command = require_object(value, "$")
    require_exact_keys(
        command,
        {
            "schemaVersion",
            "command",
            "replayId",
            "consumerId",
            "registryEntryId",
            "registryRevision",
            "requestedBy",
            "requestedAt",
            "fromInclusive",
            "toExclusive",
            "scope",
        },
        "$",
    )
    if (
        type(command["schemaVersion"]) is not int
        or command["schemaVersion"] != 1
    ):
        raise ContractError("$.schemaVersion: only version 1 is allowed")
    if command["command"] != "replay":
        raise ContractError("$.command: only replay is allowed")
    require_string(
        command["replayId"],
        "$.replayId",
        maximum=128,
        pattern=SYMBOL_PATTERN,
    )
    require_string(
        command["consumerId"],
        "$.consumerId",
        maximum=128,
        pattern=SYMBOL_PATTERN,
    )
    require_string(
        command["registryEntryId"],
        "$.registryEntryId",
        maximum=128,
        pattern=SYMBOL_PATTERN,
    )
    if (
        not isinstance(command["requestedBy"], str)
        or re.fullmatch(
            r"command:[A-Za-z0-9][A-Za-z0-9._-]{0,127}",
            command["requestedBy"],
        )
        is None
    ):
        raise ContractError(
            "$.requestedBy: expected a reviewed command reference"
        )
    requested_at = parse_utc_time(
        command["requestedAt"], "$.requestedAt"
    )
    start = parse_utc_time(
        command["fromInclusive"], "$.fromInclusive"
    )
    end = parse_utc_time(command["toExclusive"], "$.toExclusive")
    if not start < end:
        raise ContractError(
            "$: fromInclusive must precede toExclusive"
        )
    if end > requested_at:
        raise ContractError("$.toExclusive: cannot exceed requestedAt")
    if requested_at - start > timedelta(days=MAX_REPLAY_DAYS):
        raise ContractError(
            "$.fromInclusive: exceeds the 14-day replay cutoff"
        )
    if end - start >= timedelta(days=MAX_REPLAY_DAYS):
        raise ContractError(
            "$: replay window must be shorter than 14 days"
        )
    approved = validate_registry(registry, as_of=requested_at)
    if command["consumerId"] != approved["consumerId"]:
        raise ContractError("$.consumerId: not bound to registry entry")
    if command["registryEntryId"] != approved["entryId"]:
        raise ContractError("$.registryEntryId: does not match registry")
    if approved["enabled"] is not True:
        raise ContractError("$.registryEntryId: entry is disabled")
    if requested_at < parse_utc_time(
        approved["reviewedAt"], "$.registry.reviewedAt"
    ):
        raise ContractError(
            "$.requestedAt: precedes the reviewed registry entry"
        )
    if (
        type(command["registryRevision"]) is not int
        or command["registryRevision"] < 1
        or command["registryRevision"] != approved["revision"]
    ):
        raise ContractError(
            "$.registryRevision: does not match registry entry"
        )
    scope = _validate_replay_scope(command["scope"], "$.scope")
    approved_scope = approved["scope"]
    if (
        scope["subscriptionId"].casefold()
        != approved_scope["subscriptionId"].casefold()
    ):
        raise ContractError("$.scope.subscriptionId: outside approved scope")
    for field in ("resourceGroups", "resourceTypes", "eventTypes"):
        approved_values = {
            str(item).casefold()
            for item in approved_scope[field]
        }
        if any(
            str(item).casefold() not in approved_values
            for item in scope[field]
        ):
            raise ContractError(f"$.scope.{field}: outside registry grant")
    return command


def _validate_replay_scope(
    value: Any, where: str
) -> dict[str, Any]:
    scope = require_object(value, where)
    require_exact_keys(
        scope,
        {
            "subscriptionId",
            "resourceGroups",
            "resourceTypes",
            "eventTypes",
        },
        where,
    )
    parse_uuid(scope["subscriptionId"], f"{where}.subscriptionId")
    groups = require_unique_strings(
        scope["resourceGroups"], f"{where}.resourceGroups"
    )
    if any(
        re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._()-]{0,79}", item)
        is None
        for item in groups
    ):
        raise ContractError(
            f"{where}.resourceGroups: invalid resource-group name"
        )
    resource_types = require_unique_strings(
        scope["resourceTypes"],
        f"{where}.resourceTypes",
    )
    if any(len(item) > 160 for item in resource_types):
        raise ContractError(
            f"{where}.resourceTypes: type exceeds 160 characters"
        )
    if any(
        RESOURCE_TYPE_PATTERN.fullmatch(item) is None
        for item in resource_types
    ):
        raise ContractError(
            f"{where}.resourceTypes: invalid provider type"
        )
    event_types = require_unique_strings(
        scope["eventTypes"], f"{where}.eventTypes"
    )
    if any(item not in EVENT_TYPES for item in event_types):
        raise ContractError(f"{where}.eventTypes: event type is not allowed")
    return scope


def _manifest_payload(entries: list[dict[str, str]]) -> dict[str, Any]:
    return {
        "bundle": "herald-feed-contract",
        "files": entries,
        "majorVersion": 2,
        "schemaVersion": 1,
    }


def build_bundle_manifest(root: Path) -> dict[str, Any]:
    entries: list[dict[str, str]] = []
    for relative in sorted(BUNDLE_FILES):
        path = root / Path(*relative.split("/"))
        try:
            raw = normalized_bundle_bytes(path.read_bytes())
        except OSError as error:
            raise ContractError(f"Cannot read bundle file {relative}: {error}") from error
        entries.append(
            {
                "path": relative,
                "sha256": hashlib.sha256(raw).hexdigest(),
            }
        )
    payload = _manifest_payload(entries)
    return {
        **payload,
        "bundleSha256": hashlib.sha256(
            canonical_json_bytes(payload)
        ).hexdigest(),
    }


def verify_bundle_manifest(
    root: Path,
    *,
    manifest_path: Path | None = None,
    manifest: dict[str, Any] | None = None,
) -> dict[str, Any]:
    if manifest is None:
        if manifest_path is None:
            raise ContractError("A bundle manifest is required")
        manifest = require_object(load_json(manifest_path), "manifest")
    manifest = require_object(manifest, "manifest")
    require_exact_keys(
        manifest,
        {
            "schemaVersion",
            "bundle",
            "majorVersion",
            "files",
            "bundleSha256",
        },
        "manifest",
    )
    if (
        type(manifest["schemaVersion"]) is not int
        or manifest["schemaVersion"] != 1
    ):
        raise ContractError("manifest.schemaVersion: only version 1 is allowed")
    if manifest["bundle"] != "herald-feed-contract":
        raise ContractError("manifest.bundle: unexpected bundle")
    if (
        type(manifest["majorVersion"]) is not int
        or manifest["majorVersion"] != 2
    ):
        raise ContractError("manifest.majorVersion: expected 2")
    files = manifest["files"]
    if not isinstance(files, list) or len(files) != len(BUNDLE_FILES):
        raise ContractError("manifest.files: expected the complete bundle")
    entries: list[dict[str, str]] = []
    for index, value in enumerate(files):
        entry = require_object(value, f"manifest.files[{index}]")
        require_exact_keys(
            entry, {"path", "sha256"}, f"manifest.files[{index}]"
        )
        relative = require_string(
            entry["path"],
            f"manifest.files[{index}].path",
            maximum=180,
        )
        if (
            relative not in BUNDLE_FILES
            or relative.startswith("/")
            or "\\" in relative
            or ".." in Path(relative).parts
        ):
            raise ContractError(
                f"manifest.files[{index}].path: path is not in the bundle"
            )
        if (
            not isinstance(entry["sha256"], str)
            or re.fullmatch(r"[0-9a-f]{64}", entry["sha256"])
            is None
        ):
            raise ContractError(
                f"manifest.files[{index}].sha256: expected SHA-256"
            )
        entries.append(entry)
    if [item["path"] for item in entries] != sorted(BUNDLE_FILES):
        raise ContractError(
            "manifest.files: paths are incomplete or duplicated"
        )
    for entry in entries:
        path = root / Path(*entry["path"].split("/"))
        try:
            actual = hashlib.sha256(
                normalized_bundle_bytes(path.read_bytes())
            ).hexdigest()
        except OSError as error:
            raise ContractError(
                f"Cannot read bundle file {entry['path']}: {error}"
            ) from error
        if actual != entry["sha256"]:
            raise ContractError(
                f"manifest.files: digest mismatch for {entry['path']}"
            )
    payload = _manifest_payload(entries)
    expected_bundle = hashlib.sha256(
        canonical_json_bytes(payload)
    ).hexdigest()
    if manifest["bundleSha256"] != expected_bundle:
        raise ContractError("manifest.bundleSha256: aggregate digest mismatch")
    return manifest


def parser() -> argparse.ArgumentParser:
    result = argparse.ArgumentParser(
        description="Validate and package the Herald feed contract."
    )
    subcommands = result.add_subparsers(dest="command", required=True)
    validate = subcommands.add_parser("validate")
    validate.add_argument(
        "--kind",
        choices=("event", "registry", "replay"),
        required=True,
    )
    validate.add_argument("--path", required=True)
    validate.add_argument("--registry")
    sanitize = subcommands.add_parser("sanitize-event")
    sanitize.add_argument("--path", required=True)
    verify = subcommands.add_parser("verify-bundle")
    verify.add_argument(
        "--manifest",
        default="contracts/feed/bundle-manifest.json",
    )
    build = subcommands.add_parser("write-manifest")
    build.add_argument(
        "--output",
        default="contracts/feed/bundle-manifest.json",
    )
    return result


def main() -> int:
    args = parser().parse_args()
    try:
        if args.command == "validate":
            value = load_json(Path(args.path))
            if args.kind == "event":
                output = validate_event(value)
            elif args.kind == "registry":
                output = validate_registry(value)
            else:
                if args.registry is None:
                    raise ContractError("--registry is required for replay")
                output = validate_replay(
                    value, load_json(Path(args.registry))
                )
            print(json.dumps(output, indent=2, sort_keys=True))
            return 0
        if args.command == "sanitize-event":
            output = sanitize_event(load_json(Path(args.path)))
            print(json.dumps(output, indent=2, sort_keys=True))
            return 0
        if args.command == "verify-bundle":
            verify_bundle_manifest(
                ROOT, manifest_path=ROOT / Path(args.manifest)
            )
            print("Contract bundle: pass")
            return 0
        manifest = build_bundle_manifest(ROOT)
        output_path = ROOT / Path(args.output)
        output_path.parent.mkdir(parents=True, exist_ok=True)
        output_path.write_text(
            json.dumps(manifest, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
        )
        print(f"Wrote {output_path}")
        return 0
    except (ContractError, OSError) as error:
        print(f"contract error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
