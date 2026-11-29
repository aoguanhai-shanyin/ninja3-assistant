"""The public Python launchers use the released Worker and inherit its JSON streams."""
import io
from contextlib import redirect_stderr
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

from ninja3_assistant.entrypoints import published


class PublishedWorkerTest(unittest.TestCase):
    def test_forwards_arguments_and_exit_code(self):
        executable = Path('release folder') / 'worker' / 'Ninja3Worker.exe'
        arguments = ['--mode', 'run', '--folder', 'MuMu folder', '--daily-tasks', 'monthly', 'rank']
        with patch.object(published, 'published_worker', return_value=executable), \
                patch.object(sys, 'argv', ['ninja3-worker', *arguments]), \
                patch.object(published.subprocess, 'call', return_value=7) as run:
            self.assertEqual(published.main(), 7)
            run.assert_called_once_with([str(executable), *arguments])

    def test_missing_worker_reports_the_resolved_path(self):
        executable = Path('missing release') / 'worker' / 'Ninja3Worker.exe'
        with patch.object(published, 'published_worker', return_value=executable), \
                patch.object(published.subprocess, 'call', side_effect=FileNotFoundError), \
                redirect_stderr(io.StringIO()) as errors:
            self.assertEqual(published.main(), 127)
            self.assertIn(str(executable), errors.getvalue())
