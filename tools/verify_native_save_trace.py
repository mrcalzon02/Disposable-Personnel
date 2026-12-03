#!/usr/bin/env python3
"""Summarize allowlisted Disposable Personnel runtime diagnostics for a headed test."""

import argparse
from collections import Counter
import io
import json
from pathlib import Path
import re
import sys


PREFIX = "[Disposable Personnel] "
SCENARIOS = (
    "manual-roundtrip", "autosave-roundtrip", "autosave-fallback",
    "new-floor", "visited-floor", "restart-reload",
)
FIXED_EVENTS = {
    "Options hook registered: Show(Action)": "options_hook",
    "Options hook registered: OnEnable()": "options_hook",
    "Options hook unavailable.": "options_unavailable",
    "Native observation unavailable.": "observation_unavailable",
    "Mission observation enabled. Raid metadata ABI unavailable.": "raid_abi_unavailable",
    "Coherent save candidate observed.": "save_candidate",
    "Coherent load candidate observed. Observed save candidate matches.": "load_match",
    "Coherent load candidate observed. Observed save candidate differs.": "load_differs",
    "Coherent load candidate observed. No comparable save candidate.": "load_without_comparison",
    "Save attempt yielded no coherent candidate.": "save_rejected",
    "Load attempt yielded no coherent candidate.": "load_rejected",
    "Save revision capture unavailable.": "capture_unavailable",
    "Save revision candidate hashing unavailable.": "hash_unavailable",
}
for _route in ("ManualRaidLaunch", "FloorTransition", "SaveLoad", "StationVisit", "Unclassified", "None"):
    FIXED_EVENTS[f"Initialized dungeon observation {_route}."] = f"route_{_route}"

BOOL = r"(True|False)"
SECTION = r"(?:Session|Metadata|Header|Space|Dungeon)"
SECTIONS = rf"(None|{SECTION}(?:, {SECTION}){{0,4}})"
PATTERNS = (
    ("mission_hooks", re.compile(rf"Mission observation enabled\. Manual raid route {BOOL}, floor route {BOOL}, save load route {BOOL}\.")),
    ("save_hooks", re.compile(rf"Save observation hooks installed\. Write scope {BOOL}, read scope {BOOL}\.")),
    ("capture_hooks", re.compile(rf"Save candidate capture enabled\. Write scope {BOOL}, read scope {BOOL}\.")),
    ("save_attempt", re.compile(rf"Save attempt observed writes\. Manual {SECTIONS}, autosave {SECTIONS}\. "
                                rf"Write call exceptions\. Manual {SECTIONS}, autosave {SECTIONS}\. Manager exception observed {BOOL}\.")),
    ("load_attempt", re.compile(rf"Load attempt observed nonempty reads\. Manual {SECTIONS}, autosave {SECTIONS}\. "
                                rf"Manager exception observed {BOOL}\.")),
)
CAPTURE_TERMINAL = frozenset((
    "save_candidate", "save_rejected", "load_match", "load_differs", "load_without_comparison",
    "load_rejected", "capture_unavailable", "hash_unavailable",
))


def parse_trace(lines):
    """Accept whole messages only. Unrelated or modified lines never reach the report."""
    for line in lines:
        if len(line) > 512:
            continue
        message = line.strip()
        if not message.startswith(PREFIX):
            continue
        message = message[len(PREFIX):]
        fixed = FIXED_EVENTS.get(message)
        if fixed is not None:
            yield fixed, ()
            continue
        for event, pattern in PATTERNS:
            match = pattern.fullmatch(message)
            if match is not None:
                yield event, match.groups()
                break


def ready(events):
    kinds = {kind for kind, _ in events}
    if "options_hook" not in kinds or kinds.intersection((
        "options_unavailable", "observation_unavailable", "raid_abi_unavailable",
    )):
        return False
    for hook, required in (("mission_hooks", 3), ("save_hooks", 2), ("capture_hooks", 2)):
        observations = [details for kind, details in events if kind == hook]
        if observations != [("True",) * required]:
            return False
    return True


def complete_family(details, autosave):
    selected, other = (details[1], details[0]) if autosave else (details[0], details[1])
    sections = selected.split(", ")
    return (
        details[-1] == "False" and other == "None" and len(sections) == 3 and "Session" in sections
        and len({"Metadata", "Header"}.intersection(sections)) == 1
        and len({"Space", "Dungeon"}.intersection(sections)) == 1
        and (len(details) == 3 or details[2:4] == ("None", "None"))
    )


def capture_steps(events):
    return [(kind, details) for kind, details in events
            if kind in CAPTURE_TERMINAL or kind in {"save_attempt", "load_attempt"}]


def has_route(events, route):
    return any(kind == f"route_{route}" for kind, _ in events)


def load_route_observed(events):
    load_index = next((index for index, (kind, _) in enumerate(events) if kind == "load_attempt"), len(events))
    return has_route(events[load_index + 1:], "SaveLoad")


def roundtrip(events, autosave):
    steps = capture_steps(events)
    # Attempt summaries carry no correspondence ID. Only a window with one
    # save and one load can safely attribute the asynchronous candidate lines.
    return (
        [kind for kind, _ in steps] == ["save_attempt", "save_candidate", "load_attempt", "load_match"]
        and complete_family(steps[0][1], autosave)
        and complete_family(steps[2][1], autosave)
        and load_route_observed(events)
    )


def rejected_mixed_load(events):
    steps = capture_steps(events)
    return (
        [kind for kind, _ in steps] == ["load_attempt", "load_rejected"]
        and all(value != "None" for value in steps[0][1][:2]) and steps[0][1][-1] == "False"
        and load_route_observed(events)
    )


