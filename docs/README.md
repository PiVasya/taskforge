# TaskForge — чистый file-driven K3s

Ветка `cluster-v2` описывает один K3s-кластер с одним control plane, общим API,
scheduler и service network. Application namespace — `taskforge-v2`, database
namespace — `taskforge-v2-db`. Старый TaskForge/`develop`/production-стек этой
моделью не управляется.

Начните с [практического порядка запуска](../../deploy/README.md). Деплой
выполняется только явно: главный скрипт на control plane и скрипт подключения
на agent. CI/CD не подключается к серверам.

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

Справочник: [запуск и enforce](../../deploy/README.md),
[CI и диагностика](operations/K3S_CI_RUNBOOK.md),
[проверки работоспособности](operations/HEALTHCHECKS.md).

## Проверки

```bash
bash scripts/tests/repository-k3s.sh --tooling  # Deployment, renderer и сохранённые tooling-контракты
bash scripts/tests/fast.sh                     # В том числе .NET 10 и Go
```

Тесты по исходникам и мокам не заменяют реальные pgEdge/Spock, K3s и WireGuard
интеграционные проверки. Новые EF-миграции создаются только при изменении модели;
перенос топологии сам по себе их не требует.
