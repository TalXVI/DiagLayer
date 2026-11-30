"""Shared paths and child-process environment for the offline tools."""

import os
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TEST_EXECUTABLE = ROOT / "tests/DiagLayer.Tests/bin/Release/net48/DiagLayer.Tests.exe"
PLUGIN_DLL = "src/DiagLayer/bin/Release/net48/DiagLayer.dll"
PACKAGE_DLL = "BepInEx/plugins/DiagLayer/DiagLayer.dll"


def require(condition, message):
    # Don't use assert, python -O strips it
    if not condition:
        raise SystemExit("FAIL: " + message)


def load_local_env():
    env_file = ROOT / ".env.local"
    if not env_file.is_file():
        return

    for raw in env_file.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        key = key.strip()
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
            value = value[1:-1]
        if key:
            os.environ.setdefault(key, value)


def configured_directory(variable, default=None):
    load_local_env()
    value = os.environ.get(variable) or default
    if not value:
        raise RuntimeError(f"Set {variable} to your local installation directory.")
    path = Path(value).expanduser().resolve()
    if not path.is_dir():
        raise FileNotFoundError(f"{variable} directory does not exist: {path}")
    return path


def installation_paths():
    game_default = None
    if os.name == "nt" and os.environ.get("PROGRAMFILES(X86)"):
        game_default = Path(os.environ["PROGRAMFILES(X86)"]) / "Steam/steamapps/common/Valheim"

    return (
        configured_directory("PROFILE_PATH"),
        configured_directory("VALHEIM_PATH", game_default),
    )


def child_environment(profile, game):
    return dict(
        os.environ,
        PROFILE_PATH=str(profile),
        VALHEIM_PATH=str(game),
        PYTHONDONTWRITEBYTECODE="1",
        DOTNET_CLI_TELEMETRY_OPTOUT="1",
        DOTNET_GENERATE_ASPNET_CERTIFICATE="false",
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false",
        DOTNET_CLI_HOME=str(ROOT / ".dotnet-home"),
        MSBUILDDISABLENODEREUSE="1",
        DOTNET_CLI_USE_MSBUILD_SERVER="0",
    )


def managed_path(game):
    candidates = [game / name / "Managed" for name in ("valheim_Data", "valheim_server_Data")]
    existing = [p for p in candidates if (p / "assembly_valheim.dll").is_file()]
    if len(existing) != 1:
        raise RuntimeError(f"Expected one client or dedicated-server managed directory under {game}.")
    return existing[0]


def reference_assemblies():
    package_cache = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
    default = package_cache / "microsoft.netframework.referenceassemblies.net48/1.0.3/build"
    root = configured_directory("DIAGLAYER_REFERENCE_ASSEMBLIES_PATH", default)

    if not (root / ".NETFramework/v4.8/mscorlib.dll").is_file():
        raise FileNotFoundError(f"Missing .NET Framework 4.8 reference assemblies under {root}")
    return str(root) + os.sep
