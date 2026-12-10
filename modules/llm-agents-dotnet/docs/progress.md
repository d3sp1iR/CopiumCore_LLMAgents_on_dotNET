# Журнал работ

Журнал фиксирует реализованные результаты и фактически выполненные проверки. Плановые показатели и заглушки не считаются пройденными приёмочными испытаниями.

## 2026-11-19 — начальный каркас

- Изучено ТЗ, выбрана структура переносимого модуля согласно разделу 18.
- Создана solution с проектами Domain, Application, Infrastructure, API и Console; зависимости направлены к прикладным слоям.
- Добавлены настройки .NET 10, `.gitignore`, описание архитектуры и инструкции запуска.
- API содержит `/health` и временный `/ready` со статусом 503. Консоль пока не выполняет пользовательские команды.
- Добавлены Dockerfile и workflow CI для восстановления, сборки и запуска тестов solution. Фактические результаты CI следует проверять в GitHub Actions; тестовых проектов пока нет.
- FR/AT: каркас для FR-13 и E0; приёмочные испытания ещё не пройдены.
- Проверки: `global.json`, solution и файлы проектов успешно разобраны как JSON/XML. В [GitHub Actions](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/44603527690) для коммита `207a4dd` прошли restore и Release build; команда test завершилась успешно, но тестовых проектов пока нет. SDK `dotnet` локально отсутствует, Docker daemon не ответил за 10 секунд; запуск контейнера не проверен.
- Реальные модель, хранилище и транспорт ещё не подключены. Следующий этап — контракты и вертикальный срез из раздела 18 ТЗ.

## 2026-11-19 — начало вертикального среза

- Добавлен черновик OpenAPI для минимального вертикального среза; маршруты агента, сессии и запуска пока не реализованы. Форматы политик и параметры интеграции требуют уточнения.
- Добавлена доменная модель Run: обязательные идентификаторы, версия агента, дедлайн и переходы состояний из раздела 5 ТЗ.
- Добавлены модульные тесты допустимых и запрещённых переходов и проверки входных данных. Это часть FR-04 и FR-14, но не реализация API, worker или приёмочных испытаний.
- Проверка: [CI для d777c8e](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/44604645072) восстановил зависимости, собрал solution и выполнил 11 тестов успешно. Локальный .NET SDK отсутствует.

## 2026-11-20 — чтение тестового метаграфа

- Создан отдельный тестовый HTTP-сервис с синтетическими объектами `req-17` и `doc-9`, версиями и ответом 404; добавлены HTTP-тесты.
- Добавлены порт чтения и демонстрационный HTTP-адаптер с проверкой ответа и тестами. Адаптер ещё не подключён к API агента или MAF.
- Это подготовка к FR-05, а не приёмка AT-05: данные находятся в памяти, контроль доступа, фрагменты, связи и MetaQuery отсутствуют. Тестовый сервис не предназначен для реальных данных.
- Проверка: [CI для 5f29289](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/44730493502) успешно собрал solution и выполнил 20 тестов: 11 доменных, 6 адаптера и 3 HTTP-теста Graph API. Локальный .NET SDK отсутствует.

## 2026-11-20 — проверка локальной модели для E1

- На локальном Ollama с моделью `qwen3:4b-instruct` выполнен прямой запрос `/api/chat` со схемой инструмента `getObject`. Модель вернула tool call `getObject` с аргументом `objectId: req-17`. Это проверка способности модели выбирать инструмент, а не сквозной тест MAF или E1.
- Оборудование: NVIDIA GeForce RTX 3060, доступно 6 ГиБ VRAM; Linux WSL2; Ollama 0.40.13. SDK устанавливается отдельно для локальных проверок.

## 2026-11-20 — сборка вертикального среза

- Добавлены демонстрационные API агента, сессии, запуска и чтения карточки предложения; данные хранятся в памяти, проверки прав нет. Применение изменений не реализовано.
- Добавлены консольный HTTP-клиент и runtime MAF/MEAI для Ollama с чтением объектов и проверкой кандидата `groupCode` на основе фактически прочитанных данных. Отдельное ребро `supportedBy` отсутствует; локальный fixture использует `decisionId` и обратную ссылку на заявку.
- [CI для 6cc1f9a](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/44732315226) собрал решение и выполнил 22 теста. API-тест предложения использовал тестовый исполнитель; сквозной прогон с настоящей моделью ещё предстоит, поэтому E1 пока не засчитан.
- Запуск демонстрационного профиля описан в `docs/e1.md`.

