# TaskForge: независимый cluster-v2

Полный исходный checkout новой ветки. Для локального запуска см. `local/START_LOCAL_RU.md`; отдельный патч старого develop не нужен.

## Новая БД

- Для новой K3s-версии выбран **YugabyteDB YSQL** — не PostgreSQL storage, хотя .NET продолжает подключаться через PostgreSQL-протокол Npgsql (`5433`).
- При `RF=3` подтверждённые записи в реплицированных фрагментах хранятся на трёх *data nodes*. Запись подтверждается большинством реплик (2/3); API выполняет **одну транзакцию**, а не три независимых записи.
- Три раздельные установки YugabyteDB — не единая база. Для трёх стран нужен **один** YugabyteDB universe с тремя дата-узлами, межкластерным DNS/маршрутизацией/TLS. Шаблон `geo-universe.template.yaml` **нельзя применять без конфигурации оператора**.
- Создаются 11 логических баз оставшихся сервисов; Tasks хранит определения, Solutions — попытки всех пяти типов заданий.
- Отдельные `sql-postgres`/`sql-mysql` служат для **безопасного выполнения SQL пользователей**, а не для данных самого TaskForge. Они не должны быть доступны из приложенческого YugabyteDB.

## Что можно проверить на тестовом кластере

Для настоящего RF3 нужен K3s с **тремя независимыми физическими узлами**. Пометить три узла:

```bash
kubectl label node NODE_A taskforge.io/db-node=true
kubectl label node NODE_B taskforge.io/db-node=true
kubectl label node NODE_C taskforge.io/db-node=true
TASKFORGE_YUGABYTE_LAB_ACK=yes-lab-only bash infrastructure/k8s/taskforge-yugabyte/db/install-lab.sh
TASKFORGE_YUGABYTE_LAB_ACK=yes-lab-only bash infrastructure/k8s/taskforge-yugabyte/db/create-lab-databases.sh
```

**Это лабораторный запуск, без production TLS/credentials/storage.** Старую PostgreSQL БД эти скрипты не трогают. Физически проверить отказоустойчивость можно только на развёрнутом трёхузловом YugabyteDB стенде.

В полный исходный checkout добавлены `tools/k3s/generate.mjs`, `tools/k3s/preflight.sh` и `tools/k3s/check-ysql-compat.mjs`. Генератор даёт **11 migration Jobs**, **11 API deployments**, **11 API services** и один **worker deployment** (`rating-worker`). Везде потребуются подготовленные Kubernetes Secrets с отдельными подключениями YSQL.

Подробный порядок: `infrastructure/k8s/taskforge-yugabyte/README.md`.

## Что остаётся недоделанным

Реальный multi-country YugabyteDB universe, K3s gateway/frontend, раннеры и SQL-изоляция, Redis, RabbitMQ, SeaweedFS, production TLS, бэкапы, chaos/integration tests. Это **не production-ready релиз**. Новый проект независим от любых существующих установок. Перенос данных — отдельная будущая операция, не часть установки.
