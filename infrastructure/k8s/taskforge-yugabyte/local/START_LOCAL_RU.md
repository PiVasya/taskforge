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
7. Проверяет существующие credentials и PVC, собирает исходники с Docker cache (или скачивает готовые CI-образы с `--images ghcr`),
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

### Два источника образов: исходники или GHCR

Профиль (`core` / `all-api`) по-прежнему определяет набор сервисов, а `--images`
определяет только источник прикладных образов. Используются те же локальные
Kubernetes, YugabyteDB, PVC и секреты, независимо от режима.

```bash
# Полностью локальная сборка (по умолчанию): учитывает незакоммиченные правки.
bash infrastructure/k8s/taskforge-yugabyte/local/install-fedora.sh --profile all-api --images local

# Полулокальный запуск без компиляции: готовые образы из успешного CI.
git switch cluster-v2
git pull --ff-only
bash infrastructure/k8s/taskforge-yugabyte/local/install-fedora.sh --profile all-api --images ghcr
```

GHCR-режим требует Git checkout с историей ветки, доступ к GitHub Actions API
и GHCR. Он разрешает конкретные SHA-теги из успешных CI runs и завершённых
успешных publish jobs. При инкрементальных релизах берётся более ранний SHA
неизменившегося образа, только если его входы сборки совпадают с текущим
checkout по инвентарю `scripts/ci/k3s-image-impact.py`. Изменённые локальные
входы сборки требуют `--images local` или успешной публикации. Изменения
установщика и документации сами по себе не требуют пересборки образов.
Mutable-теги веток, `latest`, `develop` и автоматическая подмена не используются.

Можно отдельно проверить выбор образов без развёртывания:

```bash
python3 infrastructure/k8s/taskforge-yugabyte/local/resolve-release-images.py all-api
```

Публичные метаданные GitHub не требуют авторизации; при исчерпании лимита API
можно передать `GH_TOKEN` через окружение (не коммитьте и не выводите токен).
При недостающей истории выполните `git fetch` (для shallow clone —
`git fetch --unshallow`). Уже доступные SHA-теги K3s не скачиваются повторно.
Недостающие образы сначала скачиваются напрямую в K3s CRI. Для закрытых
GHCR packages можно использовать существующую авторизацию локального Docker:
`docker login ghcr.io` (или `sudo docker login ghcr.io`, если установщик
использует sudo Docker). Необходимые права — только чтение пакетов. В этом
случае готовый образ импортируется потоком, без временного tar-файла. При
недоступности подходящего образа установка останавливается до миграций,
а не начинает скрытую локальную сборку.

`all-api` использует 24 прикладных образа из 27 публикуемых (в том числе front
и sql-worker; PostgreSQL и MySQL — отдельные сторонние sandbox providers).
Локальный gateway использует проверенный upstream Nginx и сгенерированный
локальный конфиг, а не опубликованный gateway с другой конфигурацией.
Прямой CRI pull не меняет исходный профиль, node placement, securityContext,
сети, миграционные Jobs или существующее хранилище. Все rollout и live-проверки
выполняются также в GHCR-режиме.

При `--images local` неизменённый образ, уже импортированный в K3s (совпадает
ID конфигурации образа), повторно не копируется. Остальные импортируются
потоком из локального Docker, без временного tar-файла.

### Восстановление после ErrImageNeverPull без новой сборки

Успех `docker build` и `ctr images import` не означает, что образ сохранится
в CRI до запуска Pod. Kubelet может удалить ещё не используемый образ при
высоком заполнении диска. `Never` нужен для использования именно проверенных
локальных образов, без неявного скачивания другого тега. Перед подготовкой
образов проверяется `DiskPressure` и реальный `imageFs` по kubelet stats;
порог GC берётся из действующей конфигурации kubelet (при недоступности
используется стандартный 85%). Если статистика недоступна, выводится
предупреждение. После подготовки, перед миграциями и перед приложениями
проверяется весь набор точных тегов в CRI. При `ErrImageNeverPull` migration
Job теперь останавливает сценарий ожидания досрочно. Данные не удаляются.
Не отключайте GC, не повышайте пороги ради запуска и не очищайте чужие
Docker volumes, images, networks или Kubernetes PVC.

