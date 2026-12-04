"""Consumer-visible coverage for the dependency-free CI selector."""
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "select-ci.py"
SPEC = importlib.util.spec_from_file_location("select_ci", SCRIPT)
SELECTOR = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SELECTOR)


class SelectionTests(unittest.TestCase):
    def assert_selection(self, paths, *, tests=False, publishing=False, android=None,
                         aot=False, validate=False, event="pull_request", manual_aot=False):
        # The APK bundles the same shared assemblies as the desktop entries, so it
        # follows publishing wherever the selection is conservative; pass android
        # explicitly only to pin that down.
        self.assertEqual(
            SELECTOR.classify_changes(paths, event, manual_aot),
            {"tests": tests, "android": publishing if android is None else android,
             "aot": aot, "validate": validate},
        )

    def test_documentation_only_runs_nothing(self):
        self.assert_selection([
            "README.md", "CONTRIBUTING.md", "docs/guide/nested.txt", "plans/ci.md",
            ".omo/state.json", "LICENSE", "LICENSE.MIT",
            ".github/ISSUE_TEMPLATE/bug.yml", ".github/PULL_REQUEST_TEMPLATE.md",
        ])

    def test_build_metadata_is_not_hidden_by_documentation_paths(self):
        for path in ("docs/Directory.Build.props", "plans/Fixture.csproj", ".omo/build.targets"):
            with self.subTest(path=path):
                self.assert_selection([path], tests=True, publishing=True, aot=True)

    def test_build_metadata_is_always_conservative(self):
        for path in (
            "tests/Dsh.Tests/Dsh.Tests.csproj", "tests/Dsh.Tests/Directory.Build.props",
            "tests/Dsh.Tests/custom.targets", "Directory.Build.props", "global.json",
            "DeepSeekHarness.slnx", "NuGet.Config",
        ):
            with self.subTest(path=path):
                self.assert_selection([path], tests=True, publishing=True, aot=True)

    def test_ci_itself_only_requires_validation(self):
        # CI 自身的改动由 actionlint 与选测规则单测把关, 不必为此再跑一遍全部测试。
        for path in (
            ".github/workflows/ci.yml", ".github/workflows/ci-tests.yml",
            ".github/workflows/release.yml", ".github/workflows/new-job.yaml",
            "scripts/select-ci.py", "tests/ci/test_select_ci.py", "tests/ci/test_other.py",
        ):
            with self.subTest(path=path):
                self.assert_selection([path], validate=True)

    def test_android_only_change_builds_only_the_apk(self):
        self.assert_selection(["src/Dsh.Android/MainActivity.cs"], android=True)

    def test_test_project_change_runs_tests_without_publishing(self):
        for path in (
            "tests/Dsh.Tests/UnitTests.cs", "tests/Dsh.Tests/Fixtures/prompt.md",
            "tests/Dsh.Tests/TuiRawModeEndToEndTests.cs", "tests/Dsh.Tests/DeletedTests.cs",
        ):
            with self.subTest(path=path):
                self.assert_selection([path], tests=True)

    def test_source_change_covers_tests_and_publishing(self):
        # 嵌入到产物里的 markdown 不是文档: 它随程序集一起发布。
        for path in (
            "src/Dsh.Core/Agent.cs", "src/Dsh.Gui/ViewModels/MainViewModel.cs",
            "src/Dsh.Tui/ChatWindow.cs", "src/Dsh.Core/prompts/system.md",
            "assets/README.md", "scripts/smoke-web-host.ps1", "native/plugin_guard/guard.c",
            "tests/Dsh.NativePluginSample/SamplePlugin.cs", "unexpected/path",
        ):
            with self.subTest(path=path):
                self.assert_selection([path], tests=True, publishing=True, aot=True)

    def test_mixed_paths_take_the_union(self):
        self.assert_selection(
            ["docs/ci.md", "tests/Dsh.Tests/UnitTests.cs", ".github/workflows/release.yml"],
            tests=True, validate=True,
        )
        self.assert_selection(
            ["README.md", "tests/Dsh.Tests/UnitTests.cs", "src/Dsh.Android/MainActivity.cs"],
            tests=True, android=True,
        )

    def test_push_does_not_add_aot(self):
        self.assert_selection(["src/Dsh.Core/Agent.cs"], event="push", tests=True, publishing=True)

    def test_manual_runs_everything_except_opted_out_aot(self):
        for aot in (False, True):
            with self.subTest(aot=aot):
                self.assert_selection([], event="workflow_dispatch", manual_aot=aot,
                                      tests=True, publishing=True, aot=aot, validate=True)


