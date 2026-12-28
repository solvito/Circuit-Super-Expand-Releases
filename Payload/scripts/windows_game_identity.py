"""Give the owned Windows test copy a separate native Unity save identity.

The original Steam installation is never changed. Only the two serialized
PlayerSettings names may differ from the verified original game file.
"""
from __future__ import annotations

import copy
import hashlib
import json
import os
from pathlib import Path
import re
import uuid

RELATIVE = 'circuit-superstars_Data/globalgamemanagers'
COMPANY = 'CircuitSuperExpand.PrivateTests'
SESSION = re.compile(r'[A-Za-z0-9][A-Za-z0-9_-]{0,79}\Z', re.ASCII)


def _hash(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _session(value: str) -> str:
    if not isinstance(value, str) or not SESSION.fullmatch(value):
        raise ValueError('Invalid private test session identity.')
    return value


def _owned(root: Path, path: Path) -> Path:
    root, path = Path(root).absolute(), Path(path).absolute()
    if root.resolve() != root or not path.is_relative_to(root):
        raise ValueError('Identity path is outside the owned workspace.')
    current = path
    while True:
        if current.is_symlink() or getattr(current, 'is_junction', lambda: False)():
            raise ValueError('Linked identity paths are not permitted.')
        if current == root:
            break
        current = current.parent
    if path.resolve() != path:
        raise ValueError('Identity path is not canonical.')
    return path


def _paths(root: Path, target: Path):
    root = _owned(root, root)
    target = _owned(root, target)
    if target == root:
        raise ValueError('The test game must have its own directory.')
    return (root, target, _owned(root, target / RELATIVE),
            _owned(root, root / 'build/windows-game-identity.json'),
            _owned(root, root / 'build/windows-game-original/globalgamemanagers'))


def _baseline(root: Path) -> tuple[dict, dict]:
    path = _owned(root, root / 'reference/baseline/game-files.json')
    baseline = json.loads(path.read_text(encoding='utf-8'))
    rows = [row for row in baseline['files'] if row.get('path') == RELATIVE]
    if len(rows) != 1 or not isinstance(rows[0].get('size'), int):
        raise ValueError('The original PlayerSettings baseline is unavailable.')
    return baseline, rows[0]


def _original(data: bytes, row: dict) -> None:
    if len(data) != row['size'] or _hash(data) != row['sha256']:
        raise ValueError('Original PlayerSettings bytes do not match the baseline.')


def _objects(data: bytes):
    import UnityPy
    from UnityPy.files.SerializedFile import SerializedFile
    environment = UnityPy.load(data)
    files = list(environment.files.values())
    if len(files) != 1 or not isinstance(files[0], SerializedFile):
        raise ValueError('Expected one unbundled Unity settings file.')
    objects = {obj.path_id: obj for obj in environment.objects}
    if len(objects) != len(list(environment.objects)):
        raise ValueError('Duplicate Unity object IDs.')
    settings = [obj for obj in objects.values() if obj.type.name == 'PlayerSettings']
    if len(settings) != 1:
        raise ValueError('Expected exactly one PlayerSettings object.')
    return files[0], objects, settings[0]


def _validate_patch(original: bytes, patched: bytes, company: str, product: str) -> None:
    source_file, source, source_settings = _objects(original)
    result_file, result, result_settings = _objects(patched)
    if (source.keys() != result.keys()
            or source_settings.path_id != result_settings.path_id
            or source_file.unity_version != result_file.unity_version
            or source_file.target_platform != result_file.target_platform):
        raise ValueError('Unity settings object inventory or file identity changed.')
    # Serialized-file offsets and padding may change during serialization; every
    # semantic header/type/reference field must remain identical.
    for field in ('_enable_type_tree', 'types', 'script_types', 'externals',
                  'unknown', '_m_target_platform', 'big_id_enabled', 'ref_types',
                  'userInformation'):
        if getattr(source_file, field) != getattr(result_file, field):
            raise ValueError('Unity settings type or external-reference metadata changed.')
    for field in ('version', 'endian', 'reserved'):
        if getattr(source_file.header, field) != getattr(result_file.header, field):
            raise ValueError('Unity settings serialization version changed.')
    expected = copy.deepcopy(source_settings.read_typetree())
    expected['companyName'], expected['productName'] = company, product
    if result_settings.read_typetree() != expected:
        raise ValueError('PlayerSettings changed beyond the two isolation names.')
    for object_id, obj in source.items():
        other = result[object_id]
        if obj.type_id != other.type_id or obj.type.name != other.type.name:
            raise ValueError('Unity settings object type inventory changed.')
        if object_id != source_settings.path_id and obj.get_raw_data() != other.get_raw_data():
            raise ValueError('An unrelated Unity settings object changed.')


def _patch(original: bytes, session: str) -> bytes:
    file, _, settings = _objects(original)
    tree = settings.read_typetree()
    tree['companyName'], tree['productName'] = COMPANY, 'CircuitSuperstars-' + _session(session)
    settings.save_typetree(tree)
    patched = file.save()
    _validate_patch(original, patched, tree['companyName'], tree['productName'])
    return patched


def _atomic(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    try:
        with temporary.open('xb') as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


def _check_receipt(receipt: dict, target: Path, row: dict) -> tuple[str, str]:
    session = _session(receipt.get('session'))
    product = 'CircuitSuperstars-' + session
    if (receipt.get('schemaVersion') != 1 or receipt.get('target') != str(target)
            or receipt.get('path') != RELATIVE or receipt.get('originalSha256') != row['sha256']
            or receipt.get('originalSize') != row['size']
            or receipt.get('companyName') != COMPANY or receipt.get('productName') != product
            or receipt.get('state') not in ('prepared', 'configured')
            or not re.fullmatch(r'[0-9a-f]{64}', str(receipt.get('patchedSha256', '')))):
        raise ValueError('Private game identity receipt does not match this test copy.')
    return session, product


def allowed_override(root: Path, target: Path, baseline: dict, row: dict) -> bool:
    """Permit only the exact, receipted and semantically checked identity change."""
    if row.get('path') != RELATIVE:
        return False
    try:
        return _allowed_override(root, target, baseline, row)
    except (OSError, KeyError, TypeError, AttributeError) as error:
        raise ValueError('Private game identity evidence is missing or invalid.') from error


def _allowed_override(root: Path, target: Path, baseline: dict, row: dict) -> bool:
    root, target, game_file, receipt_path, original_path = _paths(root, target)
    canonical, canonical_row = _baseline(root)
    if (row != canonical_row or baseline.get('steamBuildId') != canonical.get('steamBuildId')
            or baseline.get('gameDirectory') != canonical.get('gameDirectory')):
        raise ValueError('PlayerSettings override does not match the canonical baseline.')
    receipt = json.loads(receipt_path.read_text(encoding='utf-8'))
    _, product = _check_receipt(receipt, target, row)
    original, current = original_path.read_bytes(), game_file.read_bytes()
    _original(original, row)
    if (receipt['state'] != 'configured' or _hash(current) != receipt['patchedSha256']
            or len(current) != receipt.get('patchedSize')):
        raise ValueError('Private game identity is changed, incomplete, or missing.')
    _validate_patch(original, current, COMPANY, product)
    return True


def configure(root: Path, target: Path, session_id: str) -> dict:
    """Stage a new identity from the preserved original and record its exact bytes."""
    session_id = _session(session_id)
    root, target, game_file, receipt_path, original_path = _paths(root, target)
    baseline, row = _baseline(root)
    if target.resolve() == Path(baseline['gameDirectory']).resolve():
        raise ValueError('The original Steam installation cannot be configured as a test copy.')
    lock_path = _owned(root, root / 'build/windows-game-identity.lock')
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    try:
        lock = os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    except FileExistsError as error:
        raise ValueError('Another identity operation is active; preserve its recovery files.') from error
    try:
        os.close(lock)
        current = game_file.read_bytes()
        previous = json.loads(receipt_path.read_text(encoding='utf-8')) if receipt_path.exists() else None
        if previous is not None:
            _, previous_product = _check_receipt(previous, target, row)
        if original_path.exists():
            original = original_path.read_bytes()
        elif _hash(current) == row['sha256']:
            original = current
        elif previous is not None:
            source = Path(baseline['gameDirectory']) / RELATIVE
            if source.is_symlink() or source.resolve() != source.absolute():
                raise ValueError('Original Steam settings source is linked.')
            original = source.read_bytes()
        else:
            raise ValueError('Preserved unknown changes to the test game settings.')
        _original(original, row)
        if _hash(current) != row['sha256']:
            if (previous is None or _hash(current) != previous['patchedSha256']
                    or len(current) != previous.get('patchedSize')):
                raise ValueError('Preserved changed or unreceipted test game settings.')
            _validate_patch(original, current, COMPANY, previous_product)
        patched = _patch(original, session_id)
        receipt = {'schemaVersion': 1, 'target': str(target), 'path': RELATIVE,
                   'session': session_id, 'companyName': COMPANY,
                   'productName': 'CircuitSuperstars-' + session_id,
                   'originalSha256': row['sha256'], 'originalSize': row['size'],
                   'patchedSha256': _hash(patched), 'patchedSize': len(patched),
                   'state': 'prepared'}
        if not original_path.exists():
            _atomic(original_path, original)
        # Journal first: a process interruption preserves the exact intended hashes.
        _atomic(receipt_path, (json.dumps(receipt, indent=2) + '\n').encode('utf-8'))
        if game_file.read_bytes() != current:
            raise ValueError('Test game settings changed during identity preparation.')
        _atomic(game_file, patched)
        receipt['state'] = 'configured'
        _atomic(receipt_path, (json.dumps(receipt, indent=2) + '\n').encode('utf-8'))
        allowed_override(root, target, baseline, row)
        return receipt
    finally:
        lock_path.unlink(missing_ok=True)
