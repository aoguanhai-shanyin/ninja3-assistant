from pathlib import Path
import tempfile
import unittest

from tools.build.frame_release_manifest import source_hashes


class ReleaseSourceManifestTests(unittest.TestCase):
    def test_nested_worker_sources_count_as_inputs_but_generated_code_does_not(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            implementation = 'worker/Activities/Daily/MailboxRewards.cs'
            expected = {implementation, 'worker/Program.cs', 'worker/Vision/OnnxOcr.LICENSE',
                        'Directory.Build.props', 'global.json'}
            generated = {'worker/obj/Release/Worker.GlobalUsings.g.cs', 'worker/bin/Debug/Worker.Generated.cs'}
            for name in expected | generated:
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(name, encoding='utf-8')

            baseline = source_hashes(root)
            self.assertEqual(baseline.keys(), expected)
            (root / implementation).write_text('updated implementation', encoding='utf-8')
            self.assertNotEqual(source_hashes(root)[implementation], baseline[implementation])