class CommandLineTests(unittest.TestCase):
    def run_selector(self, *, event="push", base="HEAD", head="HEAD", aot="false",
                     output=None, cwd=ROOT):
        command = [sys.executable, str(SCRIPT), "--event", event, "--base", base,
                   "--head", head, "--aot", aot]
        if output is not None:
            command.extend(["--output", str(output)])
        return subprocess.run(command, cwd=cwd, capture_output=True, text=True)

    def parse_output(self, output):
        return {
            key: json.loads(value)
            for key, value in (line.split("=", 1) for line in output.splitlines())
        }

    def test_initial_push_does_not_need_diffable_revisions(self):
        for base in ("", "0" * 40):
            with self.subTest(base=base):
                result = self.run_selector(base=base, head="invalid-revision", aot="true")
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(self.parse_output(result.stdout), {
                    "tests": True, "android": True, "aot": False, "validate": True,
                })

    def test_manual_bypasses_git_and_honors_aot_input(self):
        for aot in ("true", "false"):
            with self.subTest(aot=aot):
                result = self.run_selector(event="workflow_dispatch", base="invalid-base",
                                           head="invalid-head", aot=aot)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(self.parse_output(result.stdout), {
                    "tests": True, "android": True, "aot": aot == "true", "validate": True,
                })

    def test_invalid_git_revisions_fail_without_selection_output(self):
        for event, base, head in (
            ("push", "invalid-base:revision", "HEAD"),
            ("push", "HEAD", "invalid-head:revision"),
            ("pull_request", "0" * 40, "HEAD"),
            ("pull_request", "", "HEAD"),
        ):
            with self.subTest(event=event, base=base, head=head):
                result = self.run_selector(event=event, base=base, head=head)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(result.stdout, "")

    def test_output_file_is_appended_and_empty_diff_runs_nothing(self):
        with tempfile.TemporaryDirectory(dir=ROOT) as directory:
            output = Path(directory) / "github-output"
            output.write_text("existing=value\n", encoding="utf-8")
            result = self.run_selector(output=output)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(result.stdout, "")
            contents = output.read_text(encoding="utf-8")
            self.assertTrue(contents.startswith("existing=value\n"))
            self.assertEqual(self.parse_output(contents.removeprefix("existing=value\n")), {
                "tests": False, "android": False, "aot": False, "validate": False,
            })

    def test_real_git_diff_preserves_newlines_in_paths(self):
        with tempfile.TemporaryDirectory(dir=ROOT) as directory:
            root = Path(directory)
            def git(*args):
                return subprocess.run(["git", *args], cwd=root, check=True,
                                      capture_output=True, text=True).stdout.strip()
            git("init")
            git("-c", "user.name=CI Selector", "-c", "user.email=selector@example.invalid",
                "commit", "--allow-empty", "-m", "Base")
            base = git("rev-parse", "HEAD")
            source = root / "src" / "embedded\nprompt.md"
            source.parent.mkdir()
            source.write_text("A production prompt", encoding="utf-8")
            git("add", "--", "src")
            git("-c", "user.name=CI Selector", "-c", "user.email=selector@example.invalid",
                "commit", "-m", "Prompt")
            result = self.run_selector(event="pull_request", base=base, head="HEAD", cwd=root)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(self.parse_output(result.stdout), {
                "tests": True, "android": True, "aot": True, "validate": False,
            })

    def test_rename_from_production_to_documentation_keeps_production_checks(self):
        with tempfile.TemporaryDirectory(dir=ROOT) as directory:
            root = Path(directory)
            def git(*args):
                return subprocess.run(["git", *args], cwd=root, check=True,
                                      capture_output=True, text=True).stdout.strip()
            git("init")
            source = root / "src" / "prompt.md"
            source.parent.mkdir()
            source.write_text("A production prompt", encoding="utf-8")
            git("add", "--", "src")
            git("-c", "user.name=CI Selector", "-c", "user.email=selector@example.invalid",
                "commit", "-m", "Production prompt")
            base = git("rev-parse", "HEAD")
            (root / "docs").mkdir()
            git("mv", "src/prompt.md", "docs/prompt.md")
            git("-c", "user.name=CI Selector", "-c", "user.email=selector@example.invalid",
                "commit", "-m", "Move prompt")
            result = self.run_selector(event="pull_request", base=base, head="HEAD", cwd=root)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(self.parse_output(result.stdout), {
                "tests": True, "android": True, "aot": True, "validate": False,
            })


if __name__ == "__main__":
    unittest.main()