# CopiumCore — LLM-агенты на .NET

Модуль исполнения LLM-агентов на .NET для платформы метаграфов. Репозиторий содержит локальный профиль с Ollama и воспроизводимый автономный профиль для проверки контракта Storage, согласования и записи. Требования описаны в [ТЗ](CopiumCore_TZ.md).

## Автономный стенд в Compose

Стенд запускает API, SQLite и HTTP-заглушку Storage на синтетических данных. Запросы исполняет детерминированный агент стенда. Реальный прогон Ollama описан отдельно в [руководстве E1](modules/llm-agents-dotnet/docs/e1.md).

Из корня репозитория:

```bash
docker compose up -d --build
docker compose ps
curl -fsS http://127.0.0.1:5000/ready
curl -fsS http://127.0.0.1:5080/health
docker compose --profile tools build console
docker compose --profile tools run --rm console
```

Если установлен отдельный Compose, используйте `docker-compose`. Порты можно задать через `COPIUM_API_PORT` и `COPIUM_STORAGE_PORT`. SQLite сохраняется в томе `service-data`. Журнал синтетических ревизий и память агента сохраняются в томе `fixture-memory`. Явный сброс стенда возвращает граф на ревизию 42 и очищает синтетическую память.

Полный прогон с согласованием и чтением старой и новой ревизий:

```bash
dotnet build CopiumCore.slnx -c Release
COPIUMCORE_E4_API_URL=http://127.0.0.1:5000 \
COPIUMCORE_E4_STORAGE_URL=http://127.0.0.1:5080 \
bash modules/llm-agents-dotnet/tools/local_e4_rehearsal.sh
```

Прогон сбрасывает только синтетический граф стенда. Он проверяет `pendingReview`, решение `Approved`, событие `ProposalCommitted` и независимое чтение ревизий 42 и 43. Для остановки используйте `docker compose down`.

Для сквозной проверки с локальной Ollama, запущенной отдельно на `127.0.0.1:11434`, остановите контейнерный стенд и выполните:

```bash
dotnet build CopiumCore.slnx -c Release
COPIUMCORE_E4_AGENT_MODE=ollama bash modules/llm-agents-dotnet/tools/local_e4_rehearsal.sh
```

Этот прогон оставляет тот же локальный Storage и согласование, а запрос исполняет реальная модель вместо детерминированного агента стенда.

## Локальный Metagraph Storage fixture

Внешний Storage API для локальной разработки не требуется. Поднимите совместимый синтетический fixture:

```bash
dotnet run --project modules/llm-agents-dotnet/src/CopiumCore.StorageFixture -- --urls http://127.0.0.1:5080
```

В отдельном терминале запустите CopiumCore с Storage client:

```bash
Metagraph__BaseUrl=http://127.0.0.1:5080 \
CopiumCore__Demo=true CopiumCore__UseSqlite=true \
dotnet run --project modules/llm-agents-dotnet/src/CopiumCore.Api -- --urls http://127.0.0.1:5000
```

Fixture содержит синтетические `Atom#101` и `Atom#202`, хранит снимки ревизий, memory items, pending proposals, атомарные локальные decisions и event polling. Данные in-memory; сервис не требует credentials, не является настоящим Storage и не предназначен для production/live MG-07. Сверка на текущем локальном прогоне: `GET http://127.0.0.1:5080/health` вернул `Healthy`, `GET /api/v1/revisions/head` вернул revision `42`.

## Требования

- .NET SDK 10 (версия определяется `global.json`)
- Docker — для контейнерного запуска

## Сборка и запуск

Из корня репозитория:

```bash
dotnet restore CopiumCore.slnx
dotnet build CopiumCore.slnx -c Release --no-restore
dotnet run --project modules/llm-agents-dotnet/src/CopiumCore.Api
```

Адрес HTTP отображается при запуске. `GET /health` проверяет работу процесса; `GET /ready` проверяет зависимости автономного профиля и возвращает 503 с причиной, если профиль или его зависимости недоступны. Для запуска демонстрационного агента и консоли используйте руководство E1 ниже.

Тестовый Graph API с синтетическими данными можно запустить отдельно:

```bash
dotnet run --project modules/llm-agents-dotnet/src/CopiumCore.TestGraphApi
```

`GET /objects/req-17` и `GET /objects/doc-9` возвращают демонстрационные объекты, неизвестный ID — 404. Сервис не проверяет права и предназначен только для изолированного стенда с синтетическими данными.

Контейнер из корня репозитория:

```bash
docker build -f modules/llm-agents-dotnet/Dockerfile -t copiumcore-api .
docker run --rm -p 8080:8080 copiumcore-api
```

Инструкция по локальному вертикальному срезу — в [руководстве E1](modules/llm-agents-dotnet/docs/e1.md), описание границ — в [архитектуре](modules/llm-agents-dotnet/docs/architecture.md), фактический ход работ — в [журнале](modules/llm-agents-dotnet/docs/progress.md). Состояние транспортного клиента Metagraph Storage и ограничения его подключения описаны в [отдельном документе](modules/llm-agents-dotnet/docs/metagraph-storage.md). Текущий профиль и границы проверок описаны в [отчёте приёмки Storage](modules/llm-agents-dotnet/docs/mg-acceptance.md).
