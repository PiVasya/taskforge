#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
# One entrypoint for the isolated single-node Fedora LAB; never production.
THIS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$THIS/../../../.." && pwd)"
PROFILE=all-api
IMAGE_SOURCE=local
# Never inherit a published-image map from a previous shell invocation.
unset TASKFORGE_LOCAL_RELEASE_IMAGES
PREPARE=0
SERVE=1
K3S_VERSION='v1.36.6+k3s1'
STAGE=arguments
fail(){ printf 'BLOCKED [%s]: %s\n' "$STAGE" "$*" >&2; exit 2; }
usage(){ cat <<'EOF'
Usage: bash infrastructure/k8s/taskforge-yugabyte/local/install-fedora.sh [--profile core|all-api] [--images local|ghcr] [--prepare-only] [--no-serve]
Run as your normal Fedora user with sudo access, NOT sudo bash.
Default: prepare host, build source images, deploy all-api, check site, then
keep loopback port-forward in foreground. Ctrl-C stops only port-forward.
--images local   build current checkout (default, includes uncommitted changes)
--images ghcr    pull compatible images from successful cluster branch CI
--prepare-only  install/check host and Kubernetes network, no app build/deploy
--no-serve      finish after site smoke check; no persistent port-forward
This is the isolated, single-node RF1 lab, not a production installer.
EOF
}
while (($#)); do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --profile) (($# >= 2)) || fail 'Missing profile'; PROFILE="$2"; shift ;;
    --images) (($# >= 2)) || fail 'Missing image source'; IMAGE_SOURCE="$2"; shift ;;
    --prepare-only) PREPARE=1 ;;
    --no-serve) SERVE=0 ;;
    *) fail "Unknown argument: $1" ;;
  esac
  shift
done
[[ "$PROFILE" == core || "$PROFILE" == all-api ]] || fail 'Choose core or all-api'
[[ "$IMAGE_SOURCE" == local || "$IMAGE_SOURCE" == ghcr ]] || fail 'Choose --images local or ghcr'
(( EUID != 0 )) || fail 'Run as your normal user; installer invokes sudo only for host operations.'
[[ -f "$ROOT/00_AI_READ_THIS_FIRST.md" ]] || fail 'Missing TaskForge source checkout'
[[ -r /etc/os-release ]] || fail 'Cannot identify operating system'
# System-owned distribution metadata.
. /etc/os-release
[[ "${ID:-}" == fedora ]] || fail 'This entrypoint supports Fedora only'
[[ "$(uname -m)" == x86_64 ]] || fail 'This branch builds Linux amd64 images; other architectures are not validated'
command -v dnf >/dev/null || fail 'Fedora with DNF and systemd required (not an immutable Fedora image)'
[[ -d /run/systemd/system ]] || fail 'Run on the actual Fedora system or VM, not inside a container'
command -v sudo >/dev/null || fail 'sudo is required'
command -v flock >/dev/null || fail 'flock is required (util-linux)'

