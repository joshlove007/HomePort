"""Tests for check_library_pointer.py, with throwaway repositories in place of HomePort and the library."""
import http.server
import json
import os
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("check_library_pointer.py")
LIBRARY = "https://github.com/joshlove007/OwnWaters"
PATH = "external/OwnWaters"
GITMODULES = f'[submodule "{PATH}"]\n\tpath = {PATH}\n\turl = {LIBRARY}.git\n\tbranch = lib-release\n'


class LibraryPointerTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(folder.cleanup)
        self.app, self.library = Path(folder.name, "app"), Path(folder.name, "library")
        self.summary = Path(folder.name, "summary.md")
        # Git goes to the throwaway library where the script names the real address.
        self.environment = {key: value for key, value in os.environ.items()
                            if not key.startswith("GIT") and key not in ("BASE", "PR", "GH_TOKEN")}
        self.environment |= {
            "GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": f"url.{self.library.as_uri()}.insteadOf",
            "GIT_CONFIG_VALUE_0": LIBRARY + ".git", "GITHUB_STEP_SUMMARY": str(self.summary),
            "GITHUB_REPOSITORY": "example/app", "PR": "7", "GITHUB_API_URL": "http://127.0.0.1:9",
        }
        for user in ("AUTHOR", "COMMITTER"):
            self.environment |= {f"GIT_{user}_NAME": "Test", f"GIT_{user}_EMAIL": "test@example.com"}
        for root in (self.app, self.library):
            root.mkdir()
            self.git(root, "init", "-q", "-b", "main")
        self.v1 = self.release("lib-v0.9.0")
        self.v2 = self.release("lib-v0.10.0", "-a", "-m", "Annotated, and newer although 1 sorts before 9")
        self.untagged = self.release(None)
        self.git(self.library, "switch", "-q", "-c", "side", self.v2)
        self.side = self.release("lib-v0.11.0")
        self.git(self.library, "switch", "-q", "main")

    def git(self, root, *arguments):
        return subprocess.run(["git", *arguments], cwd=root, env=self.environment, check=True,
                              capture_output=True).stdout.decode().strip()

    def release(self, tag, *options):
        self.git(self.library, "commit", "-q", "--allow-empty", "-m", tag or "No release")
        if tag:
            self.git(self.library, "tag", *options, tag)
        return self.git(self.library, "rev-parse", "HEAD")

    def commit(self, pointer, gitmodules=GITMODULES, path=PATH):
        (self.app / ".gitmodules").write_text(gitmodules, encoding="utf-8", newline="\n")
        self.git(self.app, "add", ".gitmodules")
        if pointer:
            self.git(self.app, "update-index", "--add", "--cacheinfo", f"160000,{pointer},{path}")
        self.git(self.app, "commit", "-q", "--allow-empty", "-m", "Change")

    def run_check(self, base=None):
        environment = self.environment | ({"BASE": base} if base else {})
        result = subprocess.run([sys.executable, str(SCRIPT)], cwd=self.app, env=environment, capture_output=True)
        return result.returncode, (result.stdout + result.stderr).decode("utf-8")

    def assert_result(self, code, expected, base=None):
        actual, output = self.run_check(base)
        self.assertEqual(code, actual, output)
        self.assertIn(expected, output)
        return output

    def pull_request(self, text):
        """An API that gives the pull request this text."""
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                found = self.path == "/repos/example/app/pulls/7"
                self.send_response(200 if found else 404)
                self.end_headers()
                self.wfile.write(json.dumps({"body": text}).encode())

            def log_message(self, *arguments):
                pass

        server = http.server.HTTPServer(("127.0.0.1", 0), Handler)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.environment["GITHUB_API_URL"] = f"http://127.0.0.1:{server.server_port}"

    def test_a_release_passes_without_a_notice(self):
        self.commit(self.v1)
        self.commit(self.v1)
        for base in (None, "HEAD^1"):
            self.assertNotIn("::", self.assert_result(0, "is lib-v0.9.0.", base))

    def test_a_commit_that_is_no_release_on_main_fails(self):
        for pointer in (self.untagged, self.side, "1" * 40):
            self.commit(pointer)
            self.assert_result(1, "isn't a lib-v* release on the main branch")

    def test_a_tag_that_is_no_version_does_not_count(self):
        self.git(self.library, "tag", "lib-v0.12.0-test", self.untagged)
        self.commit(self.untagged)
        self.assert_result(1, "isn't a lib-v* release")

    def test_gitmodules_has_to_be_ours(self):
        for text in (GITMODULES.replace("https:", "http:"), GITMODULES.replace("joshlove007", "example"),
                     GITMODULES.replace("lib-release", "main"), GITMODULES.replace("\tbranch = lib-release\n", ""),
                     GITMODULES + "\tignore = all\n", GITMODULES + f"\turl = {LIBRARY}.git\n",
                     GITMODULES + '[submodule "other"]\n\tpath = other\n\turl = https://example.com/other.git\n', ""):
            with self.subTest(text):
                self.commit(self.v1, text)
                self.assert_result(1, ".gitmodules must have only")

    def test_another_repository_fails(self):
        self.commit(self.v1)
        self.commit(self.v1, path="external/copy")
        self.assert_result(1, "'external/copy'")

    def test_a_missing_submodule_fails(self):
        self.commit(None)
        self.assert_result(1, "isn't a submodule any more")

    def test_a_first_pointer_and_a_newer_one_get_a_notice(self):
        self.commit(None)
        self.commit(self.v1)
        self.assert_result(0, "::notice title=Shared library::added at lib-v0.9.0.", "HEAD^1")
        self.commit(self.v2)
        expected = f"from lib-v0.9.0 to lib-v0.10.0: {LIBRARY}/compare/lib-v0.9.0...lib-v0.10.0"
        self.assert_result(0, f"::notice title=Shared library::{expected}", "HEAD^1")
        self.assertIn(expected, self.summary.read_text(encoding="utf-8"))

    def test_going_back_fails_unless_the_text_says_so(self):
        self.commit(self.v2)
        self.commit(self.v1)
        # Main and the weekly build have no pull request to ask.
        self.assert_result(0, "is lib-v0.9.0.")
        self.assert_result(1, "can't be read", "HEAD^1")
        for text in (None, "Nothing", "Library step back: lib-v0.8.0", "No Library step back: lib-v0.9.0",
                     "Library step back: lib-v0.9.0 or so"):
            with self.subTest(text):
                self.pull_request(text)
                self.assert_result(1, 'add the line "Library step back: lib-v0.9.0"', "HEAD^1")
        self.pull_request("Why\r\nLibrary step back: lib-v0.9.0\r\nMore")
        self.assert_result(0, "::warning title=Shared library::goes back on purpose, from lib-v0.10.0 to lib-v0.9.0", "HEAD^1")

    def test_a_base_that_is_no_release_gets_a_warning(self):
        self.commit(self.untagged)
        self.commit(self.v1)
        self.assert_result(0, "::warning title=Shared library::now lib-v0.9.0.", "HEAD^1")

    def test_an_unreachable_library_fails(self):
        self.commit(self.v1)
        self.environment["GIT_CONFIG_KEY_0"] = f"url.{self.library.as_uri()}-gone.insteadOf"
        self.assert_result(1, "git fetch failed")


if __name__ == "__main__":
    unittest.main()
