# TaskForge: чистый K3s и WireGuard full mesh

Этот каталог заменяет прежние deployment/reconciler-модели. Есть два K3s-entrypoint:

- `init-master.sh` — только на bootstrap `controlPlaneNode`: первый pinned K3s
  server с `cluster-init:true`, pgEdge/Spock, desired resources и closed-world enforce;
- `join-node.sh` — на каждой другой ноде: при `roles.controlPlane:true` подключает
  pinned K3s server к embedded etcd, при `false` запускает обычный `k3s-agent`.
  В обоих случаях join не применяет TaskForge-ресурсы.

Кластер не задаёт верхний предел для etcd voter-ов. Нужны минимум три участника;
кворум etcd растёт вместе с их числом, а отказоустойчивость равна
`floor((число voter-ов - 1) / 2)`. Нечётное число участников обычно даёт лучшую
отказоустойчивость на каждый добавленный узел. Дополнительные compute-only ноды
не добавляются в etcd. `controlPlaneNode` обозначает только начальный bootstrap;
etcd выбирает лидера автоматически.

## Обновление из панели администратора

Кнопка «Обновить кластер» скачивает полную карту immutable image references,
опубликованную последним успешным CI run в ветку `k3s-release`. CI сначала
собирает затронутые образы и переносит неизменившиеся ссылки из предыдущей
карты; первая публикация собирает весь каталог. API проверяет репозиторий,
ветку, полный набор образов и SHA-теги, затем создаёт отдельный updater Job.
Этот Job запускает подходящие миграции БД, меняет только изменившиеся образы
cluster-labelled Deployment, DaemonSet и StatefulSet в application namespace,
последовательно ждёт готовности каждого workload и обновляет в том числе
`observability-api`. Прогресс хранится в аннотации Job, поэтому обновление
переживает рестарт API и закрытие страницы. PVC, database Pods, K3s и сторонние
образы не меняются. Полная closed-world сверка ресурсов и host/K3s изменения
по-прежнему требуют явного запуска `init-master.sh` с актуальными
`cluster.json` и `images.json`.

Новые Kubernetes-объекты кнопка обновления не создаёт. После первого добавления
support-bot выполните полный reviewed reconcile через `init-master.sh`; дальше
его immutable image обновляется обычной кнопкой вместе с остальными workload’ами.

После присоединения всех control-plane узлов полный `init` настраивает CoreDNS по
одной готовой реплике на каждый активный `fullApi` узел и запрещает размещение на
etcd-only узлах. Это сохраняет DNS доступным при отказе одной API-ноды и не делает
узел bootstrap DNS-зависимостью.

Отдельный `mesh/mesh.py` создаёт WireGuard full mesh для N серверов. Coordinator
только распространяет публичный registry по authenticated SSH и не является relay.
Приватный ключ каждой ноды создаётся и остаётся на этой ноде.

## 1. Подготовка

Нужны root/sudo, `python3`, Node.js 22, `kubectl`, `helm`, `curl`, `openssl`,
`systemctl`, `ip`, `wg`, `wg-quick` и SSH client. Для SSH-команд coordinator-а
на удалённой стороне нужен non-interactive `sudo -n` для
`/usr/local/sbin/taskforge-mesh`; для K3s join — чтение server token через
`sudo -n`. Не помещайте токены и приватные ключи в команды или JSON.

Скопируйте examples в локальные ignored-файлы на каждом сервере:

```bash
( set -Eeuo pipefail; cp deploy/cluster.example.json deploy/cluster.json; cp deploy/images.example.json deploy/images.json )
```

