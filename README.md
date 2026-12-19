# Herald

Herald turns Azure resource activity into a clean, durable, versioned event
stream for downstream applications. It receives resource-change events,
removes fields that consumers do not need, stores canonical CloudEvents, and
delivers those events to authorized services such as Augur.

**Documentation:** [GitHub Pages](https://tinodo.github.io/herald/)

**Runtime:** three .NET Azure Function workers provide Event Grid intake,
canonicalization, private archive, scoped replay, and Augur fan-out. The
reference development deployment uses managed identities and private data
endpoints.

## Capabilities

- Accept Azure Event Grid resource events or bounded HTTP batches.
- Normalize successful changes into versioned v2 CloudEvents.
- Persist canonical events for bounded, registry-authorized replay.
- Publish the same canonical event to the Augur ingress queue.
- Use managed identity for Azure Storage and telemetry access.

## Observe the running system

There is no packaged Grafana dashboard or Azure Workbook. The deployed
reference sends worker telemetry to workspace-based Application Insights,
then uses Azure Monitor and Log Analytics for health and diagnostics.

1. Open the deployment resource group in the Azure portal and locate the
   Herald Function App workers and Application Insights resource.
2. Filter to **Function App** resources to see the `FeedController`,
   `Sanitizer`, and `Archive` workers. Each app provides **Functions**,
   **Monitor**, and **Log stream**.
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
