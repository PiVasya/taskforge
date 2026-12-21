# TaskForge K3s: CI/CD release gate

**Target:** `cluster-v2`, `k3s-*` and `k3s/**`. Workflow:
`.github/workflows/k3s-sandbox-ci.yml`. Он тестирует исходники, собирает образы и
публикует immutable release, но никогда не подключается к серверам и не выполняет
live deployment. Назначение публикации:
`ghcr.io/<owner>/taskforge-k3s-lab/<component>:<commit-sha>`.

Историческое `taskforge-k3s-lab` в GHCR namespace — только сохранённое имя OCI
registry path. Kubernetes namespaces новой установки строго `taskforge-v2` и
`taskforge-v2-db`.

## Release graph

1. `changes` выбирает affected images от последнего успешного workflow baseline;
   при отсутствии пригодного baseline выполняет полный build.
2. Repository/Kubernetes validation проверяет два entrypoint, full-mesh/enforce
   contracts, runtime rendering, pgEdge topology, migration boundaries и gateway.
3. Независимые gates проверяют .NET APIs, stateful recovery, React, SQL/runners и
   analyzer behavior.
4. pgEdge job проверяет EF model drift, migrations и фактические schema/persistence
   операции на disposable database/mesh fixtures.
5. GHCR release запускается только после успеха всех required jobs и публикует
   выбранные images по exact commit SHA.

В workflow нет SSH deploy credentials, production endpoints, `:develop` или
`:latest` release tags. `taskforge-deploy-k3s-<sha>` artifact содержит `deploy/`
без локальных `cluster.json` и `images.json`; example release должен успешно
рендериться до upload.

## Локальная проверка исходников

```bash
# Все source/security/deployment checks и расширенные tooling regressions.
bash scripts/tests/repository-k3s.sh --tooling

# Дополнительные .NET/Go/frontend gates, если установлены их toolchains.
bash scripts/tests/fast.sh
```

`repository-k3s.sh` не устанавливает K3s, не создаёт WireGuard interface и не
применяет manifests. Отдельные CI steps используют Docker для disposable gateway,
SeaweedFS и pgEdge integration; отсутствие Docker или другого обязательного
toolchain нельзя считать успешной проверкой.

## Failure triage

**Repository & Kubernetes validation:** откройте первый failing step. Проверьте
missing/forbidden paths, duplicate desired identity, image inventory, namespaces,
pgEdge three-primary topology и migration ownership. Не отключайте branch/layout
или release-boundary checks ради зелёного статуса.

**.NET/API или runtime tests:** исправляйте конкретный failed project/test. Матрица
.NET tests и OCI image selection могут отличаться: изменение shared test inputs
может требовать тесты без публикации образа.

**React:** сохраните test/coverage и production build как обязательные gates.
Не заменяйте failed test обновлением snapshots без анализа поведения.

**pgEdge schema & persistence:** различайте `start`, `create`, `migrate`, `verify`,
`diagnose` и `cleanup`. Для migration failure читайте полный EF log/artifact, а не
только последний Docker banner. `verify` обязан подтверждать migration history,
domain tables и реальные операции, а не только открытый SQL port. Cleanup относится
к disposable CI resources и не является разрешением удалить live PVC.

**GHCR release skipped:** это обычно следствие failed/skipped required job, а не
самостоятельная registry problem. Сначала исправьте upstream gate.

## Перед явным запуском на серверах

Скопируйте `deploy/cluster.example.json` и `deploy/images.example.json` в ignored
локальные файлы, замените placeholders и используйте согласованный набор immutable
images одного успешного release. Проверьте SHA-256 reviewed K3s installer и
выполните render до `init-master.sh`.

Фактические команды WireGuard init/join/approve, K3s init/join, повторного enforce
и read-only audit находятся в `deploy/README.md`. Успешный CI не доказывает live
K3s/WireGuard integration и не авторизует adoption существующего кластера.
