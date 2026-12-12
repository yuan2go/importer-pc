"""Plan Industrial core from the checked-out Git diff and verify its final results."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys


ROOT = Path(__file__).resolve().parents[1]
DESKTOPS = ['Sportmaster']
ROOT_GUIDES = {'AGENTS.md', 'README.md', 'CHANGELOG.md'}

# Short, deterministic regression contracts only. Never start a field collector.
SHORT_SUITES = {'test_dual_camera_performance.py': 25, 'test_stability_qualification.py': 10,
                'test_qualification_cli_contract.py': 1}
SHORT_SELECTORS = {'--dual-camera-performance': ('PASS PERF33 ', 21),
                   '--win11-stability': ('PASS STABILITY01', 49)}


def check_short_result(name, code, output):
    lines = output.splitlines()
    if code or any(line.startswith('FAIL ') for line in lines):
        raise ValueError(f'{name}: verification failed, exit={code}')
    if name in SHORT_SELECTORS:
        prefix, expected = SHORT_SELECTORS[name]
        passed = [line for line in lines if line.startswith('PASS ')]
        if len(passed) != expected or any(not line.startswith(prefix) for line in passed):
            raise ValueError(f'{name}: expected {expected} matching results, got {len(passed)}')
        if name == '--win11-stability' and not passed[-1].startswith('PASS STABILITY01 COMPLETE;'):
            raise ValueError('Missing stability completion evidence')
    else:
        expected = SHORT_SUITES[name]
        if re.findall(r'^Ran (\d+) tests? in ', output, re.MULTILINE) != [str(expected)] or 'OK' not in lines:
            raise ValueError(f'{name}: expected {expected} successful tests without skips')
        if name == 'test_qualification_cli_contract.py':
            cases = [line for line in lines if line.startswith('PASS QualificationCliContract_EndToEnd ')]
            if (len(cases) != 14 or len({line.split()[2] for line in cases}) != 14 or
                    'PASS QualificationCliContract_EndToEnd valid BackupVerified ANALYZED_REVIEW_REQUIRED' not in cases or
                    'PASS QualificationCliContract_EndToEnd unsupported exit 2' not in cases):
                raise ValueError('Incomplete Release CLI contract matrix')


def qualification_preflight():
    verification = ROOT / 'tests/Ipc.Application.Verification/bin/Release/net10.0/Ipc.Application.Verification.dll'
    for name in (*SHORT_SUITES, *SHORT_SELECTORS):
        args = ([sys.executable, '-B', '-X', 'utf8', '-m', 'unittest', 'discover', '-s', 'scripts', '-p', name, '-v']
                if name in SHORT_SUITES else ['dotnet', str(verification), str(ROOT), name])
        result = subprocess.run(args, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                encoding='utf-8-sig', timeout=200)
        print(result.stdout, flush=True)
        check_short_result(name, result.returncode, result.stdout)
        print(f'PASS short regression {name} exit={result.returncode}', flush=True)
    print('SHORT_ONLY: 24/72 h field qualification NOT_GRANTED')


def changed_paths(root, event_name, event):
    if event_name == 'pull_request':
        base = event['pull_request']['base']['sha']
    elif event_name == 'push':
        base = event['before']
    else:
        return None
    if not base or set(base) == {'0'}:
        return None
    try:
        # Both sides of moves/deletions matter; no hosting API page/file limit.
        result = subprocess.run(
            ['git', 'diff', '--name-only', '--no-renames', '-z', base, 'HEAD', '--'],
            cwd=root, check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    except subprocess.CalledProcessError:
        return None  # A missing push base must request full verification, never skip it.
    return [name.decode('utf-8') for name in result.stdout.split(b'\0') if name]


def plan(paths, scope=None):
    core = False
    desktops = []
    branches = False
    printing = False
    if scope is not None:
        if scope not in {'regression', 'branches', 'print', 'all'}:
            raise ValueError(f'Unknown Industrial core scope: {scope}')
        core = scope in {'regression', 'all'}
        desktops = DESKTOPS.copy() if core else []
        branches = scope in {'branches', 'all'}
        printing = scope in {'print', 'all'}
        reason = f'Manual scope: {scope}'
    elif paths is None:
        core, desktops = True, DESKTOPS.copy()
        reason = 'Git comparison unavailable: full regression'
    else:
        for path in paths:
            # These guides are embedded by Sportmaster.Desktop; prose elsewhere
            # under docs is not compiled. Non-Markdown inputs (including UI tokens)
            # and any unknown path retain the complete existing verification.
            if path.startswith('docs/operator/') and path.endswith('.md'):
                desktops = ['Sportmaster']
            elif path in ROOT_GUIDES or path.startswith('docs/') and path.endswith('.md'):
                continue
            else:
                core, desktops = True, DESKTOPS.copy()
                break
        reason = ('Code, configuration, tooling or other build inputs: full regression' if core else
                  'Embedded operator guides: SM compilation and document checks' if desktops else
                  'Documentation only: document checks')
    return {'core': core, 'desktops': desktops,
            'branches': branches, 'print': printing, 'reason': reason}


def workflow_outputs(selected):
    return {key: json.dumps(value, separators=(',', ':'))
            for key, value in selected.items() if key != 'reason'}


def check_results(needs):
    repository = needs['repository-checks']
    if repository['result'] != 'success':
        raise ValueError(f"Repository checks did not succeed: {repository['result']}")
    outputs = repository['outputs']
    expected = {
        'core-regression': json.loads(outputs['core']),
        'windows-build': bool(json.loads(outputs['desktops'])),
        'product-branch-evidence': json.loads(outputs['branches']),
        'operator-print': json.loads(outputs['print']),
    }
    errors = []
    for job, required in expected.items():
        actual = needs[job]['result']
        wanted = 'success' if required else 'skipped'
        if actual != wanted:
            errors.append(f'{job}: expected {wanted}, got {actual}')
    if errors:
        raise ValueError('\n'.join(errors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='command', required=True)
    commands.add_parser('plan')
    commands.add_parser('gate')
    commands.add_parser('qualification-preflight')
    args = parser.parse_args()
    if args.command == 'qualification-preflight':
        qualification_preflight()
        return
    if args.command == 'plan':
        event_name = os.environ['GITHUB_EVENT_NAME']
        event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text(encoding='utf-8'))
        scope = event.get('inputs', {}).get('scope', 'regression') if event_name == 'workflow_dispatch' else None
        paths = None if scope is not None else changed_paths(ROOT, event_name, event)
        selected = plan(paths, scope)
        outputs = workflow_outputs(selected)
        with Path(os.environ['GITHUB_OUTPUT']).open('a', encoding='utf-8') as output:
            output.writelines(f'{key}={value}\n' for key, value in outputs.items())
        with Path(os.environ['GITHUB_STEP_SUMMARY']).open('a', encoding='utf-8') as summary:
            summary.write('## Industrial core selection\n\n' + selected['reason'] + '\n\n')
            summary.writelines(f'- {key}: `{value}`\n' for key, value in outputs.items())
        print(json.dumps(selected, indent=2))
    else:
        check_results(json.loads(os.environ['IPC_CI_NEEDS']))
        print('PASS Industrial core: every selected job succeeded; only unselected jobs were skipped')


if __name__ == '__main__':
    main()
