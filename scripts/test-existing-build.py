"""Run the offline suite in the locally installed Unity Mono runtime."""

import argparse
import ctypes
import os
from pathlib import Path
import re
import subprocess
import sys

from tooling import ROOT, TEST_EXECUTABLE, child_environment, configured_directory, installation_paths, managed_path


def mono_library(game):
    override = os.environ.get("DIAGLAYER_MONO_LIBRARY")
    if override:
        path = Path(override).expanduser().resolve()
        if not path.is_file():
            raise FileNotFoundError(f"DIAGLAYER_MONO_LIBRARY does not exist: {path}")
        return path

    names = {
        "win32": ("mono-2.0-bdwgc.dll",),
        "linux": ("libmonobdwgc-2.0.so", "libmono-2.0-bdwgc.so"),
        "darwin": ("libmonobdwgc-2.0.dylib", "libmono-2.0-bdwgc.dylib"),
    }
    if sys.platform not in names:
        raise RuntimeError("Set DIAGLAYER_MONO_LIBRARY for this platform.")

    folder = game / "MonoBleedingEdge/EmbedRuntime"
    matches = [folder / name for name in names[sys.platform] if (folder / name).is_file()]
    if len(matches) != 1:
        raise RuntimeError(
            f"Expected one Unity Mono library under {folder}; set DIAGLAYER_MONO_LIBRARY explicitly."
        )
    return matches[0]


