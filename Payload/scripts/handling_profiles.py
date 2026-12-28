"""Standalone handling profiles, signed adjustments and installed vanilla catalogue.

This module never writes game assets or saves. Active profiles and their history
live under build/handling; the game launcher snapshots the active JSON per run.
"""
from __future__ import annotations

from contextlib import ExitStack
import hashlib
import json
import math
from pathlib import Path
import uuid

import standalone_game as game

ROOT = Path(__file__).resolve().parents[1]
MAX_PROFILE_BYTES = 256 * 1024


def vanilla_profile():
    return {'schemaVersion': 1, 'global': {}, 'cars': {}}


def canonical_bytes(profile):
    return json.dumps(profile, sort_keys=True, separators=(',', ':'),
                      ensure_ascii=True, allow_nan=False).encode('utf-8')


def profile_hash(profile):
    return hashlib.sha256(canonical_bytes(profile)).hexdigest()


def schema_path(root=ROOT):
    return game.owned(root, Path(root) / 'handling/fields.json')


def active_path(root=ROOT):
    return game.owned(root, Path(root) / 'build/handling/active.json')


def load_schema(root=ROOT):
    value = game.read(schema_path(root))
    if value.get('schemaVersion') != 1 or not isinstance(value.get('fields'), list):
        raise ValueError('Unsupported handling field schema. Rebuild the handling editor.')
    keys = [f.get('key') for f in value['fields']]
    if not keys or len(set(keys)) != len(keys) or any(not isinstance(k, str) for k in keys):
        raise ValueError('Handling field schema contains missing or duplicate keys.')
    return value


def load_catalogue(root=ROOT):
    path = game.owned(root, Path(root) / 'handling/catalogue.json')
    value = game.read(path)
    if value.get('schemaVersion') != 1 or not isinstance(value.get('cars'), list):
        raise ValueError('Unsupported vanilla car catalogue. Refresh the handling catalogue.')
    if value.get('fieldsSha256') != game.digest(schema_path(root)):
        raise ValueError('Handling catalogue and field schema differ. Refresh the catalogue before editing.')
    car_ids = [car.get('id') for car in value['cars']]
    if not car_ids or len(set(car_ids)) != len(car_ids):
        raise ValueError('Vanilla car catalogue has missing or duplicate car identities.')
    return value


def effective_value(field, vanilla, global_percent=0, car_percent=0):
    """Match runtime's percentage composition, including native endpoint controls."""
    if global_percent == 0 and car_percent == 0:
        return vanilla  # exact vanilla, even outside an editing bound
    factor = (1 + global_percent / 100) * (1 + car_percent / 100)
    mode = field.get('mode', 'scale')
    if mode == 'scale':
        result = vanilla * factor
    elif mode == 'loss':
        result = 1 - (1 - vanilla) * factor
    elif mode == 'offset':
        result = vanilla + field.get('reference', 1) * (global_percent + car_percent) / 100
    else:
        raise ValueError('Unknown handling adjustment mode: ' + str(mode))
    minimum = field.get('minValue', float('-inf'))
    maximum = field.get('maxValue', float('inf'))
    return min(maximum, max(minimum, result))


