# Herald

Herald turns Azure resource activity into a clean, durable, versioned event
stream for downstream applications. It receives resource-change events,
removes fields that consumers do not need, stores canonical CloudEvents, and
delivers those events to authorized services such as Augur.

**Documentation:** [GitHub Pages](https://tinodo.github.io/herald/)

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

**Operator console.** One web page, hosted as its own Function app with its
own managed identity. Only the people you list can sign in, through Microsoft
Entra ID. It refreshes every 30 seconds and shows:

- the depth of the `raw-events`, `herald-ingest` and `herald-canonical` queues
  and of their failed-message queues;
- the newest archived events: resource, change and time;
- the consumer registry: who is registered, the destination type and name, a
  scope summary, and whether the review is still current. Entries authorize
  scoped replay; live delivery is configured in the Archive worker and is not
  filtered by them.

**Azure Monitor workbook.** *Herald operations*, in the deployment resource
group (also under **Monitor → Workbooks**). It shows a funnel from Azure
change to archived event with runs and failures for each stage, throughput
over time, why events are rejected, failed runs, exceptions, messages moved to
failed queues, Event Grid delivery metrics and the Function App inventory. It
reads only Herald's own Application Insights. A change that Herald refuses on
purpose is logged as the warning *Rejected Event Grid input*, with the reason,
the operation and the shape of the resource ID (never a name), and is counted
under *Why events are rejected*; it is answered as received, so it is not a
failed run and Azure does not send it again. *Failed* means a fault.

The templates and the owner script that turn both on belong to the deployment
definition, which also decides who may sign in; they are not part of this
repository.

To go deeper, use the standard Azure views:

1. Open the deployment resource group in the Azure portal and locate the
   Herald Function App workers and Application Insights resource.
2. Filter to **Function App** resources to see the `FeedController`,
   `Sanitizer`, and `Archive` workers and the operator console. Each app
   provides **Functions**, **Monitor**, and **Log stream**.
3. Open the Herald Application Insights resource for **Live metrics**,
   **Failures**, and **Logs**. This query summarizes worker invocations:

   ```kusto
   requests
   | where timestamp > ago(24h)
   | summarize invocations = count(), failures = countif(success == false)
       by cloud_RoleName, operation_Name
   | order by failures desc, invocations desc
   ```

4. Open the Event Grid system topic and check **Published Events**, **Matched
   Events**, **Delivery Succeeded Events**, **Delivery Failed Events**,
   **Dropped Events**, and **Dead Lettered Events**.
5. Open the Herald Storage account. The `raw-events`, `herald-ingest`, and
   `herald-canonical` queues show pipeline backlog, while the
   `herald-archive` container holds canonical output. Archive fan-out lands in
   the `herald-events` queue in the Augur Storage account.
6. Open **GitHub Actions** in `tinodo/herald` to check the `validate` run and
   the `docs` build and Pages deployment for the current `main` commit.

The runtime Storage accounts disable public network access. Browse queue and
Blob data only from an authorized host or network path that can reach their
private endpoints.

**Licence:** [MIT](LICENSE).

Microsoft Azure and the named Microsoft services are trademarks of the Microsoft group of companies. They are named only to describe the technologies Herald uses; no endorsement is implied.
