"""Thunderstore upload rules for the package sources.

Rules follow https://wiki.thunderstore.io/mods/creating-a-package and
https://wiki.thunderstore.io/mods/updating-a-package.
"""

import re

from tooling import ROOT, require

PACKAGE = ROOT / "package"
VERSION = re.compile(r"\d+\.\d+\.\d+")


def check_sources(manifest):
    name = manifest["name"]
    version = manifest["version_number"]

    require(re.fullmatch(r"[A-Za-z0-9_]{1,128}", name), "Package name must be 1-128 characters of A-Z a-z 0-9 _")
    require(
        isinstance(manifest["description"], str) and len(manifest["description"]) <= 250,
        "Package description must be at most 250 characters",
    )
    require(VERSION.fullmatch(version), "version_number must be Major.Minor.Patch without a suffix")
    require(isinstance(manifest["website_url"], str), "website_url must be a string, even if empty")
    require(
        manifest["dependencies"] == ["denikson-BepInExPack_Valheim-5.4.2351"],
        "Package dependencies changed",
    )

    png = (PACKAGE / "icon.png").read_bytes()
    require(png[:8] == b"\x89PNG\r\n\x1a\n" and png[16:24] == b"\0\0\x01\0\0\0\x01\0", "Icon is not a 256x256 PNG")

    (ROOT / "README.md").read_text(encoding="utf-8")  # Blows up here if someone saved it as ANSI

    # Make sure csproj, Plugin.cs, and CHANGELOG all match manifest.json before we lock in a version
    project = (ROOT / "src/DiagLayer/DiagLayer.csproj").read_text(encoding="utf-8")
    require(f"<Version>{version}</Version>" in project, f"DiagLayer.csproj <Version> is not {version}")

    plugin = (ROOT / "src/DiagLayer/Plugin.cs").read_text(encoding="utf-8")
    require(f'"DiagLayer", "{version}")]' in plugin, f"Plugin.cs BepInPlugin version is not {version}")

    release_notes(version)


def release_notes(version):
    """Return the text of the newest changelog section, which has to be the one for this version."""
    changelog = (PACKAGE / "CHANGELOG.md").read_text(encoding="utf-8")
    latest = re.search(r"^## (\S+)[^\n]*(.*?)(?=^## |\Z)", changelog, re.MULTILINE | re.DOTALL)
    require(latest and latest.group(1) == version, f"CHANGELOG.md does not start with a ## {version} section")

    notes = latest.group(2).strip()
    require(notes, f"The ## {version} section in CHANGELOG.md is empty")
    return notes