## 2026-11-20 — сквозная проверка E1

- Локальный прогон Console → API → MAF → Ollama 0.40.13 (`qwen3:4b-instruct`) → Test Graph API завершился `succeeded` / `proposalCreated`, запуск `2a12f1f7c1f04ba2b76376cc83586065`. Консоль показала источники `req-17` версии `7`, `doc-9` версии `3` и предложение `76cda1f0338b4a598c7b73d906fdab5e` со статусом `pendingReview`: `req-17.groupCode` из null в `ИУ5-31Б`.
- Повторное чтение графа подтвердило, что `req-17` остался версии `7` с `groupCode: null`. Предложение не применяется автоматически.
- `dotnet test CopiumCore.slnx -c Release --no-restore` на SDK 10.0.404: 47 тестов прошли, включая 25 проверок валидатора runtime.
- Результат подтверждает демонстрационный вертикальный срез E1, но не полноценную приёмку всех требований ТЗ. Предыдущие попытки вернули `insufficientEvidence` или ошибку; генерация модели нестабильна. В успешном ответе свободный текст ошибочно указал версию «-3», хотя структурированное доказательство содержит `3`. Свободное описание модели не проверяется на достоверность; доверять следует проверенным структурированным полям.
- Данные и предложения существуют только в памяти, авторизация и применение отсутствуют, `/ready` остаётся 503; граф использует поля-ссылки вместо ребра `supportedBy`.

## 2026-11-22 — E2: SQLite review и CAS-срез

