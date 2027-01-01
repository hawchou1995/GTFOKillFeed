#!/usr/bin/env python3
"""Permanent release-metadata gate for KillFeed.

Prevents a release from silently carrying dependency versions older than the
previous release (for example when an old source tree's manifest/README is
copied back into the candidate).

Checks:
1. Version agreement: manifest.json, Thunderstore/manifest.json, PluginInfo.cs,
   src/GTFOKillFeed.csproj, README heading and CHANGELOG all name the same version.
2. Dependency floor: every dependency in release_dependency_floor.json (taken
   from the previous installed release) must appear in both manifests and both
   README files at a version >= the floor, and no manifest/README mention of that
   package may be below the floor.
3. Manifest parity: Thunderstore/manifest.json and manifest.json declare the same
   name, version and dependency list.

Usage:
    python tools/verify_release_deps.py [--root DIR]
    python tools/verify_release_deps.py --negative   # prove every gate can fail
"""

import argparse
import glob
import json
import os
import re
import shutil
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FLOOR = "tools/release_dependency_floor.json"
MANIFESTS = ("manifest.json", "Thunderstore/manifest.json")
READMES = ("README.md", "Thunderstore/README.md")
PLUGIN_INFO = "src/HawChow.GTFOKillFeed/PluginInfo.cs"
CSPROJ = "src/GTFOKillFeed.csproj"
CHANGELOG = "CHANGELOG.md"
VERSION_RE = re.compile(r"(\d+(?:\.\d+)+)")


class GateError(Exception):
    pass


def read_text(root, rel):
    with open(os.path.join(root, rel), "rb") as handle:
        return handle.read().decode("utf-8-sig")


def parse_version(text):
    parts = tuple(int(x) for x in text.split("."))
    # Normalise 3.2 vs 3.2.0
    while len(parts) > 1 and parts[-1] == 0:
        parts = parts[:-1]
    return parts


def dep_version(token, package):
    prefix = package + "-"
    if not token.startswith(prefix):
        return None
    raw = token[len(prefix):]
    if not VERSION_RE.fullmatch(raw):
        return None
    return raw


def evaluate(root, verbose=True):
    checks = 0
    failures = []

    def gate(gid, ok, detail=""):
        nonlocal checks
        checks += 1
        if verbose:
            print(("DEPGATE %-48s " % gid) + ("OK" if ok else "FAIL  " + detail))
        if not ok:
            failures.append(gid)

    # ---- floor data -------------------------------------------------------
    floor = {}
    try:
        data = json.loads(read_text(root, FLOOR))
        for pkg, ver in data["dependencies"].items():
            floor[pkg] = parse_version(ver)
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        gate("floor.readable", False, "cannot read %s: %s" % (FLOOR, error))

    # ---- manifests --------------------------------------------------------
    manifests = {}
    for rel in MANIFESTS:
        try:
            manifests[rel] = json.loads(read_text(root, rel))
            gate("manifest.parse:" + rel, True)
        except (OSError, ValueError) as error:
            manifests[rel] = None
            gate("manifest.parse:" + rel, False, str(error))

    root_manifest = manifests.get(MANIFESTS[0])
    ts_manifest = manifests.get(MANIFESTS[1])

    version = None
    if isinstance(root_manifest, dict):
        version = root_manifest.get("version_number")
        gate("manifest.name", root_manifest.get("name") == "KillFeed", str(root_manifest.get("name")))
    else:
        gate("manifest.name", False, "manifest.json unusable")

    if root_manifest is not None and ts_manifest is not None:
        gate("manifest.parity",
             root_manifest.get("name") == ts_manifest.get("name")
             and root_manifest.get("version_number") == ts_manifest.get("version_number")
             and root_manifest.get("dependencies") == ts_manifest.get("dependencies"),
             "root=%r thunderstore=%r" % (root_manifest.get("dependencies"), ts_manifest.get("dependencies")))
    else:
        gate("manifest.parity", False, "manifest missing")

    for rel, man in manifests.items():
        deps = man.get("dependencies") if isinstance(man, dict) else None
        if not isinstance(deps, list):
            for pkg in floor:
                gate("manifest.floor:%s:%s" % (rel, pkg), False, "dependencies missing or not a list")
            continue
        for pkg, floor_ver in floor.items():
            versions = []
            for token in deps:
                if not isinstance(token, str):
                    continue
                raw = dep_version(token, pkg)
                if raw is not None:
                    versions.append((raw, parse_version(raw)))
            lowered = [raw for raw, ver in versions if ver < floor_ver]
            ok = bool(versions) and not lowered and max(ver for _, ver in versions) >= floor_ver
            gate("manifest.floor:%s:%s" % (rel, pkg), ok,
                 "found=%r floor=%s" % ([raw for raw, _ in versions], ".".join(str(x) for x in floor_ver)))

    # ---- README docs ------------------------------------------------------
    for rel in READMES:
        try:
            text = read_text(root, rel)
            gate("readme.present:" + rel, True)
        except OSError as error:
            gate("readme.present:" + rel, False, str(error))
            continue
        for pkg, floor_ver in floor.items():
            pattern = re.compile(re.escape(pkg) + r"-(\d+(?:\.\d+)+)")
            found = pattern.findall(text)
            ok_present = any(parse_version(v) >= floor_ver for v in found)
            gate("readme.dep-present:%s:%s" % (rel, pkg), bool(found) and ok_present,
                 "found=%r floor=%s" % (found, ".".join(str(x) for x in floor_ver)))
            low = [v for v in found if parse_version(v) < floor_ver]
            gate("readme.dep-floor:%s:%s" % (rel, pkg), not low,
                 "below floor %s: %r" % (".".join(str(x) for x in floor_ver), low))

    # ---- version agreement ------------------------------------------------
    details = []
    ok = True
    try:
        plugin_info = read_text(root, PLUGIN_INFO)
        m = re.search(r'Version\s*=\s*"([^"]+)"', plugin_info)
        plugin_version = m.group(1) if m else None
        details.append("PluginInfo=%r" % plugin_version)
        ok = ok and plugin_version is not None and plugin_version == version
    except OSError as error:
        details.append("PluginInfo unreadable: %s" % error)
        ok = False
    try:
        csproj = read_text(root, CSPROJ)
        m = re.search(r"<Version>([^<]+)</Version>", csproj)
        csproj_version = m.group(1) if m else None
        details.append("csproj=%r" % csproj_version)
        ok = ok and csproj_version is not None and csproj_version == version
    except OSError as error:
        details.append("csproj unreadable: %s" % error)
        ok = False
    try:
        readme = read_text(root, READMES[0])
        m = re.search(r"^#\s+KillFeed\s+(\d+(?:\.\d+)+)\s*$", readme, re.M)
        readme_version = m.group(1) if m else None
        details.append("README=%r" % readme_version)
        ok = ok and readme_version is not None and readme_version == version
    except OSError as error:
        details.append("README unreadable: %s" % error)
        ok = False
    gate("version.pin", ok and bool(version), "manifest=%r %s" % (version, ", ".join(details)))

    try:
        changelog = read_text(root, CHANGELOG)
        gate("changelog.version", bool(version) and ("## " + version) in changelog,
             "CHANGELOG must contain '## %s'" % version)
    except OSError as error:
        gate("changelog.version", False, str(error))

    return checks, failures