В `cluster.json` замените все адреса, SSH inventory, node names и placeholders.
Namespace и `controlPlaneNode` должны соответствовать зафиксированной топологии.
Как минимум у трёх серверов установите `roles.controlPlane:true`,
у agents — `false`. Роли `fullApi` и `database` должны совпадать: узел с Full API
обязан иметь локальную PostgreSQL primary, а compute-only и storage-only узлы
PostgreSQL не запускают. Для приложений нужны минимум два узла с Full API и
PostgreSQL. Для etcd нужны минимум три голосующих участника. Третий сервер
может участвовать в голосовании без Full API, PostgreSQL и вычислений.
Новую primary можно добавлять по одной: менеджер оставляет уже существующие
базы и сначала синхронизирует новую primary с одним здоровым участником через
Spock. Удаление primary выполняется как отдельная проверяемая топологическая
операция: перед удалением менеджер проверяет синхронизацию mesh, снимает Spock
подписки и лишь затем удаляет узел из pgEdge. CloudNativePG останавливает
отключённую primary через hibernation и сохраняет её PVC для восстановления;
освобождение этих данных — отдельное действие. Для
вычислительной ноды `computeReplicas`
задаёт количество каждого runner-а; значение `0` оставляет образ полностью
выключенным на этой ноде. `image-analyzer` по умолчанию имеет `0` реплик на всех
compute-нодах; включать его нужно явно после проверки доступной памяти.
`fileStoreNodes` задаёт узлы SeaweedFS отдельно от Full API. В списке должны быть
`storageNode` и все Full API-ноды; compute-only узел может хранить SeaweedFS
workload и локальный PVC без локальной PostgreSQL.

При смене `storageNode` сначала проверьте репликацию и содержимое S3 на новых
узлах. Если у каждого из них уже есть собственный том SeaweedFS с именем
`seaweedfs-<хеш узла>-data`, задайте `nodeScopedFileStores: true`, чтобы сохранить
эти привязки и на новом `storageNode`. По умолчанию он использует `seaweedfs-data`.
Для RabbitMQ по умолчанию используется `rabbitmq-data`. Чтобы подключить
подготовленный том на новом узле, укажите его имя в `rabbitmqClaim`, например
`rabbitmq-data-176`. Перед переключением остановите запись в старый брокер,
перенесите его данные и проверьте привязку нового тома. Сами эти параметры
данные не копируют. Сохраните старые тома до проверки нового размещения.

В `images.json` замените каждый placeholder на immutable GHCR reference из
успешного CI release: точный 40-символьный commit tag или SHA-256 digest. Runtime
требует полный согласованный набор образов, а не частичный release.

`supportBotPrimaryNode` задаёт предпочитаемый узел для единственного Telegram
бота. Он должен иметь `fullApi:true`; при отказе узла Kubernetes переносит
Deployment на другой Full API узел. Перед первым reconcile положите токен в
root-only state-файл на bootstrap-сервере, не в репозиторий и не в командную
строку:

```bash
sudo install -d -o root -g root -m 0700 /var/lib/taskforge
sudo install -o root -g root -m 0600 /dev/null /var/lib/taskforge/support-bot-credentials.json
sudoedit /var/lib/taskforge/support-bot-credentials.json
```

Содержимое файла:

```json
{"token":"<Telegram BotFather token>","supportGroupId":"<chat id или пустая строка>"}
```

Полный init создаёт отдельный `taskforge-support-bot-secrets`, смонтированный
только в support-bot. Старый Docker poller на 176 нужно остановить перед первым
reconcile с этим Deployment, иначе два процесса будут одновременно опрашивать
один Telegram token.

`k3sInstallScriptSha256` — SHA-256 фактически скачанного и просмотренного
`https://get.k3s.io`, а не хеш K3s binary. Скачайте installer отдельно, проверьте
содержимое и запишите его digest в конфиг. При любом изменении installer старая
конфигурация безопасно остановит установку.

### HTTPS на всех узлах Full API

Публичный доступ включается один раз для всего кластера. В `cluster.json`
задайте `"publicUrl": "https://taskforge.by"` со своим доменом и
`"publicEdge": true`. Удалите ручные `gatewayNodePort`, `gatewayVpnPort` и
`gatewayProxyCidrs`. Для закрытого стенда опустите `publicEdge`.
Используйте актуальные скрипты установки на каждой машине.

