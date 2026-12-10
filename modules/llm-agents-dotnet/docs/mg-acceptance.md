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

Полный прогон после проверки доступа к карточкам и восстановления из SQLite:

- Domain: 11
- AgentRuntime: 32
- Infrastructure: 33
- TestGraphApi: 5
- API: 33
- StorageFixture: included in build and exercised by Infrastructure HTTP acceptance test
- Total: **114 passed**
- Local Console → API → deterministic fixture agent → Storage proposal → reviewer approve → event → old/new revision rehearsal: **passed**, repeatable with fixture reset.

Сквозной прогон 2026-12-10 подтвердил отказ оператору, одно событие фиксации, 20 повторов одобрения с сохранённым результатом и независимое чтение неизменённой ревизии 42 и новой ревизии 43.

## Interpretation

This report proves the agreed local/stub profile only. It does not claim compatibility with an external Storage service or delivery to external OTLP/event-bus services, which are out of scope for the agreed profile. Authorization uses the injectable identity adapter; the local adapter remains a demo identity source and must not be exposed beyond the isolated fixture. MetaQuery is deliberately a restricted structured-query template; arbitrary XQuery execution is not included. External MG-07 is skipped/not applicable by product scope.


## Дополнительные локальные проверки 2026-12-10

- Расширенный E4 на синтетическом стенде подтвердил HTTP 404 для другого оператора при чтении карточки, аудита и актуальности. Владелец прочитал карточку, оператор получил отказ в согласовании, reviewer создал одну запись и получил сохранённое решение при 20 повторах. Отдельный тест подтвердил сохранение владельца карточки и изоляцию ролей после перезапуска SQLite, а также повторное получение результата отклонения.
- Реальная Ollama 0.40.13 с `qwen3:4b-instruct` и отдельным HTTP Storage fixture прошла сценарий `Atom#101` → `Atom#202` → карточка `pendingReview` → reviewer → `Approved`. Второй клиент прочёл пустое значение на ревизии 42 и `ИУ5-31Б` на 43. Найдено событие `ProposalCommitted` с ID той же карточки. Сценарий воспроизводится через `COPIUMCORE_E4_AGENT_MODE=ollama` в `tools/local_e4_rehearsal.sh`.
- Независимый сквозной прогон API → локальный Storage по HTTP подтвердил запись и чтение Semantic и Episodic в области владельца. При поиске с учётной записью другого оператора оба запроса вернули 404.
- Независимый HTTP-тест локального Storage проверил сохранение журнала ревизий и событий после перезапуска, scoped Semantic и Episodic, запрет записи памяти в чужую область, повтор ключа и направленные запросы с ограничением глубины. Эти проверки относятся к синтетическому профилю.
- `IndexedFreshnessTests` использовал тот же C#-валидатор и HTTP-адаптер в обеих стратегиях. На 100 предложениях в трёх повторах для каждого проверенного изменения полный обход (B) выполнял 200 реальных чтений, индекс (C) — 2. Множества затронутых карточек совпали при смене шифра, отзыве одобрения, смене заголовка и исчезновении источника. Смена одного заголовка не блокировала карточку. Полный вариант A и остальные сценарии AT-17 остаются открыты.
- `SourceGuardTests` меняет решение комиссии между предварительной проверкой и условной записью. В одной критической секции тестовый Graph API сверяет версию цели и источника. Старый diff отклоняется, независимо прочитанная версия заявки остаётся прежней.
- `OutboxRestartTests` моделирует потерю подтверждения обработчика. После перезапуска тот же ID события приходит повторно и потребитель выполняет эффект однократно. `ModelTelemetryTests` проверяет доступные числа токенов и отсутствие тестовой метки из сообщения в атрибутах и событиях трассы.
- Замер NFR-01 на промежуточном Compose-образе после прогрева: 3 серии по 5 минут, 10 клиентов, детерминированный агент. POST p95 по сериям — 275,909 / 314,961 / 211,186 мс при границе 250 мс. GET p95 — 47,805 / 87,747 / 52,583 мс при границе 150 мс. Все 18 902 POST приняты и все запуски завершились успешно, все 47 745 GET вернули 200. Граница GET выполнена в трёх сериях, граница POST — в одной. Замер характеризует HTTP и служебное хранилище этого образа.