Сначала проверьте свободное место и журнал K3s, освободите место так, чтобы
image filesystem был ниже действующего порога (желательно ниже low threshold).
Если все Docker-образы были успешно собраны из того же checkout, а исчезли
лишь их копии в K3s, можно восстановить их без компиляции:

```bash
export KUBECONFIG="$HOME/.kube/taskforge-k3s-lab.yaml"
export TASKFORGE_LOCAL_K3S_ACK=local-development-only
export TASKFORGE_LOCAL_DOCKER_HOST=unix:///var/run/docker.sock
# Использовать 1 только если для локального Docker требуется sudo.
export TASKFORGE_LOCAL_DOCKER_SUDO=1
unset TASKFORGE_LOCAL_RELEASE_IMAGES
bash infrastructure/k8s/taskforge-yugabyte/local/build-images.sh "$PWD" all-api --import-only
```

`--import-only` — явная аварийная операция с уже существующими локальными
Docker-тегами, а не новый режим сборки. Она не доказывает соответствие
образов текущему исходному коду; не используйте её после изменения входов
сборки. Она проверяет весь набор образов в Docker до начала импорта и не
копирует повторно идентичные образы. Если зависший Job существует, после
восстановления его образа Kubernetes может запустить его самостоятельно.
Дождитесь завершения именно этого Job, прежде чем повторять deployment:

```bash
kubectl -n taskforge-k3s-lab get jobs,pods
# Например, если остановился migrate-identity-api-lab1:
kubectl -n taskforge-k3s-lab wait --for=condition=complete job/migrate-identity-api-lab1 --timeout=180s
bash infrastructure/k8s/taskforge-yugabyte/local/run-local.sh "$PWD" all-api
bash infrastructure/k8s/taskforge-yugabyte/local/verify-gateway-http.sh
bash infrastructure/k8s/taskforge-yugabyte/local/port-forward.sh
```

Не удаляйте активный Job, который уже может выполнять миграцию. Если он не
завершается после восстановления образа, сначала проверьте его состояние.
После восстановления можно использовать обычный запуск с `--images ghcr`.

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

**Старый PostgreSQL/действующий сервер не участвует.** K3s локальный, RF1; в профиле `core` кодовые раннеры не включены.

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


## Удаление прежнего учебного каталога из локального стенда

Профиль `all-api` содержит 11 API, rating-worker, 10 компонентов исполнения и анализа, frontend и gateway (24 Deployment приложений, без инфраструктуры).
Отдельные каталог русского языка и учебные Telegram-боты больше не входят в
образы, маршруты, конфигурацию или EF Jobs. При повторном полном развёртывании
`retire-language-workloads.sh` убирает только прежние ресурсы этих двух сервисов
в проверенном `taskforge-k3s-lab`. На уже запущенном стенде можно отдельно
обновить gateway и выполнить этот скрипт. Он проверяет принадлежность ресурсов,
не останавливает активные migration Jobs и удаляет только устаревшие ключи
ConfigMap/Secret. Никаких DROP DATABASE, удаления PVC, изменения старого TaskForge,
других namespaces или Docker-контейнеров. Уже созданные неиспользуемые БД
сохраняются до отдельного явного решения об удалении данных.


## Полный локальный профиль

Для обычной функциональной проверки используйте `all-api`, не `core`.
Остановите прежний port-forward (Ctrl+C), запустите из корня репозитория:

```bash
bash infrastructure/k8s/taskforge-yugabyte/local/install-fedora.sh --profile all-api
```

