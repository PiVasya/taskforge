# YugabyteDB в одном K3s-кластере

Основной сценарий развёртывания находится в `devops/cluster/`. Этот модуль
получает тот же `cluster.json` и обращается к **одному** kubeconfig. Параметров
`site`, отдельных Pod/Service CIDR и пересылки DNS между кластерами здесь нет.

## Размещение и доступ

- Один Helm release `tf-yugabyte-v2`, namespace `taskforge-v2-db`.
- Три YB-Master и по одному YB-TServer на каждой выбранной DB-ноде. В начальной
  конфигурации три DB-ноды, следовательно три YB-TServer; коэффициент репликации
  остаётся RF3. Дополнительные compute-ноды не меняют размещение базы.
- Обязательная anti-affinity по `kubernetes.io/hostname` использует фактические
  labels chart `2026.1.2`: `app.kubernetes.io/name` и `release`. Node affinity
  ограничена именами DB-нод из общей конфигурации.
- ClusterIP Service `taskforge-ysql` использует `internalTrafficPolicy: Local`:
  TCP-соединение API устанавливается только с Ready TServer на его ноде. Все
  `fullApi` ноды и `storageNode` (rating-worker) обязаны иметь роль database.
  Миграционные Jobs размещаются на full-API нодах. При отсутствии локального
  endpoint удалённого fallback нет. Headless-сервис Helm нужен внутреннему обмену.
- `verify_service` сверяет Ready TServer Pod, их UID/IP и nodeName с EndpointSlices.
  Это проверка инфраструктуры при развёртывании, не дополнительное действие API
  перед SELECT. Сами EndpointSlices содержат все endpoints; фильтрует их
  kube-proxy. Не доказательство маршрута YB tablet RPC или follower reads.
  RF3, параметры placement и режим согласованности YSQL не изменяются.
- Service databases сохраняют имена `taskforge_k3s_*`, роли — `tf_*`.
  Один Secret `taskforge-db-connections` в app namespace содержит 11 API-ключей
  и ключ `rating-worker`, разделяющий только роль Solutions.
- SCRAM включён с первого запуска. По TCP разрешены только пары «свой сервис —
  своя база». `yugabyte` доступен для администрирования через локальный Unix
  socket и Kubernetes exec RBAC; TCP-вход с его стандартным паролем закрыт.
- RPC 7100/9100 доступен только DB-pods этого release. YSQL 5433 — только
  разрешённым API и rating-worker из app namespace. Исполнители кода и node
  agent доступа к SQL не получают. YCQL отключён.

PVC принадлежат конкретным DB-нодам. Отказ узла не означает перенос его
`local-path` тома на другой сервер; сохранность и доступность обеспечиваются
репликами YugabyteDB. PDB ограничивает добровольные эвакуации, но не отключение
питания. Скрипт проверки не имитирует аварийный отказ физического сервера.

## Жизненный цикл

Обычный `up` вызывает `manage.py ensure CONFIG CREDS`. Первый запуск разрешён
только при `database.mode=new`, после проверки полного списка Kubernetes
Nodes и принадлежности namespace. В DB namespace не должно быть старых pods,
StatefulSets, PVC или Secret другого release. Это не путь присоединения уже
работающей базы из трёх K3s-кластеров.

До Helm создаётся state ConfigMap. После запуска в нём закрепляются UUID
вселенной и hash конфигурации. Повторный запуск проверяет их, сохраняет
существующие пароли и **не обновляет Helm release вместе с приложением**.
Изменение дисков, числа DB-нод, версии chart или размещения требует отдельного
согласованного обслуживания базы. Восстановление после прерванной первой
установки допускается с тем же state и теми же values; `--atomic` и удаление
PVC не используются.

Файл credentials хранится вне репозитория с правами `0600`. Чтобы сохранить
действующие пароли при переносе, используют уже существующий
`db-credentials.json`. Утраченный файл при существующей базе не генерируется
заново автоматически.

Отдельные команды модуля:

```bash
python3 infrastructure/k8s/taskforge-yugabyte/cluster/manage.py render cluster.json rendered-db
python3 infrastructure/k8s/taskforge-yugabyte/cluster/manage.py check cluster.json
python3 infrastructure/k8s/taskforge-yugabyte/cluster/manage.py verify cluster.json "$HOME/.config/taskforge-cluster/db-credentials.json"
```

