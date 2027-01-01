#!/usr/bin/env python3
"""Verify the release ZIP layout, assets, manifest, version and embedded resources."""
import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import verify_baseline as vb
from package_release import EXPECTED_ASSETS, PACKAGE_ORDER, check_no_local_paths, sha
import privacy_scan

DOTNET = os.environ.get("DOTNET", "dotnet")
INSPECT = os.path.join(ROOT, "tools", "Inspect", "bin", "Release", "net6.0", "Inspect.dll")
FORBIDDEN = ("src/", ".cs", ".pdb", "bin/", "obj/", ".log", ".cfg", ".zip", "Assembly-CSharp", "BepInEx/core")


def ensure_inspect():
    if os.path.exists(INSPECT):
        return
    gtfo = os.environ.get("GTFO_DIR", "")
    if not gtfo:
        raise SystemExit("Inspect is missing and GTFO_DIR is not set")
    subprocess.run([DOTNET, "build", os.path.join(ROOT, "tools", "Inspect", "Inspect.csproj"),
                    "-c", "Release", "-v", "q", "--nologo", "-p:GTFO_DIR=" + gtfo,
                    "--configfile", os.path.join(ROOT, "nuget.config")], check=True)
    if not os.path.exists(INSPECT):
        raise SystemExit("Inspect build produced no " + INSPECT)


def dump(dll, out):
    ensure_inspect()
    out_dir = os.path.dirname(os.path.abspath(out))
    core = os.path.join(os.environ.get("GTFO_DIR", ""), "BepInEx", "core", "BepInEx.Core.dll")
    if os.path.isfile(core):
        shutil.copyfile(core, os.path.join(out_dir, "BepInEx.Core.dll"))
    subprocess.run([DOTNET, INSPECT, dll, out], check=True, capture_output=True, cwd=out_dir)
    return vb.load_dump(out)


def expected_dependencies():
    with open(os.path.join(ROOT, "tools", "release_dependency_floor.json"), encoding="utf-8") as handle:
        floor = json.load(handle)["dependencies"]
    return [pkg + "-" + ver for pkg, ver in floor.items()]


