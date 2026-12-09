> **Только обслуживание существующей трёхкластерной RF3 на время перехода.**
> Новая архитектура — один K3s-кластер. Для новых установок и управления
> используйте `devops/cluster/tf` и `docs/operations/SINGLE_CLUSTER_RU.md`.
> Этот каталог сохраняется, чтобы проверить и экспортировать уже работающую
> базу; он не создаёт целевую топологию и не объединяет Kubernetes-кластеры.

# TaskForge: уже существующая распределённая YugabyteDB (RF3)

Три независимых одноузловых K3s, одна YugabyteDB universe. Каждый API работает
со своим локальным YSQL Service (5433). Данные и роли реплицирует сама YugabyteDB;
никаких дополнительных INSERT, xCluster, общего Kubernetes control-plane или
балансировщика YSQL. Не смешивать с отдельными production PostgreSQL/Docker.

## Что находится в репозитории

* `topology.example.json` — пример инвентаря существующего стенда из трёх
  площадок (имена/CIDR по аудиту, не универсальные константы). Скопировать вне
  репозитория, уточнить реальные namespace, release, nodeName, UUID universe.
* `manage.py render` — генерирует проверяемые overlays Helm 2026.1.2,
  CoreDNS merge patch, NetworkPolicy и план маршрутов WireGuard. Это НЕ
  установка и НЕ новые конфиги с ключами. За основу берутся актуальные Helm
  values каждой машины, а не сохранённые черновики Codex. Размеры PVC,
  storageClass, ресурсы, образ, TLS и другие существующие параметры не меняются.
* `manage.py check` — чтение идентичности узла, universe UUID, RF3, зон,
  трёх master/tserver и состояния балансировки. Не останавливает Pod.
* `manage.py provision` — проверка и, по явному подтверждению, создание ролей
  и настройка прав на 11 БД действующих сервисов. Источник списка таблиц —
  `tools/database-splitter/table-ownership-map.json`. Не создаёт новые БД и
  не затрагивает оставшиеся исторические content/telegram_quiz.
* `manage.py publish` — размещение локального `taskforge-db-connections`
  с проверенными паролями и отдельным адресом своего YSQL Service. Один
  набор паролей на весь universe, один Secret на каждой площадке.

**Не запускайте старый RF1-установщик для обновления этой БД.** В новой версии
он откажется менять Helm release, если существующий RF1 не подтверждён,
даже если в локальном Kubernetes видна одна нода. Для существующей RF3
предусмотрен отдельный режим приложения без установки/инициализации БД.

## 1. Подготовка конфигурации (без изменений кластера)

Из корня репозитория, на машине администратора:

```bash
D=infrastructure/k8s/taskforge-yugabyte/distributed
umask 077
mkdir -p "$HOME/.config/taskforge-yb-rf3"
CFG="$HOME/.config/taskforge-yb-rf3/topology.json"
CREDS="$HOME/.config/taskforge-yb-rf3/db-credentials.json"
cp -n "$D/topology.example.json" "$CFG"
# Заполнить universeUuid по действующему yb-admin get_universe_config.
# Проверить все имена и сети; не менять уже существующие адреса/PVC.
${EDITOR:-nano} "$CFG"
OUT="$HOME/.config/taskforge-yb-rf3/rendered"
python3 "$D/manage.py" render "$CFG" "$OUT"
python3 "$D/manage.py" init-credentials "$CREDS"
```

`init-credentials` выполняется только один раз; повторный вызов не заменяет
файл. Хранить файл 0600 вне Git и передавать на другие площадки только через
доверенный защищённый канал. Пароль администратора в файл не включён.

Для каждой площадки задать её отдельный KUBECONFIG, выполнить `check` с
соответствующим site ID (`pc`, `site-b`, `site-c` из примера):

```bash
python3 "$D/manage.py" check "$CFG" pc
```

Проверка должна видеть все три узла ALIVE, правильный UUID и Idle=1. Никаких
повторных тестов отключения машин для этого этапа не требуется. Проверка не
заменяет ранее проведённые испытания отказа или аудит всех tablet.

Сверить `helm-topology.overlay.json` с реальными `helm get values` и
`helm get manifest` (секретные выводы хранить только локально). Для уже
работающей RF3 этот overlay **не применять**, если топология уже соответствует.
Сравнить DNS/маршруты с реальными настройками. Не применять CoreDNS merge,
если те же зоны уже объявлены другими ключами, и не заменять весь ConfigMap.
WireGuard routes — только инвентарь AllowedIPs; скрипт не управляет peer keys,
endpoint, UFW/firewalld, systemd или маршрутами ОС. Сохранить существующий VPN.

