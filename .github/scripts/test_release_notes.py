import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import release_notes


class ReleaseNotesTests(unittest.TestCase):
    def test_selects_only_exact_version_section(self):
        changelog = "# 更新日志\n\n## 1.0.0\n\n- 正式版\n\n### 细节\n\n- 内容\n\n## 0.9.0\n\n- 旧版\n"
        self.assertEqual("## 1.0.0\n\n- 正式版\n\n### 细节\n\n- 内容\n", release_notes.changelog_section(changelog, "v1.0.0"))
        self.assertIsNone(release_notes.changelog_section(changelog, "v1.0.0-preview.1"))
        self.assertIsNone(release_notes.changelog_section(changelog, "v1.0.1"))

    def test_empty_section_uses_fallback(self):
        self.assertIsNone(release_notes.changelog_section("## 1.0.1\n\n## 1.0.0\n- old\n", "v1.0.1"))

    def test_fallback_lists_commits_since_previous_ancestor_tag(self):
        with tempfile.TemporaryDirectory() as directory:
            def git(*args):
                subprocess.run(["git", *args], cwd=directory, check=True, capture_output=True)

            git("init", "-q")
            git("config", "user.name", "Test")
            git("config", "user.email", "test@example.com")
            git("commit", "--allow-empty", "-qm", "old")
            git("tag", "v1.0.0")
            git("commit", "--allow-empty", "-qm", "修复下载")
            git("tag", "v1.0.1")
            with patch.object(release_notes, "git", side_effect=lambda *args, check=True: subprocess.run(
                ["git", *args], cwd=directory, check=check, capture_output=True,
                text=True, encoding="utf-8", env={**os.environ, "LC_ALL": "C.UTF-8"}).stdout.strip()):
                notes = release_notes.commit_notes("v1.0.1")
            self.assertIn("修复下载", notes)
            self.assertNotIn("old", notes)


if __name__ == "__main__":
    unittest.main()