def run_suite(runtime, game, executable, mode, extra_args=None):
    def bind(name, result, *arguments):
        function = getattr(runtime, name)
        function.restype = result
        function.argtypes = list(arguments)
        return function

    pointer = ctypes.c_void_p
    string = ctypes.c_char_p
    integer = ctypes.c_int

    set_dirs = bind("mono_set_dirs", None, string, string)
    set_assemblies = bind("mono_set_assemblies_path", None, string)
    config_parse = bind("mono_config_parse", None, string)
    initialize = bind("mono_jit_init_version", pointer, string, string)
    register = bind("mono_add_internal_call", None, string, pointer)
    open_assembly = bind("mono_domain_assembly_open", pointer, pointer, string)
    execute = bind("mono_jit_exec", integer, pointer, pointer, integer, ctypes.POINTER(string))
    cleanup = bind("mono_jit_cleanup", None, pointer)

    managed = str(managed_path(game)).encode("utf-8")
    set_dirs(managed, str(game / "MonoBleedingEdge/etc").encode("utf-8"))
    set_assemblies(managed)
    config_parse(None)

    domain = initialize(b"DiagLayerTests", b"v4.0.30319")
    if not domain:
        raise RuntimeError("Game Mono runtime did not initialize.")

    try:
        def quaternion_identity(_euler, result):
            values = ctypes.cast(result, ctypes.POINTER(ctypes.c_float))
            for index, value in enumerate((0, 0, 0, 1)):
                values[index] = value

        def vector_zero(result):
            values = ctypes.cast(result, ctypes.POINTER(ctypes.c_float))
            for index in range(3):
                values[index] = 0

        def vector2_zero(result):
            values = ctypes.cast(result, ctypes.POINTER(ctypes.c_float))
            values[0] = 0
            values[1] = 0

        # Fake just enough Unity icalls to keep mono from crashing. Hold onto the list so ctypes doesn't GC them.
        callbacks = [
            (
                "UnityEngine.Application::get_platform",
                ctypes.CFUNCTYPE(integer)(lambda: 44 if mode == "server" else 2),
            ),
            ("UnityEngine.Object::GetOffsetOfInstanceIDInCPlusPlusObject", ctypes.CFUNCTYPE(integer)(lambda: 0)),
            ("UnityEngine.Object::CurrentThreadIsMainThread", ctypes.CFUNCTYPE(integer)(lambda: 1)),
            ("UnityEngine.Animator::StringToHash_Injected", ctypes.CFUNCTYPE(integer, pointer)(lambda span: 0)),
            ("UnityEngine.Random::get_value", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 0.5)),
            (
                "UnityEngine.Random::Range",
                ctypes.CFUNCTYPE(ctypes.c_float, ctypes.c_float, ctypes.c_float)(
                    lambda low, high: (low + high) * 0.5
                ),
            ),
            (
                "UnityEngine.Random::RandomRangeInt",
                ctypes.CFUNCTYPE(integer, integer, integer)(
                    lambda low, high: (low + high - 1) // 2 if high > low else low
                ),
            ),
            (
                "UnityEngine.Quaternion::Internal_FromEulerRad_Injected",
                ctypes.CFUNCTYPE(None, pointer, pointer)(quaternion_identity),
            ),
            ("UnityEngine.Random::get_insideUnitSphere_Injected", ctypes.CFUNCTYPE(None, pointer)(vector_zero)),
            ("UnityEngine.Random::GetRandomUnitCircle", ctypes.CFUNCTYPE(None, pointer)(vector2_zero)),
            (
                "UnityEngine.Component::get_gameObject_Injected",
                ctypes.CFUNCTYPE(pointer, pointer)(lambda component: None),
            ),
            (
                "UnityEngine.Component::get_transform_Injected",
                ctypes.CFUNCTYPE(pointer, pointer)(lambda component: None),
            ),
            (
                "UnityEngine.Behaviour::set_enabled_Injected",
                ctypes.CFUNCTYPE(None, pointer, integer)(lambda component, enabled: None),
            ),
            (
                "UnityEngine.GameObject::SetActive_Injected",
                ctypes.CFUNCTYPE(None, pointer, integer)(lambda game_object, active: None),
            ),
            (
                "UnityEngine.Transform::get_position_Injected",
                ctypes.CFUNCTYPE(None, pointer, pointer)(lambda transform, result: vector_zero(result)),
            ),
            (
                "UnityEngine.Transform::get_rotation_Injected",
                ctypes.CFUNCTYPE(None, pointer, pointer)(quaternion_identity),
            ),
            (
                "UnityEngine.Quaternion::Internal_ToEulerRad_Injected",
                ctypes.CFUNCTYPE(None, pointer, pointer)(lambda rotation, result: vector_zero(result)),
            ),
            (
                "UnityEngine.Quaternion::LookRotation_Injected",
                ctypes.CFUNCTYPE(None, pointer, pointer, pointer)(
                    lambda forward, up, result: quaternion_identity(None, result)
                ),
            ),
            (
                "UnityEngine.Random::get_rotation_Injected",
                ctypes.CFUNCTYPE(None, pointer)(lambda result: quaternion_identity(None, result)),
            ),
            ("UnityEngine.Time::get_frameCount", ctypes.CFUNCTYPE(integer)(lambda: 1)),
            ("UnityEngine.Time::get_fixedTime", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 0)),
            ("UnityEngine.Time::get_deltaTime", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 1 / 60)),
            ("UnityEngine.Time::get_unscaledTime", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 0)),
            ("UnityEngine.Time::get_realtimeSinceStartup", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 0)),
            ("UnityEngine.Time::get_time", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 0)),
            ("UnityEngine.Time::get_fixedDeltaTime", ctypes.CFUNCTYPE(ctypes.c_float)(lambda: 0.02)),
            ("UnityEngine.Screen::get_width", ctypes.CFUNCTYPE(integer)(lambda: 1920)),
            ("UnityEngine.Screen::get_height", ctypes.CFUNCTYPE(integer)(lambda: 1080)),
            ("UnityEngine.LayerMask::NameToLayer_Injected", ctypes.CFUNCTYPE(integer, pointer)(lambda span: 0)),
            # Valheim's ZoneSystem/Utils touches Application.persistentDataPath during WorldProbeTests
            (
                "UnityEngine.Application::get_persistentDataPath_Injected",
                ctypes.CFUNCTYPE(None, pointer)(lambda out_managed_span: None),
            ),
            (
                "UnityEngine.Object::Destroy_Injected",
                ctypes.CFUNCTYPE(None, pointer, ctypes.c_float)(lambda value, delay: None),
            ),
        ]

        for name, callback in callbacks:
            register(name.encode("ascii"), ctypes.cast(callback, pointer))

        test = str(executable).encode("utf-8")
        assembly = open_assembly(domain, test)
        if not assembly:
            raise RuntimeError("Mono could not open offline tests.")

        mono_args = [test, b"--mode", mode.encode("ascii")] + [arg.encode("utf-8") for arg in (extra_args or ())]
        argv = (string * (len(mono_args) + 1))(*mono_args, None)
        return execute(domain, assembly, len(mono_args), argv)
    finally:
        cleanup(domain)