def main(argv):
    ap = argparse.ArgumentParser()
    ap.add_argument("--zip", required=True)
    ap.add_argument("--baseline", required=True)
    ap.add_argument("--dll", required=True)
    ap.add_argument("--version", default=None)
    args = ap.parse_args(argv)
    failures = []

    def check(name, ok, detail=""):
        print(("  OK   " if ok else "  FAIL ") + name + " " + str(detail))
        if not ok:
            failures.append(name + ": " + str(detail))

    with open(os.path.join(ROOT, "manifest.json"), encoding="utf-8") as handle:
        expected_version = args.version or json.load(handle)["version_number"]
    expected_assembly = expected_version + ".0"
    expected_deps = expected_dependencies()

    with zipfile.ZipFile(args.zip) as zf:
        names = zf.namelist()
        check("layout.count", len(names) == 17, len(names))
        check("layout.exact", names == PACKAGE_ORDER, names)
        for name in names:
            check("layout.forbidden:" + name, not any(x in name for x in FORBIDDEN), name)
        manifest = json.loads(zf.read("manifest.json").decode("utf-8"))
        check("manifest.name", manifest.get("name") == "KillFeed", manifest.get("name"))
        check("manifest.version", manifest.get("version_number") == expected_version, manifest.get("version_number"))
        check("manifest.deps", manifest.get("dependencies") == expected_deps, manifest.get("dependencies"))
        for rel in ("manifest.json", "README.md", "CHANGELOG.md"):
            try:
                check_no_local_paths(zf.read(rel).decode("utf-8"), rel)
                check("paths:" + rel, True)
            except SystemExit as e:
                check("paths:" + rel, False, str(e))
        readme = zf.read("README.md").decode("utf-8")
        changelog = zf.read("CHANGELOG.md").decode("utf-8")
        check("docs.version.readme", ("# KillFeed " + expected_version) in readme)
        check("docs.version.changelog", ("## " + expected_version) in changelog)
        if os.path.exists(os.path.join(ROOT, "Thunderstore", "README.md")):
            check("docs.thunderstore.readme-parity",
                  readme == open(os.path.join(ROOT, "Thunderstore", "README.md"), encoding="utf-8").read())
        if os.path.exists(os.path.join(ROOT, "Thunderstore", "CHANGELOG.md")):
            check("docs.thunderstore.changelog-parity",
                  changelog == open(os.path.join(ROOT, "Thunderstore", "CHANGELOG.md"), encoding="utf-8").read())
        for name, expected in EXPECTED_ASSETS.items():
            rel = "BepInEx/plugins/GTFOKillFeed/Assets/icons/" + name
            check("asset:" + name, sha(zf.read(rel)) == expected, sha(zf.read(rel)))
        check("asset:icon.png", sha(zf.read("icon.png")) == "7294c9c1e0f4f917adbc6f5d8d7f8de057bf2a35c5fb5669a43b86a20cf03315")
        privacy = []
        for name in names:
            privacy.extend(privacy_scan.scan_blob(zf.read(name), name))
        check("privacy.entries", not privacy,
              "; ".join("%s %s@%d %s" % (f["label"], f["kind"], f["offset"], f["snippet"][:48]) for f in privacy[:6]))
        package_dll = zf.read("BepInEx/plugins/GTFOKillFeed/GTFOKillFeed.dll")
        records = privacy_scan.pe_codeview_records(package_dll)
        codeview_paths = [r for r in records if r["path"] and privacy_scan.is_absolute_local(r["path"])]
        check("privacy.dll-codeview", not codeview_paths,
              " | ".join("%s:%s" % (r["signature"], r["path"]) for r in records) if records else "no CodeView (RSDS/NB10) record")
        check("dll.matches.built", sha(package_dll) == sha(open(args.dll, "rb").read()))
        tmp = tempfile.mkdtemp(prefix="kf-pkg-", dir=os.environ.get("PI_SCRATCH_DIR", None))
        package_dll_path = os.path.join(tmp, "GTFOKillFeed.package.dll")
        with open(package_dll_path, "wb") as handle:
            handle.write(package_dll)
        base = dump(args.baseline, os.path.join(tmp, "base.jsonl"))
        final = dump(package_dll_path, os.path.join(tmp, "final.jsonl"))
        check("assembly.version", final["asm"]["version"] == expected_assembly, final["asm"]["version"])
        check("assembly.name", final["asm"]["name"] == "GTFOKillFeed", final["asm"]["name"])
        plugin_attrs = [attr for (owner, attr) in final["typeattrs"] if owner == "HawChow.GTFOKillFeed.Plugin"]
        bep_plugin = "BepInEx.BepInPlugin(str:HawChow.GTFOKillFeed,str:KillFeed,str:" + expected_version + ")"
        bep_dep = "BepInEx.BepInDependency(str:HawChow.HawCore,2)"
        check("assembly.bepinplugin", bep_plugin in plugin_attrs, plugin_attrs)
        check("assembly.bepindependency.soft", bep_dep in plugin_attrs, plugin_attrs)
        check("assembly.fileversion",
              ("System.Reflection.AssemblyFileVersionAttribute(str:" + expected_assembly + ")") in final["asmattrs"])
        check("resources.count", len(final["res"]) == 27, len(final["res"]))
        check("resources.identical", base["res"] == final["res"], "27 resources")
        check("refs.identical", base["refs"] == final["refs"], len(final["refs"]))

    if failures:
        print("SUMMARY: FAIL (%d)" % len(failures))
        return 1
    print("SUMMARY: PASS (17 package entries, 12 PNG + OFL byte-identical, 27 embedded resources, %s, "
          "no local path or CodeView PDB path in any text/binary entry)" % expected_version)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
