# Metagraph Storage acceptance evidence

Дата прогона: 2026-12-09. Профиль: автономный HTTP loopback fixture, не live Storage.

## Среда

- Repository acceptance baseline is the current committed tree; the report is updated after each autonomous release-profile change.
- .NET SDK: `10.0.100` (`global.json`).
- Storage contract: `contracts/Metagraph_Storage_OpenAPI.yaml`, SHA-256 `ab299fef05b2c6c9bcaf914cb3b7f788b95f4d91172ccd965529149029c648f0`.
- Live Storage URL: **not configured** (`METAGRAPH__BASEURL`, `STORAGE_URL` and `METAGRAPH_BASE_URL` absent).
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
| MG-07 live server | skipped | No live Storage URL, credentials or isolated dataset were provided. Loopback tests are explicitly not substituted for MG-07. |

## Commands and result

```text
dotnet restore CopiumCore.slnx                         PASS
dotnet build CopiumCore.slnx -c Release --no-restore  PASS (0 errors, 0 warnings)
dotnet test CopiumCore.slnx -c Release --no-build      PASS
```

Latest complete test counts:

- Domain: 11
- AgentRuntime: 26
- Infrastructure: 30
- TestGraphApi: 4
- API: 18
- Total: **89 passed**

The first concurrent solution test invocation had one transient API test-host timeout in `DemoRunIsIdempotentAndSerializesSession`; the latest complete rerun passed API 18/18 and the full solution passed 89/89.

## Interpretation

This report proves the autonomous contract and fixture profile only. It does not claim live Storage compatibility, live OTLP export, or delivery to an external event bus. Authorization uses the injectable identity adapter with a header implementation only for the autonomous profile. MetaQuery remains a restricted structured-query template. MG-07/live E4 remains skipped until a live Storage URL, authentication method and isolated dataset are provided. To close MG-07, provide an accessible Storage endpoint, authentication method, isolated dataset and safe test credentials.
