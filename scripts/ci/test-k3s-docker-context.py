#!/usr/bin/env python3
"""Negative regression for cross-service C# sources missing from Docker builds."""
from __future__ import annotations

import importlib.util
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / 'scripts/ci/check-k3s-docker-context.py'
spec = importlib.util.spec_from_file_location('taskforge_k3s_docker_context', SOURCE)
assert spec and spec.loader
checker = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = checker
spec.loader.exec_module(checker)


class AllDotnetDockerContextTests(unittest.TestCase):
    def test_every_dotnet_image_is_checked(self):
        self.assertEqual(len(checker.project_specs(checker.load_images())), 16)
        checker.check()

    def test_missing_shared_copy_is_detectable_before_push(self):
        for path, shared in (
            ('services/ai/api/Dockerfile', 'services/shared/Import/PostgresImportLock.cs'),
            ('services/support/api/Dockerfile', 'services/shared/Cluster/DistributedSignalR.cs'),
            ('services/minecraft/api/Dockerfile', 'services/shared/Cluster/DistributedSignalR.cs'),
        ):
            with self.subTest(dockerfile=path), tempfile.TemporaryDirectory() as tmp:
                original = (ROOT / path).read_text(encoding='utf-8')
                directory = Path(shared).parent.as_posix()
                copy = f'COPY {directory} {directory}\n'
                self.assertIn(copy, original)
                broken = Path(tmp) / 'Dockerfile'
                broken.write_text(original.replace(copy, '', 1), encoding='utf-8')
                copied = checker.published_sources(broken, ROOT)
                self.assertNotIn(Path(shared), copied)
                self.assertIn(Path('services') / Path(path).parts[1] / 'api' /
                              next((ROOT / path).parent.glob('*.csproj')).name, copied)

    def test_multi_source_copy_preserves_stage_and_context_checks(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for name in ('helper.c', 'status.c', 'Program.cs', 'Example.csproj'):
                (root / name).touch()
            dockerfile = root / 'Dockerfile'
            text = (
                'FROM gcc AS sandbox\nWORKDIR /sandbox\nCOPY helper.c status.c ./\n'
                'FROM dotnet-sdk AS build\nWORKDIR /src\n'
                'COPY Program.cs Example.csproj ./\nRUN dotnet publish Example.csproj\n'
            )
            dockerfile.write_text(text, encoding='utf-8')
            self.assertEqual(checker.published_sources(dockerfile, root), {
                Path('Program.cs'), Path('Example.csproj'),
            })
            for broken in (
                text.replace('status.c', 'missing.c'),
                text.replace('status.c', '../outside.c'),
                text.replace('Example.csproj ./', 'Example.csproj output'),
            ):
                with self.subTest(dockerfile=broken):
                    dockerfile.write_text(broken, encoding='utf-8')
                    with self.assertRaises(AssertionError):
                        checker.published_sources(dockerfile, root)

    def test_local_build_outputs_do_not_become_container_source_inputs(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for relative in (
                'service/Program.cs',
                'service/Domain/Account.cs',
                'service/obj/Generated.cs',
                'service/bin/Debug/Generated.cs',
                'service/node_modules/package/Generated.cs',
            ):
                file = root / relative
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_text('// fixture\n', encoding='utf-8')
            dockerfile = root / 'Dockerfile'
            dockerfile.write_text(
                'FROM dotnet-sdk\nWORKDIR /src\nCOPY service service\n'
                'RUN dotnet publish service/Example.csproj\n', encoding='utf-8')
            self.assertEqual(checker.published_sources(dockerfile, root), {
                Path('service/Program.cs'), Path('service/Domain/Account.cs'),
            })


if __name__ == '__main__':
    unittest.main(verbosity=2)