## 2. Подготовка ролей — ОДИН РАЗ на universe

Выполнять только после остановки писателей **нового тестового universe** на
всех площадках; старый production не трогать. Проверить, что нет других
миграционных Jobs. Для существующих DB с импортированной схемой проверить
историю EF и доступность уже имеющейся резервной копии; новые бэкапы не входят
в этот этап. Если не подтверждена безопасная процедура восстановления, не
начинать изменение живых прав.

На одной выбранной площадке:

```bash
# Сначала чтение каталогов (покажет число нужных изменений владения).
python3 "$D/manage.py" provision "$CFG" pc "$CREDS"
# После проверки и при остановленных писателях:
python3 "$D/manage.py" provision "$CFG" pc "$CREDS" --apply --ack quiesced-rf3
```

Пароль существующего администратора вводится интерактивно; пустой допустим
только при прежнем выключенном auth. Создаются роли `tf_identity`, `tf_tasks`,
`tf_solutions` и т.д. с LOGIN, без SUPERUSER/CREATEDB/CREATEROLE/REPLICATION/
BYPASSRLS, без членства в других ролях. `rating-worker` использует `tf_solutions`,
так как работает с той же БД. Повторный запуск проверяет уже созданную роль
и тот же SCRAM verifier, а не меняет пароль. Неожиданные роли, владельцы,
неинвентаризованные таблицы и схемы останавливают процедуру до изменений.

Для EF миграций роль получает владение только инвентаризованными таблицами
своей БД и право CREATE/USAGE в public. Включена `__EFMigrationsHistory`;
при ALTER TABLE принадлежащие ей identity/serial sequences меняют владельца
штатно. Не используется `REASSIGN OWNED` и не передаётся владение целой БД.
Новые таблицы создаются штатными EF Jobs, не этим скриптом. Runtime и EF
используют одну сервисную роль (как текущий контракт Secret), поэтому это
изоляция сервисов, а не раздельные DML/DDL роли внутри одного сервиса.
Ревокируются PUBLIC CONNECT/TEMP на 11 активных БД и PUBLIC CREATE на public.
Никакие данные не удаляются. DDL по разным БД не является одной транзакцией:
при частичном отказе сначала разобраться в ошибке, повторить с тем же файлом
паролей. Не удалять созданные роли и не пытаться сбросить universe.

Перед включением auth задать **сильный новый пароль администратора yugabyte**
штатной командой `\password yugabyte` в интерактивном `ysqlsh` внутри доверенного
TServer. Не передавать пароль аргументом команды. Не менять существующий
административный пароль без согласования. Не оставлять пароль по умолчанию.

## 3. Включить YSQL authentication на существующих TServer

`helm-auth.overlay.json` содержит только `gflags.tserver.ysql_enable_auth`,
`ysql_hba_conf_csv` и включение штатной readiness. Не использует chart
`authCredentials` bootstrap hooks, не создаёт admin credentials в Helm values.
HBA разрешает пароль SCRAM для 11 пар role/database; другие TCP подключения
явно отклоняются. `yugabyte` по TCP разрешён только с loopback и паролем.
Unix socket `local all yugabyte trust` сохранён только для штатной readiness
проверки/доверенного kubectl exec; доступ exec в DB pod должен быть ограничен
администраторами. Остальные socket-подключения отвергаются.

Важно: это YSQL auth, не внедрение внутреннего TLS. В проверенном стенде
был выключен TLS, RPC между узлами проходит по WireGuard. Патч не отключает
уже существующий TLS; `SSL Mode=Disable` в создаваемых строках подключения
предназначен только для текущего частного YSQL без TLS. Если TLS уже включён,
остановиться: нужен отдельный сертификатный профиль и VerifyFull. Не открывать
YSQL/RPC публично. Этот этап сам по себе не делает весь сайт production-ready.

Владелец должен проверить **реальные** Helm values текущего release,
содержимое gflags, TLS, `authCredentials` (ожидаются пустые) и точную версию
chart/образа. Если отличаются от исходного состояния, остановиться и разобрать
отличия. Сохранить защищённые копии существующих values/manifests вне Git.
Отрендерить с overlay и сравнить: неизменны master membership, имена/селекторы
StatefulSet, PVC templates, storage, master flags и образ. Не использовать
`--reset-values`, `helm uninstall`, `kubectl delete pvc` и не пересоздавать БД.
Не применять старые shell-mode proposals. Для уже работающего RF3 применять
только auth overlay, не topology overlay.

После проверки и в согласованное окно обновить **по одной площадке**. Пример
для PC (KUBECONFIG только PC, точные имена сверить с CFG):