SUMMARY_PATTERN = re.compile(
    r"Test Count:\s*(\d+),\s*Passed:\s*(\d+),\s*Failed:\s*(\d+),\s*"
    r"Warnings:\s*(\d+),\s*Inconclusive:\s*(\d+),\s*Skipped:\s*(\d+)"
)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--mode",
        choices=("client", "server"),
        default=None,
        help="Run a single role pass instead of running both roles.",
    )
    parser.add_argument(
        "--where",
        default=None,
        help="Optional NUnit test selection expression.",
    )
    parser.add_argument(
        "--worker",
        action="store_true",
        help=argparse.SUPPRESS,
    )
    args = parser.parse_args()

    if not args.worker:
        profile, game = installation_paths()
        if args.mode == "client":
            cases = [("client", game)]
        elif args.mode == "server":
            server = (
                configured_directory("DEDICATED_SERVER_PATH")
                if os.environ.get("DEDICATED_SERVER_PATH")
                else game
            )
            cases = [("server", server)]
        else:
            cases = [("client", game)]
            if os.environ.get("DEDICATED_SERVER_PATH"):
                cases.append(("server", configured_directory("DEDICATED_SERVER_PATH")))

        passed = 0
        for mode, installation in cases:
            environment = child_environment(profile, installation)
            command = [sys.executable, "-B", str(Path(__file__).resolve()), "--worker", "--mode", mode]
            if args.where:
                command.extend(["--where", args.where])

            suite = subprocess.Popen(
                command,
                cwd=ROOT,
                env=environment,
                stdout=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                errors="replace",
            )

            summary = None
            for line in suite.stdout:
                print(line, end="", flush=True)
                match = SUMMARY_PATTERN.search(line)
                if match:
                    summary = tuple(int(group) for group in match.groups())

            if suite.wait() != 0:
                return suite.returncode
            if summary is None:
                raise RuntimeError(f"The {mode} suite did not report an NUnit summary.")

            _, role_passed, failed, _, inconclusive, skipped = summary
            if failed != 0 or inconclusive != 0 or (not args.where and role_passed <= 0):
                raise RuntimeError(
                    f"The {mode} suite failed summary checks "
                    f"(passed={role_passed}, failed={failed}, inconclusive={inconclusive}, skipped={skipped})."
                )

            passed += role_passed

        if passed <= 0:
            raise RuntimeError("No test cases matched the requested filter.")

        print(f"PASS: {passed} test cases")
        return 0

    if ctypes.sizeof(ctypes.c_void_p) != 8:
        raise RuntimeError("Use 64-bit Python to load Valheim's 64-bit Mono runtime.")
    if not TEST_EXECUTABLE.is_file():
        raise FileNotFoundError("Build the offline tests with scripts/build-and-test.py first.")

    profile, game = installation_paths()
    if args.mode == "server" and os.environ.get("DEDICATED_SERVER_PATH"):
        game = configured_directory("DEDICATED_SERVER_PATH")
    os.environ.update(child_environment(profile, game))
    role_filter = "cat != ClientOnly" if args.mode == "server" else "cat != ServerOnly"
    where = f"({role_filter}) && ({args.where})" if args.where else role_filter
    extra_args = ["--noheader", "--noresult", "--workers=0", "--where", where]
    library = mono_library(game)
    dll_directory = os.add_dll_directory(str(library.parent)) if os.name == "nt" else None
    try:
        runtime = ctypes.CDLL(str(library), mode=ctypes.RTLD_GLOBAL)
        return run_suite(runtime, game, TEST_EXECUTABLE, args.mode, extra_args)
    finally:
        if dll_directory is not None:
            dll_directory.close()


if __name__ == "__main__":
    sys.exit(main())
