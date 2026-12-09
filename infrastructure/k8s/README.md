# TaskForge: один Kubernetes-кластер

Все физические ноды подключаются к одному K3s control plane через существующую
приватную VPN. Используются один kubeconfig, одна сеть Pods/Services и один DNS.
В приложении один namespace, у YugabyteDB отдельный namespace в этом же кластере.

Основной entrypoint: `devops/cluster/tf`.
Инструкция: [единый кластер](../../docs/operations/SINGLE_CLUSTER_RU.md).
Генератор: `tools/k3s/cluster/generate.mjs`.
Пакет управления экспортируется в отдельный репозиторий `taskforge-deploy`.

- На каждой ноде с ролью fullApi размещается полный набор API, front и gateway.
- Ноды compute обслуживают общий вычислительный пул независимо от входного API.
- Три DB-ноды содержат одну YugabyteDB RF3 universe: 3 masters и 3 tservers.
- Node agent управляет только вычислительными workloads своей физической ноды.
- Публикация образов в CI сама по себе ничего не развёртывает.

`taskforge-yugabyte/local/` — отдельный одновузловой стенд разработки.
`taskforge-yugabyte/distributed/` — обслуживание существующей ошибочной
трёхкластерной топологии на время переноса. Новые установки её не используют.
Конфигурации регионов не создают собственные Kubernetes-кластеры.

Живые K3s/PVC не удаляются установщиком. Перенос существующей БД требует
остановки записей, проверенной копии и восстановления в новую universe.
Старый production, PostgreSQL и его Compose остаются отдельной системой.
