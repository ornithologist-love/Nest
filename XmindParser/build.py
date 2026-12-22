#!/usr/bin/env python3
"""Unified build script for XmindParser."""

from __future__ import annotations

import argparse
import json
import re
import shutil
import subprocess
import sys
import uuid
from pathlib import Path

HOST_RUNTIME_DLL_RE = re.compile(
    r"^(Avalonia(?:\.|$)|Semi\.|FluentIcons\.|Heron\.Client(?:Framework|Controls)|"
    r"CommunityToolkit\.Mvvm(?:\.|$)|Microsoft\.Extensions\.|Serilog(?:\.|$))"
)

ALL_TARGETS = ("cli", "plugin", "app")


def read_manifest(repo: Path) -> dict:
    manifest_path = repo / "Facade" / "Heron" / "Client.Plugin.XmindParser" / "plugin.json"
    return json.loads(manifest_path.read_text(encoding="utf-8"))


def make_staging(binary_root: Path) -> Path:
    staging = binary_root / "Staging" / uuid.uuid4().hex
    staging.parent.mkdir(parents=True, exist_ok=True)
    return staging


def assert_inside_binaries(binary_root: Path, candidate: Path) -> Path:
    resolved = candidate.resolve()
    root_resolved = binary_root.resolve()
    if root_resolved not in resolved.parents:
        raise RuntimeError(f"Artifact path must be inside {root_resolved}: {resolved}")
    return resolved


def finalize_output(binary_root: Path, staging: Path, output: Path) -> Path:
    assert_inside_binaries(binary_root, staging)
    assert_inside_binaries(binary_root, output)
    output.parent.mkdir(parents=True, exist_ok=True)
    if output.exists():
        shutil.rmtree(output)
    shutil.move(str(staging), str(output))
    return output


def run_dotnet(repo: Path, args: list[str]) -> None:
    cmd = ["dotnet", *args]
    print(f"+ {' '.join(cmd)}", flush=True)
    result = subprocess.run(cmd, cwd=repo)
    if result.returncode != 0:
        raise SystemExit(result.returncode)


def verify_required(staging: Path, files: list[str], label: str) -> None:
    for name in files:
        if not (staging / name).is_file():
            raise RuntimeError(f"Missing {label} file: {name}")


def build_cli(
    repo: Path,
    binary_root: Path,
    version: str,
    cfg: str,
    framework_feed: str | None,
    self_contained: bool,
) -> None:
    project = repo / "Source" / "XmindParser.Cli" / "XmindParser.Cli.csproj"
    staging = make_staging(binary_root)
    output = binary_root / "XmindParser.Cli" / version
    args = [
        "publish", str(project),
        "-c", cfg,
        "-r", "win-x64",
        "--self-contained", "true" if self_contained else "false",
        "-o", str(staging),
        "--nologo",
    ]
    if framework_feed:
        args.append(f"-p:HeronFrameworkFeed={Path(framework_feed).resolve()}")
    run_dotnet(repo, args)
    verify_required(staging, ["XmindParser.exe", "XmindParser.Core.dll"], "CLI")
    finalize_output(binary_root, staging, output)
    print(f"CLI app: {output / 'XmindParser.exe'}")


def build_plugin(
    repo: Path,
    binary_root: Path,
    manifest: dict,
    cfg: str,
    framework_feed: str | None,
) -> None:
    project = repo / "Facade" / "Heron" / "Client.Plugin.XmindParser" / "Heron.Plugin.XmindParser.csproj"
    staging = make_staging(binary_root)
    output = binary_root / manifest["id"] / manifest["version"]
    args = [
        "publish", str(project),
        "-c", cfg,
        "-o", str(staging),
        "--nologo",
    ]
    if framework_feed:
        args.append(f"-p:HeronFrameworkFeed={Path(framework_feed).resolve()}")
    run_dotnet(repo, args)

    for dll in staging.rglob("*.dll"):
        if HOST_RUNTIME_DLL_RE.match(dll.name):
            dll.unlink()

    verify_required(
        staging,
        ["plugin.json", "Heron.Plugin.XmindParser.dll", "XmindParser.Core.dll", "XmindParser.Client.dll"],
        "plugin",
    )
    finalize_output(binary_root, staging, output)
    print(f"Plugin package: {output}")


def build_app(
    repo: Path,
    binary_root: Path,
    version: str,
    cfg: str,
    framework_feed: str | None,
    self_contained: bool,
) -> None:
    project = repo / "Facade" / "Standalone" / "XmindParser.App" / "XmindParser.App.csproj"
    staging = make_staging(binary_root)
    output = binary_root / "XmindParser.App" / version
    args = [
        "publish", str(project),
        "-c", cfg,
        "-r", "win-x64",
        "--self-contained", "true" if self_contained else "false",
        "-o", str(staging),
        "--nologo",
    ]
    if framework_feed:
        args.append(f"-p:HeronFrameworkFeed={Path(framework_feed).resolve()}")
    run_dotnet(repo, args)
    verify_required(
        staging,
        ["XmindParser.App.exe", "XmindParser.Core.dll", "XmindParser.Client.dll", "Heron.ClientControls.dll"],
        "standalone app",
    )
    finalize_output(binary_root, staging, output)
    print(f"Standalone app: {output / 'XmindParser.App.exe'}")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Build XmindParser targets.")
    parser.add_argument(
        "-t", "--target",
        nargs="+",
        choices=[*ALL_TARGETS, "all"],
        default=["all"],
        help="Build target(s): cli, plugin, app, or all (default: all).",
    )
    parser.add_argument(
        "-c", "--configuration",
        choices=["Debug", "Release"],
        default="Release",
        help="Build configuration (default: Release).",
    )
    parser.add_argument(
        "--framework-feed",
        help="Optional path to local Heron framework NuGet packages.",
    )
    parser.add_argument(
        "--framework-dependent",
        action="store_true",
        help="Publish standalone executables without bundling the .NET runtime.",
    )
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    repo = Path(__file__).resolve().parent
    binary_root = repo / "Binaries"
    manifest = read_manifest(repo)
    version = manifest["version"]
    self_contained = not args.framework_dependent

    targets: list[str] = []
    for t in args.target:
        if t == "all":
            for item in ALL_TARGETS:
                if item not in targets:
                    targets.append(item)
        elif t not in targets:
            targets.append(t)

    for t in targets:
        if t == "cli":
            build_cli(repo, binary_root, version, args.configuration, args.framework_feed, self_contained)
        elif t == "plugin":
            build_plugin(repo, binary_root, manifest, args.configuration, args.framework_feed)
        elif t == "app":
            build_app(repo, binary_root, version, args.configuration, args.framework_feed, self_contained)

    return 0


if __name__ == "__main__":
    sys.exit(main())
