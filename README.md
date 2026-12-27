# Benefits BFF Lab

[![Build and test](https://github.com/saddamazab/benefits-bff-lab/actions/workflows/ci.yml/badge.svg)](https://github.com/saddamazab/benefits-bff-lab/actions/workflows/ci.yml)

**If the service counting enrolled people goes offline, should a benefits screen show a total of zero?**

This microservices learning project puts that question behind a small web page. A backend for frontend (BFF) requests prices and enrollment in parallel, checks that both snapshots agree and returns a single response for the screen. All groups, plans and prices are fictional.

## Run three services

From a checkout with Docker Compose, run

```sh
docker compose up --build
```

Open [the overview](http://127.0.0.1:5190) after the three processes start. Only the BFF publishes a host port. Switch groups and inspect the JSON link under the table.

| Group | Catalogue | Enrollment | What the screen can show |
| --- | --- | --- | --- |
| Grove Works | Revision 4 | Revision 4 | 86 Core seats and 14 Plus seats, SAR 24,600 monthly |
| Aster Lab | Revision 2 | Revision 2 | A confirmed zero seats and SAR 0 |
| Mesa Studio | Revision 6 | Revision 5 | Current unit rates only, with a revision warning |

Each container runs the same .NET 10 build with a distinct `ROLE`. Separate Kestrel processes communicate over HTTP. [Services.cs](Services.cs) supplies independent in-memory fixtures, with the seat counts deliberately in the opposite order to the prices.

```mermaid
flowchart TD
  Page[Benefits screen] -->|One request| BFF[Overview BFF]
  BFF -->|GET rates| C[Catalogue process]
  BFF -->|GET seats| E[Enrollment process]
  C --> J{Can the snapshots be joined?}
  E --> J
  J -->|Yes| T[Rates, seats and total]
  J -->|Seats missing or inconsistent| P[Rates only]
  J -->|No trustworthy rates| X[Error response]
```

## Simulate an outage

Leave Compose running and use a second terminal. Watch the same group across these requests.

```sh
base=http://127.0.0.1:5190/v1/groups
curl -i "$base/grove/overview"
docker compose stop enrollment
curl -i "$base/grove/overview"
curl -i "$base/aster/overview"
docker compose start enrollment
```

After stopping enrollment, both groups return HTTP 200 with `coverage: "partial"`. Aster's previous zero disappears too. When enrollment is ready again, refresh to recover the verified counts. To try a slow response instead of a disconnect, run the following in a POSIX shell.

```sh
LAB_DELAY_MS=3000 docker compose up -d --no-deps enrollment
curl -i "$base/grove/overview"
docker compose down
```

Wait for enrollment to start before the curl. It now takes three seconds, beyond the BFF's 900 ms budget. The response says `enrollment: "timeout"`. An immediate request during a restart may instead report `unavailable`.

## Read the contract

[Overview.cs](Overview.cs) accepts a lowercase group ID and starts both calls before awaiting either. A shared cancellation token attaches the deadline to the caller's disconnect signal. The server waits for both reads to settle within that budget, even when the catalogue responds with an error first.

| Condition | HTTP | Visible result |
| --- | ---: | --- |
| Both snapshots agree | 200 | `complete`, individual row costs and total |
| Missing, late, invalid or out-of-date enrollment | 200 | `partial`, rates remain, counts and totals are JSON null |
| Invalid ID | 400 | Lowercase letters only, 1–32 characters |
| Group absent from catalogue | 404 | Group unknown |
| Unreachable or invalid catalogue | 502 | No rates or estimate |
| Catalogue deadline exceeded | 504 | No rates or estimate |

The join uses group ID, revision and plan code. Each plan must have exactly one valid count. Monthly costs use integer halalas (100 per SAR) and 64-bit multiplication. One missing or repeated plan invalidates the entire count snapshot. Showing a mixed total would understate a group's cost. The client clears prior totals during refresh and ignores obsolete responses when the user changes groups quickly.

## Run without Docker

Build once with the .NET 10 SDK. For the interactive demo, run the last three commands in **separate terminals** from the repository root.

```sh
dotnet build -c Release
dotnet bin/Release/net10.0/Benefits.dll --ROLE catalogue
dotnet bin/Release/net10.0/Benefits.dll --ROLE enrollment
dotnet bin/Release/net10.0/Benefits.dll --ROLE bff
```

Local defaults are port 5190 for the BFF, 5191 for catalogue and 5192 for enrollment. Use `--LAB_DELAY_MS 3000` on enrollment to simulate a slow response. Use `--BUDGET_MS 1500` on the BFF to change the shared budget.

## Verify

After the Release build, run `python3 test_benefits.py` with Python 3.11 or later. No pip packages are needed. The [integration suite](test_benefits.py) starts its own processes on ephemeral loopback ports. A synchronization barrier verifies parallel dispatch by withholding each response until the other call arrives. Additional tests check invalid payloads, plan ordering, rate revisions, deadlines and real zero counts.

## Design boundaries

The BFF simplifies this one screen while adding a network hop. A common revision detects a mismatch, but it does not create an atomic snapshot across services. Sharing a build keeps the exercise short and couples release versions. Independent deployment would need explicit compatibility tests and separate releases. The demo has no persistence, authentication or tenant access controls. Keep it local. A real deployment would authorize the group before fan-out and monitor partial responses separately from HTTP errors.
