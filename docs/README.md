# TaskForge — единый K3s-кластер

Это исходники `cluster-v2` для одного Kubernetes-кластера с общим API,
вычислительными ресурсами и YugabyteDB RF3. Управление находится в
`devops/cluster/` и экспортируется для отдельного `taskforge-deploy`.
Старый production/Compose остаётся отдельной установкой.

Начните с [единого кластера](operations/SINGLE_CLUSTER_RU.md).
Одновузловой локальный стенд сохранён для разработки и тестов.

## Архитектура

- **Education** — курсы, карты, группы и доступы.
- **Tasks** — определения заданий всех пяти типов и проверка test/math.
- **Solutions** — единственный владелец пользовательских попыток пяти типов,
  результаты, история, рейтинг, квоты и события админской ленты.
- **Execution** — техническое исполнение программ и SQL.

Подробности: [граница владения](architecture/TASK_DATA_OWNERSHIP.md).

## Проверка миграций

Миграции `ConsolidateAttempts` уже есть в Tasks и Solutions. Проверяйте drift
на ПК с .NET 10 SDK из корня проекта:

```bash
python3 scripts/ci/check-database-table-ownership.py
python3 scripts/ci/check-ef-migrations.py --targets assignment,solutions,education
```

Новые миграции генерируются только при изменении модели. Не очищайте существующую локальную БД.

Справочник: [единый кластер](operations/SINGLE_CLUSTER_RU.md), [локальный стенд K3s](operations/README_K3S_BRANCH.md),
[CI и диагностика](operations/K3S_CI_RUNBOOK.md).

## Проверки

```bash
bash scripts/tests/repository.sh  # Статика/контракты; требует готовых EF snapshots
bash scripts/tests/fast.sh        # В том числе .NET 10 и Go
bash scripts/tests/all.sh         # Плюс фронтенд-бандл и одноразовая YugabyteDB
```

Тесты по исходникам и мокам не заменяют интеграционные проверки в настоящей
YugabyteDB. Новые EF-миграции создаются только при изменении модели; перенос топологии сам по себе их не требует.
