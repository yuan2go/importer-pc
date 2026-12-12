"""Release-only contract preflight. No device, customer directory or mock verifier."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'src/Ipc.Assembly/bin/Release/net10.0/Ipc.Assembly.dll'
FIXTURE = ROOT / 'tests/Ipc.Application.Verification/bin/Release/net10.0/Ipc.Application.Verification.dll'
ANALYZER = ROOT / 'scripts/stability-qualification.py'


def run(*args, env=None):
    return subprocess.run(args, cwd=ROOT, env=env, capture_output=True, encoding='utf-8-sig', timeout=45)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def inventory(folder):
    return {p.relative_to(folder): (digest(p), p.stat().st_mtime_ns) if p.is_file() else None
            for p in folder.rglob('*')}


class QualificationCliContract_EndToEnd(unittest.TestCase):
    def test_release_analyze(self):
        self.assertTrue(APP.is_file() and FIXTURE.is_file(), 'Build the Release CLI and Application verification first')
        source = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
        with tempfile.TemporaryDirectory(prefix='qc-') as work:
            root = Path(work)
            fixture = run('dotnet', FIXTURE, ROOT, '--qualification-evidence',
                          env=dict(os.environ, TEMP=work, TMP=work, IPC_VERIFICATION_WITHOUT_VENDOR_RUNTIME='1'))
            self.assertEqual(fixture.returncode, 0, fixture.stdout + fixture.stderr)
            line, = [s for s in fixture.stdout.splitlines() if s.startswith('EVIDENCE ')]
            data = json.loads(line.removeprefix('EVIDENCE '))
            original = Path(data['Database'])
            identity = dict(RuntimeId=data['RuntimeId'], SourceCommit=source)
            samples = [dict(Normal=True, CollectedAt=data[key], ElapsedSeconds=elapsed,
                            Progress=dict(RuntimeId=data['RuntimeId'], Counter=i))
                       for i, (key, elapsed) in enumerate([('Start', 0), ('End', data['Seconds'])])]
            collection = dict(**identity, Status='SMOKE_ONLY', Samples=2, ActualNormalSeconds=data['Seconds'],
                              NormalStart=data['Start'], NormalEnd=data['End'],
                              FirstNormal=samples[0]['Progress'], LastNormal=samples[1]['Progress'])
            evidence = root / 'collection'
            evidence.mkdir()
            (evidence / 'samples.jsonl').write_text(''.join(json.dumps(s) + '\n' for s in samples), encoding='utf-8')

            def analyze(case):
                station = dict(identity, VerifierSha256=digest(APP))
                if case == 'other-binary':
                    station['VerifierSha256'] = '0' * 64
                (evidence / 'identity.json').write_text(json.dumps(station), encoding='utf-8')
                (evidence / 'collection.json').write_text(json.dumps(collection), encoding='utf-8')
                folder = root / case
                folder.mkdir()
                db = folder / original.name
                shutil.copyfile(original, db)
                recovery = Path(str(db) + '.recovery')
                shutil.copytree(str(original) + '.recovery', recovery)
                marker = recovery / 'COMPLETED.json'
                manifest = json.loads(marker.read_bytes())
                raw, = (recovery / 'receipts').glob('*.json')
                if case == 'missing':
                    raw.unlink()
                elif case == 'missing-marker':
                    marker.unlink()
                elif case == 'malformed':
                    marker.write_bytes(b'{')
                elif case == 'hash':
                    raw.write_bytes(raw.read_bytes() + b' ')
                elif case == 'database-hash':
                    with db.open('ab') as stream:
                        stream.write(b'changed')
                elif case == 'omitted-original':
                    del manifest['Files']['receipts/' + raw.name]
                    raw.unlink()
                    marker.write_text(json.dumps(manifest), encoding='utf-8')
                elif case == 'schema':
                    with sqlite3.connect(db) as connection:
                        connection.execute('CREATE TABLE unexpected(id TEXT)')
                    connection.close()
                    manifest['DatabaseHash'] = digest(db)
                    marker.write_text(json.dumps(manifest), encoding='utf-8')
                elif case in ('wal', 'shm', 'journal'):
                    Path(str(db) + '-' + case).write_bytes(b'not an offline set')
                elif case == 'other-source':
                    for name, value in [('identity', station), ('collection', collection)]:
                        (evidence / (name + '.json')).write_text(json.dumps(dict(value, SourceCommit='0' * 40)), encoding='utf-8')
                out = root / ('output-' + case)
                out.mkdir()
                before = inventory(folder)
                result = run(sys.executable, '-B', '-X', 'utf8', ANALYZER, 'analyze', '--collection', evidence,
                             '--database', db, '--verifier', APP, '--output', out / 'report.json')
                self.assertEqual(before, inventory(folder), 'Verifier changed originals or created SQLite sidecars')
                if case == 'valid':
                    self.assertEqual(result.returncode, 0, result.stderr)
                    report = json.loads((out / 'report.json').read_bytes())
                    self.assertEqual(report, json.loads(result.stdout))
                    self.assertEqual(report['Status'], 'ANALYZED_REVIEW_REQUIRED')
                    self.assertEqual(report['CollectionStatus'], 'SMOKE_ONLY')
                    self.assertTrue(report['Qualification'].startswith('NOT_GRANTED'))
                    self.assertEqual(report['Backup']['DatabaseSha256'], digest(db))
                    self.assertEqual(report['Backup']['ManifestSha256'], digest(marker))
                    self.assertEqual(report['Backup']['SourceCommit'], source)
                    self.assertEqual(report['Backup']['VerifierSha256'], digest(APP))
                    self.assertEqual(report['Backup']['DatabaseVersion'], 14)
                    self.assertEqual(report['SendAttemptsInWindow'], 1)
                    self.assertEqual(report['BusinessEventsInWindow']['RawReceiptsDurable'], 1)
                    print('PASS QualificationCliContract_EndToEnd valid', report['Backup']['Status'], report['Status'])
                else:
                    self.assertNotEqual(result.returncode, 0, case)
                    reason = {'other-source': 'SourceCommit', 'other-binary': 'VerifierSha256'}.get(case, 'BackupRefused')
                    self.assertIn(reason, result.stderr)
                    self.assertEqual(list(out.iterdir()), [], case)
                    print('PASS QualificationCliContract_EndToEnd', case, reason, 'exit', result.returncode)

            analyze('valid')
            unsupported = run('dotnet', APP, '--action', 'unsupported-qualification-action', '--file', original)
            self.assertEqual(unsupported.returncode, 2)
            self.assertEqual(json.loads(unsupported.stderr)['Status'], 'UnsupportedAction')
            self.assertIn('Unsupported parcel maintenance action', unsupported.stderr)
            print('PASS QualificationCliContract_EndToEnd unsupported exit', unsupported.returncode)
            for case in ('missing', 'missing-marker', 'malformed', 'hash', 'database-hash', 'omitted-original',
                         'schema', 'wal', 'shm', 'journal', 'other-source', 'other-binary'):
                with self.subTest(case=case):
                    analyze(case)


if __name__ == '__main__':
    unittest.main()
