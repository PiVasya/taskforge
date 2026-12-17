"""Observe the local DB pods once per wave and heartbeat, never once per API."""
from datetime import datetime
import threading
import time

from config import require
from deploy_progress import log


def ready(pod):
    return not pod['metadata'].get('deletionTimestamp') and any(
        item.get('type') == 'Ready' and item.get('status') == 'True'
        for item in pod.get('status', {}).get('conditions', []))


def tservers(c, kube):
    prefix = c['database']['prefix'] + '-yb-tserver-'
    expected = {prefix + str(i) for i in range(sum(n['roles']['database'] for n in c['nodes']))}
    return {p['metadata']['name']: p for p in kube.get('pods', namespace=c['dbNamespace'])['items']
            if p['metadata']['name'] in expected}, expected


def postgres_nodes(c):
    app_name = c['database']['appName']
    return {f"{app_name}-{node['name']}-1": (f"{app_name}-{node['name']}", node['name'])
            for node in c['nodes'] if node['roles']['database']}


def database_pods(c, kube):
    if c['database']['engine'] != 'pgedge':
        return tservers(c, kube)
    expected = postgres_nodes(c)
    response = kube.get('pods', namespace=c['dbNamespace']) or {}
    pods = {}
    for pod in response.get('items', []):
        name = pod.get('metadata', {}).get('name')
        if name in expected and pod.get('metadata', {}).get('labels', {}).get('cnpg.io/cluster') == expected[name][0]:
            pods[name] = pod
    return pods, set(expected)


def database_container(c):
    return 'postgres' if c['database']['engine'] == 'pgedge' else 'yb-tserver'


def describe(pod, container_name='yb-tserver'):
    container = next((v for v in pod.get('status', {}).get('containerStatuses', [])
                      if v['name'] == container_name), {})
    last = container.get('lastState', {}).get('terminated', {})
    now = container.get('state', {})
    reason = now.get('waiting', now.get('terminated', {})).get('reason', 'Running' if 'running' in now else '?')
    return (f"{pod['metadata']['name']}@{pod['spec'].get('nodeName','?')} "
            f"ready={ready(pod)} restarts={container.get('restartCount','?')} state={reason} "
            f"last={last.get('reason','-')}/{last.get('exitCode','-')}")


class RolloutWatch:
    def __init__(self, c, kube):
        self.c, self.kube = c, kube
        self.stop = threading.Event()
        self.baseline = None

    def check(self):
        try:
            pods, expected = database_pods(self.c, self.kube)
            container_name = database_container(self.c)
            expected_nodes = postgres_nodes(self.c) if self.c['database']['engine'] == 'pgedge' else {}
            current = {}
            failed = []
            for name in sorted(expected):
                pod = pods.get(name)
                if not pod:
                    failed.append(name+' missing')
                    continue
                container = next((v for v in pod.get('status', {}).get('containerStatuses', [])
                                  if v['name'] == container_name), {})
                current[name] = (pod['metadata']['uid'], container.get('restartCount'))
                if expected_nodes and pod.get('spec', {}).get('nodeName') != expected_nodes[name][1]:
                    failed.append(name+' is not on its configured database node '+expected_nodes[name][1])
                if (not ready(pod) or not container.get('ready') or
                        self.baseline is not None and current[name] != self.baseline[name]):
                    failed.append(describe(pod, container_name))
            label = 'PostgreSQL primary' if self.c['database']['engine'] == 'pgedge' else 'TServer'
            require(not failed, label+' unavailable or restarted during rollout. '+', '.join(failed))
            if self.baseline is None:
                self.baseline = current
                for name in sorted(pods):
                    log('DB baseline '+describe(pods[name], container_name))
        except BaseException:
            self.stop.set()
            raise

    def start_wave(self, names):
        self.check()
        self.names = set(names)
        self.started = time.monotonic()
        self.wall_start = time.time()

    def finish_wave(self):
        # Pod creation and Ready condition are observed times, separate from
        # the controller wait (which can include more than one revision).
        self.check()
        nodes = {}
        for pod in self.kube.get('pods', namespace=self.c['namespace'])['items']:
            meta = pod['metadata']
            app = meta.get('labels', {}).get('taskforge.io/workload')
            if app not in self.names or not ready(pod):
                continue
            transition = next(x for x in pod['status']['conditions'] if x['type'] == 'Ready')
            if not meta.get('creationTimestamp') or not transition.get('lastTransitionTime'):
                continue
            start = datetime.fromisoformat(meta['creationTimestamp'].replace('Z','+00:00')).timestamp()
            end = datetime.fromisoformat(transition['lastTransitionTime'].replace('Z','+00:00')).timestamp()
            duration = f'{end-start:.1f}s' if end >= start else 'clock-skew'
            value = duration if start >= self.wall_start-1 else 'existing'
            nodes.setdefault(pod['spec']['nodeName'], []).append(f'{app}={value}')
        for node, row in sorted(nodes.items()):
            log('Pod creation to Ready / '+node+' / '+', '.join(sorted(row)))

    def heartbeat(self):
        self.check()
        # Metadata only. A node may still have the old revision, so these are
        # observations, never a substitute for kubectl rollout status.
        nodes = {}
        for pod in self.kube.get('pods', namespace=self.c['namespace'])['items']:
            app = pod['metadata'].get('labels', {}).get('taskforge.io/workload')
            if app not in self.names or pod.get('status', {}).get('phase') in ('Failed', 'Succeeded'):
                continue
            node = pod['spec'].get('nodeName', 'unscheduled')
            row = nodes.setdefault(node, [])
            if ready(pod):
                row.append(None)
            else:
                status = pod.get('status', {})
                why = 'terminating' if pod['metadata'].get('deletionTimestamp') else 'not-ready'
                for container in status.get('initContainerStatuses', []) + status.get('containerStatuses', []):
                    waiting = container.get('state', {}).get('waiting', {})
                    if waiting.get('reason'):
                        why = waiting['reason']
                        break
                row.append(app+'='+why)
        for node, row in sorted(nodes.items()):
            pending = sorted(s for s in row if s)
            log(f"Wave +{time.monotonic()-self.started:.1f}s {node} pods ready={row.count(None)}/{len(row)} "
                +', '.join(pending))


def wait_recovery(c, kube, timeout=600):
    """Short stability gate after isolation. Normal RF3 checks still run afterwards."""
    deadline = time.monotonic()+timeout
    previous = None
    while True:
        pods, expected = database_pods(c, kube)
        container_name = database_container(c)
        snapshot = {}
        for name in sorted(expected):
            pod = pods.get(name)
            log('Recovery '+(describe(pod, container_name) if pod else name+' missing'))
            if pod and ready(pod):
                snapshot[name] = (pod['metadata']['uid'], tuple(sorted(
                    (v['name'], v.get('restartCount')) for v in pod.get('status', {}).get('containerStatuses', []))))
        if expected == set(snapshot) and previous == snapshot:
            return
        label = 'PostgreSQL primaries' if c['database']['engine'] == 'pgedge' else 'TServers'
        require(time.monotonic() < deadline, label+' did not stabilize. Applications remain isolated. Inspect memory and DB health.')
        previous = snapshot
        time.sleep(10)
