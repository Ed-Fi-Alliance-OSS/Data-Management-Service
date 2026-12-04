# Managed data stores dashboard

A local web page for presenting DMS-1437 to DMS-1441 as one story instead of six scripts:

**create a store → explore its organizations → add a school → refresh the snapshot → delete the store.**

Every button sends real requests to the Configuration Service and the Ed-Fi API of the demo environment.
Nothing is mocked and no progress is simulated. It is an alternative to the PowerShell demos in the
parent folder, not a replacement: both use the same environment, the same `demo-config.json`, and the
same `.work/demo-state.json`.

## Launch

Prepare the environment first, exactly as for the scripts (see the [parent README](../README.md)):

```powershell
cd eng/demos/managed-data-stores
./Prepare-DemoEnvironment.ps1
```

Then start the dashboard and open it:

```powershell
dotnet run --project eng/demos/managed-data-stores/dashboard
```

**<http://localhost:5280>**

The command works from any directory when given the project path. It needs the .NET 10 SDK, or a later
SDK with the ASP.NET Core 10 runtime installed. Stop it with Ctrl+C.

Launching the dashboard starts nothing else. It does not build, start, restart or stop the stack, and
stopping the dashboard leaves the environment running. If the services are not up, the page says so and
disables every action.

| Option | Effect |
| --- | --- |
| `--urls http://localhost:6001` | Another port. The default binds to loopback only; a non-loopback address is your decision, and then `--AllowedHosts` is yours to set too. |
| `--demoDirectory <path>` | A demo package folder other than the one beside the dashboard. |

## Reading the page

- **Environment summary**: the two services' readiness, the selected store, its template, management ID,
  ordinary data store ID and lifecycle state as the managed record reports it.
- **What talks to what**: solid lines are requests the dashboard sent; they flash when one is answered.
  Dashed lines are what happens inside the services. They are marked when relevant to the running step
  and never animated, because the page cannot see them. The diagram stays pinned to the top of the window
  while the rest of the page scrolls beneath it.
- **Steps**: the five actions, in order, each with its ticket badges. Click a step's heading to fold or
  unfold it. A step folds by itself once it has run, leaving its heading and state; unfold it to run it
  again. **Presenter notes** adds what to say and, separately, the explanation of what happens out of
  sight. The steps stay in view beside the results, like the activity feed.
- **Results**: store details, the organization hierarchy, the comparison of published snapshot and live
  data, the tenant aggregate, and the deletion.
- **Activity**: every request with its status, duration and what the answer reported; expand one for its
  JSON. Repeated polls with the same answer are one line with a count. Dimmer lines are safeguards and
  housekeeping (the environment marker check, name checks, short-lived clients); the checkbox hides them.

Two labels are used throughout. **Observed** is something a service answered. **Explanation** is what the
design says happens where the page cannot look. A job that reports `InProgress` does not show which
internal step is running, and a fast job can skip a status between two polls, so the page never claims
either.

## Presenting

Allow 5 to 8 minutes. Turn on **Presenter notes** for the talking points.

| Step | Click | Point at | Tickets |
| --- | --- | --- | --- |
| 1 | **Create data store** (Sample) | `202`, the job ID in the body, `Location` naming the managed record; job and record statuses as polls return them; the linked ordinary registration. Takes about 20 seconds. | 1437, 1438, 1439 |
| 2 | **Explore organizations** | Discovery in the feed, the token for a dedicated credential, three pages following `nextCursor` to null, the hierarchy with each direct parent. | 1440 |
| 3 | **Add demo school** | `POST /data/ed-fi/schools` → `201`; the school is in **Live in DMS** and missing from **Published before**. | 1441 |
| 4 | **Refresh this store** | `202` whose `Location` is the job; the job statuses; the school highlighted in **Published after** with its parent. | 1437, 1441 |
| 5 | **Delete data store…** | `202` with no `Location`; `PendingDelete → DeleteInProgress → Deleted`; the tombstone; the ordinary registration `404`; the same name refused with `400`. | 1438, 1439 |

Things worth saying that the page shows:

