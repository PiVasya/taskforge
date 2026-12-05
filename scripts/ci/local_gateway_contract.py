"""Read the generated gateway, not the JavaScript spelling of its route table."""
from pathlib import Path
import re
import subprocess

ROOT = Path(__file__).resolve().parents[2]


def assert_admin_feed_gateway():
    config = subprocess.check_output(
        ['node', '--input-type=module', '-e',
         "import {gatewayConfig} from './tools/k3s/local/generate.mjs'; process.stdout.write(gatewayConfig());"],
        cwd=ROOT, text=True,
    )
    # The generated regex locations are flat, one block per route. Nginx uses
    # the first matching regex unless a higher-priority exact/^~ location wins.
    locations = re.findall(r'^  location ([^\n{]+?) \{([^{}]*)\}', config, re.M)
    for path in ('/api/admin/solution-events', '/api/admin/task-solution-events'):
        matched = []
        for selector, body in locations:
            if selector.startswith('= ') and selector[2:] == path:
                raise AssertionError(f'Unexpected exact override of {path}')
            if selector.startswith('^~ ') and path.startswith(selector[3:]):
                raise AssertionError(f'Unexpected prefix override of {path}')
            if selector.startswith('~* ') and re.search(selector[3:], path, re.I):
                matched.append(body)
            elif selector.startswith('~ ') and re.search(selector[2:], path):
                matched.append(body)
        assert matched, f'Missing gateway route {path}'
        body = matched[0]
        assert "set $tf_backend 'solutions-api.taskforge-k3s-lab.svc.cluster.local:8080';" in body, f'{path} does not route to Solutions'
        assert 'proxy_buffering off;' in body and 'proxy_cache off;' in body, f'{path} must stream SSE without buffering'
        assert 'proxy_pass http://$tf_backend;' in body, f'Missing upstream for {path}'
