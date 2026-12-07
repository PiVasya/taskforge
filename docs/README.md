# TaskForge — локальная K3s/YugabyteDB ветка

Это исходники **изолированной `cluster-v2`** для запуска на компьютере
разработчика. В этом дереве **нет** старых production/dev Compose-сборок.
Работающий TaskForge на VPS не является частью этой среды.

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

Справочник: [локальная установка K3s](operations/README_K3S_BRANCH.md),
[CI и диагностика](operations/K3S_CI_RUNBOOK.md).

## Проверки

```bash
bash scripts/tests/repository.sh  # Статика/контракты; требует готовых EF snapshots
bash scripts/tests/fast.sh        # В том числе .NET 10 и Go
bash scripts/tests/all.sh         # Плюс фронтенд-бандл и одноразовая YugabyteDB
```

Тесты по исходникам и мокам не заменяют интеграционные проверки в настоящей
YugabyteDB. До генерации EF-миграций проверка ownership snapshots должна падать.
