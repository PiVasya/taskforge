# K3s: проверки работоспособности

Команды ниже предназначены для нового file-driven кластера и используют private
kubeconfig control plane. Это read-only diagnostics; не запускайте их против
старого production или `develop`.

```bash
export KUBECONFIG=/var/lib/taskforge/kubeconfig
kubectl get nodes -o wide
kubectl -n taskforge-v2 get deploy,daemonset,pods,svc,jobs
kubectl -n taskforge-v2-db get pods,pvc
kubectl -n taskforge-v2 get jobs -o custom-columns='NAME:.metadata.name,SUCCEEDED:.status.succeeded,FAILED:.status.failed'
```

Для конкретного неуспешного migration Job сначала получите его имя из предыдущей
команды, затем посмотрите ограниченный log без Secret values:

```bash
kubectl -n taskforge-v2 logs job/MIGRATION_JOB_NAME --tail=200
```

`Pending` во время начального scheduling или image pull сам по себе не является
мусором. Смотрите owner chain, events и причину ожидания. Не удаляйте PVC, Secret,
StatefulSet или ресурсы `taskforge-v2-db` как способ общего remediation.

Манифесты и probes находятся в `deploy/runtime/runtime.mjs`,
`deploy/runtime/manifest.mjs` и `deploy/render.mjs`. Порядок применения и явный
closed-world enforce описаны в `deploy/README.md`.

Дополнительные helpers создают только loopback port-forward и ограниченные
проверки gateway/protocol. Они требуют явного operator action и не являются
фоновым мониторингом или deployment entrypoint.
