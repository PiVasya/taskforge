# TaskForge: чистый K3s и WireGuard full mesh

Этот каталог заменяет прежние deployment/reconciler-модели. Есть два K3s-entrypoint:

- `init-master.sh` — только на bootstrap `controlPlaneNode`: первый pinned K3s
  server с `cluster-init:true`, pgEdge/Spock, desired resources и closed-world enforce;
- `join-node.sh` — на каждой другой ноде: при `roles.controlPlane:true` подключает
  pinned K3s server к embedded etcd, при `false` запускает обычный `k3s-agent`.
  В обоих случаях join не применяет TaskForge-ресурсы.

Текущие `taskforge-91`, `taskforge-176` и `fedora` — три etcd voter-а. Кворум — два,
допускается отказ одного control-plane узла. Дополнительные compute-only ноды не
добавляются в etcd. `controlPlaneNode` обозначает только начальный bootstrap, а не
единственный control plane.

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
У всех трёх текущих нод установите `roles.controlPlane:true`; у будущих agents —
`false`. Ровно три control-plane узла обязательны.
В `images.json` замените каждый placeholder на immutable GHCR reference из
успешного CI release: точный 40-символьный commit tag или SHA-256 digest. Runtime
требует полный согласованный набор образов, а не частичный release.

`k3sInstallScriptSha256` — SHA-256 фактически скачанного и просмотренного
`https://get.k3s.io`, а не хеш K3s binary. Скачайте installer отдельно, проверьте
содержимое и запишите его digest в конфиг. При любом изменении installer старая
конфигурация безопасно остановит установку.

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
этапе не требуются. Полный запуск выполняется после подключения всех трёх нод.
Перед apply скрипт требует Ready и Kubernetes-роли `control-plane` + `etcd` у всех
трёх настроенных server; без этого он останавливается.

Скрипт отключает Traefik, ServiceLB и metrics-server, оставляет необходимые K3s
компоненты и проверяет `kube-system` по `system/allowlist.json`. Он создаёт строго
`taskforge-v2` и `taskforge-v2-db`, запускает reviewed three-primary pgEdge/Spock
и применяет desired в порядке infra → migrations → APIs → web.

Между тремя server по WireGuard должны быть доступны TCP `2379-2380` для etcd и
TCP `6443` для Kubernetes API; для Flannel VXLAN между всеми нодами нужен UDP
`8472`. Не открывайте эти порты в публичный интернет.

Существующий чужой K3s не adopt-ится, не объединяется и не удаляется. При
отсутствии совпадающего `/var/lib/taskforge/cluster-identity.json` установка на
таком хосте блокируется. Этот patch не является миграцией текущего live cluster.

## 6. Подключение двух остальных K3s server

На `taskforge-176` и затем `fedora`, после готовности mesh и с одинаковой копией
`cluster.json`:

```bash
( set -Eeuo pipefail; sudo bash deploy/join-node.sh --config deploy/cluster.json --coordinator root@10.80.0.1 --coordinator-port 22 )
```

Каждая из этих нод имеет `roles.controlPlane:true`, поэтому получает K3s token по
SSH без печати в log, записывает `server:https://10.80.0.1:6443`, устанавливает ту
же pinned версию и запускает `k3s` как дополнительный embedded-etcd server. Она
не создаёт новый кластер и не применяет TaskForge workloads. Для будущей ноды с
`controlPlane:false` тот же entrypoint запускает только `k3s-agent`, без etcd.

Не превращайте два server в постоянную топологию: etcd требует нечётное число
voter-ов, а здесь разрешены ровно три. Не запускайте повторно `cluster-init` на
присоединяемых нодах. После подключения всех нод выполните полный master run на
bootstrap server:

```bash
( set -Eeuo pipefail; sudo bash deploy/init-master.sh --config deploy/cluster.json --images deploy/images.json )
```

Он обновит labels, установит three-primary pgEdge/Spock и применит desired.

Все server получают TLS SAN для трёх control-plane VPN addresses, а NetworkPolicy
разрешает PostgreSQL Pods обращаться к каждому Kubernetes API. При этом настроенный
`apiEndpoint` остаётся адресом bootstrap server. Это не прозрачный client failover:
для единого адреса при отказе `taskforge-91` нужен отдельно reviewed VIP или load
balancer. Не выдавайте один etcd за отказоустойчивость внешнего API endpoint.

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
