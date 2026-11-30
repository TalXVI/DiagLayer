"""Build the plugin, run the offline suite and package the DLL for Thunderstore."""

import argparse
import json
import os
import shutil
import subprocess
import sys

from thunderstore import check_sources
from tooling import ROOT, child_environment, installation_paths, load_local_env, reference_assemblies


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-only", action="store_true", help="Build without running the offline suite.")
    parser.add_argument("--no-package", action="store_true", help="Run the suite without packaging the DLL.")
    args = parser.parse_args()

    packaging = not (args.build_only or args.no_package)

    load_local_env()
    if packaging:
        if not os.environ.get("DEDICATED_SERVER_PATH"):
            raise RuntimeError("Set DEDICATED_SERVER_PATH so packaging runs both client and server tests.")

        # Catch bad manifest/changelog stuff before sitting through a full build
        check_sources(json.loads((ROOT / "package/manifest.json").read_text(encoding="utf-8")))

    dotnet = shutil.which("dotnet")
    if not dotnet:
        raise FileNotFoundError("Install the .NET SDK version pinned in global.json and put dotnet on PATH.")

    profile, game = installation_paths()
    environment = child_environment(profile, game)

    subprocess.run(
        [sys.executable, "-B", str(ROOT / "scripts/format.py"), "--check"],
        cwd=ROOT,
        env=environment,
        check=True,
    )

    project = "tests/DiagLayer.Tests/DiagLayer.Tests.csproj"
    framework = "-p:TargetFrameworkRootPath=" + reference_assemblies()

    subprocess.run(
        [
            dotnet,
            "build",
            project,
            "--configuration",
            "Release",
            "--no-restore",
            "--nologo",
            "-p:UseSharedCompilation=false",
            "-nodeReuse:false",
            framework,
        ],
        cwd=ROOT,
        env=environment,
        check=True,
    )
    if args.build_only:
        return

    # Run in a child process so a mono crash doesn't take this script down with it
    subprocess.run(
        [sys.executable, "-B", str(ROOT / "scripts/test-existing-build.py")],
        cwd=ROOT,
        env=environment,
        check=True,
    )
    if not packaging:
        return

    subprocess.run([sys.executable, "-B", str(ROOT / "scripts/package.py")], cwd=ROOT, env=environment, check=True)


if __name__ == "__main__":
    main()
