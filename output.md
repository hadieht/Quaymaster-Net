# Red-team review — multi-host branch

## Claim under review
The multi-host changes at `1facc1a0fffc0646f238490b5179e9fd485be998` aim to isolate Docker data, safety policy, and background processing per configured host. Success means host selection and host-specific operations work consistently without exposing or mutating another host’s resources, and build/tests provide adequate verification.

## Modes run
Code-security; design-security.

## Assumptions
| assumption | verified? (evidence) | if false → |
|---|---|---|
| Reviewed the exact requested branch state | Verified: `feat/multi-host-support` at SHA `1facc1a0fffc0646f238490b5179e9fd485be998`; tracked files clean at start | Findings may not apply to a later commit |
| API routes that accept `host` resolve all data and mutations through that host’s services | Not verified: maintenance and several stream routes inject shared/default services directly | Wrong-host operations or cross-host data exposure |
| Shared persistence is safely scoped by host wherever per-host behavior is expected | Partially verified: event and ignore stores take a host key; operation records include one, but operation APIs/state are shared | Data isolation and operation targeting may fail |
| Local tests exercise runtime multi-host isolation | Not verified: unit tests pass; integration test run fails during service construction | Runtime behavior remains unproven |

## Weaknesses
| # | severity | weakness | concrete scenario | evidence | suggested change |
|---|---|---|---|---|---|
| 1 | deal-breaker | Maintenance APIs and maintenance streams do not select or validate a host; the per-host providers are not used by those route handlers. | An authenticated admin intends to approve a run on host B, but `/maintenance/runs/{id}/approve` resolves the shared `IRunService` and mutates the shared run without a host selector; likewise `/stream/maintenance` observes shared runs, not a selected host’s feed. | `MaintenanceEndpoints.cs:24-44, 47-80, 94-142`; `StreamEndpoints.cs:138-183`; shared registrations `DockerDependencyInjection.cs:96-119` and forwarding into each host provider at `:193-213`. | Route maintenance requests and streams through a validated host context, or explicitly constrain/document these resources as global and prove that their run semantics cannot cross-target hosts. |
| 2 | significant | Operation records and live operation management are global despite a host column in persistence. | An authenticated user who can obtain an operation ID from one host requests `/operations/{id}` or `/stream/operations/{id}` while selecting another host; the shared manager looks up by ID alone and returns the first host’s output/status. IDs are UUIDs, so this is not a standalone unauthenticated exploit, but it violates host isolation for anyone with an ID. | Operation routes resolve `resolver.GetServices(hostName).Operations` (`MiscEndpoints.cs:49-60), but all providers forward the same shared manager (`DockerDependencyInjection.cs:58, 66, 169`). `OperationManager` uses ID-only lookups (`OperationManager.cs:206-237`); store `GetAsync` and output/finish queries filter only by ID (`DockerStores.cs:328-346`). | Enforce host in operation ID lookups/subscriptions and live state, or make operation management intentionally global and ensure host-selection cannot imply isolation. Add cross-host ID tests. |
| 3 | significant | Host selection is missing on several stream endpoints, while host validation in `QueryReader.Host` compares case-sensitively. | A caller asks for logs or operation output with `?host=hostB`; the endpoint ignores the selector and serves the default host’s object. A caller supplies a differently cased configured host name to a route that does validate and receives “Unknown host,” despite the configured host existing. | `StreamEndpoints.cs:64-99, 101-135, 147-183`; `QueryReader.cs:21-35` uses `ContainsKey(raw)`. | Resolve/validate host for each host-scoped stream; choose and consistently apply a documented case policy for configured names. |
| 4 | significant | Host-specific stack-file configuration is lost in the per-host factory. | If host B has different `DockerRootMount` or related stack settings, file discovery and mutation checks still use the global configuration, potentially refusing valid files or treating unintended paths as allowed. | `DockerDependencyInjection.cs:147-154` creates `hostConfig`, but `IStackFiles` at `:236-240` passes outer `config` to `StackFiles`. | Construct `StackFiles` with the host-specific config and test distinct per-host roots. |
| 5 | significant | Configured `SelfContainer` is not reflected in the host descriptor’s reported self identity. | An operator configures a host-specific self-container override; bootstrap uses it to set that host’s safety policy, but `/system/hosts` can report no self container because startup only copies detected policy fields and does not fall back to the configured value. | Host override at `DockerDependencyInjection.cs:147-154`; bootstrap detection uses `config.SelfContainer` (`DockerBootstrap.cs:51-53`); projection only copies non-null detected fields (`DockerHosting.cs:62-72`); host list reads those descriptor fields (`DockerEndpoints.cs:85-97`). | Set descriptor identity from the effective host configuration/detection result and test configured override reporting. |

## Security findings
1. **Confirmed isolation weakness — maintenance target not host-scoped (deal-breaker).** Source: maintenance route path and body IDs → injected shared `IRunService` / `IMaintenanceStreamFeed` → shared run state. The API has no host resolution in these endpoints. An authorized admin can act on a run without a host boundary, and behavior is ambiguous when multiple hosts exist. Runtime reproduction was blocked by test-host construction failures.
2. **Confirmed isolation weakness — operation ID lookups are global (significant).** Source: caller-supplied operation ID → host service’s forwarded shared `OperationManager` → ID-only persistent lookup and live subscription. A user with a valid ID can retrieve that host’s operation output/status regardless of selected host. Authentication/capabilities mitigate exposure but do not provide host isolation.
3. **Confirmed host-selection omission (significant).** Source: query `host` on log/operation stream routes → ignored by handler → injected default-host service. Host B requests can silently attach to default-host streams.
4. **No code edits, commits, external publication, or Docker-daemon access were performed.**

## Steelman
**Against proceeding:** The API presents host selection as a central multi-host contract, yet maintenance and some streaming endpoints bypass it, and shared operation lookup is not host-scoped. The successful API build does not demonstrate runtime isolation; the integration test run could not initialize the host.

**For proceeding:** The API builds cleanly, all 677 unit tests pass, event/stats SSE paths resolve host-specific services, host-specific ignore lists and background collectors are wired, and earlier compile blockers reported by the verifier are no longer present.

## What survives
- API build passed with **0 warnings and 0 errors**.
- Unit tests passed: **677 passed, 0 failed**.
- Event and stats SSE endpoints select host-specific event/stat services; `QueryReader.Host` rejects unknown exact host names on routes that call it.
- Per-host `IgnoreList`, `EventWatcher`, and `StatsSampler` instances are registered; `HostBackgroundTask` runs the host’s collectors with the supplied cancellation token.
- No live Docker access was used.

## Verification performed
- Recorded branch and SHA; inspected the multi-host diff and relevant route, DI, bootstrap, policy, and persistence paths.
- `git diff --check` passed at review start; tracked tree was clean (pre-existing untracked `output.md` was left untouched).
- `dotnet build src/Quaymaster.Api/Quaymaster.Api.csproj --no-restore`: passed, 0 warnings/errors.
- `dotnet test tests/Quaymaster.UnitTests/Quaymaster.UnitTests.csproj --no-restore`: passed, 677 tests.
- `dotnet test tests/Quaymaster.IntegrationTests/Quaymaster.IntegrationTests.csproj --no-restore`: **failed, 270 failures / 28 passed**. Failures consistently include host construction error: cannot resolve `ILogger<EventWatcher>` while constructing host services at `DockerDependencyInjection.cs:288`. Integration behavior is therefore unverified. No Docker daemon was contacted.

## Verdict
**do not proceed.** The missing host boundary on maintenance routes and global ID-only operation lookups are deal-breakers for claiming host isolation. Resolve and test these routes and operation access before publication; also address the per-host stack configuration and self-identity projection issues.
