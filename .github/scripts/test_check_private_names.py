"""Tests for check_private_names.py, with a made-up name in a throwaway repository."""
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("check_private_names.py")
NAME = "zz-" + "secret"


class PrivateNamesTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.git("init", "-q")
        self.git("config", "core.autocrlf", "false")
        self.add("readme.md", b"Nothing here\n")

    def git(self, *arguments, **options):
        return subprocess.run(["git", *arguments], cwd=self.root, check=True, capture_output=True, **options).stdout

    def add(self, path, data):
        file = self.root / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(data)
        self.git("add", "-A")

    def run_check(self, secret):
        environment = {key: value for key, value in os.environ.items() if key != "PRIVATE_NAMES"}
        if secret is not None:
            environment["PRIVATE_NAMES"] = secret
        result = subprocess.run([sys.executable, str(SCRIPT)], cwd=self.root, env=environment, capture_output=True)
        output = (result.stdout + result.stderr).decode("utf-8")
        self.assertNotIn(NAME, output.lower())
        return result.returncode, output

    def assert_found(self, expected, secret=NAME):
        code, output = self.run_check(secret)
        self.assertEqual(1, code, output)
        self.assertIn(expected, output)

    def test_without_the_secret_it_only_warns(self):
        for secret in (None, "", " \n"):
            code, output = self.run_check(secret)
            self.assertEqual((0, True), (code, "::warning::" in output))

    def test_nothing_found(self):
        code, output = self.run_check(f"# a note\r\n\r\n{NAME}\r\n")
        self.assertEqual((0, True), (code, "No private names found." in output))

    def test_unusable_names_fail(self):
        self.assert_found("Line 2 of PRIVATE_NAMES", f"{NAME}\nfoo(")
        self.assert_found("has no names in it", "# only a note")

    def test_text_in_any_case_with_its_line(self):
        self.add("a.txt", f"one\r\ntwo {NAME.upper()}\r\n".encode())
        self.assert_found("file=a.txt,line=2::", f"other\r\n{NAME}$\r\n")

    def test_files_git_calls_binary(self):
        self.add(".gitattributes", b"marked.txt -diff\n")
        self.add("marked.txt", NAME.encode())
        self.add("zero.bin", b"\0\1" + NAME.encode())
        self.add("bom.txt", f"é {NAME}".encode("utf-16"))
        self.add("no-bom.txt", NAME.encode("utf-16-le"))
        for file in ("marked.txt", "zero.bin", "bom.txt", "no-bom.txt"):
            self.assert_found(f"file={file},line=1::")

    def test_paths_are_counted_but_not_shown(self):
        self.add(f"é/{NAME}", b"x")
        self.add(f"{NAME}/b.txt", NAME.encode())
        for secret in (NAME, f"^{NAME}$", f"{NAME}$"):
            self.assert_found("file path(s) contain a private name", secret)

    def test_non_ascii_paths_are_searched_and_shown(self):
        self.add("é ü.txt", NAME.encode())
        self.assert_found("file=é ü.txt,line=1::")
        self.assert_found("1 file path(s)", "é ü")

    def test_symlink_targets(self):
        blob = self.git("hash-object", "-w", "--stdin", input=f"/srv/{NAME}/x".encode()).decode().strip()
        self.git("update-index", "--add", "--cacheinfo", f"120000,{blob},link")
        self.assert_found("file=link,line=1::")

    def test_a_missing_file_fails(self):
        (self.root / "readme.md").unlink()
        self.assert_found("broke (FileNotFoundError)")

    def test_nothing_tracked_fails(self):
        self.git("rm", "-q", "-f", "readme.md")
        self.assert_found("nothing was checked")


if __name__ == "__main__":
    unittest.main()
