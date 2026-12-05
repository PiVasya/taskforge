# TaskForge K3s LAB — отдельная ветка, новый CI/CD, YugabyteDB RF1

Актуальная инструкция **`docs/operations/README_K3S_BRANCH.md`**.

Доступ: `http://127.0.0.1:18080` через `port-forward.sh`.
Namespace приложения: `taskforge-k3s-lab`; namespace БД: `taskforge-k3s-lab-db`.
Секреты: `~/.config/taskforge-k3s-lab/credentials.env` и `s3-credentials.env` (0600).
Нужны `KUBECONFIG` отдельного локального K3s и `TASKFORGE_LOCAL_K3S_ACK=local-development-only`.

## Fedora: основной способ запуска

Из корня репозитория (обычный пользователь с sudo, не `sudo bash`):

```bash
bash infrastructure/k8s/taskforge-yugabyte/local/install-fedora.sh
```

На стандартной Fedora Workstation x86_64 с DNF и systemd установщик:

1. Проверяет ОС, память/диск, исходники, порты и имеющиеся Docker/Compose.
2. Ставит только отсутствующие зависимости из репозиториев Fedora; существующий
   Docker не заменяет. Docker-сборка направлена только в локальный Unix socket,
   при необходимости с sudo, без добавления пользователя в группу docker.
3. Проверяет пересечения стандартных подсетей K3s (`10.42.0.0/16`, `10.43.0.0/16`)
   с маршрутами и всеми Docker-сетями, включая неактивные. Не удаляет сети.
4. Если K3s уже установлен — проверяет одноузловой локальный кластер, CA,
   принадлежность namespaces, сохраняет его версию и конфигурацию. Если K3s нет —
   использует официальный установщик закреплённой версии `v1.36.6+k3s1`,
   проверяющий checksum бинарника, без Traefik/ServiceLB. Установка и запуск
   systemd разделены: `INSTALL_K3S_SKIP_START=true` исключает ветку upstream,
   которая при запуске фильтрует старые iptables KUBE/Flannel правила.
   SELinux не отключается; на новом K3s используется штатная политика.
5. Использует отдельный kubeconfig `~/.kube/taskforge-k3s-lab.yaml`, не меняет
   `~/.kube/config`. Не использует удалённые Docker/Helm контексты.
6. Воспроизводит подтверждённое Fedora исправление: явно связывает только
   `cni0` с существующей зоной `FedoraWorkstation` при включённом intra-zone
   forwarding. Проверяет два временных Pod, прямой обмен в обе стороны,
   Service ClusterIP и DNS. Сохраняет правило постоянно только после успеха.
   При неудаче откатывает только новые привязки и выводит диагностику.
   Отсутствие runtime или permanent привязки (`no zone`, в том числе stderr
   и exit 2 штатного firewall-cmd) не является ошибкой. Если правило уже
   работает только в runtime, установщик сначала проверит сеть, затем
   сохранит именно эту привязку. Ошибки доступа/DBus не игнорируются.
   Не использует `trusted`, `--reload`, `--runtime-to-permanent`, не меняет VPN,
   Docker-зоны, SELinux, iptables/nftables вручную или внешние порты.
7. Проверяет существующие credentials и PVC, собирает исходники с Docker cache,
   импортирует локальные образы, запускает уже имеющуюся цепочку YugabyteDB,
   RF/YSQL smoke, EF Jobs, API, worker, frontend/gateway. Проверяет готовность
   **всех** Deployment выбранного профиля, HTTP `/health/gateway` и `/register`,
   а также положительный и отрицательные сценарии CSRF через реальный Identity API.

`--prepare-only` — подготовка и реальные сетевые проверки без сборки/деплоя.
`--no-serve` — завершить после HTTP smoke test; по умолчанию installer оставляет
foreground loopback port-forward. `--profile core` — только основной профиль.
Повторный запуск той же команды использует прежние данные и Docker cache,
проверяет сети заново; успешное правило `cni0` не дублируется. Ctrl-C при
port-forward не останавливает K3s или приложение. Старый Compose не удаляется,
при запуске ранее остановленного Docker его собственные restart policy могут
автоматически запустить старые контейнеры. Старый PostgreSQL не импортируется.

### Границы автоматизации