```bash
python3 "$D/manage.py" check "$CFG" pc
# yb-admin are_nodes_safe_to_take_down для затрагиваемых узлов: по штатной
# процедуре текущей версии; до upgrade убедиться, что есть здоровый кворум.
helm upgrade tf-k3s-lab-yb yugabytedb/yugabyte \
  --namespace taskforge-k3s-lab-db --version 2026.1.2 \
  --reuse-values --no-hooks --values "$OUT/pc/helm-auth.overlay.json" \
  --wait --timeout 20m
python3 "$D/manage.py" check "$CFG" pc
```

Пример — команда оператора после проверки, а не автоматический upgrade.
Повторить на site-b, site-c с их собственными release/namespace/overlay.
Не переходить к следующему узлу, пока предыдущий не Ready и RF3 снова здоров.
Смена auth требует рестарта TServer, поэтому некоторое время площадки имеют
разные настройки: держать писателей остановленными до завершения всех трёх.
При проблеме остановиться, не выполнять автоматические откаты, не менять RF.
Проверить реальные HBA/flags и готовность всех узлов, затем следующая секция.

## 4. Подключить приложения к своей локальной БД

На каждой площадке подготовить её app namespace (`taskforge-k3s-lab` в
примере) с существующей меткой `taskforge.io/use=k3s-isolated-lab` или `k3s-v2`.
Если namespace ещё нет, создать его отдельно; не переименовывать действующие.

Сверить `networkpolicy.review.json` с живыми policies. Разрешить 5433 только
локальным API/EF Jobs/rating-worker из своего app namespace, не раннерам.
Политика сохраняет internode RPC 7100/9100, DNS и peer Pod CIDR/VPN IP.
K8s policies аддитивны; отдельно исключить более широкие действующие правила
и убедиться, что правила firewall/VPN сохраняют internode связь. Применение
этого файла заменяет историческую `yugabyte-internode-only`, поэтому требует
проверки, а не слепого apply. Не применять сетевые файлы без необходимости.

```bash
# На каждой площадке — свой KUBECONFIG и site ID, тот же файл credentials:
python3 "$D/manage.py" publish "$CFG" pc "$CREDS" --ack authenticated-local-ysql
```

`publish` проверяет идентичность universe и локального YSQL endpoint,
успешный пароль, отказ пустому/неверному паролю и отказ в соседней БД для
каждой роли через локальный TServer. Это проверка аутентификации, не сетевой
тест из API Pod. Старый dummy Secret может быть заменён, неизвестные
существующие credentials не перезаписываются. Secret содержит 12 ключей,
ровно под текущий manifest.mjs. Никакого fallback на чужой YSQL.

### Запуск локального тестового приложения PC поверх существующей RF3

После отдельной подготовки/загрузки образов обычными командами проекта:

```bash
export TASKFORGE_LOCAL_K3S_ACK=local-development-only
export TASKFORGE_DB_MODE=distributed-existing
export TASKFORGE_DISTRIBUTED_TOPOLOGY="$CFG"
export TASKFORGE_DISTRIBUTED_SITE=pc
# KUBECONFIG — прежний dedicated loopback kubeconfig PC.
bash infrastructure/k8s/taskforge-yugabyte/local/run-local.sh "$PWD" all-api
```

Этот режим НЕ вызывает install-db/create-databases/smoke-write и не
перезаписывает Secret соединений. Остальная локальная инфраструктура
приложения использует существующий процесс. По умолчанию EF Jobs пропускаются:
схема должна соответствовать релизу. Только у назначенного координатора,
при отсутствии других миграторов, разрешить штатные последовательные Jobs
через `TASKFORGE_DISTRIBUTED_MIGRATIONS_ACK=single-coordinator`.

На 91 и 176 пока использовать отдельный, явно проверенный deployment профиль
приложения со своим namespace и своим Secret. `run-local.sh` намеренно не
превращён в удалённый installer и не меняет локальный Kubernetes guard. Общие
API manifests уже поддерживают `taskforge-db-connections`; их миграционные
Jobs нельзя независимо запускать на трёх площадках. Профиль общего приложения,
межсайтовые Redis/RabbitMQ/S3, rollout API на 91/176, резервное копирование,
внутренний TLS и смена VPN endpoint при переезде — отдельные задачи.

## Границы проверки

В репозитории нет доступа к реальным kubeconfig, Helm releases, секретам или
живой БД. Скрипты проверяются на локальных fixtures и сохранённой структуре
аудита. Срабатывание guard/генерация JSON не доказывают, что live SQL DDL,
Helm upgrade или CNI network policies прошли на трёх серверах. Оператор должен
проверить эти пункты перед продолжением. Никаких EF model changes нет, поэтому
новые миграции не создаются.
