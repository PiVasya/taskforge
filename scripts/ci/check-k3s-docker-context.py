#!/usr/bin/env python3
"""Check C# build-stage sources in *every* .NET OCI image from the K3s inventory.

A successful host-side dotnet publish does not prove a Dockerfile copied external
Compile/ProjectReference inputs. This static check is run before any GHCR push.
It intentionally rejects unfamiliar Docker COPY syntax instead of silently skipping it.
"""
from __future__ import annotations

import importlib.util
import os
from pathlib import Path
import shlex
import sys
from xml.etree import ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]


def load_images(root: Path = ROOT):
    script = ROOT / 'scripts/ci/k3s-image-impact.py'
    spec = importlib.util.spec_from_file_location('taskforge_k3s_image_impact', script)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    module.validate(root)
    return module.IMAGES


def published_sources(dockerfile: Path, context: Path) -> set[Path]:
    """Return destinations relative to build WORKDIR for sources before dotnet publish.

    Every .NET Dockerfile in the inventory publishes under /src. FROM resets the
    prior stage's copied inputs; a sandbox stage cannot satisfy .NET references.
    """
    copies: set[Path] = set()
    workdir = None
    found_publish = False
    for original in dockerfile.read_text(encoding='utf-8').splitlines():
        line = original.strip()
        if not line or line.startswith('#'):
            continue
        if line.startswith('FROM '):
            copies.clear()
            workdir = None
        if line.startswith('WORKDIR '):
            workdir = line.removeprefix('WORKDIR ').strip()
        if line.startswith('RUN dotnet publish '):
            found_publish = True
            break
        if not line.startswith('COPY '):
            continue
        parts = shlex.split(line)
        if len(parts) < 3 or any(token.startswith('--') for token in parts[1:]):
            raise AssertionError(f'Unsupported pre-publish COPY in {dockerfile}: {line}')
        *sources, dest = parts[1:]
        if len(sources) > 1 and not dest.endswith('/'):
            raise AssertionError(f'Multi-source COPY requires a directory destination: {dockerfile}: {line}')
        for src in sources:
            if '*' in src or '$' in src or '*' in dest or '$' in dest:
                raise AssertionError(f'Variable/glob COPY requires explicit parser support: {dockerfile}: {line}')
            source = (context / src).resolve()
            if not source.exists() or not source.is_relative_to(context.resolve()):
                raise AssertionError(f'Docker COPY source is outside build context or missing: {dockerfile}: {src}')
            destination = Path(dest.lstrip('/'))
            if source.is_file():
                if dest.endswith('/') or dest in ('.', './'):
                    destination = destination / source.name
                copies.add(destination)
            else:
                for directory, children, files in os.walk(source):
                    children[:] = [name for name in children if name not in {
                        'bin', 'obj', '.git', 'node_modules', 'TestResults', 'coverage',
                    }]
                    for name in files:
                        file = Path(directory) / name
                        copies.add(destination / file.relative_to(source))
    if not found_publish or workdir != '/src':
        raise AssertionError(f'Unexpected .NET build stage in {dockerfile}: publish={found_publish}, WORKDIR={workdir}')
    return copies


def project_specs(images, root: Path = ROOT):
    result = []
    for image in images:
        dockerfile = root / image.file
        if 'RUN dotnet publish ' not in dockerfile.read_text(encoding='utf-8'):
            continue
        csprojs = sorted(dockerfile.parent.glob('*.csproj'))
        if len(csprojs) != 1:
            raise AssertionError(f'Expected exactly one project adjacent to {image.file}, found {csprojs}')
        result.append((image, csprojs[0]))
    return result


def check(root: Path = ROOT):
    images = load_images(root)
    specs = project_specs(images, root)
    if len(specs) != 16:
        raise AssertionError(f'Missing .NET coverage: only {len(specs)} / {len(images)} images inspected')
    for image, proj_path in specs:
        relative_project = proj_path.relative_to(root / image.context)
        copied = published_sources(root / image.file, root / image.context)
        if relative_project not in copied:
            raise AssertionError(f'{image.name}: Docker build omits project {relative_project}')
        # Explicit Compile/ProjectReference items need copying even when the
        # host-side build succeeds. We check the actual resolved source paths.
        model = ET.parse(proj_path).getroot()
        checked = 0
        for item in model.iter():
            if item.tag.split('}')[-1] not in {'Compile', 'ProjectReference'}:
                continue
            include = item.get('Include')
            if not include or '$(' in include or '%(' in include:
                raise AssertionError(f'{image.name}: unsupported project include: {include}')
            matches = sorted(proj_path.parent.glob(include))
            if not matches:
                raise AssertionError(f'{image.name}: missing project source: {include}')
            for path in matches:
                resolved = path.resolve()
                if not resolved.is_relative_to((root / image.context).resolve()):
                    raise AssertionError(f'{image.name}: source escapes build context: {include}')
                source_in_context = resolved.relative_to((root / image.context).resolve())
                if source_in_context not in copied:
                    raise AssertionError(f'{image.name}: Docker build omits {source_in_context} (Include={include})')
                checked += 1
        # Validate the implicit .NET glob and Program.cs too. These catch a
        # missing local project COPY even for projects with no external Include.
        project_dir = proj_path.parent.relative_to(root / image.context)
        source_count = 0
        for path in proj_path.parent.rglob('*.cs'):
            if {'bin', 'obj', 'tests'} & set(path.relative_to(proj_path.parent).parts):
                continue
            if path.relative_to(root / image.context) not in copied:
                raise AssertionError(f'{image.name}: Docker build omits local C# source {path}')
            source_count += 1
        if source_count == 0:
            raise AssertionError(f'{image.name}: no C# source files found')
        print(f'OK: {image.name}: {source_count} own .cs, {checked} external inputs')
    front_docker = (root / 'apps/web/Dockerfile').read_text(encoding='utf-8')
    if 'COPY . .' not in front_docker or 'RUN npm ci' not in front_docker:
        raise AssertionError('React build image must copy sources and npm ci')
    for f in ('apps/web/package.json', 'apps/web/package-lock.json'):
        if not (root / f).is_file():
            raise AssertionError(f'Missing frontend build dependency {f}')
    print(f'PASS: all {len(specs)} .NET Docker images checked; frontend context checked')


if __name__ == '__main__':
    try:
        check()
    except (AssertionError, OSError, ValueError, ET.ParseError) as error:
        print('FAIL:', error, file=sys.stderr)
        sys.exit(1)