- Это **локальный RF1 стенд**, не production. SELinux и firewall остаются как
  настроены администратором. Привязка cni0 к общей зоне Workstation не даёт
  отдельной изоляции от Wi-Fi/других интерфейсов этой зоны. Внешние порты
  специально не открываются, но K3s API слушает согласно настройкам K3s.
- Автоматическое исправление firewall рассчитано на штатную зону
  `FedoraWorkstation` с `forward: yes`. При кастомной зоне, других привязках
  cni0 или выключенном forwarding установщик не переносит интерфейс и не
  расширяет зону: проверяет существующую сеть и при необходимости останавливается.
  Fedora Server с иной зоной, нетипичные CNI/CIDR и immutable Fedora не заявлены
  как полностью автоматические сценарии.
- Если существует чужой K3s, несовместимая подсеть, другой CA, занятый 6443,
  кастомные Rancher repo, недостающие исходные миграции или неизвестные
  credentials — остановка с причиной, а не разрушительная очистка. Прерванный
  запуск с уже созданной службой или распознаваемым частичным bootstrap можно
  повторить. Неизвестный частичный K3s не перезаписывается.
- Если 18080 занят, развёртывание и HTTP smoke всё равно выполняются через
  динамический loopback порт; чужой процесс не останавливается.
- Новая установка использует доступные подписанные Fedora RPM; версия K3s и
  Yugabyte chart закреплены, RPM и базовые OCI теги не являются полным lockfile.
- Тесты `python3 scripts/ci/test-fedora-installer.py` проверяют логику через
  имитацию системных/Kubernetes команд и настоящий генератор манифестов.
  Они не заменяют реальную установку на чистой Fedora или тест перезагрузки.

Документация: https://docs.k3s.io/installation/requirements ;
https://docs.k3s.io/installation/configuration ;
https://firewalld.org/documentation/man-pages/firewall-cmd.html .

## Независимое объектное хранилище

Новый стенд создаёт `seaweedfs` (SeaweedFS 4.56, `weed mini`) и отдельный
`seaweedfs-data` PVC. Доступ приложений — только S3 через `seaweedfs:8333`,
bucket `taskforge-k3s-lab-files`. Установщик не обращается к хранилищу,
секретам, томам или API другого TaskForge и ничего оттуда не импортирует.
Существующие ресурсы других установок не удаляются. Имеющиеся ресурсы
**этого** изолированного лабораторного стенда сохраняются.

Перед сборкой исходников проверяется наличие инфраструктурных образов через
K3s containerd. После запуска хранилища и после gateway запускается временный
S3 Job: подписанная запись, чтение, сравнение байтов, удаление, проверка отказа
для анонимного запроса и неверного ключа. Job удаляется по TTL; объект удаляет
сам тест. Одного открытого TCP-порта для успешного запуска недостаточно.
Перед PUT оба режима ожидают реального подписанного ответа: ListObjects
напрямую, NoSuchKey для нового уникального ключа через gateway. Повторяются
только временные сетевые ошибки/HTTP 5xx из ограниченного списка; максимум
12 попыток. Ошибки авторизации и неправильный маршрут не маскируются.
При сбое выводятся Service, EndpointSlice и Pod без содержимого секретов.

Если все Deployment уже прошли rollout, а остановилась только итоговая
S3-проверка gateway, после обновления скриптов можно повторить её без сборки,
миграций и перезапуска приложения (из корня репозитория):

```bash
export KUBECONFIG="$HOME/.kube/taskforge-k3s-lab.yaml"
export TASKFORGE_LOCAL_K3S_ACK=local-development-only
bash infrastructure/k8s/taskforge-yugabyte/local/verify-storage.sh gateway && \
  bash infrastructure/k8s/taskforge-yugabyte/local/port-forward.sh
```

Это проверка уже развёрнутого приложения, не применение новых исходников.
Для полного цикла установки используется `install-fedora.sh`.

## Обновление только Gateway

После изменения генератора `tools/k3s/local/generate.mjs` остановите прежний
port-forward (Ctrl+C), если он запущен. Из корня репозитория:

