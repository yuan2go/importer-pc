"""CI selection must keep build inputs and cannot turn incomplete work green."""
import json
from pathlib import Path
import re
import subprocess
import tempfile
import unittest

import industrial_ci as ci


class IndustrialCiTests(unittest.TestCase):
    def test_short_gates_reject_missing_mixed_failed_and_skipped_results(self):
        self.assertEqual(set(ci.SHORT_SELECTORS), {'--dual-camera-performance', '--win11-stability'})
        for selector, (prefix, expected) in ci.SHORT_SELECTORS.items():
            lines = [prefix + str(n) for n in range(expected)]
            if selector == '--win11-stability':
                lines[-1] = 'PASS STABILITY01 COMPLETE; synthetic'
            ci.check_short_result(selector, 0, '\n'.join(lines))
            for code, log in [(2, lines), (0, []), (0, lines[:-1]), (0, lines + ['FAIL late']),
                              (0, ['PASS wrong suite', *lines[1:]])]:
                with self.subTest(selector=selector, code=code), self.assertRaises(ValueError):
                    ci.check_short_result(selector, code, '\n'.join(log))
        for name, count in ci.SHORT_SUITES.items():
            for summary in ['Ran 0 tests in 0s\nOK', f'Ran {count} tests in 1s\nOK (skipped=1)']:
                with self.assertRaises(ValueError):
                    ci.check_short_result(name, 0, summary)
        with self.assertRaisesRegex(ValueError, 'contract matrix'):
            ci.check_short_result('test_qualification_cli_contract.py', 0, 'Ran 1 test in 1s\nOK')

    def test_qualification_entry_points_and_documented_selectors(self):
        workflow = (ci.ROOT / '.github/workflows/industrial-core.yml').read_text(encoding='utf-8')
        self.assertIn('scripts/industrial_ci.py qualification-preflight', workflow)
        self.assertNotIn('stability-qualification.py collect', workflow)
        for path in ['scripts/stability-qualification.py', 'src/Ipc.Assembly/ParcelCli.cs',
                     'scripts/test_qualification_cli_contract.py', 'tests/Ipc.Desktop.UiVerification/Program.cs']:
            self.assertTrue(ci.plan([path])['core'])
        docs = ci.ROOT / 'docs/runtime'
        text = (docs / 'latency-capacity-01.md').read_text(encoding='utf-8')
        commands = '\n'.join(re.findall(r'```powershell(.*?)```', text, re.S))
        self.assertNotIn('--latency-', commands)
        ui = (ci.ROOT / 'tests/Ipc.Desktop.UiVerification/Program.cs').read_text(encoding='utf-8')
        allowed = set(re.findall(r'"(--[a-z0-9-]+)"', ui.split('Console.Error.WriteLine')[0]))
        documented = re.findall(r'Ipc.Desktop.UiVerification.dll\s+(--[a-z0-9-]+)', commands)
        self.assertTrue(documented and set(documented) <= allowed)
        for selector in ci.SHORT_SELECTORS:
            self.assertIn(selector, commands)
        self.assertIn('qualification-preflight', (docs / 'win11-24x7-stability-remediation-01.md').read_text(encoding='utf-8'))

    def test_current_desktop_selection(self):
        self.assertEqual(['Sportmaster'], ci.DESKTOPS)

    def test_prose_skips_compilation_but_embedded_guides_and_inputs_do_not(self):
        prose = ci.plan(['AGENTS.md', 'README.md', 'docs/runtime/industrial-ci-policy-01.md'])
        self.assertFalse(prose['core'])
        self.assertEqual([], prose['desktops'])
        guides = ci.plan(['docs/operator/quick-guide.md', 'docs/design/sm-parcel-rounds.md'])
        self.assertFalse(guides['core'])
        self.assertEqual(['Sportmaster'], guides['desktops'])
        for path in ['docs/ui/tokens/tokens.json', 'src/Ipc.Application.ParcelFlow/ParcelRuntime.cs',
                     'config/sportmaster/business.json', 'tests/Ipc.Core.Tests/CoreRegression.cs',
                     '.github/workflows/industrial-core.yml', 'scripts/release_documents.py',
                     'Directory.Build.props', 'new-build-input']:
            with self.subTest(path=path):
                selected = ci.plan(['docs/operator/quick-guide.md', path])
                self.assertTrue(selected['core'])
                self.assertEqual(ci.DESKTOPS, selected['desktops'])

    def test_manual_specialties_are_independent(self):
        for scope, expected in [('regression', (True, False, False)),
                                ('branches', (False, True, False)),
                                ('print', (False, False, True)),
                                ('all', (True, True, True))]:
            with self.subTest(scope=scope):
                selected = ci.plan(None, scope)
                self.assertEqual(expected, (selected['core'], selected['branches'], selected['print']))
                self.assertEqual(bool(selected['desktops']), selected['core'])
        with self.assertRaises(ValueError):
            ci.plan(None, 'typo')

    def test_git_diff_keeps_deleted_and_renamed_code_and_more_than_300_paths(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)

            def git(*args):
                return subprocess.check_output(['git', *args], cwd=root, stderr=subprocess.PIPE).decode().strip()

            def commit():
                git('add', '.')
                git('-c', 'user.name=CI test', '-c', 'user.email=ci@example.invalid', 'commit', '-m', 'fixture')
                return git('rev-parse', 'HEAD')

            git('init')
            source = root / 'production.cs'
            source.write_text('class Production {}', encoding='utf-8')
            removed = root / 'removed.cs'
            removed.write_text('class Removed {}', encoding='utf-8')
            base = commit()
            docs = root / 'docs'
            docs.mkdir()
            source.rename(docs / 'renamed.md')
            removed.unlink()
            for index in range(305):
                (docs / f'guide-{index}.md').write_text('# Guide', encoding='utf-8')
            commit()
            for event, payload in [('push', {'before': base}),
                                   ('pull_request', {'pull_request': {'base': {'sha': base}}})]:
                with self.subTest(event=event):
                    paths = ci.changed_paths(root, event, payload)
                    self.assertGreater(len(paths), 300)
                    self.assertIn('production.cs', paths)
                    self.assertIn('removed.cs', paths)
                    self.assertIn('docs/renamed.md', paths)
                    self.assertTrue(ci.plan(paths)['core'])
            for before in ['0' * 40, 'f' * 40]:
                missing = ci.changed_paths(root, 'push', {'before': before})
                self.assertIsNone(missing)
                self.assertEqual(ci.DESKTOPS, ci.plan(missing)['desktops'])

    def test_gate_requires_completion_of_the_exact_selected_jobs(self):
        for selected in [ci.plan(['README.md']), ci.plan(['docs/operator/quick-guide.md']),
                         ci.plan(None), ci.plan(None, 'branches'), ci.plan(None, 'print'), ci.plan(None, 'all')]:
            outputs = ci.workflow_outputs(selected)
            needs = {'repository-checks': {'result': 'success', 'outputs': outputs}}
            for job, required in [('core-regression', selected['core']),
                                  ('windows-build', bool(selected['desktops'])),
                                  ('product-branch-evidence', selected['branches']),
                                  ('operator-print', selected['print'])]:
                needs[job] = {'result': 'success' if required else 'skipped'}
            ci.check_results(needs)
            for job in needs:
                original = needs[job]['result']
                for failed in ['failure', 'cancelled', 'skipped' if original == 'success' else 'success']:
                    with self.subTest(plan=selected['reason'], job=job, result=failed):
                        needs[job]['result'] = failed
                        with self.assertRaises(ValueError):
                            ci.check_results(needs)
                needs[job]['result'] = original
            broken = json.loads(json.dumps(needs))
            del broken['repository-checks']['outputs']['core']
            with self.assertRaises(KeyError):
                ci.check_results(broken)


if __name__ == '__main__':
    unittest.main()
