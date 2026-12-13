import copy
import json
from pathlib import Path
import tempfile
import unittest
from commercial_delivery import digest, evaluate, plan, CASES, ENGINEERING_SCOPES, distribution_signature


class DeliveryGate(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.source, self.inventory = 'a' * 40, 'B' * 64
        self.report = plan(self.source, self.inventory)
        for row in self.report['Cases']:
            if CASES[row['Id']][0] == 'engineering':
                file = self.root / (row['Id'] + '.json')
                receipt = dict(Status='PASS', SourceCommit=self.source, FixtureCommit=self.source,
                               MediumInventorySha256=self.inventory, ExitCode=0, Passed=5, Scope=ENGINEERING_SCOPES[row['Id']])
                evidence = []
                if row['Id'] == 'wpf':
                    fonts = [dict(Scene=f'{locale}/{stage}/{role}', Weight=weight, GlyphCount=1)
                             for locale in ('zh-CN', 'en-US', 'ru-RU') for stage in ('options', 'review', 'complete')
                             for role, weight in (('heading', 500), ('status', 400))]
                    fonts += [dict(Scene='language/' + role, Weight=weight, GlyphCount=1) for role, weight in
                              [('prompt', 500), ('continue', 500), ('cancel', 400), ('zh-CN', 400), ('en-US', 400), ('ru-RU', 400)]]
                    font_file = self.root / 'FONT-RESOLUTION.json'
                    font_file.write_text(json.dumps(dict(Fonts=fonts, Resources=[
                        dict(Uri=name) for name in ('NotoSansCJKsc-Regular.otf', 'NotoSansCJKsc-Medium.otf', 'OFL.txt')])))
                    receipt.update(InstallerStages=9, FontResolutionSha256=digest(font_file))
                    evidence.append(dict(Path=font_file.name, Sha256=digest(font_file)))
                file.write_text(json.dumps(receipt))
                row.update(Status='PASS', Evidence=[dict(Path=file.name, Sha256=digest(file)), *evidence])

    def check(self, report=None, level='engineering'):
        return evaluate(self.root, report or self.report, self.source, self.inventory, level)

    def test_engineering_never_promotes_missing_field_acceptance(self):
        self.assertEqual('PASS', self.check()['Status'])
        self.assertEqual('NOT_GRANTED_BY_THIS_TOOL', self.check()['ProductionApproval'])
        self.assertEqual(7, len(self.check(level='production')['Outstanding']))

    def test_one_real_case_receipt_cannot_prove_other_engineering_cases(self):
        core = self.report['Cases'][0]['Evidence']
        for row in self.report['Cases']:
            if CASES[row['Id']][0] == 'engineering':
                row['Evidence'] = copy.deepcopy(core)
        with self.assertRaisesRegex(ValueError, 'another verification case'):
            self.check()

    def test_fail_not_run_blocked_stop_required_scope(self):
        for status in ('FAIL', 'NOT_RUN', 'BLOCKED'):
            value = copy.deepcopy(self.report); value['Cases'][0]['Status'] = status
            self.assertEqual('FAIL', self.check(value)['Status'])

    def test_missing_duplicate_foreign_source_and_missing_evidence(self):
        for mutation in (
            lambda v: v['Cases'].pop(),
            lambda v: v['Cases'].__setitem__(1, v['Cases'][0]),
            lambda v: v.update(SourceCommit='c' * 40),
            lambda v: v['Cases'][0].update(Evidence=[]),
            lambda v: v['Cases'][0].update(Status='SKIPPED'),
            lambda v: v['Cases'][0]['Evidence'][0].update(Path='../outside.json'),
        ):
            value = copy.deepcopy(self.report); mutation(value)
            with self.assertRaises(ValueError): self.check(value)

    def test_receipt_identity_and_bytes_are_checked(self):
        file = self.root / 'core.json'
        file.write_text(file.read_text().replace(self.source, 'f' * 40))
        with self.assertRaises(ValueError): self.check()
        self.report['Cases'][0]['Evidence'][0]['Sha256'] = digest(file)
        with self.assertRaises(ValueError): self.check()

    def test_wpf_rejects_missing_or_tampered_font_evidence(self):
        row = next(row for row in self.report['Cases'] if row['Id'] == 'wpf')
        missing = copy.deepcopy(self.report)
        next(row for row in missing['Cases'] if row['Id'] == 'wpf')['Evidence'].pop()
        with self.assertRaisesRegex(ValueError, 'font evidence'):
            self.check(missing)
        (self.root / row['Evidence'][1]['Path']).write_text('{}')
        with self.assertRaisesRegex(ValueError, 'Changed evidence'):
            self.check()

    def test_component_receipt_requires_positive_complete_same_source_assertions(self):
        row = next(row for row in self.report['Cases'] if row['Id'] == 'components')
        file = self.root / row['Evidence'][0]['Path']
        receipt = json.loads(file.read_text())
        for mutation in (dict(Passed=0), dict(Passed=4), dict(FixtureCommit='b' * 40)):
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                file.write_text(json.dumps(receipt | mutation))
                row['Evidence'][0]['Sha256'] = digest(file)
                self.check()

    def test_unsigned_manifest_or_manual_pass_cannot_substitute_signer(self):
        # No certificate was provided. Even manually completed cases cannot grant
        # Authenticode status or fabricate an approved publisher.
        self.assertEqual('BLOCKED', distribution_signature(self.root, None)['Status'])
        self.assertEqual('BLOCKED', distribution_signature(self.root, self.root / 'public.cer')['Status'])


if __name__ == '__main__': unittest.main()
