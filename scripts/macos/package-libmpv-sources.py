#!/usr/bin/env python3
"""Archive the exact source inputs and notices from a completed libmpv build."""

import argparse
import hashlib
import re
import subprocess
import tarfile
import zipfile
from pathlib import Path


PREFIX = "libmpv-macos-arm64"
NOTICE = re.compile(
    r"^(?:licen[cs]es?|copying|copyright|notices?|authors|patents|third[._-]party[._-]notices?)(?:[._-].*)?$",
    re.IGNORECASE,
)
NOTICE_ALIASES = {"ftl.txt", "gplv2.txt", "readme.ijg", "legal.txt"}


def git(directory, *args):
    return subprocess.check_output(["git", "-C", str(directory), *args], text=True).strip()


def checksum(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def source_manifest(work, repository, runtime, projects):
    recipe = f"https://github.com/iina/deps-buildscripts/tree/{git(work, 'rev-parse', 'HEAD')}"
    zapline = f"https://github.com/chrispatsatzis/zapline/tree/{git(repository, 'rev-parse', 'HEAD')}"
    lines = [
        f"Binary ZIP SHA-256: {checksum(runtime)}",
        f"IINA build scripts and patches: {recipe}",
        f"Zapline build wrapper and CI: {zapline}",
        "",
        "The source archive contains the fetched source archives and the source trees after patching.",
        "The IINA build scripts and patches are available at the commit linked above.",
        "To rebuild, see scripts/macos/build-libmpv.sh in the linked Zapline revision.",
        "The original archives can seed the IINA checkout's sources directory. The cloned",
        "source trees in this bundle include their submodules as fetched for this build.",
        "FFmpeg was built with --enable-gpl and --enable-version3 (GPLv3-or-later).",
        "",
        "Git source checkouts and recursive submodules used by this build:",
    ]
    for project in projects:
        if (project / ".git").exists():
            submodules = git(project, "submodule", "status", "--recursive")
            if any(line.startswith(("-", "U")) for line in submodules.splitlines()):
                raise ValueError(f"Incomplete submodule checkout in {project.name}")
            lines.extend([
                f"{project.name}: {git(project, 'remote', 'get-url', 'origin')}",
                git(project, "rev-parse", "HEAD"),
                submodules,
            ])
    lines.extend(["", "Source pins and download URLs:", (work / "versions.env").read_text()])
    return "\n".join(lines)


def archive_source(info):
    parts = Path(info.name).parts
    if ".git" in parts or (len(parts) > 1 and parts[1].startswith(".tmp_extract_")):
        return None
    return info


def notice_files(project):
    for path in sorted(project.rglob("*")):
        relative = path.relative_to(project)
        if ".git" in relative.parts or not path.is_file() or path.is_symlink():
            continue
        if (NOTICE.fullmatch(path.name) or path.name.lower() in NOTICE_ALIASES
                or any(part.lower() == "licenses" for part in relative.parts[:-1])):
            yield path


def package(work, repository, output):
    sources = work / "sources"
    projects = sorted(path for path in sources.iterdir() if path.is_dir() and not path.name.startswith("."))
    if not projects:
        raise ValueError(f"No dependency source trees in {sources}")

    runtime = output / f"{PREFIX}.zip"
    manifest = source_manifest(work, repository, runtime, projects)
    manifest_name = f"{PREFIX}-sources.txt"
    (output / manifest_name).write_text(manifest, encoding="utf-8")

    with tarfile.open(output / f"{PREFIX}-sources.tar.gz", "w:gz", compresslevel=3) as archive:
        archive.add(output / manifest_name, arcname=manifest_name)
        archive.add(sources, arcname="sources", filter=archive_source)
        for name in (".github/workflows/macos-libmpv.yml", "scripts/macos/build-libmpv.sh",
                     "scripts/macos/package-libmpv-sources.py", "LICENSE"):
            archive.add(repository / name, arcname=f"zapline/{name}")

    with zipfile.ZipFile(output / f"{PREFIX}-notices.zip", "w", zipfile.ZIP_DEFLATED) as archive:
        archive.writestr(manifest_name, manifest)
        for project in projects:
            notices = list(notice_files(project))
            if not notices:
                raise ValueError(f"No license or notice files found in {project.name}")
            for path in notices:
                archive.write(path, path.relative_to(sources))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("work", type=Path, help="IINA checkout containing the completed build")
    parser.add_argument("repository", type=Path, help="Zapline checkout used to build the runtime")
    parser.add_argument("output", type=Path, help="Directory holding the runtime ZIP")
    args = parser.parse_args()
    package(args.work, args.repository, args.output)
