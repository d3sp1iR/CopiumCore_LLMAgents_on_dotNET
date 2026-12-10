# Metagraph Storage acceptance evidence

Дата прогона: 2026-12-10. Профиль: автономный локальный Storage-compatible fixture + loopback tests, не внешний live Storage. Пользователь подтвердил, что внешние провайдеры/API не являются требованием; автономный fixture является целевым Storage профилем для локального E4. Полный runnable rehearsal: `tools/local_e4_rehearsal.sh`.

## Среда

- Repository acceptance baseline is the current committed tree; the report is updated after each autonomous release-profile change.
- .NET SDK: `10.0.100` (`global.json`).
- Storage contract: `contracts/Metagraph_Storage_OpenAPI.yaml`, SHA-256 `ab299fef05b2c6c9bcaf914cb3b7f788b95f4d91172ccd965529149029c648f0`.
- Local Storage fixture: `http://127.0.0.1:5080`, `/health` returned `Healthy`, head revision `42` during this run. Start command: `dotnet run -c Release --project modules/llm-agents-dotnet/src/CopiumCore.StorageFixture -- --urls http://127.0.0.1:5080`. Fixture reset is `POST /__fixture/reset`; it is explicitly local-only.
- External/live Storage URL: **not configured** (`METAGRAPH__BASEURL`, `STORAGE_URL` and `METAGRAPH_BASE_URL` absent); external MG-07 marked not applicable/skipped for the agreed local-only profile.
- Live OTLP collector: **not configured** (`OpenTelemetry:OtlpEndpoint` absent).
- Live event bus: **not configured** (`EventBus:Url` absent).

## Matrix

| Test | Status | Evidence |
|---|---|---|
| MG-01 transport | passed (autonomous) | `MetagraphStorageClientTests.RealHttpPreservesPathsRevisionsAndProposalPayload`, numeric `ulong` and encoded `Atom#101`; 27 Infrastructure tests pass. |
| MG-02 snapshot/tools | passed (autonomous typed slice) | `StorageLifecycleFixtureTests.HeadSnapshotMemoryProposalDecisionAndHistoricalReadRoundTrip` and `RuntimeStorageEndToEndTests.RuntimeUsesOneSnapshotAndPersistsSearchableScopedMemory`; one revision is asserted for all runtime element reads. |
| MG-03 memory | passed (autonomous typed slice) | Runtime E2E writes and searches scoped Episodic memory; fixture asserts agent/user/session/task isolation fields. |
| MG-04 full cycle | passed (autonomous fixture) | `StorageLifecycleFixtureTests` asserts Pending, reviewer decision, Approved, committed revision 43, old revision value and new revision value; API fixture lifecycle test also passes. |
| MG-05 conflicts/reconciliation | passed (autonomous fixture) | `DecisionResponseLossIsReconciledFromRemoteCommitEvent` simulates remote commit plus lost decision response, observes local `reconciling`, then verifies `/reconcile` restores `approved` and `committedRevision=43` from the matching event. Live server remains separate. |
| MG-06 events/FR-15 | passed (autonomous typed impact matrix) | SQLite outbox retry, HTTP event sink, Storage event client, duplicate/gap cursor, SQLite cursor persistence, hosted poller, and explicit dependency impact rules are tested. `groupCode` and relation `active` changes affect dependencies; unrelated `title` change does not. Full live event ordering remains unverified. |
| MG-07 external server | not applicable / skipped | Product profile is local + stubs by user decision. Local runnable Storage-compatible fixture is verified over HTTP; external service compatibility is explicitly out of scope. |

## Commands and result

```text
dotnet restore CopiumCore.slnx                         PASS
dotnet build CopiumCore.slnx -c Release --no-restore  PASS (0 errors, 0 warnings)
dotnet test CopiumCore.slnx -c Release --no-build      PASS
```

Latest complete test counts:

- Domain: 11
- AgentRuntime: 26
- Infrastructure: 31
- TestGraphApi: 4
- API: 18
- StorageFixture: included in build and exercised by Infrastructure HTTP acceptance test
- Total: **90 passed**
- Local Console → API → deterministic fixture agent → Storage proposal → reviewer approve → event → old/new revision rehearsal: **passed**, repeatable with fixture reset.

Latest complete run on 2026-12-10 passed all 90 tests. The separate rehearsal also passed end-to-end and confirmed revision 42 unchanged and revision 43 committed.

## Interpretation

This report proves the agreed local/stub profile only. It does not claim compatibility with an external Storage service or delivery to external OTLP/event-bus services, which are out of scope for the agreed profile. Authorization uses the injectable identity adapter; the local adapter remains a demo identity source and must not be exposed beyond the isolated fixture. MetaQuery is deliberately a restricted structured-query template; arbitrary XQuery execution is not included. External MG-07 is skipped/not applicable by product scope.
