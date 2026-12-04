#!/usr/bin/env python3
"""Build a Quasimorph test package from a local, authorized Managed directory."""

import argparse
import json
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile


ROOT = Path(__file__).resolve().parent.parent
MOD_ASSEMBLIES = {
    "DisposablePersonnel.Core.dll",
    "DisposablePersonnel.Persistence.dll",
    "DisposablePersonnel.Providers.dll",
    "DisposablePersonnel.Presentation.dll",
    "DisposablePersonnel.Mod.dll",
}


def resolve_client_id(override=None, offline_only=False, default_file=None):
    if offline_only:
        if override is not None:
            raise ValueError("Offline-only packaging cannot specify a Twitch application ID")
        return ""
    if override is None:
        path = default_file if default_file is not None else ROOT / "config" / "twitch-public-client-id.txt"
        try:
            override = path.read_text(encoding="utf-8").strip()
        except (OSError, UnicodeError):
            raise ValueError("Project public Twitch application ID is missing; use --offline-only for a disconnected package") from None
    if re.fullmatch(r"[A-Za-z0-9_-]{1,128}", override) is None:
        raise ValueError("Twitch application ID must be a nonempty public application ID")
    return override


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--managed", required=True, type=Path, help="Quasimorph_Data/Managed directory")
    parser.add_argument("--output", required=True, type=Path, help="Destination ZIP for the native smoke test")
    parser.add_argument("--dotnet", default="dotnet", help=".NET SDK executable")
    pairing = parser.add_mutually_exclusive_group()
    pairing.add_argument("--twitch-client-id", help="Override the project's registered public Twitch application ID")
    pairing.add_argument("--offline-only", action="store_true", help="Explicitly build without Twitch pairing")
    args = parser.parse_args()
    managed = args.managed.resolve()
    output = args.output.resolve()
    if not managed.is_dir():
        parser.error("--managed must refer to an existing Managed directory")
    try:
        client_id = resolve_client_id(args.twitch_client_id, args.offline_only)
    except ValueError as error:
        parser.error(str(error))
    manifest = ROOT / "workshop" / "modmanifest.json"
    assemblies = json.loads(manifest.read_text(encoding="utf-8"))["Assemblies"]
    if len(assemblies) != len(MOD_ASSEMBLIES) or set(assemblies) != MOD_ASSEMBLIES:
        parser.error("The manifest must list each mod assembly exactly once")

    output.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix=".disposable-personnel-", dir=output.parent) as staging:
        staging = Path(staging)
        binaries = staging / "build"
        subprocess.run([
            args.dotnet, "build", str(ROOT / "src" / "Mod" / "DisposablePersonnel.Mod.csproj"),
            "--configuration", "Release", "--output", str(binaries),
            "--disable-build-servers", "-m:1", "-p:UseSharedCompilation=false",
            f"-p:QuasimorphManagedPath={managed}",
            f"-p:TwitchPublicClientId={client_id}",
        ], check=True)
        package = staging / "package.zip"
        with ZipFile(package, "w", compression=ZIP_DEFLATED) as archive:
            archive.write(manifest, manifest.name)
            for assembly in assemblies:
                archive.write(binaries / assembly, assembly)
        package.replace(output)
    print(f"Native test package: {output}")
    print("Twitch pairing configured: " + str(bool(client_id)).lower())


if __name__ == "__main__":
    main()