- Добавлен опциональный профиль `CopiumCore:UseSqlite`: SQLite хранит proposals, версии решений, idempotency records и outbox events. E1 остаётся in-memory профилем.
- Review API поддерживает `If-Match`, `Idempotency-Key`, approve/reject, повтор решения и конфликт устаревшей версии. Запись proposal в SQLite выполняется до публикации run как `succeeded`, чтобы GET завершённого запуска не видел незаписанную карточку.
- Добавлен application-порт `IChangeWriter` и HTTP-адаптер с `expectedVersion` и устойчивым `operationId`. Test Graph API теперь имеет stateful CAS endpoint `PUT /objects/{id}/attributes/{field}` с защитой от конкурентной версии и повторного эффекта.
- Проверка: CI для [f88a905](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/45068741221) прошёл: restore, Release build и все тесты solution. CI для [5755a9a](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/45069240974) также зелёный; первый CI для `4017f66` остановился на compile fix в вызове reject и исправлен следующим коммитом.
- Добавлен HTTP-тест CAS: успешный переход версии 7→8, replay по тому же `operationId` и конфликт со stale `expectedVersion`. CI для `5974a5a` остановился на отсутствующем `System.Net.Http.Json` в тесте; using добавлен, повторная проверка обязательна.
- Добавлен SQLite-аудит решений в той же транзакции, что и переход proposal и outbox; доступен `GET /proposals/{id}/audit`, API-тест проверяет approve и replay. CI для `bdbb8e1` прошёл: restore, Release build и все тесты solution, включая CAS replay/stale conflict. CI для `5877a88` также зелёный после добавления audit endpoint и проверки.
- Добавлен отдельный адаптер GigaChat через общий `IChatClient`: Ollama остаётся provider по умолчанию, а `CopiumCore:ModelProvider=GigaChat` использует GigaChat OAuth и Chat Completions API. GigaChat требует `GigaChat:Credentials` или `GIGACHAT_CREDENTIALS`; отсутствие credentials не влияет на Ollama.
- Добавлен `tools/at02_gigachat_smoke.py`: без `GIGACHAT_CREDENTIALS` он возвращает машинно-читаемый `skipped` с причиной. Исправление аудита 2026-12-01: при наличии credentials скрипт лишь отправляет запрос с заранее заданными, не созданными ID и не проверяет провайдера, завершение или tool-call цикл; пригодность для live AT-02 не подтверждена.
- Добавлен E3-срез provenance/staleness: `GET /proposals/{id}/staleness` перечитывает все evidence через `IGraphReader`, возвращает `SOURCE_VERSION_CHANGED`, `SOURCE_NOT_FOUND` или `SOURCE_UNAVAILABLE`; approve блокируется при устаревшем основании. CI для `6b97b39` прошёл: restore, Release build и все тесты solution.
- Добавлен API-тест с изменённой версией evidence: proposal хранит версию `3`, reader возвращает `4`, endpoint должен объяснить `SOURCE_VERSION_CHANGED`. Проверка выполняется в CI текущего коммита.
- Добавлен `SqliteRunStore`: sessions и runs сохраняются в SQLite, terminal transitions записываются после выполнения, а `GET /runs/{id}` читает persisted state после исчезновения in-memory записи. CI для `0565e2f` прошёл: restore, Release build и все тесты solution.
- Добавлен restart-тест: завершённый run создаётся первым API-хостом и читается вторым хостом с той же SQLite-базой. Проверка выполняется в CI текущего коммита.
- Добавлен cancel-срез: per-run `CancellationTokenSource`, `POST /runs/{id}/cancel`, terminal status `cancelled` сохраняется через `SqliteRunStore`. Добавлен интеграционный тест с блокирующим executor; CI для `80ddd81` прошёл: restore, Release build и все тесты solution.
- Добавлен `OutboxDispatcher` с `IEventSink`, повторным polling и отметкой `published`; SQLite-тест проверяет публикацию `llm.proposal.created` и отсутствие повторного эффекта по `eventId`. CI для `d375c40` прошёл: restore, Release build и все тесты solution.
- Добавлен SQLite provenance index `provenance_index`, который строится из сохранённых `SourceRef` в одной транзакции с proposal/outbox. Endpoint `GET /proposals/by-source/{sourceId}` возвращает зависимые proposal IDs; API-тест проверяет индекс для `doc-9`. CI для `3b84b86` прошёл: restore, Release build и все тесты solution.
- AT-17: скрипт `tools/at17_benchmark.py` создал фиксированный snapshot `seed=17017`, 100 proposal и изменение `doc-042` версии 3→4. Первоначальный A/B/C cost benchmark был симуляцией: B — 400 reads, C — 1 read, B/C нашли один stale proposal `proposal-042`.
- Выполнен локальный probe Ollama `qwen3:4b-instruct` для 100 записей fixture: 100/100 `/api/chat` вызовов вернули запрос инструмента `getObject`, ошибок 0, median latency `323.4291 ms`. Исправление аудита 2026-12-01: инструмент в этом probe не исполнялся и задачи не пересчитывались; это не реальная стратегия A и не приёмка AT-17. Отдельный smoke подтвердил `done=true` и аргумент `objectId=req-17`.
- Исправлен порядок approve при подключённом Graph: SQLite CAS резервирует proposal в `applying`, Graph CAS выполняется с устойчивым `operationId`, затем решение фиксируется как `approved`; при Graph conflict reservation освобождается. Review-only профиль без `Graph:Url` сохраняет прямой SQLite CAS. CI для `5be40be` прошёл: restore, Release build и все тесты solution.
- Добавлен timeout/recovery-срез: необязательный `timeoutMs` сохраняется как deadline, истечение переводит run в `timedOut/RUN_TIMEOUT`, пользовательский cancel остаётся `cancelled`; при старте SQLite-профиля queued/running записи переводятся в `failed/RUN_INTERRUPTED`. Добавлен интеграционный timeout-тест. CI для `44feb6b` прошёл restore/build, но тест timeout обнаружил гонку: ранняя отмена происходила до сохранения `running`; сохранение состояния перенесено в защищённый блок. Повторный CI для `b0fb8f8` зелёный: restore, Release build и все тесты solution.
- Добавлен интеграционный recovery-тест: первый API-хост сохраняет `running`, второй при старте переводит запись в `failed/RUN_INTERRUPTED`. CI для [b1e9d77](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/45073051135) зелёный: restore, Release build и все тесты solution.
- Добавлен API integration test конкурентных approve/reject через реальный Test Graph API и общий SQLite store: ровно один decision выигрывает, второй получает conflict; Graph изменяется только при approved и получает одну версию 7→8. CI для [ec2f73e](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/45073479354) зелёный: restore, Release build и все тесты solution.
- Локальный Ollama smoke выполнен после запуска daemon: `/api/tags` показал `qwen3:4b-instruct` с capability `tools`; прямой `/api/chat` smoke вернул `done=true` и `getObject(objectId=req-17)`. OpenAI больше не является частью локального E2/E3 профиля. После удаления OpenAI dependency и добавления `--live-a` CI для [4444750](https://github.com/d3sp1iR/CopiumCore_LLMAgents_on_dotNET/actions/runs/45084235255) зелёный: restore, Release build и все тесты solution.
- Ограничения: восстановление не повторяет неопределённый running execution и не создаёт поздних proposals.

## 2026-12-10 — автономный E4 profile и локальный Storage fixture

- По решению пользователя внешние провайдеры и подключение к live API не являются требованиями продукта; целевой профиль — локальные зависимости и заглушки.
- Добавлен отдельный runnable `CopiumCore.StorageFixture`: синтетические snapshots, memory, structured query, Pending proposal, атомарное approve/reject, committedRevision и event polling. Запуск: `dotnet run -c Release --project modules/llm-agents-dotnet/src/CopiumCore.StorageFixture -- --urls http://127.0.0.1:5080`.
- Фактическая HTTP-проверка fixture: `/health` → `Healthy`, `/api/v1/revisions/head` → revision `42`. Integration test использует настоящий MetagraphStorageClient поверх HTTP и проходит полный snapshot/proposal/decision/historical-read сценарий.
- Добавлен `tools/local_e4_rehearsal.sh`: запускает StorageFixture + API, использует deterministic local fixture agent, прогоняет Console, получает pending proposal, подтверждает reviewer, проверяет ProposalCommitted и исторические чтения 42/43. Фактическая репетиция прошла: `proposalCreated`, `Approved`, `committedRevision=43`, rev42 оставляет null, rev43 содержит `ИУ5-31Б`. Ollama для этого профиля не требуется.
- Reviewer headers зарегистрированы только при `CopiumCore:Demo=true`; production не получает `HeaderIdentityContext` по умолчанию. Это безопасная автономная заглушка, не production identity.
- Полный прогон `dotnet restore CopiumCore.slnx`, Release build и `dotnet test CopiumCore.slnx -c Release --no-build`: 90 тестов прошли (Domain 11, AgentRuntime 26, Infrastructure 31, TestGraphApi 4, API 18), build 0 warnings/0 errors.
- Live external Storage/OTLP/event bus не проверяются и не входят в согласованный локальный scope; MG-07 обозначен not applicable/skipped, а не подменён live-evidence. Отчёт: `docs/mg-acceptance.md`.

## 2026-11-23 — локальная проверка после установки SDK

- Локально установлен .NET SDK `10.0.100` в пользовательский каталог `/home/despy/.dotnet`, соответствующий `global.json`; добавлены `DOTNET_ROOT` и PATH в `~/.bashrc`.
- `dotnet restore CopiumCore.slnx` и `dotnet build CopiumCore.slnx -c Release --no-restore` прошли успешно: 0 ошибок и 0 предупреждений.
- Локальный `dotnet test CopiumCore.slnx -c Release --no-build` прошёл: 55 тестов успешно — Domain 11, AgentRuntime 25, Infrastructure 6, TestGraphApi 4, API 9.
- Для SQLite-тестов использована пользовательская symlink `~/.local/lib/libsqlite3.so` на установленную системную `libsqlite3.so.0`; исходники и конфигурация проекта не менялись.

## 2026-12-01 — аудит соответствия ТЗ

- Исправление прежней оценки: E2 и E3 реализованы только частично, условия перехода по разделам 16, 20–21 ТЗ не подтверждены. Зелёная сборка и 55 тестов не являются доказательством выполнения всех FR/AT. E4 и выпуск не завершены.
- Критичные пробелы: отсутствует проверка роли reviewer и ограничение доступа; проверка версий источников не атомарна с записью в Graph; неизвестный исход удалённой записи не сверяется. Review-only `approved` без writer не доказывает применение. До устранения этих ограничений нельзя заявлять выполнение AT-04, AT-08, AT-09 и обязательных инвариантов выпуска.
- AT-02: live GigaChat не проверен, Ollama E1 является лишь частичным свидетельством, два полных провайдерных trace отсутствуют. Имеющийся скрипт при наличии credentials не является полноценным acceptance harness.
- AT-17 не пройден: A/B/C в `tools/at17_benchmark.py` — вычислительная симуляция по Python-структурам, а не измерения хранилища и общего валидатора. Live probe только получает tool calls; равенство множеств stale ID, несколько сценариев и точность не установлены. Исправлены метки в `docs/at17/report.json` и генераторе, исторические значения не перезаписывались новыми замерами.
- Не подтверждены остальные обязательные сценарии AT-01…16, включая MetaQuery, память, корректную доставку outbox, Compose и NFR-измерения. `/ready` остаётся 503. Репетиция защиты и release tag не проводились; внешняя интеграция не подтверждена.

## Интеграция Metagraph Storage — подготовка

- Получен исходный `Metagraph_Storage_OpenAPI.yaml` версии 1.0.0; SHA-256 `ab299fef05b2c6c9bcaf914cb3b7f788b95f4d91172ccd965529149029c648f0` совпал с новым ТЗ. Неизменённая копия сохранена в `contracts/Metagraph_Storage_OpenAPI.yaml`.
- Добавлен отдельный HTTP-клиент Storage для health, head, чтения элемента, создания proposal и `/decision`, с `ulong` ревизиями, кодированием ID, ограничением ответа, отменой, статусом HTTP-ошибки и без автоматического повтора записи. Добавлен extension для `IHttpClientFactory`; по `Metagraph:BaseUrl` клиент регистрируется в DI API, но пока не используется в маршрутах и runtime. Loopback HTTP-тесты покрывают кодирование ID, большие `uint64`, в том числе числовые ID в children, тела proposal, HTTP-ошибки, лимит ответа, тайм-аут, отмену и отсутствие повтора записи.
- Исправлено чтение сохранённой версии proposal из SQLite; API-тест проверяет версию после решения.
- Локально на SDK 10.0.100 прошли `dotnet restore CopiumCore.slnx`, `dotnet build CopiumCore.slnx -c Release --no-restore` (0 ошибок, 0 предупреждений) и `dotnet test CopiumCore.slnx -c Release --no-build` (73 теста: Domain 11, AgentRuntime 25, Infrastructure 23, TestGraphApi 4, API 10). SQLite загружался через пользовательскую symlink, описанную выше.
- Добавлен отдельный `ISnapshotGraphReader` и `MetagraphSnapshotGraphReader`: сначала фиксируется `head` как `GraphSnapshot.Revision`, затем каждый элемент читается с той же ревизией и typed literals проецируются в существующий `GraphObject`. Это только безопасная граница чтения; существующий demo Graph API и прямой `IChangeWriter` не реализуют Storage proposal/decision и снимки.
- Добавлен CRUD конфигураций агентов: `PUT /agents/{id}` с `If-Match` и конфликтом версии, `DELETE /agents/{id}` с архивированием/disable; архивированные агенты исключаются из списка и новых сессий.
- Добавлены API-маршруты `POST /storage/query`, `POST /storage/memory` и `POST /storage/memory/search`, делегирующие typed Storage client; без `Metagraph:BaseUrl` возвращается `DEPENDENCY_UNAVAILABLE`. Локальные проверки этой контрольной точки: API 13 тестов, Infrastructure 24 теста; Release build без ошибок.
- Review approve/reject теперь требуют демонстрационный trusted-контекст `X-User-Id` и `X-Role: reviewer`; без него возвращается `403 REVIEWER_REQUIRED`. Это минимальная политика для автономного стенда, не полноценная внешняя authentication/authorization: headers не являются доказательством личности без reverse proxy или OIDC. API-тесты обновлены и проходят 13/13.
- Runtime получил optional typed tools при зарегистрированном Storage: `queryMetagraph` принимает только ограниченный параметризованный `StructuredQueryRequest` с оператором `eq`, а `searchMemory` использует scoped Episodic memory. DI API теперь передаёт настроенный `MetagraphStorageClient` в `AgentExecutor`; без Storage сохраняется прежний Ollama/demo путь и только `getObject`. Build, AgentRuntime 25/25 и API 13/13 проходят.
- Выделен `IIdentityContext` и `HeaderIdentityContext`: approve/reject получают reviewer через identity adapter, а не напрямую из `Program.cs`; текущий header adapter явно остаётся автономной заглушкой до OIDC/reverse-proxy. Добавлены `ProposalImpact` tests для groupCode, relation active и нерелевантного title.
- Storage client получил `GET /api/v1/events/stream?sinceRevision=N`, typed `StorageEvent` DTO и cursor, который дедуплицирует `eventId`, двигает `NextRevision` и помечает пропуски ревизий как gap. Добавлены SQLite cursor store, hosted `StorageEventPoller`, `POST /proposals/{id}/reconcile` и `StorageReconciliation`, подтверждающий `Approved/committedRevision` только по matching `ProposalCommitted` событию. API response-loss fixture проверяет remote commit + потерю ответа + reconciliation; field-sensitive staleness не блокирует нерелевантную смену версии. Полный прогон: Infrastructure 27/27, API 18/18.
- Обновлена автономная acceptance matrix `docs/mg-acceptance.md`: MG-01…MG-06 имеют fixture evidence, MG-07/live E4 явно `skipped` из-за отсутствия live URL/credentials/dataset; полный текущий прогон даёт 89 passed (Domain 11, AgentRuntime 26, Infrastructure 30, TestGraphApi 4, API 18).
- Добавлен configurable OpenTelemetry pipeline: `OpenTelemetry:OtlpEndpoint` включает OTLP trace exporter, ASP.NET Core и HttpClient instrumentation; без endpoint остаются локальные ActivitySource spans. Добавлен `HttpEventSink`, включаемый через `EventBus:Url`, с event envelope `eventId/type/aggregateId/payload` и статусной обработкой HTTP. Тест sink проверяет envelope и failure propagation.
- Добавлены ActivitySource spans для `CopiumCore.run`, `CopiumCore.agent.execute` и HTTP-вызовов Metagraph Storage с run/agent/session/task и HTTP method/path tags. Это instrumentation hook без экспортера OpenTelemetry; подключение exporter остаётся отдельным шагом.
- Добавлен runtime-level E2E test с fake `IChatClient` и HTTP Storage fixture: runtime выполняет tool-call, snapshot reader передаёт одинаковую revision 42, после структурированного ответа сохраняется Episodic memory в полном scope, а search возвращает её обратно. AgentRuntime suite теперь 26/26.
- Добавлен автономный Storage-compatible loopback fixture и end-to-end transport test: один сценарий проверяет `head → два чтения на revision 42 → memory put/search в полном scope → create Pending → decision Approved → committedRevision 43 → старый и новый snapshot чтения`. Infrastructure suite теперь 25/25; это не MG-07 live-server evidence.
- Основной `AgentExecutor` теперь получает `ISnapshotGraphReader` при настроенном Storage: каждый run сначала фиксирует `head`, затем все `getObject` читаются на одной snapshot revision; LocalAgentExecutor передаёт agent/session/task в runtime. После валидного результата runtime сохраняет scoped Episodic memory с ключом run и source run correlation. Без Storage прежний demo reader сохраняется.
- Добавлен durable SQLite repository конфигураций агентов: при `CopiumCore:UseSqlite=true` create/update/archive записываются в таблицу `agents`, а при старте восстанавливаются вместе с archived-флагом. Reload/архивирование покрыты отдельным API test.
- Реализован первый durable Storage proposal lifecycle: SQLite хранит `remoteProposalId`, `snapshotRevision`, `committedRevision`, `remoteStatus` и состояние `reconciling`; после локального сохранения proposal API получает `head`, регистрирует `UpdateElement` в Storage и сохраняет remote ID. При approve с remote ID вызывается Storage `/decision`; статус и committed revision сохраняются. Ошибка create/decision переводит proposal в `reconciling` и не делает автоматический повтор.
- Добавлен API fixture-тест полного пути `head → createProposal → remote ID → approve → decision → committedRevision`; API suite теперь 14/14, Infrastructure 24/24, AgentRuntime 25/25, Release build без ошибок. Fixture-тест не доказывает поведение настоящего Storage; MG-07 остаётся skipped. Интеграцию нельзя считать готовой до связанного сквозного сценария, проверки reviewer, сохранения `reconciling` и подтверждения гарантии атомарной защиты снимка. MG-07 на настоящем сервере не выполнен: URL и доступ не предоставлены.