Собираются также code-analyzer, шесть языковых раннеров, execution-worker,
image-analyzer и sql-worker (SQLite, PostgreSQL и MySQL). JavaScript доступен в пакетной проверке;
интерактивный компилятор поддерживает C++, C#, Java, Python и Pascal.
Ключ подписи RSA хранится локально в `~/.config/taskforge-k3s-lab/code-analyzer-private.pem`
(0600), автоматически не ротируется. Раннеры получают только открытый ключ,
без прикладных секретов. При неуспешной проверке rollout, S3 или исполнения
установщик останавливает только новые компоненты исполнения (не базы и не PVC).
Live-проверка проверяет выбранные запреты сети, отказ при отсутствии подписи
и изменении исходника, положительные batch/interactive сценарии и SQL
изоляцию/готовность всех трёх движков. Это не полный аудит песочницы или браузерных функций.
PostgreSQL и MySQL развёртываются в отдельных sandbox Pod; SQLite выполняется в sql-worker. Все три обязательны в all-api. Пароли и digest фиксируются в `~/.config/taskforge-k3s-lab/sql-runtime.json` (0600), без автоматической ротации. Хранилище sandbox-провайдеров временное: датасеты остаются в Tasks. Пользовательский SQL нельзя подключать к бизнес-БД. 1C выведен из эксплуатации. Image-анализатор развёртывается, но задания с изображениями
требуют отдельной проверки через приложение.

На новой БД каталог намеренно пуст. При обновлении существующего стенда курсы, аккаунты, PVC и БД сохраняются; очистка не нужна.
Тестовые курсы и задания создавайте через админку после получения необходимых прав.
Не удаляйте старый Pod MinIO вслепую: текущий профиль использует SeaweedFS.

### Проверка уже работающего сайта (без очистки БД)

`all-api` включает SQLite, PostgreSQL и MySQL для SQL-заданий. PostgreSQL и MySQL
имеют свои временные sandbox-данные и отдельный секрет; данные TaskForge в
YugabyteDB не очищаются. Существующий RabbitMQ 3.13 оставлен без смены major.

В выделенном тестовом курсе подготовьте четыре задания code/image/test/math и
SQL-задания с опубликованными целями всех трёх движков. У тестового ученика должны
быть доступ к курсу, достаточная энергия и доступные попытки. Создайте локальный
JSON (не коммитьте его):

```json
{
  "courseId": "00000000-0000-0000-0000-000000000001",
  "code": {"assignmentId": "00000000-0000-0000-0000-000000000002", "language": "python", "code": "print(42)", "input": ""},
  "image": {"assignmentId": "00000000-0000-0000-0000-000000000003", "language": "python", "code": "<correct image program>", "input": ""},
  "test": {"assignmentId": "00000000-0000-0000-0000-000000000004", "answers": [{"questionId": "00000000-0000-0000-0000-000000000005", "selectedOptionKey": "a"}]},
  "math": {"assignmentId": "00000000-0000-0000-0000-000000000006", "answers": [{"blockId": "00000000-0000-0000-0000-000000000007", "text": "42"}]},
  "sql": {
    "sqlite": {"assignmentId": "00000000-0000-0000-0000-000000000008", "sql": "SELECT 42"},
    "postgresql": {"assignmentId": "00000000-0000-0000-0000-000000000008", "sql": "SELECT 42"},
    "mysql": {"assignmentId": "00000000-0000-0000-0000-000000000008", "sql": "SELECT 42"}
  }
}
```

Замените UUID, программы и ответы настоящими корректными значениями тестовых
заданий. Для нескольких целей одного движка добавьте `engineProfileId` в
соответствующую запись. SQL может использовать одно мультидвижковое задание или
три разных. Токены вводите без отображения и не сохраняйте в файле:

```bash
read -rs -p 'Test student token: ' TASKFORGE_E2E_USER_TOKEN; echo
read -rs -p 'Admin token: ' TASKFORGE_E2E_ADMIN_TOKEN; echo
export TASKFORGE_E2E_USER_TOKEN TASKFORGE_E2E_ADMIN_TOKEN
python3 scripts/tests/site-e2e-local.py --fixtures /path/to/fixtures.json --allow-test-attempts
unset TASKFORGE_E2E_USER_TOKEN TASKFORGE_E2E_ADMIN_TOKEN
```

Используются текущие `KUBECONFIG` и `TASKFORGE_LOCAL_K3S_ACK`, собственный
loopback port-forward и реальные HTTP-запросы. До записи проверяются доступ,
курс, задания и цели SQL. Скрипт создаёт семь попыток и три SQL preview, проверяет
результаты, историю и SSE администратора, доступность рейтинга; не удаляет
данные, не создаёт курс или пользователей и не пересчитывает рейтинг. При падении
уже созданные попытки сохраняются; проверьте их перед повторным запуском.