`verify` проверяет фактический RF3, размещение, membership, Service endpoints,
активные HBA flags и все 11 ролей через каждый YB-TServer: правильный пароль,
неправильный пароль, отсутствие пароля и отказ подключения к чужой базе.
Сетевая ошибка не засчитывается как успешный отказ по паролю.

## Перенос существующей вселенной

Три уже работающих K3s нельзя объединить сменой kubeconfig. Сначала сохраняют
живую исходную вселенную и подготавливают отдельный целевой кластер. Если для
этого нужно переиспользовать те же физические машины, сначала необходима
проверенная репетиция восстановления на отдельных узлах/VM и согласованное
окно обслуживания. Этот инструмент не выполняет `k3s-uninstall`, очистку
datadir, удаление Helm release или PVC исходной базы.

Логический перенос создаёт **новый universe UUID**. Он сохраняет SQL-схемы,
данные, EF migration history и sequences. Параметры физического размещения,
старые Kubernetes объекты и глобальные роли исходной вселенной не копируются.
Роли создаются по контракту TaskForge с теми же или явно выбранными новыми
credentials; импорт выполняется ограниченной ролью каждой базы.

Экспортируют всю RF3-вселенную один раз через один выбранный endpoint, а не
три независимых копии одинаковых баз. Все writers должны оставаться
остановленными с начала экспорта до переключения. Каждая база имеет свой
consistent dump; единый snapshot между разными базами без остановки writers
этот процесс не обещает.

```bash
python3 infrastructure/k8s/taskforge-yugabyte/cluster/migrate.py export \
  "$HOME/Documents/Codex/2026-12-08/x20/work/auth-patch-test/topology.json" \
  site-b "$HOME/.kube/taskforge-k3s-91.yaml" \
  "$HOME/.config/taskforge-yb-rf3/db-credentials.json" \
  "$HOME/taskforge-backup-before-single-cluster" --ack writers-stopped
```

Экспорт создаёт private directory, 11 SQL-файлов и manifest с SHA-256,
размером, inventory таблиц и количеством строк. Незавершённый экспорт
сохраняет `INCOMPLETE.json` и не принимается для восстановления.

```bash
python3 infrastructure/k8s/taskforge-yugabyte/cluster/migrate.py inspect \
  "$HOME/taskforge-backup-before-single-cluster"
```

Сначала подготавливают только новую БД (`manage.py ensure`); приложения и EF
migration Jobs до импорта не запускают. Во всех 11 целевых базах не должно
быть прикладных таблиц; app namespace не должен содержать pods. Версия YSQL
должна совпадать с исходной — обновление базы не совмещается с переносом.

```bash
python3 infrastructure/k8s/taskforge-yugabyte/cluster/migrate.py restore \
  cluster.json "$HOME/.config/taskforge-cluster/db-credentials.json" \
  "$HOME/taskforge-backup-before-single-cluster" \
  --ack empty-target-writers-stopped
```

Перед импортом проверяются все hashes, UUID, отсутствие данных и clients.
После — inventory, row counts и проверки входа. Прерванный или неудачный
импорт остаётся помеченным `in-progress`; обычный запуск приложений блокируется.
Повторная команда не удаляет уже импортированные таблицы и не начинает импорт
поверх них. Причину и дальнейшее восстановление разбирают отдельно.

Сверка counts не доказывает побайтовое равенство всех значений или корректность
пользовательских сценариев. После импорта нужны проверки входа, курсов,
попыток и истории на целевом приложении, затем явное переключение трафика.
Исходную вселенную сохраняют до их завершения. SQL backup **не включает** S3
объекты, очередь RabbitMQ, RSA/JWT/application secrets и настройки внешних
интеграций; их перенос и политика обработки должны быть согласованы отдельно.

Использованные форматы: [официальный YSQL export/import](https://docs.yugabyte.com/stable/manage/backup-restore/export-import-data/)
и [ysql_dump](https://docs.yugabyte.com/stable/admin/ysql-dump/).
Дамп передаётся в `ysqlsh` по stdin, пароли и данные не печатаются в журнал.

Offline regression tests:

```bash
python3 scripts/ci/test-single-cluster-yugabyte.py
python3 scripts/ci/test-distributed-yugabyte.py
```

Это проверки поведения инструментов с подменёнными внешними вызовами.
Они не заменяют реальный restore rehearsal, межхостовую проверку NetworkPolicy
и проверку отказоустойчивости нового кластера.