STATE="$HOME/.config/taskforge-k3s-lab"
KCFG="$HOME/.kube/taskforge-k3s-lab.yaml"
[[ ! -L "$STATE" && ! -L "$KCFG" ]] || fail 'Unexpected symlink in dedicated lab configuration'
mkdir -p "$STATE" "$HOME/.kube"
exec 9>"$STATE/install.lock"
flock -n 9 || fail 'Another installer is already running under this user'
# Bash keeps the lock in its saved close-on-exec descriptor while the group
# runs with fd 9 closed. Do not pass an open writable home file to Docker,
# containerd/CNI, iptables-restore or any other external command (SELinux AVC).
{
TMP=$(mktemp -d)
cleanup(){
  local rc=$?
  trap - EXIT
  rm -rf "$TMP" 9>&-
  if ((rc != 0 && rc != 130)); then
    printf 'FAILED at stage: %s (exit %s). No destructive reset was requested. See output above.\n' "$STAGE" "$rc" >&2
  fi
  exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
step(){ STAGE="$1"; printf '\n========== %s ==========\n' "$STAGE"; }
cd "$ROOT"

step 'Host audit and packages'
printf 'Fedora %s; profile=%s; images=%s; source=%s\n' "${VERSION_ID:-unknown}" "$PROFILE" "$IMAGE_SOURCE" "$ROOT"
free -h || true
df -h "$ROOT" /var/lib /tmp
ram_kib=$(awk '/^MemTotal:/ {print $2}' /proc/meminfo)
if ((ram_kib < 12*1024*1024)); then echo 'WARNING: below recommended 12 GiB RAM for this lab.'; fi
for dir in /var/lib /tmp; do
  free_kib=$(df -Pk "$dir" | awk 'END {print $4}')
  ((free_kib >= 5*1024*1024)) || fail "Less than 5 GiB free on $dir; refusing to build/start large images"
  if ((free_kib < 40*1024*1024)); then echo "WARNING: less than recommended 40 GiB free on $dir"; fi
done
ss -ltn | awk 'NR==1 || $4 ~ /:(80|443|6443|18080)$/' || true
sudo -v
# DNF only installs missing tools. No system upgrade, no --allowerasing.
pkgs=()
for spec in python3:python3 curl:curl openssl:openssl helm:helm node:nodejs; do
  cmd=${spec%%:*}; pkg=${spec#*:}
  command -v "$cmd" >/dev/null || pkgs+=("$pkg")
done
if ! command -v firewall-cmd >/dev/null && systemctl is-active --quiet firewalld; then
  fail 'Active firewalld without firewall-cmd; repair the host package first'
fi
if ((${#pkgs[@]})); then sudo dnf install -y "${pkgs[@]}"; fi
node -e 'if (+process.versions.node.split(".")[0] < 22) process.exit(1)' || fail 'Node.js 22+ is required; refusing to replace an existing Node installation'
helm version --short
if (( ! PREPARE )); then
  python3 "$ROOT/scripts/ci/check-database-table-ownership.py" || fail 'EF model ownership check failed; review source migrations first'
fi

if (( ! PREPARE )) && [[ "$IMAGE_SOURCE" == ghcr ]]; then
  step 'Resolve published images from successful GitHub Actions'
  TASKFORGE_LOCAL_RELEASE_IMAGES="$(python3 "$THIS/resolve-release-images.py" "$PROFILE")"
  export TASKFORGE_LOCAL_RELEASE_IMAGES
fi

step 'Docker audit (local socket only)'
# Never build through a remote Docker context, or use Podman masquerading as Docker.
if ! command -v docker >/dev/null; then
  if systemctl cat docker.service >/dev/null 2>&1 || command -v dockerd >/dev/null; then
    fail 'Existing Docker engine without a client; refusing to replace its packages'
  fi
  sudo dnf install -y moby-engine docker-cli docker-buildx
  sudo systemctl enable --now docker.service
fi
DOCKER_BIN=$(command -v docker)
[[ "$(docker --version)" == Docker\ version* ]] || fail 'Docker-compatible shim found; actual Docker Engine required'
# A local Docker endpoint is explicit even when the user's default context is remote.
unset DOCKER_HOST DOCKER_CONTEXT DOCKER_TLS_VERIFY DOCKER_CERT_PATH
if ! docker --host unix:///var/run/docker.sock info >/dev/null 2>&1; then
  if ! sudo "$DOCKER_BIN" --host unix:///var/run/docker.sock info >/dev/null 2>&1; then
    systemctl cat docker.service >/dev/null 2>&1 || fail 'No local docker.service; not changing a rootless/custom engine'
    if systemctl is-active --quiet docker.service; then
      fail 'Existing local Docker daemon is active but inaccessible'
    fi
    echo 'Starting existing Docker service; its own restart policies remain in force.'
    sudo systemctl start docker.service
    sudo "$DOCKER_BIN" --host unix:///var/run/docker.sock info >/dev/null || fail 'Local Docker unavailable'
  fi
  export TASKFORGE_LOCAL_DOCKER_SUDO=1
  DOCKER=(sudo "$DOCKER_BIN" --host unix:///var/run/docker.sock)
else
  export TASKFORGE_LOCAL_DOCKER_SUDO=0
  DOCKER=("$DOCKER_BIN" --host unix:///var/run/docker.sock)
fi
export TASKFORGE_LOCAL_DOCKER_HOST=unix:///var/run/docker.sock
if [[ "$IMAGE_SOURCE" == local ]]; then
  if ! "${DOCKER[@]}" buildx version >/dev/null 2>&1; then
    # Don't mix distro plugins with a third-party Docker CE installation.
    if rpm -q moby-engine >/dev/null 2>&1; then
      sudo dnf install -y docker-buildx
    else
      fail 'Existing Docker distribution needs its matching Buildx plugin'
    fi
  fi
  "${DOCKER[@]}" buildx version
fi
printf 'Existing Compose containers (retained):\n'
"${DOCKER[@]}" ps -a --filter label=com.docker.compose.project --format '{{.Names}} | {{.Label "com.docker.compose.project"}} | {{.Status}}'
python3 "$THIS/fedora-preflight.py" docker-networks

step 'Local K3s discovery / bootstrap'
if systemctl cat k3s-agent.service >/dev/null 2>&1; then
  fail 'Existing k3s-agent service found; refusing to turn a joined node into a lab server'
fi
if systemctl cat k3s.service >/dev/null 2>&1; then
  command -v k3s >/dev/null || fail 'Existing k3s.service has no accessible K3s binary'
  if ! systemctl is-active --quiet k3s.service; then
    # Do not start an arbitrary stopped cluster. Existing local lab config or
    # our bootstrap marker is needed; cluster identity is validated below.
    [[ -f "$KCFG" || -f "$STATE/bootstrap.started" ]] || fail 'Stopped unrecognized K3s service; not starting it'
    if [[ -f "$KCFG" ]]; then
      sudo test -f /etc/rancher/k3s/k3s.yaml || fail 'Missing local K3s admin kubeconfig'
      sudo cat /etc/rancher/k3s/k3s.yaml > "$TMP/kubeconfig-before-start"
      if ! command -v kubectl >/dev/null; then
        mkdir -p "$TMP/bin"
        printf '#!/usr/bin/env bash\nexec %q kubectl "$@"\n' "$(command -v k3s)" > "$TMP/bin/kubectl"
        chmod 700 "$TMP/bin/kubectl"; export PATH="$TMP/bin:$PATH"
      fi
      python3 "$THIS/fedora-preflight.py" compare-configs "$KCFG" "$TMP/kubeconfig-before-start"
    fi
    sudo systemctl start --no-block k3s.service
  fi
  echo 'Reusing existing K3s service; no upgrade, restart or flag changes.'
else
  # No data/config from an older K3s install is ever overwritten. A failed
  # bootstrap before systemd unit creation can resume only with our marker,
  # the exact binary version, and no existing cluster data.
  [[ ! -e "$KCFG" ]] || fail 'Dedicated kubeconfig exists without k3s.service; not overwriting it'
  if sudo test -e /etc/rancher/k3s || sudo test -e /var/lib/rancher/k3s; then
    fail 'Existing K3s configuration/data without k3s.service; not overwriting it'
  fi
  RESUME=0
  if [[ -f "$STATE/bootstrap.started" && "$(cat "$STATE/bootstrap.started")" == "$K3S_VERSION" ]]; then
    RESUME=1
  fi
  if command -v k3s >/dev/null; then
    if (( ! RESUME )) || ! k3s --version | head -n1 | grep -Fq "k3s version $K3S_VERSION "; then
      fail 'Existing K3s binary without its service; not overwriting it'
    fi
    echo 'Resuming interrupted bootstrap before cluster creation.'
  fi
  [[ -z "$(ss -H -ltn 'sport = :6443')" ]] || fail 'TCP 6443 already in use; no service was stopped'
  python3 "$THIS/fedora-preflight.py" fresh-routes
  # Upstream SELinux installer replaces rancher-k3s-common*.repo. A previous
  # interrupted run may have created exactly its stock Fedora repo; all
  # other pre-existing repository configuration is left untouched.
  if compgen -G '/etc/yum.repos.d/rancher-k3s-common*.repo' >/dev/null; then
    (( RESUME )) || fail 'Existing Rancher package repository without a K3s service; not overwriting it'
    python3 "$THIS/fedora-preflight.py" resume-repo
  fi
  # Official version-pinned install script performs release binary checksum verification.
  # New lab disables packaged public ingress/LB; existing installations are never reconfigured.
  curl --fail --show-error --silent --location --retry 3 --connect-timeout 15 --max-time 120 \
    "https://raw.githubusercontent.com/k3s-io/k3s/$K3S_VERSION/install.sh" -o "$TMP/k3s-install.sh"
  sh -n "$TMP/k3s-install.sh"
  printf '%s\n' "$K3S_VERSION" > "$STATE/bootstrap.started"
  FLAGS='server --disable=traefik,servicelb --write-kubeconfig-mode=0600 --flannel-backend=vxlan --cluster-cidr=10.42.0.0/16 --service-cidr=10.43.0.0/16'
  if command -v getenforce >/dev/null && [[ "$(getenforce)" != Disabled ]]; then
    FLAGS+=' --selinux'
  fi
  # Do not inherit K3S_URL, token, or any install flags from the user's shell.
  sudo env -i PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
    INSTALL_K3S_VERSION="$K3S_VERSION" INSTALL_K3S_EXEC="$FLAGS" INSTALL_K3S_SYMLINK=skip \
    INSTALL_K3S_SKIP_START=true sh "$TMP/k3s-install.sh"
  # Upstream automatic start also rewrites KUBE-/Flannel iptables rules. Skip
  # that path and let the normal systemd service reconcile its own networking.
  sudo systemctl start --no-block k3s.service
fi
K3S_BIN=$(command -v k3s)
"$K3S_BIN" --version
# Use the matching K3s client regardless of another kubectl on PATH.
mkdir -p "$TMP/bin"
printf '#!/usr/bin/env bash\nexec %q kubectl "$@"\n' "$K3S_BIN" > "$TMP/bin/kubectl"
chmod 700 "$TMP/bin/kubectl"
export PATH="$TMP/bin:$PATH"
# Copy only the local canonical admin config, never ~/.kube/config.
for attempt in $(seq 1 60); do
  if sudo test -s /etc/rancher/k3s/k3s.yaml; then break; fi
  sleep 2
done
if ! sudo test -s /etc/rancher/k3s/k3s.yaml; then
  sudo journalctl -u k3s.service -n 60 --no-pager >&2 || true
  fail 'Local K3s admin kubeconfig was not created'
fi
sudo cat /etc/rancher/k3s/k3s.yaml > "$TMP/kubeconfig"
# Validate the canonical endpoint before making even a read-only API call.
python3 "$THIS/fedora-preflight.py" compare-configs "$TMP/kubeconfig" "$TMP/kubeconfig"
if [[ -e "$KCFG" ]]; then python3 "$THIS/fedora-preflight.py" compare-configs "$KCFG" "$TMP/kubeconfig"; fi
unset HELM_KUBEAPISERVER HELM_KUBECONTEXT HELM_KUBECAFILE HELM_KUBETOKEN HELM_KUBEASUSER HELM_KUBEASGROUPS HELM_KUBEINSECURE_SKIP_TLS_VERIFY HELM_KUBETLS_SERVER_NAME HELM_NAMESPACE
# Keep Helm repository/cache configuration isolated from the user's other projects.
unset HELM_REPOSITORY_CONFIG HELM_REPOSITORY_CACHE HELM_REGISTRY_CONFIG
export HELM_CONFIG_HOME="$STATE/helm/config" HELM_CACHE_HOME="$STATE/helm/cache" HELM_DATA_HOME="$STATE/helm/data"
export YB_CHART_VERSION=2026.1.2
export KUBECONFIG="$TMP/kubeconfig"
export TASKFORGE_LOCAL_K3S_ACK=local-development-only
for attempt in $(seq 1 60); do
  if kubectl --request-timeout=5s get --raw=/readyz >/dev/null 2>&1 && kubectl --request-timeout=5s get nodes -o name | grep -q '^node/'; then break; fi
  sleep 2
done
if ! kubectl --request-timeout=10s get --raw=/readyz; then
  sudo journalctl -u k3s.service -n 60 --no-pager >&2 || true
  fail 'Local K3s API did not become ready'
fi
kubectl wait --for=condition=Ready nodes --all --timeout=180s
python3 "$THIS/fedora-preflight.py" cluster
bash "$THIS/guard-local-context.sh"
# install to a new file, atomic replacement of only the verified dedicated config.
CONFIG_NEW=$(mktemp "$HOME/.kube/.taskforge-k3s-lab.XXXXXX")
install -m 0600 "$TMP/kubeconfig" "$CONFIG_NEW"
mv -fT "$CONFIG_NEW" "$KCFG"
export KUBECONFIG="$KCFG"
rm -f "$STATE/bootstrap.started"

step 'Real Pod / Service / DNS preflight and Fedora firewall reconciliation'
# Wait for CNI interface creation, not for DB startup.
for attempt in $(seq 1 45); do
  if ip link show cni0 >/dev/null 2>&1; then break; fi
  sleep 2
done
if command -v firewall-cmd >/dev/null; then
  sudo firewall-cmd --get-active-zones || true
  sudo firewall-cmd --get-policies || true
fi
python3 "$THIS/fedora-preflight.py" network
kubectl -n kube-system rollout status deployment/coredns --timeout=180s
kubectl -n kube-system rollout status deployment/local-path-provisioner --timeout=180s
kubectl get storageclass local-path >/dev/null
if ((PREPARE)); then echo 'SUCCESS: Fedora host and K3s network prepared; no TaskForge deployment performed.'; exit 0; fi

step 'Protect existing credentials'
bash "$THIS/init-secrets.sh" --check-only
step 'Check kubelet image filesystem before preparing images'
python3 "$THIS/check-image-cache.py" --storage
step 'Preflight infrastructure images (K3s containerd)'
bash "$THIS/preflight-images.sh" "$ROOT" "$PROFILE"
if [[ "$IMAGE_SOURCE" == local ]]; then
  step 'Build exact checkout images (Docker cache)'
  bash "$THIS/build-images.sh" "$ROOT" "$PROFILE"
else
  step 'Pull published application images (K3s cache)'
  bash "$THIS/pull-release-images.sh" "$ROOT" "$PROFILE"
fi
step 'Deploy YugabyteDB and TaskForge'
bash "$THIS/run-local.sh" "$ROOT" "$PROFILE"

step 'HTTP and browser request security smoke test via temporary loopback port-forward'
bash "$THIS/verify-gateway-http.sh"
printf '\nSUCCESS: %s deployed; gateway, frontend and browser request security checks passed.\n' "$PROFILE"
if (( ! SERVE )); then
  printf 'To access site: KUBECONFIG=%q %s kubectl -n taskforge-k3s-lab port-forward --address 127.0.0.1 svc/local-gateway 18080:8080\n' "$KCFG" "$K3S_BIN"
  exit 0
fi
step 'Serve site on loopback'
if [[ -n "$(ss -H -ltn 'sport = :18080')" ]]; then
  echo 'Port 18080 already occupied; application is deployed. Existing listener was not stopped.'
  echo 'Set up an alternative loopback port using k3s kubectl port-forward.'
  exit 0
fi
echo 'Open http://127.0.0.1:18080 (Ctrl-C stops only this port-forward)'
# Do not exec; EXIT trap must remove temporary files and release the installer lock.
kubectl -n taskforge-k3s-lab port-forward --address 127.0.0.1 svc/local-gateway 18080:8080
exit 0
} 9>&-
