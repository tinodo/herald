# Security overview

This repository is public. Keep secrets, tenant identifiers, subscription
identifiers, real resource names, private addresses, local paths, personal
data, copied vendor documentation, and unredacted incident evidence out of
tracked files, commit messages, issues, pull requests, logs, and artifacts.

Report vulnerabilities through GitHub private vulnerability reporting as
described in `SECURITY.md`. Public issues are for non-sensitive product
defects only.

Changes arrive through pull requests. Public workflows do not receive secrets
or cloud identity, and do not contain cloud-login actions, target values, or
deployment commands. Exact deployment targets and identities remain outside
the public repository. Trusted workflows pin actions to immutable commits,
use restricted permissions, and invoke only reviewed scripts. Release
approval remains manual.

## Operator console

The operator console is a separate Function app with its own managed identity.
It stays closed until an owner turns it on and lists the people who may use it:

- Microsoft Entra ID built-in authentication protects every route, and sign-in
  requires an explicit user assignment. The app also checks the signed-in
  object identifier against its own allow list, and it fails closed when that
  list is empty or authentication is off.
- The app registration holds no secret. The console's managed identity is its
  only credential.
- The console is read-only. It serves static files and one JSON snapshot, only
  answers GET and HEAD, and cannot send, replay, delete or change anything.
- Its managed identity can read the archive and registry containers and the
  properties (message counts) of Herald's own queues. It has no role on any
  consumer's Storage, on scopes, or on any Azure Monitor resource, and each
  role assignment is scoped to one container or queue. The queue role is a
  custom role that grants only reading queue properties: it cannot peek,
  receive, add or delete messages. Apart from full access to its own
  deployment-and-state Storage account, it holds nothing broader.
- It never reads message bodies. A message moved to a failed queue can predate
  sanitization, so only counts are shown. The event list shows only a
  resource's name, type, kind of change and time; the full resource identifier
  is dropped on the server, so no subscription identifier or resource group
  name reaches the browser. The registry view likewise leaves out subscription
  identifiers, resource group names and full destination resource identifiers.
- Pages are served with a strict content security policy, and the console
  never reads or shows secrets or keys.
- The Azure Monitor workbook reads Herald's own Application Insights with the
  viewer's own permissions and grants nothing to any worker.

Before a push, run:

```text
python -B tools/hygiene/check.py
```

The command scans the complete candidate workspace and outgoing commits, lints
workflows, runs the focused Python checks, and verifies locked restore inputs
without writing feed configuration.
The read-only settings verifier reports pass or fail for each settings group:

```text
python -B tools/github/verify.py --repository owner/repository
```
