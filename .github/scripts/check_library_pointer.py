"""Fails when external/OwnWaters, the shared library's submodule, isn't a release of it.

The pointer has to be the commit of a lib-vX.Y.Z tag that is on OwnWaters' main, .gitmodules has to name exactly that
repository and branch, and nothing else may be a submodule. The address in .gitmodules alone proves little: GitHub also
hands out a fork's commits under the original address, and a checkout takes whatever commit the pointer names.

With BASE set (a pull request: the commit it merges into), a changed pointer gets a notice with both versions. Going back
to an older one fails, since that's what committing with an old checkout does. When it's meant, the pull request's text
says so on a line of its own, with the version: "Library step back: lib-v0.1.0".
"""
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.request

LIBRARY = "https://github.com/joshlove007/OwnWaters"
PATH = "external/OwnWaters"
GITMODULES = {
    f"submodule.{PATH}.path": PATH,
    f"submodule.{PATH}.url": LIBRARY + ".git",
    f"submodule.{PATH}.branch": "lib-release",
}
TAG = re.compile(r"lib-v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)")
STEP_BACK = re.compile(r"^[ \t]*Library step back:[ \t]*(lib-v[0-9.]+)[ \t]*\r?$", re.IGNORECASE | re.MULTILINE)


class CheckError(Exception):
    """A problem to show on the pull request."""


def git(*arguments, folder=None):
    result = subprocess.run(["git", *arguments], cwd=folder, capture_output=True)
    if result.returncode != 0:
        raise CheckError(f"git {arguments[0]} failed: {result.stderr.decode('utf-8', 'replace').strip()}")
    return result.stdout.decode("utf-8", "replace")


def submodules(commit):
    """Every submodule in the commit, with or without an entry in .gitmodules: path to commit."""
    found = {}
    for entry in git("ls-tree", "-r", "-z", "--full-tree", commit).split("\0"):
        if entry.startswith("160000 "):
            details, path = entry.split("\t", 1)
            found[path] = details.split()[2]
    return found


def check_gitmodules():
    entries = git("config", "--blob", "HEAD:.gitmodules", "--list", "-z").split("\0")
    # Compared as a list, so a second value for the same name counts too.
    if sorted(entry.partition("\n")[::2] for entry in entries if entry) != sorted(GITMODULES.items()):
        raise CheckError(".gitmodules must have only the path, address and branch of the shared library: "
                         + ", ".join(f"{name.rpartition('.')[2]} = {value}" for name, value in GITMODULES.items()))


def fetch_library(folder):
    git("init", "-q", "--bare", folder)
    for attempt in range(3):
        try:
            # The address is the one above, never the one in .gitmodules.
            git("fetch", "-q", "--no-tags", "--filter=blob:none", LIBRARY + ".git",
                "+refs/heads/main:refs/heads/main", "+refs/tags/lib-v*:refs/tags/lib-v*", folder=folder)
            return
        except CheckError:
            if attempt == 2:
                raise
            time.sleep(5 * (attempt + 1))


def releases(folder):
    """The versions on the library's main: commit to version, as numbers, the newest one if it has more."""
    found = {}
    for tag in git("tag", "--list", "lib-v*", "--merged", "refs/heads/main", folder=folder).split():
        if match := TAG.fullmatch(tag):
            commit = git("rev-parse", f"refs/tags/{tag}^{{commit}}", folder=folder).strip()
            found[commit] = max(found.get(commit, (0, 0, 0)), tuple(int(number) for number in match.groups()))
    return found


def name(version):
    return "lib-v" + ".".join(str(number) for number in version)


def pull_request_text():
    """The text as it is now, so running the job again after an edit is enough."""
    api, repository, number = (os.environ.get(key, "") for key in ("GITHUB_API_URL", "GITHUB_REPOSITORY", "PR"))
    request = urllib.request.Request(f"{api}/repos/{repository}/pulls/{number}",
                                     headers={"Authorization": f"Bearer {os.environ.get('GH_TOKEN', '')}"})
    try:
        with urllib.request.urlopen(request, timeout=30) as answer:
            return json.load(answer).get("body") or ""
    except (OSError, ValueError) as error:
        raise CheckError(f"The library goes back to an older version, and the pull request's text can't be read: {error}") from None


def tell(kind, message):
    print(f"::{kind} title=Shared library::{message}")
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a", encoding="utf-8") as file:
            file.write(f"**Shared library:** {message}\n\n")


def compare(old_commit, commit, found):
    new = found[commit]
    if old_commit is None:
        tell("notice", f"added at {name(new)}.")
        return
    old = found.get(old_commit)
    if old is None:
        tell("warning", f"now {name(new)}. It was {old_commit}, which isn't a release, so check yourself that this is newer.")
        return
    change = f"from {name(old)} to {name(new)}: {LIBRARY}/compare/{name(old)}...{name(new)}"
    if new < old:
        meant = [match.lower() for match in STEP_BACK.findall(pull_request_text())]
        if name(new) not in meant:
            raise CheckError(
                f"This goes back {change} . If that's an accident (an old checkout of {PATH}), run "
                f"git restore --source origin/main --staged {PATH} && git submodule update --init, and commit. If it's meant, "
                f"add the line \"Library step back: {name(new)}\" to the pull request's text and run this job again.")
        tell("warning", f"goes back on purpose, {change}")
        return
    tell("notice", change)


def check():
    now = submodules("HEAD")
    if extra := sorted(set(now) - {PATH}):
        raise CheckError(f"Another repository was added as a submodule: {', '.join(map(repr, extra))}. "
                         "Remove it with git rm --cached.")
    if PATH not in now:
        raise CheckError(f"{PATH} isn't a submodule any more.")
    check_gitmodules()
    commit = now[PATH]
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
        fetch_library(folder)
        found = releases(folder)
    if commit not in found:
        raise CheckError(f"{PATH} points to {commit}, which isn't a lib-v* release on the main branch of {LIBRARY} . "
                         "Check out a release's tag there and commit that.")
    print(f"{PATH} is {name(found[commit])}.")
    if base := os.environ.get("BASE"):
        before = submodules(base).get(PATH)
        if before != commit:
            compare(before, commit, found)


def main():
    try:
        check()
    except CheckError as error:
        # One line: a workflow command ends at the first line break.
        tell("error", " ".join(str(error).split()))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
