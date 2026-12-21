# Redis cache in TaskForge

TaskForge uses Redis as a shared L2 cache and for node-local session/energy state.
Services fall back to PostgreSQL/internal APIs when an ordinary cache is empty.
Cache loss must not be treated as permission to delete a PVC or business database.

```text
service -> in-process memory/IDistributedCache -> node-local Redis -> internal API/PostgreSQL
```

## Clean K3s topology

`deploy/render.mjs` creates exactly one disposable `cache-redis-*` Deployment per
eligible node and one `node-cache-redis` ClusterIP Service with local traffic
policy. Energy Redis is separately isolated and named deterministically. The old
shared `redis` Deployment is not part of desired state.

Node Agent does not create or reconcile Redis. Only an explicit master run applies
desired and removes an unapproved stateless Redis root with exact UID precondition.
Do not recreate Redis through ad-hoc node scripts: change the reviewed desired
renderer/configuration and rerun `deploy/init-master.sh` on control plane.

## Environment contract

Application configuration supplies cache TTLs and credentials through reviewed
ConfigMaps/Secrets. Secret values are not printed by bootstrap or inventory.
Typical non-secret settings are:

```env
CACHE_ENABLED=true
CACHE_DEFAULT_TTL_SECONDS=300
CACHE_METADATA_TTL_SECONDS=300
CACHE_USER_SUMMARIES_TTL_SECONDS=120
CACHE_LEADERBOARD_TTL_SECONDS=30
CACHE_ACTIVITY_TTL_SECONDS=30
```

The exact generated values and node routing are in `deploy/runtime/runtime.mjs`
and `deploy/render.mjs`.

## Read-only checks

Use the private control-plane kubeconfig and inspect metadata/status only:

```bash
export KUBECONFIG=/var/lib/taskforge/kubeconfig
kubectl -n taskforge-v2 get deployments,services,pods -l taskforge.io/node-cache-redis=true
kubectl -n taskforge-v2 get deployments,pods -l taskforge.io/energy-redis=true
```

An unexpected extra Redis Deployment will appear in the next explicit enforce plan.
Unknown resources block the whole mutation instead of being adopted or guessed away.
Secrets, database resources and PVCs are protected from this generic prune.

Cache flush/reset is an application-level operation, not a routine deployment step.
Do not include passwords in shell commands, logs or CI output.