def copy_tree(root):
    scratch = os.environ.get("PI_SCRATCH_DIR") or tempfile.gettempdir()
    target = tempfile.mkdtemp(prefix="kf-depgate-", dir=scratch)
    ignore = shutil.ignore_patterns(".git", "bin", "obj", "__pycache__", "orig")
    shutil.copytree(root, os.path.join(target, "repo"), ignore=ignore)
    return os.path.join(target, "repo")


def rewrite(root, rel, transform):
    path = os.path.join(root, rel)
    original = open(path, "rb").read().decode("utf-8-sig")
    updated = transform(original)
    if updated == original:
        raise GateError("negative control made no change in %s" % rel)
    open(path, "wb").write(updated.encode("utf-8"))


def negative(root):
    work = copy_tree(root)
    results = []

    def control(name, gate_id, edits):
        backups = {}
        try:
            for rel, transform in edits:
                path = os.path.join(work, rel)
                backups[rel] = open(path, "rb").read()
                rewrite(work, rel, transform)
            unused_checks, failures = evaluate(work, verbose=False)
            ok = gate_id in failures
            detail = "gate %s raised" % gate_id if ok else "expected %s, got %r" % (gate_id, failures)
        except (GateError, OSError) as error:
            ok, detail = False, str(error)
        finally:
            for rel, data in backups.items():
                open(os.path.join(work, rel), "wb").write(data)
        results.append((name, ok, detail))
        print(("PASS " if ok else "FAIL ") + name + ": " + detail)

    prefix = "BepInEx-BepInExPack_GTFO"
    core = "HawChow-HawCore"
    try:
        control("root manifest BepInEx downgraded", "manifest.floor:manifest.json:" + prefix,
                [("manifest.json", lambda t: t.replace(prefix + "-3.2.4", prefix + "-3.2.3", 1))])
        control("root manifest HawCore downgraded", "manifest.floor:manifest.json:" + core,
                [("manifest.json", lambda t: t.replace(core + "-1.3.28", core + "-1.3.27", 1))])
        control("Thunderstore manifest dependency dropped", "manifest.floor:Thunderstore/manifest.json:" + core,
                [("Thunderstore/manifest.json", lambda t: t.replace(',\n    "' + core + '-1.3.28"', '', 1))])
        control("Thunderstore manifest diverges from root", "manifest.parity",
                [("Thunderstore/manifest.json", lambda t: t.replace(prefix + "-3.2.4", prefix + "-3.2.5", 1))])
        control("root README BepInEx downgraded", "readme.dep-floor:README.md:" + prefix,
                [("README.md", lambda t: t.replace(prefix + "-3.2.4", prefix + "-3.2.3", 1))])
        control("Thunderstore README HawCore downgraded", "readme.dep-floor:Thunderstore/README.md:" + core,
                [("Thunderstore/README.md", lambda t: t.replace(core + "-1.3.28", core + "-1.0.0", 1))])
        control("root README dependency mention removed", "readme.dep-present:README.md:" + core,
                [("README.md", lambda t: t.replace(core + "-1.3.28", "HawCore", 10))])
        manifest = json.loads(read_text(root, "manifest.json"))
        current = manifest["version_number"]
        parts = [int(x) for x in current.split(".")]
        parts[-1] += 1
        drifted = ".".join(str(x) for x in parts)
        control("manifest version drifted", "version.pin",
                [("manifest.json", lambda t: t.replace('"version_number": "%s"' % current, '"version_number": "%s"' % drifted, 1))])
    finally:
        shutil.rmtree(os.path.dirname(work), ignore_errors=True)

    bad = [item for item in results if not item[1]]
    print("SUMMARY: " + ("all %d negative controls raised the expected gate" % len(results)
                         if not bad else "%d control(s) did not fail as expected" % len(bad)))
    return 0 if not bad else 1


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", default=ROOT)
    parser.add_argument("--negative", action="store_true")
    args = parser.parse_args(argv)
    root = os.path.abspath(args.root)
    if args.negative:
        return negative(root)
    checks, failures = evaluate(root)
    print("DEPGATE RESULT gates=%d failures=%d" % (checks, len(failures)))
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
