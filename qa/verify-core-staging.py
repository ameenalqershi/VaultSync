"""Disposable CI-only qualification of the existing executable Core admission guard."""
import importlib.util
import json
import stat
import sys
from pathlib import Path
from unittest.mock import patch

root = Path(sys.argv[1]).resolve(strict=True)
commit = sys.argv[2]
evidence = Path(sys.argv[3])
if root.parent != Path(__import__('os').environ['RUNNER_TEMP']).resolve() or root.name != 'core-staging':
    raise RuntimeError('expected isolated runner directory')
repo = Path.cwd()
spec = importlib.util.spec_from_file_location('media', repo / 'scripts/stage_recovery_host.py')
media = importlib.util.module_from_spec(spec)
spec.loader.exec_module(media)
worker = media.worker
app, source, host, controller = [root / n for n in ('UI', 'DiskWorker', 'RecoveryHost', 'RecoveryController')]
launcher = root / 'recovery-controller-launch'
display = root / 'recovery-display-launch'
systemd, xorg = root / 'systemd', root / 'Xorg'
records = []

def reject(action, module, output, core, label, bit):
    original = stat.S_IMODE(core.stat().st_mode)
    assert not original & 0o111
    digest = worker.digest(core)
    core.chmod(original | bit)
    try:
        with patch.object(module, 'read_identity', side_effect=AssertionError('identity probe reached')) as probe:
            try:
                action()
            except ValueError as exc:
                assert str(exc) == 'Core assembly must not be executable', str(exc)
            else:
                raise AssertionError('invalid mode accepted')
            probe.assert_not_called()
        assert not output.exists()
        assert worker.digest(core) == digest
        assert stat.S_IMODE(core.stat().st_mode) == original | bit
        records.append({'case': label, 'execute_bit': oct(bit), 'result': 'refused_before_probe_or_output'})
    finally:
        core.chmod(original)

for directory in (app, source):
    for bit in (0o100, 0o010, 0o001, 0o111):
        reject(lambda: worker.stage(source, app, commit), worker, app / 'DiskWorker',
               directory / 'VaultSync.Core.dll', 'desktop/' + directory.name, bit)
        assert not list(app.glob('.worker-build-*'))

count = worker.stage(source, app, commit)
reader = app / 'DiskWorker'
manifest = reader / 'worker.installation.json'
original_manifest = manifest.read_bytes()
assert json.loads(original_manifest)['sourceCommit'] == commit
records.append({'case': 'desktop/positive', 'files': count, 'result': 'staged'})

for mode in ('headless', 'graphical', 'capture'):
    extra = (display, xorg) if mode == 'graphical' else (None, None)
    output = root / ('installation-' + mode)
    action = lambda: media.stage(host, controller, reader, launcher, systemd,
                                  output, commit, 'en', mode, *extra)
    for directory in (host, controller, reader):
        for bit in (0o100, 0o010, 0o001, 0o111):
            try:
                if directory == reader:
                    value = json.loads(original_manifest)
                    next(r for r in value['files'] if r['name'] == 'VaultSync.Core.dll')['executable'] = True
                    manifest.write_text(json.dumps(value))
                reject(action, worker, output, directory / 'VaultSync.Core.dll', mode + '/' + directory.name, bit)
            finally:
                manifest.write_bytes(original_manifest)
    count = action()
    receipt = json.loads((output / media.MANIFEST).read_bytes())
    assert receipt['sourceCommit'] == commit and receipt['controllerMode'] == mode
    assert count == len(receipt['files'])
    for record in receipt['files']:
        target = output / record['path']
        assert worker.digest(target) == record['sha256']
        assert bool(target.stat().st_mode & 0o111) == record['executable']
    assert (output / 'host/DiskWorker/worker.installation.json').read_bytes() == original_manifest
    records.append({'case': mode + '/positive', 'files': count, 'result': 'staged'})

assert sum(r['result'] == 'refused_before_probe_or_output' for r in records) == 44
assert sum(r['result'] == 'staged' for r in records) == 4
evidence.write_text(json.dumps({'source': commit, 'cases': records}, indent=2) + '\n')
print('44 invalid mode refusals and 4 positive actual staging controls passed')