def validate_profile(payload, root=ROOT):
    if (not isinstance(payload, dict) or set(payload) != {'schemaVersion', 'global', 'cars'}
            or type(payload.get('schemaVersion')) is not int or payload['schemaVersion'] != 1
            or not isinstance(payload.get('global'), dict) or not isinstance(payload.get('cars'), dict)):
        raise ValueError('Profile must contain schemaVersion 1, global settings and per-car settings.')
    # A missing/all-empty profile is valid even in minimal launcher test fixtures.
    if not payload['global'] and not payload['cars']:
        return vanilla_profile()
    fields = {f['key']: f for f in load_schema(root)['fields']}
    cars = {c['id']: c for c in load_catalogue(root)['cars']}

    def settings(value):
        if not isinstance(value, dict):
            raise ValueError('Each settings scope must be an object of percentage adjustments.')
        result = {}
        for key, percent in value.items():
            if key not in fields:
                raise ValueError('Unknown handling setting: ' + str(key))
            f = fields[key]
            if type(percent) not in (int, float) or not math.isfinite(percent):
                raise ValueError(f['label'] + ' must be a finite percentage.')
            if not f['minPercent'] <= percent <= f['maxPercent']:
                raise ValueError(f"{f['label']} must be between {f['minPercent']}% and +{f['maxPercent']}%.")
            if percent:
                result[key] = int(percent) if float(percent).is_integer() else percent
        return result

    result = {'schemaVersion': 1, 'global': settings(payload['global']), 'cars': {}}
    for car_id, values in payload['cars'].items():
        if car_id not in cars:
            raise ValueError('Unknown game car: ' + str(car_id))
        values = settings(values)
        if values:
            result['cars'][car_id] = values
    if len(canonical_bytes(result)) > MAX_PROFILE_BYTES:
        raise ValueError('Handling profile is too large.')
    # Check all real baselines, rather than accepting a combination that can
    # produce a nonfinite native value after global/per-car composition.
    for car_id, car in cars.items():
        local = result['cars'].get(car_id, {})
        resolved = {}
        for key, field in fields.items():
            if key not in car['vanilla']:
                raise ValueError(f'Vanilla catalogue lacks {key} for {car_id}.')
            value = effective_value(field, car['vanilla'][key], result['global'].get(key, 0), local.get(key, 0))
            if not math.isfinite(value):
                raise ValueError('Handling combination produced a nonfinite value: ' + key)
            resolved[key] = value
        # Runtime rejects invalid RPM ranges too; keep the editor actionable.
        min_key = next((k for k, f in fields.items() if f.get('component') == 'motor' and f.get('path') == 'minRPM'), None)
        max_key = next((k for k, f in fields.items() if f.get('component') == 'motor' and f.get('path') == 'maxRPM'), None)
        if min_key and max_key and resolved[min_key] >= resolved[max_key]:
            raise ValueError(f'Minimum RPM must remain below maximum RPM for {car["name"]}.')
    return result


def read_profile(path, root=ROOT):
    path = game.ordinary(path)
    if path.stat().st_size > MAX_PROFILE_BYTES:
        raise ValueError('Handling profile is too large.')
    def unique_object(pairs):
        value = {}
        for key, item in pairs:
            if key in value:
                raise ValueError('Duplicate handling profile property: ' + key)
            value[key] = item
        return value
    value = json.loads(path.read_text(encoding='utf-8-sig'), object_pairs_hook=unique_object)
    return validate_profile(value, root)


def load_active(root=ROOT):
    path = active_path(root)
    return read_profile(path, root) if path.exists() else vanilla_profile()


def installation_directories(root=ROOT):
    main = game.base(root)
    result = [main]
    instances = main / 'instances'
    if instances.is_dir():
        result.extend(game.owned(root, p) for p in sorted(instances.iterdir()) if p.is_dir())
    return result


def running_games(root=ROOT):
    result = []
    for directory in installation_directories(root):
        runs = directory / 'runs'
        if not runs.is_dir():
            continue
        expected = directory / 'game' / game.EXE
        for receipt in runs.glob('*/launch.json'):
            try:
                row = game.read(receipt)
                if row.get('status') == 'running' and game.process_image(row.get('pid')) == expected:
                    result.append({'pid': row['pid'], 'instance': directory.name, 'runId': receipt.parent.name})
            except (OSError, ValueError, KeyError, TypeError):
                continue
    return result


def running_status(root=ROOT):
    running = running_games(root)
    busy = False
    for directory in installation_directories(root):
        try:
            with game.lock(root, directory / 'installation.lock'):
                pass
        except ValueError:
            busy = True
    return {'running': bool(running) or busy, 'games': running, 'installationBusy': busy}


def apply_profile(payload, root=ROOT):
    root = game.ordinary(root)
    profile = validate_profile(payload, root)
    with ExitStack() as stack:
        # Shared active settings affect every named instance and hidden server.
        stack.enter_context(game.lock(root, Path(root) / 'build/handling/profile.lock'))
        for directory in installation_directories(root):
            stack.enter_context(game.lock(root, directory / 'installation.lock'))
        if running_games(root):
            raise ValueError('Close the standalone game and its private race server before applying handling values.')
        path = active_path(root)
        if path.exists():
            history = game.owned(root, path.parent / 'history' / (uuid.uuid4().hex + '.json'))
            # Preserve exact prior bytes, including a malformed hand-edited file
            # that Reset to vanilla must be able to recover from.
            game.copy_verified(path, history, game.digest(path), path.stat().st_size)
        game.write(path, profile)
    return {'active': profile, 'activeSha256': profile_hash(profile), 'applied': True}


def state(root=ROOT):
    schema = load_schema(root)
    catalogue = load_catalogue(root)
    active = load_active(root)
    return {'schemaVersion': 1, 'fields': schema['fields'], 'cars': catalogue['cars'],
            'active': active, 'activeSha256': profile_hash(active), 'status': running_status(root),
            'activePath': str(active_path(root)), 'vanilla': not active['global'] and not active['cars']}