- K3s создаёт по одному Pod `public-https` на каждом активном Full API.
  Роль определяется метками узла, в том числе при изменении через панель.
  Отключение роли убирает шлюз. Порты 80 и 443 должны быть свободны.
  Если их занимает другая программа, шлюз не останавливает её.
- Nginx слушает адрес WireGuard и назначенные узлу публичные IPv4.
  Между ним и `local-gateway` работает внутренний Service с
  `internalTrafficPolicy: Local`. Публичный NodePort не нужен. При смене
  адресов интерфейса пересоздайте Pod шлюза на этом узле.
- Скрипты установки настраивают системный таймер `taskforge-edge-firewall`.
  Раз в 30 секунд он проверяет сокеты Nginx. Правила добавляются только
  для процессов нужного Pod K3s. На публичных адресах разрешены сети
  Cloudflare из `runtime/cloudflare-real-ip.conf`, на VPN — включённые
  участники инвентаря с соответствующим ключом WireGuard. При остановке
  шлюза снимаются собственные правила UFW или firewalld. Существующие
  правила администратора сохраняются. Таймер не включает сам файрвол.
- DNS с проксированием Cloudflare должен указывать на доступный публичный
  адрес. Внешний файрвол и NAT должны пропускать 80 и 443 до нужного узла.
  Узел за общим NAT доступен по VPN. Подключать один внешний адрес
  к нескольким машинам без отдельного маршрутизатора нельзя.
- Общий сертификат запрашивает и продлевает cert-manager через Let's Encrypt.
  Пропускайте HTTP-запросы к `/.well-known/acme-challenge/` без авторизации
  и кэширования. Первый выпуск требует работающего маршрута на порт 80.
  На время выпуска шлюз принимает HTTP. После обновления Secret
  `taskforge-public-tls` все шлюзы перечитывают сертификат без рестарта.
  Не переносите ключи в Git или на диск каждого узла.
- Проверьте `kubectl -n taskforge-v2 get ds public-https local-gateway`,
  `kubectl -n taskforge-v2 get certificate public-https` и
  `systemctl status taskforge-edge-firewall.timer`. Для прямой проверки
  конкретного узла подставьте VPN-адрес в
  `curl --resolve taskforge.by:443:10.80.0.4 https://taskforge.by/api/system-status`.

## 2. WireGuard: первый сервер

На `taskforge-91` выполните с реальными reachable endpoint/SSH values:

```bash
( set -Eeuo pipefail; sudo python3 deploy/mesh/mesh.py init --name taskforge-91 --vpn-address 10.80.0.1 --endpoint PUBLIC_IP_91:51820 --ssh-host root@REACHABLE_SSH_91 --cluster-name taskforge --interface wg-taskforge )
```

`--endpoint` можно опустить, если публично reachable endpoint отсутствует.
`--persistent-keepalive 25` задавайте только NAT-ноде, которой он действительно
нужен. Скрипт создаёт `/var/lib/taskforge/mesh/` и `/etc/wireguard/wg-taskforge.conf`
с mode `0600`, затем запускает `wg-quick@wg-taskforge`.

## 3. WireGuard: явное подключение каждой новой ноды

На новом сервере, например `taskforge-176`:

```bash
( set -Eeuo pipefail; sudo python3 deploy/mesh/mesh.py join --name taskforge-176 --vpn-address 10.80.0.2 --endpoint PUBLIC_IP_176:51820 --ssh-host root@REACHABLE_SSH_176 --coordinator root@REACHABLE_SSH_91 --cluster-name taskforge --interface wg-taskforge )
```

Нода генерирует свою ключевую пару и отправляет coordinator-у только публичный
join request. На `taskforge-91` проверьте имя, VPN IP, endpoint и public key в
`/var/lib/taskforge/mesh/requests/taskforge-176.json`, затем явно одобрите:

```bash
( set -Eeuo pipefail; sudo taskforge-mesh approve taskforge-176 )
```

