set windows-shell := ["powershell.exe", "-NoLogo", "-NoProfile", "-Command"]

python := if os_family() == "windows" { "python" } else { "python3" }

[private]
default:
    @just --list

# Build plugin and tests
build:
    {{python}} -B scripts/build-and-test.py --build-only

# Build, run offline tests, and package dist/
test:
    {{python}} -B scripts/build-and-test.py

# Run offline tests on the existing build
retest:
    {{python}} -B scripts/test-existing-build.py

# Build Thunderstore zip in dist/
package:
    {{python}} -B scripts/package.py

# Test pushed main commit and cut a GitHub release
release:
    {{python}} -B scripts/release.py

# Run dotnet format + CSharpier
format:
    {{python}} -B scripts/format.py --write

# Check formatting
format-check:
    {{python}} -B scripts/format.py --check
