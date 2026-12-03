import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


TOOL = Path(__file__).resolve().parents[2] / "tools" / "verify_native_save_trace.py"
PREFIX = "[Disposable Personnel] "
HOOKS = (
    "Mission observation enabled. Manual raid route True, floor route True, save load route True.",
    "Save observation hooks installed. Write scope True, read scope True.",
    "Save candidate capture enabled. Write scope True, read scope True.",
    "Options hook registered: OnEnable()",
)
ACTIVE = "Session, Dungeon, Header"
LOAD_ROUTE = "Initialized dungeon observation SaveLoad."
FLOOR_ROUTE = "Initialized dungeon observation FloorTransition."


def saved(manual, autosave):
    return (f"Save attempt observed writes. Manual {manual}, autosave {autosave}. "
            "Write call exceptions. Manual None, autosave None. Manager exception observed False.")


def loaded(manual, autosave):
    return f"Load attempt observed nonempty reads. Manual {manual}, autosave {autosave}. Manager exception observed False."


def roundtrip(autosave):
    manual, auto = ("None", ACTIVE) if autosave else (ACTIVE, "None")
    return (
        saved(manual, auto), "Coherent save candidate observed.", loaded(manual, auto),
        LOAD_ROUTE, "Coherent load candidate observed. Observed save candidate matches.",
    )


class VerifyNativeSaveTraceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def trace(self, name, *events, encoding="utf-8"):
        path = self.root / name
        path.write_text("".join(PREFIX + event + "\n" for event in events), encoding=encoding)
        return path

    def run_tool(self, *args):
        return subprocess.run([sys.executable, str(TOOL), "--commit", "A" * 40,
                               "--assembly-sha256", "c" * 64, *map(str, args)],
                              check=False, capture_output=True, text=True)

    def test_build_only_and_launch_only_do_not_pass(self):
        build_only = self.run_tool("--require-observations")
        self.assertEqual(build_only.returncode, 1, build_only.stderr)
        report = json.loads(build_only.stdout)
        self.assertEqual(report["source_commit"], "a" * 40)
        self.assertEqual(report["probe_checks"]["probe_hooks"]["status"], "unverified")
        self.assertFalse(report["all_probe_checks_observed"])

        launch = self.trace("launch.log", *HOOKS, "Initialized dungeon observation Unclassified.")
        output = self.root / "result.json"
        observed = self.run_tool(launch, "--output", output)
        self.assertEqual(observed.returncode, 0, observed.stderr)
        self.assertEqual(observed.stdout, "")
        report = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(report["probe_checks"]["probe_hooks"]["status"], "observed")
        self.assertEqual(report["probe_checks"]["manual_raid_route"]["status"], "unverified")
        self.assertIn("headed_gameplay_and_main_menu_return", report["requires_separate_evidence"])

    def test_scoped_ordered_diagnostics_pass_only_probe_checks(self):
        launch = self.trace("launch.log", *HOOKS, "Initialized dungeon observation ManualRaidLaunch.")
        samples = {
            "manual-roundtrip": self.trace("manual.log", *roundtrip(False)),
            "autosave-roundtrip": self.trace("auto.log", *roundtrip(True), encoding="utf-16"),
            "autosave-fallback": self.trace("fallback.log", loaded("Session, Header", ACTIVE),
                                            "Load attempt yielded no coherent candidate.", LOAD_ROUTE),
            "new-floor": self.trace("new-floor.log", FLOOR_ROUTE),
            "visited-floor": self.trace("visited-floor.log", FLOOR_ROUTE),
            "restart-reload": self.trace("restarted.log", *HOOKS, loaded(ACTIVE, "None"), LOAD_ROUTE,
                                         "Coherent load candidate observed. No comparable save candidate."),
        }
        args = [argument for name, path in samples.items() for argument in ("--scenario", f"{name}={path}")]
        observed = self.run_tool(launch, "--require-observations", "--package-sha256", "D" * 64, *args)
        self.assertEqual(observed.returncode, 0, observed.stderr or observed.stdout)
        report = json.loads(observed.stdout)
        self.assertEqual(report["package_sha256"], "d" * 64)
        self.assertTrue(report["all_probe_checks_observed"])
        self.assertTrue(all(value["status"] == "observed" for value in report["probe_checks"].values()))
        self.assertIn("native_alias_binding_and_recovery", report["requires_separate_evidence"])
        self.assertIn("complete_save_and_campaign_lineage", report["requires_separate_evidence"])

    def test_ambiguous_and_unscoped_logs_do_not_supply_extra_evidence(self):
        secret = "private-canary-path-token"
        events = (*HOOKS, LOAD_ROUTE, *[line for line in roundtrip(False) if line != LOAD_ROUTE],
                  FLOOR_ROUTE, "Initialized dungeon observation ManualRaidLaunch. " + secret,
                  "Coherent load candidate observed. Observed save candidate matches. " + secret)
        path = self.trace(secret + ".log", *events)
        report = self.run_tool(path)
        checks = json.loads(report.stdout)["probe_checks"]
        for key in ("manual_raid_route", "manual_roundtrip", "new_floor_route", "visited_floor_route"):
            self.assertEqual(checks[key]["status"], "unverified")
        self.assertNotIn(secret, report.stdout)
        self.assertNotIn(str(self.root), report.stdout)

        duplicate = self.trace("extra-save.log", saved(ACTIVE, "None"), *roundtrip(False))
        scoped = self.run_tool("--scenario", f"manual-roundtrip={duplicate}")
        self.assertEqual(json.loads(scoped.stdout)["probe_checks"]["manual_roundtrip"]["status"], "unverified")

        duplicate_path = self.run_tool("--scenario", f"new-floor={path}", "--scenario", f"visited-floor={path}")
        self.assertEqual(duplicate_path.returncode, 2)
        self.assertIn("distinct trace file", duplicate_path.stderr)
        self.assertNotIn(secret, duplicate_path.stderr)


if __name__ == "__main__":
    unittest.main()
