# CopiumCore — LLM-агенты на .NET

Начальный каркас модуля платформы метаграфов. Целевой сценарий и требования описаны в `CopiumCore_TZ.md`; реализация пока находится на этапе E0.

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

Адрес HTTP отображается при запуске. `GET /health` проверяет работу процесса; `GET /ready` возвращает 503, так как production-зависимости ещё не реализованы. Для запуска демонстрационного агента и консоли используйте руководство E1 ниже.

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

Инструкция по локальному вертикальному срезу — в [руководстве E1](modules/llm-agents-dotnet/docs/e1.md), описание границ — в [архитектуре](modules/llm-agents-dotnet/docs/architecture.md), фактический ход работ — в [журнале](modules/llm-agents-dotnet/docs/progress.md). Состояние транспортного клиента Metagraph Storage и ограничения его подключения описаны в [отдельном документе](modules/llm-agents-dotnet/docs/metagraph-storage.md). Полноценные хранение, авторизация и применение изменений ещё не реализованы.
