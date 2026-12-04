"""Select CI consumers from changed paths without requiring third-party packages.

规则按"改动会影响什么"给出最小够用的校验, 而不是把所有路径都映射到全部校验:

- `.github/workflows/**`、本脚本、`tests/ci/**` 只影响 CI 自身, 跑 actionlint 与规则单测即可;
- `src/Dsh.Android/**` 只影响 APK, 不牵动桌面入口;
- `tests/Dsh.Tests/**` 只影响测试本身, 不必重建发布档;
- 构建元数据、原生源码、其余 `src/**`、`scripts/**` 与未知路径影响入口产物, 连发布档一起验证;
- 纯文档改动不触发任何校验。
"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys


DOCUMENTATION_PREFIXES = ("docs/", "plans/", ".omo/", ".github/ISSUE_TEMPLATE/")

# 构建元数据: 改这些等于改所有入口的产物与发布档。
BUILD_METADATA_NAMES = {
    "Directory.Build.props",
    "Directory.Build.targets",
    "Directory.Packages.props",
    "global.json",
    "NuGet.Config",
}
BUILD_METADATA_SUFFIXES = (".csproj", ".props", ".targets", ".slnx", ".sln")


def is_documentation(path):
    if path.startswith(DOCUMENTATION_PREFIXES):
        return True
    if path == ".github/PULL_REQUEST_TEMPLATE.md":
        return True
    return "/" not in path and (
        path.endswith(".md") or path == "LICENSE" or path.startswith("LICENSE.")
    )


def is_build_metadata(path):
    name = os.path.basename(path)
    return name in BUILD_METADATA_NAMES or path.endswith(BUILD_METADATA_SUFFIXES)


def is_ci_itself(path):
    if path.startswith(".github/workflows/"):
        return path.endswith((".yml", ".yaml"))
    return path == "scripts/select-ci.py" or path.startswith("tests/ci/")


def classify_changes(paths, event, aot=False, full=False):
    """Return consumer selections; paths may name files that no longer exist."""
    full = full or event == "workflow_dispatch"
    tests = full
    # 发布档(AOT/APK)验证的是入口产物: 只有测试工程自身的改动不必重建它们。
    publishing = full
    validate = full
    android = full
    for path in paths:
        if is_build_metadata(path):
            # 构建元数据先于文档判定: docs/*.props 仍是构建输入。
            tests = publishing = True
        elif is_documentation(path):
            continue
        elif is_ci_itself(path):
            validate = True
        elif path.startswith("src/Dsh.Android/"):
            android = True
        elif path.startswith("tests/Dsh.Tests/"):
            tests = True
        else:
            tests = publishing = True
    return {
        "tests": tests,
        # The APK bundles the same shared assemblies the desktop entries publish.
        "android": android or publishing,
        "aot": publishing and (aot if event == "workflow_dispatch" else event == "pull_request"),
        "validate": validate,
    }


def changed_paths(base, head):
    result = subprocess.run(
        ["git", "diff", "--no-renames", "--name-only", "-z", base, head, "--"],
        stdout=subprocess.PIPE,
        check=True,
    )
    return [os.fsdecode(path) for path in result.stdout.split(b"\0") if path]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--event", required=True, choices=("push", "pull_request", "workflow_dispatch"))
    parser.add_argument("--base", required=True)
    parser.add_argument("--head", required=True)
    parser.add_argument("--aot", required=True, choices=("true", "false"))
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    full = args.event == "workflow_dispatch" or (
        args.event == "push" and (not args.base or set(args.base) == {"0"})
    )
    try:
        paths = [] if full else changed_paths(args.base, args.head)
    except (OSError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Unable to determine CI changes: {error}\n")
    selection = classify_changes(paths, args.event, args.aot == "true", full=full)
    lines = [f"{key}={json.dumps(value, separators=(',', ':'))}\n" for key, value in selection.items()]
    if args.output is None:
        sys.stdout.write("".join(lines))
    else:
        with args.output.open("a", encoding="utf-8") as output:
            output.writelines(lines)


if __name__ == "__main__":
    main()