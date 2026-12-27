"""Test the pushed main commit and create its GitHub release, which publishes it to Thunderstore."""

import json
import shutil
import subprocess
import sys

from thunderstore import release_notes
from tooling import ROOT, require


def git(*args):
    # Leave stderr alone so git's own explanation still shows up when it fails
    return subprocess.run(["git", *args], cwd=ROOT, check=True, stdout=subprocess.PIPE, text=True).stdout.strip()


def main():
    gh = shutil.which("gh")
    require(gh, "Install the GitHub CLI (gh) and sign in with gh auth login")

    manifest = json.loads((ROOT / "package/manifest.json").read_text(encoding="utf-8"))
    version = manifest["version_number"]
    tag = "v" + version

    require(not git("status", "--porcelain"), "Commit or stash every change before releasing")
    require(git("branch", "--show-current") == "main", "Release from main")

    git("fetch", "--quiet", "origin", "main")

    commit = git("rev-parse", "HEAD")
    require(commit == git("rev-parse", "origin/main"), "Push main so it matches origin/main before releasing")
    require(not git("ls-remote", "--tags", "origin", "refs/tags/" + tag), f"{tag} already exists on GitHub")

    notes = release_notes(version)

    subprocess.run([sys.executable, "-B", str(ROOT / "scripts/build-and-test.py")], cwd=ROOT, check=True)

    archive = ROOT / "dist" / f"{manifest['name']}-{version}.zip"
    subprocess.run(
        [
            gh,
            "release",
            "create",
            tag,
            str(archive),
            "--target",
            commit,
            "--title",
            f"{manifest['name']} {version}",
            "--notes",
            notes,
        ],
        cwd=ROOT,
        check=True,
    )


if __name__ == "__main__":
    main()