Coordinator увеличивает `generation` и отправляет registry всем approved peers.
Каждая нода получает по одному `[Peer]` на каждую другую ноду и только
`AllowedIPs = PEER_VPN_IP/32`. Default route и `0.0.0.0/0` не создаются.

Если distribution неполон, команда завершится ошибкой. Для первой ноды, у которой
ещё нет registry, повторите `sudo taskforge-mesh distribute` на coordinator.
Уже принявшая registry нода может выполнить `sudo taskforge-mesh sync`.
Не считайте offline-ноду подключённой. После восстановления связи повторите
distribution/sync и проверьте handshake.

Повторите join/approve для `fedora` и любых следующих серверов. Проверка:

```bash
( set -Eeuo pipefail; sudo taskforge-mesh status; sudo wg show wg-taskforge )
```

Две NAT-only ноды без reachable endpoint не получат direct connection автоматически.
Нужен reachable endpoint либо отдельно спроектированный relay; coordinator сам
трафик не пересылает.

## 4. Проверка desired без установки

На control plane, из корня репозитория:

```bash
( set -Eeuo pipefail; root="$(mktemp -d)"; python3 deploy/cluster.py render --config deploy/cluster.json --images deploy/images.json --output "$root/release"; printf 'Rendered inventory: %s\n' "$root/release/desired/inventory.json" )
```

Render ничего не применяет. Output directory должна быть новой или пустой.
Проверьте `desired/inventory.json` и YAML/JSON-манифесты перед запуском.

## 5. Первый embedded-etcd K3s server и TaskForge

Сначала убедитесь, что WireGuard address `10.80.0.1` уже существует на
`wg-taskforge`. Затем только на `taskforge-91`:

Сначала подготовьте только bootstrap server, чтобы остальные ноды могли получить token:

```bash
( set -Eeuo pipefail; sudo bash deploy/init-master.sh --host-only --config deploy/cluster.json )
```

`--host-only` включает `cluster-init:true` для первого embedded-etcd server, но не
устанавливает pgEdge и не применяет TaskForge workloads; release images на этом
этапе не требуются. Полный запуск выполняется после подключения всех server-нод.
Перед apply скрипт требует Ready и Kubernetes-роли `control-plane` + `etcd` у всех
настроенных server; без этого он останавливается.

Скрипт отключает Traefik, ServiceLB и metrics-server, оставляет необходимые K3s
компоненты и проверяет `kube-system` по `system/allowlist.json`. Он создаёт строго
`taskforge-v2` и `taskforge-v2-db`, запускает pgEdge/Spock на всех узлах с ролью
`database` и применяет desired в порядке infra → migrations → APIs → web.
Добавление базы выполняется по одному узлу за запуск: новый primary копирует
данные ровно с одного существующего источника, ждёт sync и затем подключается
к оставшимся узлам без повторного полного копирования. Состояние `adding`
сохраняет незавершённый bootstrap для безопасного повтора после сбоя; временная
Helm-подсказка bootstrap не считается постоянным drift. WAL sender/slot/worker
лимиты рассчитываются из числа узлов и 11 баз приложения, с запасом на sync;
`max_worker_processes` увеличивается вместе с ними.
Для больших разовых транзакций Spock sender/receiver timeout выставлен в 30 минут:
короткий таймаут может оборвать `spock_output` callback до commit и заставить
подписчика повторить транзакцию с последнего подтверждённого LSN. Проверка полного
mesh ждёт догоняющую репликацию до двух часов и требует отставание не больше 64 MiB.
Spock оставляет `last_update_wins`, но не сохраняет полные образы строк в
`spock.resolutions`: при повторной заливке крупных строк журнал конфликтов может
занимать гигабайты на каждом узле, не влияя на применённые данные. Это не удаляет
уже накопленный журнал: в текущем Spock 5.0.15 нет настройки автоматического TTL,
поэтому очистку накопленных записей нужно проводить отдельно после разбора истории.

