# Independent TaskForge Kubernetes deployment

This branch is not an upgrade of any existing deployment. No old credentials,
volumes, databases, endpoints, cluster agents or registry tags are needed.

- Fedora local lab: `taskforge-k3s-lab`, separate `taskforge-k3s-lab-db`,
  new YSQL logical databases, Redis, RabbitMQ and SeaweedFS mini. Use the single
  `taskforge-yugabyte/local/install-fedora.sh` entrypoint.
- RF3 testing: isolated `taskforge-v2-db` namespace and explicitly supplied
  independent kubeconfig. Not a complete public production rollout.
- Future multi-country topology: separate Kubernetes clusters and private
  networking, one distributed YugabyteDB universe, independently provisioned
  SeaweedFS with redundant metadata and storage, and unique secrets/endpoints.
  The overlays under `overlays/` are planning documents, not deployable HA.

A future offline data import is not part of infrastructure installation.
