"""Format (or check) the C# sources: the IDE style fixes, then CSharpier."""

import argparse
import shutil
import subprocess

from tooling import ROOT, child_environment, installation_paths, reference_assemblies

PROJECTS = [
    "src/DiagLayer/DiagLayer.csproj",
    "tests/DiagLayer.Tests/DiagLayer.Tests.csproj",
]

CSHARPIER_TARGETS = [
    "src",
    "tests",
]

STYLE_DIAGNOSTICS = [
    "IDE0007",
    "IDE0008",
    "IDE0028",
    "IDE0300",
    "IDE0301",
    "IDE0302",
    "IDE0303",
    "IDE0304",
    "IDE0048",
    "IDE0054",
    "IDE0074",
    "IDE0078",
    "IDE0083",
    "IDE0150",
]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--write", action="store_true", help="Apply formatting in place.")
    mode.add_argument("--check", action="store_true", help="Fail if any file would change.")
    args = parser.parse_args()

    dotnet = shutil.which("dotnet")
    if not dotnet:
        raise FileNotFoundError("Install the .NET SDK version pinned in global.json and put dotnet on PATH.")

    profile, game = installation_paths()
    environment = child_environment(profile, game)
    # dotnet format refuses -p: for no good reason, so cram TargetFrameworkRootPath into the env instead
    environment["TargetFrameworkRootPath"] = reference_assemblies()

    subprocess.run(
        [dotnet, "tool", "restore"],
        cwd=ROOT,
        env=environment,
        check=True,
    )

    for project in PROJECTS:
        subprocess.run(
            [dotnet, "restore", project, "--ignore-failed-sources", "--nologo", "-p:NuGetAudit=false"],
            cwd=ROOT,
            env=environment,
            check=True,
        )

    # Run CSharpier last since dotnet format changes declarations/initializers
    for project in PROJECTS:
        format_style(dotnet, project, args.write, environment)

    if args.write:
        subprocess.run([dotnet, "csharpier", "format", *CSHARPIER_TARGETS], cwd=ROOT, env=environment, check=True)
    else:
        subprocess.run([dotnet, "csharpier", "check", *CSHARPIER_TARGETS], cwd=ROOT, env=environment, check=True)


def format_style(dotnet, project, write, environment):
    command = [dotnet, "format", "style", project, "--diagnostics", *STYLE_DIAGNOSTICS, "--severity", "info"]
    if not write:
        command.append("--verify-no-changes")
    subprocess.run(command, cwd=ROOT, env=environment, check=True)


if __name__ == "__main__":
    main()