Импорт существующей БД выполняйте только после готовности mesh и только в один
назначенный primary для каждой БД. Остальные узлы должны получить строки через
Spock. Не загружайте один и тот же dump независимо во все primary: при одинаковых
PK входящие строки встретят уже существующие локальные строки, а `last_update_wins`
разрешит конфликт и сохранит локальную копию. Этот bootstrap-скрипт не выполняет
импорт production-данных; для него нужен отдельный миграционный шаг с одним
назначенным writer.

Между всеми server по WireGuard должны быть доступны TCP `2379-2380` для etcd и
TCP `6443` для Kubernetes API; для Flannel VXLAN между всеми нодами нужен UDP
`8472`. Не открывайте эти порты в публичный интернет.

`init` и `join` сами настраивают host firewall для Flannel: nft guard разрешает
UDP `8472` только по `vpnInterface` от адресов enabled peer-нод; UFW получает
точечные ingress rules, а при активном firewalld добавляется обмен между Pod CIDR.
Оба K3s unit связываются с `wg-quick@<vpnInterface>`: WireGuard поднимается перед
K3s, а его перезапуск перезапускает только локальный K3s unit и заново собирает
Flannel маршруты и VXLAN FDB из актуальных записей Kubernetes.
На уже присоединённой ноде те же настройки можно идемпотентно сверить через
`sudo python3 deploy/cluster.py host-network --config deploy/cluster.json` — без
перезапуска K3s, если настройки уже совпадают.
Миграционные Jobs делают до двух повторов при временной ошибке; при повторном
`init` уже завершённые Jobs сохраняются, а упавшие Jobs этого же release
проверяются по labels, удаляются по UID и создаются заново. Ошибка Job выводится
сразу, без ожидания полного таймаута. Перед изменением кластера `init` проверяет,
что каждая immutable GHCR ссылка действительно существует.

Существующий чужой K3s не adopt-ится, не объединяется и не удаляется. При
отсутствии совпадающего `/var/lib/taskforge/cluster-identity.json` установка на
таком хосте блокируется. Этот patch не является миграцией текущего live cluster.

## 6. Присоединение и повышение K3s server

Для новой ноды, на которой ещё нет K3s agent/server, после готовности mesh и с
одинаковой копией `cluster.json`:

```bash
( set -Eeuo pipefail; sudo bash deploy/join-node.sh --config deploy/cluster.json --coordinator root@10.80.0.1 --coordinator-port 22 )
```

При `roles.controlPlane:true` entrypoint получает K3s token по SSH без печати в
log, подключает pinned K3s server к существующему кластеру и не применяет
TaskForge workloads. Он заранее проверяет свободные `2379`, `2380` и `6443`,
а затем ждёт регистрации нового Kubernetes Node в состоянии Ready; для server
также проверяются control-plane и etcd labels. При `false` он запускает обычный
`k3s-agent` и ждёт Ready.

Для уже присоединённого TaskForge agent, который нужно сделать etcd voter-ом,
не меняйте роль и не запускайте `join-node.sh` вслепую. Добавляйте voter-ы по
одному, когда текущий etcd имеет кворум. Перед операцией на здоровом
control-plane сохраните snapshot и проверьте его наличие:

```bash
sudo k3s etcd-snapshot save --name "before-node-add-$(date -u +%Y%m%dT%H%M%SZ)"
sudo k3s etcd-snapshot ls
```

`promote-agent.sh --preflight` проверяет только локальные identity/version/порты;
он не создаёт snapshot и не проверяет удалённый quorum. Порты TCP `2379-2380` и
`6443` должны быть свободны на целевой ноде. Если эти порты занимает старый
Docker etcd, сначала проверьте, что это его ожидаемый single-member кластер, и
запустите `deploy/isolate-legacy-etcd.sh` на целевом сервере. Скрипт сохраняет
Compose-конфиг, переносит только публикацию портов legacy etcd на loopback
`127.0.0.2`, пересоздаёт только этот контейнер и проверяет, что Docker etcd и
Patroni PostgreSQL снова здоровы. Он не трогает PostgreSQL, его volume, S3 или
gateway.

