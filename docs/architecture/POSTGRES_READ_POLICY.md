# PostgreSQL read and write consistency

Scope: clean K3s / pgEdge-Spock topology rendered from configured database
nodes. Каждый full-API узел использует собственный PostgreSQL primary.

## Policy

- Каждый full-API node получает `Database:LocalHost`, указывающий на Service его
  собственного PostgreSQL primary.
- Reads и writes используют обычные PostgreSQL/Npgsql transaction semantics этого
  primary. Смена engine не разрешает ослаблять authorization, uniqueness,
  idempotency, job claim или session checks.
- `Database:LocalIdentityReadEnabled` включает reviewed local-primary read
  instrumentation; он не включает follower/stale reads и не меняет isolation level.
- `LOCAL-ATOMIC` tasks/top quota operations остаются Redis Lua на originating node;
  это отдельный контролируемый контракт, а не распределённая SQL/Redis транзакция.

Классификация относится к назначению операции, а не к HTTP verb. GET может списывать
энергию или изменять состояние, POST может только читать metadata. Доступ, роли,
session revocation, конфиденциальные specs, verdict ownership, locks и writes всегда
требуют актуального authoritative path.

## Репликация и границы

Spock соединяет настроенные независимые primary логической репликацией. Локальная запись не
означает мгновенную видимость на двух других нодах. Нельзя описывать эту топологию
как один синхронный PostgreSQL cluster, Patroni failover или глобальную distributed
transaction.

Readiness и migration Jobs должны использовать тот же reviewed local-primary
routing. При изменении схемы сначала применяются совместимые миграции, затем
запускаются API. Конкретный порядок выполняет `deploy/init-master.sh`.

## Обязательные проверки

- EF model drift и migration history для всех 11 service databases;
- disposable pgEdge/PostgreSQL migrations, writes/reads и advisory locks;
- реальную Spock replication и catch-up между настроенными primary;
- поведение при недоступной локальной БД и при задержке репликации;
- отсутствие non-primary read routing и remote database fallback в rendered desired;
- сохранение pool/session semantics после reconnect, COMMIT, ROLLBACK и cancellation.

Source/render tests не доказывают live replication lag, conflict behavior или
производительность. Для них нужен отдельный integration/acceptance стенд.
