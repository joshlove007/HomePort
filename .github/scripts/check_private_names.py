"""Fails when a tracked file, its path or a symlink's target matches a private name.

The names are in the PRIVATE_NAMES Actions secret, one Python regular expression per line (case doesn't matter; blank
lines and # lines are ignored), so they're never in the repository. Logs are public: only the file and line are printed,
never a name or the matching text. Anything that goes wrong fails the check and never passes as "nothing found".
"""
import codecs
import os
import re
import subprocess
import sys


class CheckError(Exception):
    """A problem whose message is safe to print."""


def patterns(secret):
    lines = [line.strip() for line in secret.replace("\r", "\n").split("\n")]
    found = []
    for number, line in enumerate(lines, 1):
        if line and not line.startswith("#"):
            try:
                found.append(re.compile(line, re.IGNORECASE))
            except re.error:
                raise CheckError(f"Line {number} of PRIVATE_NAMES isn't a valid regular expression.") from None
    if not found:
        raise CheckError("PRIVATE_NAMES is set but has no names in it.")
    return found


def texts(data):
    """The ways to read a file. Binary files are read too, and UTF-16 with or without a byte order mark."""
    yield data.replace(b"\0", b"").decode("utf-8", "replace")
    if data.startswith((codecs.BOM_UTF16_LE, codecs.BOM_UTF16_BE)):
        yield data.decode("utf-16", "replace")


def tracked():
    """Every tracked path and whether it's a symlink. Submodules have no content here, so only their path counts."""
    output = subprocess.run(["git", "ls-files", "-s", "-z"], check=True, capture_output=True).stdout
    for entry in filter(None, output.split(b"\0")):
        details, path = entry.split(b"\t", 1)
        yield os.fsdecode(path), details.split(b" ")


def content(path, mode, blob):
    if mode == b"160000":
        return b""
    if mode == b"120000":
        return subprocess.run(["git", "cat-file", "blob", blob.decode()], check=True, capture_output=True).stdout
    with open(path, "rb") as file:
        return file.read()


def escape(value):
    """For a workflow command's property, so an odd file name can't add a command of its own."""
    for character, code in (("%", "%25"), ("\r", "%0D"), ("\n", "%0A"), (":", "%3A"), (",", "%2C")):
        value = value.replace(character, code)
    return value.encode("utf-8", "replace").decode("utf-8")


def check(names):
    def private(text):
        return any(name.search(text) for name in names)

    lines, hidden, files = [], 0, 0
    for path, (mode, blob, _) in tracked():
        files += 1
        numbers = {number for text in texts(content(path, mode, blob))
                   for number, line in enumerate(text.split("\n"), 1) if private(line.rstrip("\r"))}
        # Printing a path that matches would show the name, and so could a part of it.
        if private(path) or any(private(part) for part in path.split("/")):
            hidden += 1
        else:
            lines += [(path, number) for number in sorted(numbers)]
    if not files:
        raise CheckError("No tracked files were found, so nothing was checked.")
    return lines, hidden


def main():
    secret = os.environ.get("PRIVATE_NAMES", "")
    if not secret.strip():
        print("::warning::PRIVATE_NAMES isn't set, so private names weren't checked (expected for forks and Dependabot).")
        return 0
    lines, hidden = check(patterns(secret))
    for path, number in lines:
        print(f"::error file={escape(path)},line={number}::A private name is used here. "
              "Use an example name, such as example.com.")
    if hidden:
        print(f"::error::{hidden} file path(s) contain a private name (not shown here).")
    if lines or hidden:
        return 1
    print("No private names found.")
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    try:
        sys.exit(main())
    except CheckError as problem:
        print(f"::error::{problem}")
    except Exception as problem:  # Its message could quote a name, so only its kind is printed.
        print(f"::error::The check for private names broke ({type(problem).__name__}).")
    sys.exit(1)