def refresh_catalogue(root=ROOT):
    """Extract actual serialized values through native descriptor/component pointers."""
    import UnityPy
    root = game.ordinary(root)
    fields = load_schema(root)['fields']
    data = root / 'build/standalone/game/circuit-superstars_Data'
    bundles = data / 'StreamingAssets/aa/StandaloneWindows64'
    _, baseline_rows, _ = game.baseline(root)
    paths = [bundles / 'vehicle_assets_all.bundle', bundles / 'gameobj_assets_all.bundle', data / 'Managed/Assembly-CSharp.dll']
    sources = []
    for path in paths:
        rel = path.relative_to(data.parent).as_posix()
        actual = game.digest(path)
        if actual != baseline_rows[rel]['sha256']:
            raise ValueError('Vanilla handling source differs from original baseline: ' + str(path))
        sources.append({'path': path.relative_to(root).as_posix(), 'sha256': actual})
    objects, files = {}, {}
    for path in paths[:2]:
        env = UnityPy.load(path.read_bytes())
        for obj in env.objects:
            files[obj.assets_file.name.casefold()] = obj.assets_file
            objects[(obj.assets_file.name.casefold(), obj.path_id)] = obj

    def resolve(owner, pointer):
        file_id, path_id = pointer['m_FileID'], pointer['m_PathID']
        file_name = owner.assets_file.name
        if file_id:
            file_name = owner.assets_file.externals[file_id - 1].path.replace('\\', '/').split('/')[-1]
        try:
            return objects[(file_name.casefold(), path_id)]
        except KeyError as error:
            raise ValueError('Unresolved native car asset reference: ' + str(pointer)) from error

    decoded = {}

    def tree(obj):
        key = (obj.assets_file.name.casefold(), obj.path_id)
        if key not in decoded:
            decoded[key] = obj.read_typetree()
        return decoded[key]

    cars = []
    for descriptor in objects.values():
        if descriptor.type.name != 'MonoBehaviour':
            continue
        d = tree(descriptor)
        if 'vehiclePrefab' not in d:
            continue
        prefab = resolve(descriptor, d['vehiclePrefab'])
        p = tree(prefab)
        components = [resolve(prefab, item['component']) for item in p['m_Component']]
        pipeline = next((obj for obj in components if obj.type.name == 'MonoBehaviour' and 'wheelsSetup' in tree(obj)), None)
        if pipeline is None:
            raise ValueError('Car prefab lacks its native automobile pipeline: ' + d['m_Name'])
        pipeline_data = tree(pipeline)
        component_data = {}
        for name in ['motor', 'brakes', 'steering', 'wheelsSetup', 'centerOfMass']:
            component_data[name] = tree(resolve(pipeline, pipeline_data[name]))
        component_data['rigidbody'] = tree(resolve(pipeline, pipeline_data['cachedRigidbody']))
        condition = resolve(pipeline, pipeline_data['condition'])
        component_data['wear'] = tree(resolve(condition, tree(condition)['damageAndWearData']))
        vanilla = {}
        for field in fields:
            if field['component'] == 'custom':
                native = field.get('vanilla', 0.0)
            else:
                native = component_data[field['component']]
                path = field['path']
                if field['component'] == 'rigidbody':
                    path = {'mass': 'm_Mass', 'drag': 'm_Drag', 'angularDrag': 'm_AngularDrag'}.get(path, path)
                for part in path.split('.'):
                    if part not in native:
                        raise ValueError(f'Native field {field["component"]}.{path} absent for {d["m_Name"]}.')
                    native = native[part]
            if type(native) not in (int, float) or not math.isfinite(native):
                raise ValueError('Native handling field is not finite numeric: ' + field['key'])
            vanilla[field['key']] = native
        cars.append({'id': d['m_Name'], 'name': d['displayName']['text'], 'prefab': p['m_Name'],
                     'sortPriority': d['sortPriority'], 'vanilla': vanilla,
                     'descriptorSource': {'file': descriptor.assets_file.name, 'pathId': descriptor.path_id}})
    if not cars:
        raise ValueError('No native vehicle descriptors were found.')
    catalogue = {'schemaVersion': 1, 'generatedUtc': game.utcnow(), 'unityPyVersion': UnityPy.__version__,
                 'fieldsSha256': game.digest(schema_path(root)), 'sources': sources,
                 'cars': sorted(cars, key=lambda row: (row['sortPriority'], row['name']))}
    game.write(game.owned(root, root / 'handling/catalogue.json'), catalogue)
    return catalogue