- A store nobody has refreshed has no published organizations. Step 4's first refresh of a new store
  therefore publishes all of them, and the page says how many were new.
- If the tenant's scheduled refresh runs between step 3's two reads, the school is already published.
  The page reports that instead of the usual gap.
- Deleting a store does not stop the environment, and its database name stays reserved, which is why
  every run generates a new name.

Optional, outside the main flow:

- **Optional: show the two refusals** (step 2): no token is `401`; an ordinary Ed-Fi API client assigned to
  that very data store is `403`.
- **Refresh every store** (step 4): one job for the tenant, then every data store's count before and after.
- **Minimal** template (step 1): schema and descriptors only. Explore shows an empty projection, and
  **Add demo school** is unavailable because there is no district to attach a school to.
- **Use this store** (step 1): run steps 2 to 4 on a store this demo already created, such as the Sample
  store preparation made. On that store, step 4 shows the smallest possible change: one more
  organization than before.

To rehearse, start again at step 1. Results are kept per store while the dashboard runs and are cleared
when it restarts; ownership is in the state file and survives.

## How it relates to the scripts

The dashboard's backend sends the same requests as demos `02`, `04`, `05` and `99-Cleanup.ps1`, and keeps
their safeguards:

- Before every operation it checks the environment marker vendor recorded in `.work/demo-state.json`.
  State from another catalog disables every action and shows the recovery command.
- A managed store, an application or a short-lived API client is used or deleted only while the resource
  with the recorded ID still has the recorded name.
- A store it creates is recorded as created by this demo as soon as the request is accepted, in the same
  shape the scripts use, plus `"createdBy": "dashboard"`. `99-Cleanup.ps1` therefore deletes stores the
  dashboard left behind, and the dashboard can use and delete stores the scripts created.
- A store's tracking changes only on confirmation: `deleted` when the managed record reads `Deleted`,
  `absent` when the catalog has no such record. Any other answer leaves it recorded, and the step can be
  run again.
- It deletes only through `DELETE /v3/dataStores/manage/{id}`, and never drops a database by name.

Deleting the store preparation made is allowed, after a confirmation that says what it is. The
PowerShell demos then need `./Prepare-DemoEnvironment.ps1` again, as after a full `99-Cleanup.ps1`.

Do not run a script and a dashboard step at the same moment: both rewrite the state file.

## What the backend will and will not do

- It listens on `localhost` only, and refuses requests whose `Host` is anything else.
- Credentials stay in the backend process. The administrator secret, tokens, client keys and secrets,
  connection strings and continuation cursors are withheld by name from every body shown, and any value
  the backend has handled is also removed by value from all text sent to the page.
- It exposes eight fixed operations and two read-only views. None takes a URL, a path or a command.
- One operation runs at a time. A second request is answered `409`.
- Operations require a header only the page sends, so another site open in the same browser cannot
  start one.
- Polling is bounded by `jobTimeoutSeconds` in `demo-config.json`.

It is a presenter's tool for a local demo environment. It has no sign-in of its own; do not expose it.

## Troubleshooting

| Symptom | Cause and fix |
| --- | --- |
| Banner: `The Configuration Service is not ready` | The stack is not running, or the Configuration Service is not operational. Run `./Prepare-DemoEnvironment.ps1`. |
| Banner: `The demo state cannot be used` | The state file is from another catalog. Run the command the banner shows ([stale state](../README.md#stale-state)). |
| `No demo configuration at ...` on start | The environment has not been prepared. Run `./Prepare-DemoEnvironment.ps1`. |
| `Failed to bind to address` on start | Port 5280 is taken, possibly by another dashboard. Stop it, or pass `--urls`. |
| A step fails | The red card gives the service's own message and what to do. Nothing unconfirmed leaves the state, so run the step again. The script troubleshooting table in the parent README applies to the same messages. |
| `The projection read ... stopped after 100 pages` | The store holds more organizations than 100 pages of `projectionPageSize` (2 by default, to show paging). Raise it in `demo-config.json` and restart the dashboard. An incomplete read is never shown; earlier results stay. |
| `Another operation is still running` | Wait for the running step. Job polling stops by itself after `jobTimeoutSeconds`. |
