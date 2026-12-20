"""Offline publication decision; does not run publish.sh or contact either host."""
import importlib.util
from pathlib import Path
import unittest
spec = importlib.util.spec_from_file_location('beta_guard', Path(__file__).parent / 'lib/beta_guard.py')
guard = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guard)
class Guard(unittest.TestCase):
    def test_both_hosts_must_be_proven_not_newer(self):
        target = '0.2.0-dev.29'
        for hosts, expected in [(['0.2.0-dev.28', target], True), ([target, target], True),
            (['0.2.0-dev.30+beta.1', target], False), ([target, '0.2.0-dev.30+beta.1'], False),
            ([None, target], False), (['invalid JSON', target], False), (['1.0.0-dev..1', target], False)]:
            self.assertEqual(guard.decide(target, hosts)[0], expected, hosts)
        self.assertTrue(guard.decide(target, [None, None], force=True)[0])
        self.assertFalse(guard.decide(target, [target, target], disabled=True, force=True)[0])

    def test_unreadable_and_invalid_json_cli_never_moves_either_host(self):
        import tempfile
        import subprocess
        import sys
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root / 'github.json').write_text('{"version":"0.2.0-dev.29"}')
            for text in [None, '{invalid', '{"version":"garbage"}', '{"version":"0.2.0-dev.29+beta.x"}']:
                path = root / 'frostdev.json'
                if text is not None:
                    path.write_text(text)
                result = subprocess.run([sys.executable, str(Path(__file__).parent / 'lib/beta_guard.py'), '0.2.0-dev.29', str(path), str(root / 'github.json')], capture_output=True, text=True)
                self.assertEqual(result.returncode, 1)
                self.assertIn('BETA CHANNEL NOT MOVED', result.stdout)

    def test_a_rerun_reads_no_file_as_no_manifest_and_an_empty_one_as_unknown(self):
        import tempfile
        import subprocess
        import sys
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'empty.json').write_text('')
            (root / 'old.json').write_text('{"version": "0.2.0-dev.33.21"}')
            run = lambda fd, gh: subprocess.run([sys.executable, '-I', str(Path(__file__).parent / 'lib/beta_guard.py'), '0.2.0-dev.33.22',
                                                 str(root / fd), str(root / gh), '--again', 'dev'], capture_output=True, text=True)
            self.assertEqual(run('none.json', 'none.json').returncode, 0)
            self.assertEqual(run('old.json', 'none.json').returncode, 0)
            self.assertEqual(run('empty.json', 'old.json').returncode, 2)
            self.assertEqual(run('old.json', 'empty.json').returncode, 2)

    def test_a_rerun_never_takes_a_channel_back(self):
        target = '0.2.0-dev.33.22'
        for live, code in [((target, target), 0), (('0.2.0-dev.33.21', target), 0), ((target, '0.2.0-dev.33.21'), 0),
            (('', ''), 0), (('', target), 0), (('0.2.0-dev.33.23', target), 1), ((target, '0.2.0-dev.34'), 1),
            (('', '0.2.0'), 1), ((None, target), 2), ((target, 'garbage'), 2), (('0.2.0-dev.34', None), 2)]:
            for channel in ('dev', 'stable', 'beta'):
                got, why = guard.again(target, live, channel)
                self.assertEqual(got, code, (live, why))
                self.assertIn(f'the {channel} channel', why.lower())
        # a test build: the same version's next number is newer, the release itself too
        self.assertEqual(guard.again('0.2.0-dev.34+beta.2', ['0.2.0-dev.34+beta.3', ''], 'beta')[0], 1)
        self.assertEqual(guard.again('0.2.0-dev.34+beta.2', ['0.2.0-dev.34', ''], 'beta')[0], 1)
        self.assertEqual(guard.again('0.2.0-dev.34+beta.2', ['0.2.0-dev.34+beta.2', '0.2.0-dev.34+beta.1'], 'beta')[0], 0)


if __name__ == "__main__":
    unittest.main()