Затем включите `roles.controlPlane:true` в `cluster.json` и доставьте конфиг,
`promote-agent.sh`, `cluster.py`, `config.py` и нужные модули deploy на целевую
ноду. Сначала выполните безопасный preflight, затем повышение:

```bash
( set -Eeuo pipefail; sudo bash deploy/promote-agent.sh deploy/cluster.json --preflight )
( set -Eeuo pipefail; sudo bash deploy/promote-agent.sh deploy/cluster.json )
```

Скрипт сверяет cluster identity, pinned K3s version, VPN address и свободные
порты, создаёт root-only backup identity/config/systemd unit, останавливает
только `k3s-agent`, создаёт `k3s` server unit и ждёт Ready + `control-plane` +
`etcd`. Он не удаляет datastore и не запускает `cluster-init`. Если startup
завершился без Ready, не запускайте `join-node.sh`; сначала проверьте quorum и
membership, затем используйте `--finalize` только после того, как K3s server уже
здоров. Не удаляйте backup до завершения проверки.

Для четырёх voter-ов нужны три доступных участника. Это позволяет одному узлу
быть недоступным; если Fedora спит, 91, 176 и 244 должны оставаться доступными
все вместе. В общем случае для `N` текущих voter-ов перед добавлением нужны
`floor(N / 2) + 1` здоровых участников. etcd сам выбирает и переизбирает
лидера, поэтому 176 может стать текущим лидером, но не является постоянным
master. `controlPlaneNode` остаётся
меткой первоначального bootstrap. После проверки всех voter-ов полный
`init-master.sh` сверяет host/network desired, обновляет labels, устанавливает
масштабируемый pgEdge/Spock mesh и применяет ресурсы:

```bash
( set -Eeuo pipefail; sudo bash deploy/init-master.sh --config deploy/cluster.json --images deploy/images.json )
```

Все server получают TLS SAN для настроенных control-plane VPN addresses, а
NetworkPolicy разрешает PostgreSQL Pods, updater и observability обращаться к
каждому Kubernetes API. При этом настроенный `apiEndpoint` остаётся адресом
bootstrap server. Это не прозрачный client failover: для единого адреса при
отказе `taskforge-91` нужен отдельно reviewed VIP или load balancer. Не выдавайте
один etcd за отказоустойчивость внешнего API endpoint.

## 7. Повторный reconcile и closed-world deletion

Каждый повторный полный `init-master.sh` — явный reconcile/enforce. В `taskforge-v2`
неутверждённые stateless roots (например, лишние Redis Deployments) физически
удаляются через API DELETE с exact UID precondition. Generated ReplicaSet/Pod
сохраняются только по owner UID chain к desired workload.

При любом unknown kind/conflict весь delete-план блокируется. Secrets, PVC/PV,
StatefulSets и весь `taskforge-v2-db` обычный enforcer не удаляет. `kube-system`
только проверяется по allowlist, автоматического system prune нет.

Между ручными запусками фонового enforcement нет: это не постоянный admission или
default-deny против root/cluster-admin. `enabled:false`/`draining:true` убирает
node workloads из rendered desired, сохраняя исходные `computeReplicas`; database
topology автоматически не дренируется и не удаляется.

Read-only audit по уже сохранённому inventory:

```bash
( set -Eeuo pipefail; sudo python3 deploy/cluster.py audit --config deploy/cluster.json --inventory /ABSOLUTE/PATH/TO/desired/inventory.json )
```

`audit` ничего не удаляет. Для нового desired сначала выполните `render`.

## 8. Проверки исходников

```bash
( set -Eeuo pipefail; bash scripts/tests/repository-k3s.sh --tooling )
( set -Eeuo pipefail; git diff --check )
```

Эти проверки не заменяют disposable/real K3s и WireGuard integration. Они не
авторизуют live deploy и не должны запускаться против production.
