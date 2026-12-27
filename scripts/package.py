"""Create a local Thunderstore ZIP from the built DLL."""

import hashlib
import json
import zipfile

from thunderstore import check_sources
from tooling import PACKAGE_DLL, PLUGIN_DLL, ROOT, require


def main():
    package = ROOT / "package"
    manifest = json.loads((package / "manifest.json").read_text(encoding="utf-8"))
    check_sources(manifest)

    built = ROOT / PLUGIN_DLL
    require(built.is_file(), f"Missing {PLUGIN_DLL}. Build the plugin first.")

    sources = {"README.md": ROOT / "README.md", "LICENSE": ROOT / "LICENSE", PACKAGE_DLL: built}
    members = ["manifest.json", "README.md", "CHANGELOG.md", "LICENSE", "icon.png", PACKAGE_DLL]
    output = ROOT / "dist" / (manifest["name"] + "-" + manifest["version_number"] + ".zip")
    output.parent.mkdir(exist_ok=True)

    with zipfile.ZipFile(output, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for member in members:
            info = zipfile.ZipInfo(member, date_time=(2026, 9, 30, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o100644 << 16
            archive.writestr(info, sources.get(member, package / member).read_bytes(), compresslevel=9)

    print(
        json.dumps(
            {
                "package": str(output),
                "sha256": hashlib.sha256(output.read_bytes()).hexdigest(),
                "dllSHA256": hashlib.sha256(built.read_bytes()).hexdigest(),
                "members": members,
            },
            indent=2,
        )
    )


if __name__ == "__main__":
    main()