```bash
export KUBECONFIG="$HOME/.kube/taskforge-k3s-lab.yaml"
export TASKFORGE_LOCAL_K3S_ACK=local-development-only
bash infrastructure/k8s/taskforge-yugabyte/local/update-gateway.sh && \
  bash infrastructure/k8s/taskforge-yugabyte/local/port-forward.sh
```

Скрипт применяет только ConfigMap и Deployment `local-gateway` в собственном
namespace. Хеш конфигурации в шаблоне Pod автоматически запускает rollout при
изменении файла. Проверяются подписанные S3-запросы, frontend и реальная CSRF
защита регистрации (отрицательные запросы с некорректным логином и паролем)
и положительный запрос logout без cookies (HTTP 200, удаление tf_at и tf_rt
с корректными атрибутами cookies для прямого HTTP). Trace ID используется только
для диагностики: его формат и наличие не влияют на проверку безопасности.
Реальные аккаунты и лимит регистрации не затрагиваются при успешном тесте.
Перед применением манифестов скрипт проверяет наличие точного образа Gateway
в K3s containerd и при необходимости скачивает его. Nginx закреплён на
`1.30.8-alpine` (исправления CVE-2026-123007, CVE-2026-123633 и последующий
CVE-2026-132779). Перед стартом проверяются версия бинарника и `nginx -t`.
Включён `http2 on;`, HTTP/1.1 сохранён, HTTP-проба проверяет реальное
согласование обоих протоколов через временный loopback port-forward.
Для этого нужен curl с HTTP2 (обычный пакет Fedora). Локальный URL остаётся
HTTP: браузер обычно использует HTTP/1.1, а curl проверяет HTTP/2 через
`--http2-prior-knowledge` (h2c). HTTPS-шаблон в этом репозитории также включает
HTTP/2 на закреплённой версии, но локальный стенд не включает TLS и не
изменяет старый production. Не заменяйте образ на старый Nginx при включённом HTTP/2.
Образы API не пересобираются, EF-миграции не запускаются, БД и чужие ресурсы не
изменяются. Gateway — прямой HTTP edge лаборатории: исходный Host с портом
сохраняется, клиентские forwarded-заголовки перезаписываются. HTTPS/TLS за
внешним балансировщиком потребует отдельной конфигурации доверенных прокси.

## Ручные команды (если хост уже подготовлен)

```bash
bash infrastructure/k8s/taskforge-yugabyte/local/build-images.sh "$PWD" core
bash infrastructure/k8s/taskforge-yugabyte/local/run-local.sh "$PWD" core
bash infrastructure/k8s/taskforge-yugabyte/local/port-forward.sh
```

**Старый PostgreSQL/действующий сервер не участвует.** K3s локальный, RF1; кодовые раннеры пока не включены.

### Проверка RF и повторный запуск

`verify-db.sh` сначала проверяет единственный Ready master/tserver, затем читает
JSON `yb-admin get_universe_config`. Если RF задан в `replicationInfo.liveReplicas.numReplicas`,
используется он; при отсутствии явного RF проверяется фактический флаг `replication_factor`
работающего master через JSON `/api/v1/varz`. Несовпадение RF, недоступность API или
невалидный JSON останавливают запуск. Проверяется также реальный YSQL и число data nodes.

`smoke-write.sh` сверяет свежую запись в отдельной сессии и фактическое размещение
всех tablets тестовой таблицы через `yb_tablet_metadata` (YugabyteDB 2026.1).
Это проверка тестовой таблицы, а не аудит всех таблиц или тест отказоустойчивости.
Helm использует RF=1 по официальной схеме `replicas.master=1, replicas.tserver=1`;
версии chart и имена ресурсов не изменены. Все `.sh` в `local/` и `db/`
должны храниться в Git с режимом `100755`. Повторный запуск не требует удаления PVC.

### Готовность YSQL

В `helm-values-single.yaml` включены штатные readiness probes YB-Master и
YB-TServer. Helm `--wait` ожидает готовности БД, а не только запуска контейнеров.
После этого `verify-db.sh` по-прежнему проверяет RF, YSQL и число data nodes.
При ошибке Helm или верификации `install-db.sh` выводит состояние ресурсов,
события Kubernetes и ограниченные текущие/предыдущие логи Master/TServer,
завершаясь с исходным кодом ошибки. PVC не удаляются.
