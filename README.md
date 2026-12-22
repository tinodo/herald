# Herald

Herald turns Azure resource activity into a clean, durable, versioned event
stream for downstream applications. It receives resource-change events,
removes fields that consumers do not need, stores canonical CloudEvents, and
delivers those events to authorized services such as Augur.

**Documentation:** [GitHub Pages](https://tinodo.github.io/herald/) —
[how it works](https://tinodo.github.io/herald/architecture.html),
[consume the feed](https://tinodo.github.io/herald/consumers.html) and
[operate it](https://tinodo.github.io/herald/operate.html).

**Runtime:** three .NET Azure Function workers provide Event Grid intake,
canonicalization, private archive, scoped replay, and Augur fan-out. A fourth
Function app, the operator console, shows what they are doing. The reference
development deployment uses managed identities and private data endpoints.

## Capabilities

- Accept Azure Event Grid resource events or bounded HTTP batches.
- Normalize successful changes into versioned v2 CloudEvents. Azure writes one
  resource ID in more than one casing (a write event can carry `resourcegroups`,
  as in Microsoft's documented example, where a delete event carries
  `resourceGroups`), so the intake accepts any casing of the fixed words and
  of the subscription UUID and publishes the ID in the form
  `/subscriptions/<lowercase UUID>/resourceGroups/<group>/providers/...`.
  Names and types keep the casing Azure gave them, so a consumer compares them
  without regard to case.
- Refuse, on purpose, what the v2 contract does not carry: a change to a nested
  item such as a role assignment on a resource, a lock or a diagnostic setting,
  and an event that disagrees with itself. A refusal is logged as the warning
  *Rejected Event Grid input* and answered as received, so Azure does not send
  the same change again; a fault still fails the run, so Azure does.
- Persist canonical events for bounded, registry-authorized replay.
- Publish the same canonical event to the Augur ingress queue.
- Use managed identity for Azure Storage and telemetry access.
- Show the running feed in a sign-in-protected operator console and an Azure
  Monitor workbook. Both are read-only and show only Herald's own data.

## Observe the running system

Two read-only views ship with the runtime. Neither can send, replay or change
anything, and neither shows data that belongs to a consumer.

- **Operator console.** One web page, its own Function app with its own managed
  identity; only the people you list can sign in through Microsoft Entra ID. It
  opens with one sentence on whether Herald is working, then shows the last 24
  hours of archived events, the depth of the pipeline queues and their
  failed-message queues, the newest archived events and the consumer registry,
  refreshed every 30 seconds.
- **Azure Monitor workbook.** *Herald operations*, with tabs for the overview,
  the changes Herald refused and why, faults, and the platform (Event Grid
  metrics and the Function App inventory). It reads only Herald's own
  Application Insights.

A change that Herald refuses on purpose is logged as the warning *Rejected
Event Grid input*, with the reason, the operation and the shape of the resource
ID (never a name). It is counted, not treated as a failed run, and answered as
received, so Azure does not send it again. *Failed* means a fault.

The templates and the owner script that turn both on belong to the deployment
definition, which also decides who may sign in; they are not part of this
repository. The [Operate page](https://tinodo.github.io/herald/operate.html)
explains what each number means, what to do when one looks wrong, and which
Azure views to open. The runtime storage accounts disable public network
access: browse queue and blob data only from a host that can reach their private
endpoints.

## Build and verify

```text
dotnet restore Herald.slnx --locked-mode
dotnet build Herald.slnx -c Release --no-restore
dotnet test Herald.slnx -c Release --no-build
python contracts/feed/verify_bundle.py
python -B tools/hygiene/check.py --verify-only
```

**Licence:** [MIT](LICENSE).

Microsoft Azure and the named Microsoft services are trademarks of the Microsoft group of companies. They are named only to describe the technologies Herald uses; no endorsement is implied.
