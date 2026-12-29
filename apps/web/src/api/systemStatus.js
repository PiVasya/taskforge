import api from './http';

export async function getSystemStatus({ signal } = {}) {
  const { data } = await api.get('/api/admin/cluster', { signal });
  return data;
}

export async function getEtcdStatus(node, { signal } = {}) {
  const { data } = await api.get(`/api/admin/cluster/etcd/${encodeURIComponent(node)}`, { signal, timeout: 30000 });
  return data;
}

export async function transferEtcdLeader(node, target, { signal } = {}) {
  const { data } = await api.post(`/api/admin/cluster/etcd/${encodeURIComponent(node)}/leader`, { target }, { signal, timeout: 50000 });
  return data;
}

export async function updateKubernetesCluster({ signal } = {}) {
  const cacheBust = `${Date.now()}-${Math.random().toString(16).slice(2)}`;
  const releaseResponse = await fetch(
    `https://raw.githubusercontent.com/PiVasya/taskforge/k3s-release/images.json?update=${cacheBust}`,
    { cache: 'no-store', signal },
  );
  if (!releaseResponse.ok) {
    throw new Error(`Не удалось скачать карту образов из CI: HTTP ${releaseResponse.status}.`);
  }
  const releaseManifest = await releaseResponse.json();
  const { data } = await api.post('/api/admin/cluster/update', { releaseManifest }, {
    signal,
    timeout: 30 * 1000,
  });
  return data;
}

export async function getKubernetesClusterRollout(updateId, { signal } = {}) {
  const { data } = await api.get(`/api/admin/cluster/update/${encodeURIComponent(updateId)}`, {
    signal,
    timeout: 30 * 1000,
  });
  return data;
}

export async function getActiveKubernetesClusterRollout({ signal } = {}) {
  const { data } = await api.get('/api/admin/cluster/update/active', {
    signal,
    timeout: 30 * 1000,
  });
  return data || null;
}

export async function getKubernetesContainerLogs({ namespace, pod, container, previous = false, tailLines = 200, signal }) {
  const path = `/api/admin/cluster/kubernetes/namespaces/${encodeURIComponent(namespace)}/pods/${encodeURIComponent(pod)}/containers/${encodeURIComponent(container)}/logs`;
  const { data } = await api.get(path, {
    params: { previous, tailLines },
    responseType: 'text',
    timeout: 20 * 1000,
    signal,
  });
  return data;
}

function downloadFileName(response, fallback) {
  const disposition = response.headers?.['content-disposition'] || '';
  const encoded = /filename\*=UTF-8''([^;]+)/i.exec(disposition)?.[1];
  const quoted = /filename="([^"]+)"/i.exec(disposition)?.[1];
  let fileName = quoted || fallback;
  if (encoded) {
    try { fileName = decodeURIComponent(encoded); } catch { fileName = encoded; }
  }
  return fileName;
}

async function downloadArchive(url, fallbackFileName, { signal, onProgress } = {}) {
  const response = await api.get(url, {
    responseType: 'blob',
    timeout: 30 * 60 * 1000,
    signal,
    onDownloadProgress: event => {
      if (typeof onProgress !== 'function') return;
      const loaded = Math.max(0, Number(event?.loaded) || 0);
      const rawTotal = Number(event?.total);
      const total = Number.isFinite(rawTotal) && rawTotal > 0 ? rawTotal : null;
      const rawProgress = Number(event?.progress);
      const percent = total
        ? Math.max(0, Math.min(100, Math.round(loaded / total * 100)))
        : Number.isFinite(rawProgress)
          ? Math.max(0, Math.min(100, Math.round(rawProgress * 100)))
          : null;
      const rawRate = Number(event?.rate);
      onProgress({ loaded, total, percent, rate: Number.isFinite(rawRate) && rawRate > 0 ? rawRate : null });
    },
  });
  return { blob: response.data, fileName: downloadFileName(response, fallbackFileName) };
}

export async function downloadKubernetesLogs(options = {}) {
  return downloadArchive('/api/admin/cluster/kubernetes/logs/download', 'taskforge-k3s-logs.zip', options);
}