def restarted_load(events):
    steps = capture_steps(events)
    load_index = next((index for index, (kind, _) in enumerate(events) if kind == "load_attempt"), 0)
    return (
        ready(events[:load_index]) and [kind for kind, _ in steps] == ["load_attempt", "load_without_comparison"]
        and (complete_family(steps[0][1], False) or complete_family(steps[0][1], True))
        and load_route_observed(events)
    )


def summarize(process_traces, scenarios, commit, assembly_sha256, package_sha256):
    traces = process_traces + list(scenarios.values())
    counts = Counter(kind for trace in traces for kind, _ in trace)

    def pair(name, autosave):
        if name in scenarios:
            return roundtrip(scenarios[name], autosave)
        return any(roundtrip(trace, autosave) for trace in process_traces)

    checks = {
        "probe_hooks": (any(ready(trace) for trace in traces),
                        "Need one process trace with Options and all mission, save and capture hooks enabled."),
        "manual_raid_route": (bool(counts["route_ManualRaidLaunch"]), "No ManualRaidLaunch route was recorded."),
        "manual_roundtrip": (pair("manual-roundtrip", False),
                             "Need one isolated manual save, coherent candidate, matching manual load, and SaveLoad route."),
        "autosave_roundtrip": (pair("autosave-roundtrip", True),
                               "Need one isolated autosave, coherent candidate, matching autosave load, and SaveLoad route."),
        "mixed_fallback_rejected": (rejected_mixed_load(scenarios.get("autosave-fallback", ())),
                                    "Need a scoped fallback load with both save families observed, a rejected candidate, and SaveLoad."),
        "new_floor_route": (has_route(scenarios.get("new-floor", ()), "FloorTransition"),
                            "Need a separate new-floor action trace containing FloorTransition."),
        "visited_floor_route": (has_route(scenarios.get("visited-floor", ()), "FloorTransition"),
                                "Need a separate visited-floor action trace containing FloorTransition."),
        "restart_reload_route": (restarted_load(scenarios.get("restart-reload", ())),
                                  "Need fresh-process hook logs and a scoped SaveLoad without a comparable prior save."),
    }
    return {
        "schema_version": 1,
        "source_commit": commit,
        "game_assembly_sha256": assembly_sha256,
        "package_sha256": package_sha256,
        "process_traces": len(process_traces),
        "scoped_scenarios": sorted(scenarios),
        "observed_event_counts": dict(counts),
        "probe_checks": {key: {"status": "observed"} if seen else {"status": "unverified", "reason": reason}
                         for key, (seen, reason) in checks.items()},
        "all_probe_checks_observed": all(seen for seen, _ in checks.values()),
        "requires_separate_evidence": {
            "headed_gameplay_and_main_menu_return": "Keep the headed artifact and runner cleanup receipt with the report.",
            "overwrite_and_copied_slot_behavior": "These logs omit exact revision, slot and overwrite identities.",
            "complete_save_and_campaign_lineage": "Coherent candidates cover only the sections observed in the active save or load.",
            "native_alias_binding_and_recovery": "The diagnostic probe does not bind aliases or verify that the native game displays them.",
        },
    }


def hex_value(length):
    def parse(value):
        if not re.fullmatch(rf"[0-9a-fA-F]{{{length}}}", value):
            raise argparse.ArgumentTypeError(f"Expected exactly {length} hexadecimal characters")
        return value.lower()
    return parse


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("traces", type=Path, nargs="*", help="Local Player.log or redacted process trace")
    parser.add_argument("--scenario", action="append", default=[], metavar="NAME=TRACE",
                        help="Separate trace window for a known action: " + ", ".join(SCENARIOS))
    parser.add_argument("--commit", required=True, type=hex_value(40), help="Tested source SHA supplied by the runner")
    parser.add_argument("--assembly-sha256", required=True, type=hex_value(64), help="Installed Assembly-CSharp.dll SHA-256")
    parser.add_argument("--package-sha256", type=hex_value(64), help="SHA-256 of the package used in the run")
    parser.add_argument("--output", type=Path, help="JSON report path. Default writes the report to stdout")
    parser.add_argument("--require-observations", action="store_true", help="Exit 1 if any probe check remains unverified")
    args = parser.parse_args(argv)

    scenario_paths = {}
    for item in args.scenario:
        name, separator, path = item.partition("=")
        if name not in SCENARIOS or name in scenario_paths or not separator or not path:
            parser.error("Each scenario must have a recognized, unique NAME and a TRACE path")
        scenario_paths[name] = Path(path)

    paths = args.traces + list(scenario_paths.values())
    try:
        resolved = [path.resolve() for path in paths]
        if len(set(resolved)) != len(resolved):
            parser.error("Provide a distinct trace file for each trace window")
        if args.output and args.output.resolve() in resolved:
            parser.error("The report path must differ from all input traces")
        traces = {}
        for path in paths:
            with path.open("rb") as raw:
                encoding = "utf-16" if raw.peek(2)[:2] in {b"\xff\xfe", b"\xfe\xff"} else "utf-8-sig"
                with io.TextIOWrapper(raw, encoding=encoding, errors="replace") as stream:
                    traces[path] = list(parse_trace(stream))
        report = summarize([traces[path] for path in args.traces],
                           {name: traces[path] for name, path in scenario_paths.items()},
                           args.commit, args.assembly_sha256, args.package_sha256)
        output = json.dumps(report, indent=2, sort_keys=True) + "\n"
        if args.output:
            args.output.write_text(output, encoding="utf-8")
        else:
            sys.stdout.write(output)
    except (OSError, RuntimeError, ValueError):
        parser.error("Could not read the trace inputs or write the JSON report")
    return int(args.require_observations and not report["all_probe_checks_observed"])


if __name__ == "__main__":
    sys.exit(main())
