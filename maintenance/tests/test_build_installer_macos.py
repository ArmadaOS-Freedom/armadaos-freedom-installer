"""Tests for build_installer_macos.py: the macOS window build reuses the shared checks and
packages every EDL toolchain for macos-arm64 with the freshly generated pins."""

import hashlib
import io
import json
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

_HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(_HERE.parent))
sys.path.insert(0, str(_HERE))

import build_installer  # noqa: E402
import build_installer_macos  # noqa: E402
import fetch_build_inputs  # noqa: E402
import test_build_installer as shared  # noqa: E402

DYLIB = b"libusb-dylib-arm64"


def _sha(data):
    return hashlib.sha256(data).hexdigest()


def _nupkg():
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_STORED) as zf:
        zf.writestr("runtimes/win-x64/native/libusb-1.0.dll", b"libusb-dll")
        zf.writestr("runtimes/osx-arm64/native/libusb-1.0.dylib", DYLIB)
    return buf.getvalue()


def _fetch(manifest, output_dir, ids=None):
    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    files = {}
    for dl in manifest["downloads"]:
        if ids is not None and dl["id"] not in ids:
            continue
        data = _nupkg() if dl["id"] == "libusbPackage" else (
            b"libusb license text\n" if dl["id"] == "libusbLicense" else f"{dl['id']}\n".encode())
        path = out / dl["name"]
        path.write_bytes(data)
        files[dl["id"]] = str(path.resolve())
    return files


def _compile(argv, cwd, env, phase):
    joined = " ".join(str(a) for a in argv)
    if "build-edl-ng.sh" in joined:
        assert argv[-1] == "osx-arm64", argv
        out = Path(argv[2])
        out.mkdir(parents=True, exist_ok=True)
        (out / "edl-ng").write_bytes(b"fresh-mac-client")
        return
    if "build-boot-packers-macos.sh" in joined:
        out = Path(argv[3])
        out.mkdir(parents=True, exist_ok=True)
        (out / "MultiBootKernelPatcher").write_bytes(b"fresh-mac-packer")
        (out / "UnpackTool").write_bytes(b"fresh-mac-unpacker")
        return
    raise AssertionError(f"unexpected _run: {argv}")


class MacPrepareTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory(prefix="bim ")
        root = Path(self._tmp.name)
        self.repo_root, manifest = shared._build_fixture_repo(root / "repo")
        for dl in manifest["downloads"]:
            if dl["id"] == "libusbPackage":
                dl["extractMacos"] = {
                    "path": "runtimes/osx-arm64/native/libusb-1.0.dylib",
                    "bytes": len(DYLIB),
                    "sha256": _sha(DYLIB),
                }
        self.manifest_path = self.repo_root / "maintenance" / "build-inputs.json"
        self.manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
        self.work_dir = root / "work"

    def tearDown(self):
        self._tmp.cleanup()

    def _prepare(self):
        calls = []

        def fake_package(ns):
            calls.append(ns)
            Path(ns.output).write_bytes(b"zip")
            return {"profile": ns.profile}

        with mock.patch.object(fetch_build_inputs, "fetch_all", side_effect=_fetch), \
             mock.patch.object(build_installer, "_run", side_effect=_compile), \
             mock.patch.object(build_installer_macos.package_edl, "package", side_effect=fake_package):
            record = build_installer_macos.prepare(self.repo_root, self.work_dir, manifest_path=self.manifest_path)
        return record, calls

    def test_packages_every_profile_for_macos_with_fresh_pins(self):
        record, calls = self._prepare()
        self.assertEqual([ns.profile for ns in calls], ["tb322fc", "tb323fu", "tb710fu", "tb324zc"])
        for ns in calls:
            if ns.profile == "tb324zc":
                self.assertEqual(Path(ns.loader_root), (self.repo_root / "vendor/qualcomm/tb324zc").resolve())
            self.assertEqual(ns.platform, "macos-arm64")
            self.assertEqual(Path(ns.python).read_bytes(), b"pythonMacos\n")
            self.assertEqual(Path(ns.build_pins_json), Path(record["toolPinsJson"]))
            self.assertEqual(Path(ns.usbLibrary).read_bytes(), DYLIB)
        pins = json.loads(Path(record["toolPinsJson"]).read_text(encoding="utf-8"))
        self.assertEqual(pins["tools"]["client"]["sha256"], _sha(b"fresh-mac-client"))
        self.assertEqual(pins["tools"]["packer"]["sha256"], _sha(b"fresh-mac-packer"))
        cs = Path(record["toolPinsSource"]).read_text(encoding="utf-8")
        self.assertIn(_sha(b"fresh-mac-unpacker"), cs)

    def test_props_name_the_pins_source_and_every_input(self):
        record, _ = self._prepare()
        props = Path(record["propsPath"]).read_text(encoding="utf-8")
        self.assertIn("<BundledToolPinsSource>", props)
        for prop in build_installer_macos._PROPERTY_NAMES:
            self.assertIn(f"<{prop}>", props)

    def test_props_embed_the_macos_platform_tools(self):
        record, _ = self._prepare()
        path = Path(record["inputs"]["BundledPlatformToolsArchive"])
        self.assertEqual(path.read_bytes(), b"platformToolsMacos\n")
        props = Path(record["propsPath"]).read_text(encoding="utf-8")
        self.assertIn(
            f"<BundledPlatformToolsArchive>{build_installer._xml_escape(str(path))}</BundledPlatformToolsArchive>",
            props)

    def test_fetches_only_the_macos_inputs(self):
        with mock.patch.object(fetch_build_inputs, "fetch_all", side_effect=_fetch) as fetch_mock, \
             mock.patch.object(build_installer, "_run", side_effect=_compile), \
             mock.patch.object(build_installer_macos.package_edl, "package",
                               side_effect=lambda ns: Path(ns.output).write_bytes(b"zip") and {}):
            build_installer_macos.prepare(self.repo_root, self.work_dir, manifest_path=self.manifest_path)
        ids = fetch_mock.call_args.kwargs["ids"]
        self.assertEqual(ids, fetch_build_inputs.BUILDER_IDS["macos"])
        self.assertNotIn("platformTools", ids)
        self.assertNotIn("python", ids)

    def test_publish_signs_and_verifies_the_finished_bundle(self):
        record, _ = self._prepare()
        app_csproj = self.repo_root / "src" / "FreedomInstaller.App" / "FreedomInstaller.App.csproj"
        self.assertNotIn("<Version>", app_csproj.read_text(encoding="utf-8"))
        out = Path(self._tmp.name) / "publish out"
        calls = []
        queries = []
        env = {"CONTROLLED": "1"}

        def fake_run(argv, cwd, env, phase):
            calls.append([str(a) for a in argv])
            if argv[0] == "dotnet":
                target = Path(argv[argv.index("-o") + 1])
                target.mkdir(parents=True)
                (target / "FreedomInstaller.Mac").write_bytes(b"apphost")
            elif argv[0] == "codesign" and "--force" in argv:
                # the bundle must be complete before it is sealed
                app = Path(argv[-1])
                assert (app / "Contents" / "Info.plist").is_file()
                assert (app / "Contents" / "MacOS" / "FreedomInstaller.Mac").is_file()

        def fake_query(argv, cwd, env, check, capture_output, text):
            queries.append({"argv": [str(a) for a in argv], "cwd": cwd, "env": env,
                            "check": check, "capture_output": capture_output, "text": text})
            return mock.Mock(stdout="9.8.7\n")

        with mock.patch.object(build_installer, "_run", side_effect=fake_run), \
             mock.patch.object(build_installer_macos.subprocess, "run", side_effect=fake_query):
            app = build_installer_macos.publish(self.repo_root, record, out, env=env)
        project = self.repo_root / "src" / "FreedomInstaller.Mac" / "FreedomInstaller.Mac.csproj"
        self.assertEqual(len(queries), 1)
        self.assertEqual(queries[0]["argv"], [
            "dotnet", "msbuild", str(project), "-getProperty:Version", "-nologo",
            "-p:Configuration=Release", "-p:RuntimeIdentifier=osx-arm64", "-p:SelfContained=true",
            f"-p:BundledBuildInputsProps={record['propsPath']}",
        ])
        self.assertEqual(queries[0]["cwd"], str(self.repo_root.resolve()))
        self.assertIs(queries[0]["env"], env)
        self.assertTrue(queries[0]["check"])
        self.assertTrue(queries[0]["capture_output"])
        self.assertTrue(queries[0]["text"])
        self.assertEqual(calls[0][0], "dotnet")
        self.assertEqual(calls[1], ["codesign", "--force", "--deep", "--sign", "-", str(app)])
        self.assertEqual(calls[2], ["codesign", "--verify", "--strict", "--deep", str(app)])
        self.assertIn("<string>9.8.7</string>", (app / "Contents" / "Info.plist").read_text(encoding="utf-8"))

    def _publish_after_query(self, query):
        record, _ = self._prepare()
        out = Path(self._tmp.name) / "publish out"
        calls = []

        def fake_run(argv, cwd, env, phase):
            calls.append([str(a) for a in argv])

        with mock.patch.object(build_installer, "_run", side_effect=fake_run), \
             mock.patch.object(build_installer_macos.subprocess, "run", side_effect=query):
            with self.assertRaises(SystemExit) as caught:
                build_installer_macos.publish(self.repo_root, record, out, env={})
        return calls, caught.exception

    def test_publish_rejects_an_empty_queried_version_before_starting_publish(self):
        def empty_query(argv, cwd, env, check, capture_output, text):
            return mock.Mock(stdout="\n")

        calls, error = self._publish_after_query(empty_query)
        self.assertEqual(calls, [])
        self.assertIn("empty Version", str(error))

    def test_publish_reports_a_failed_version_query_without_starting_publish(self):
        def failed_query(argv, cwd, env, check, capture_output, text):
            raise subprocess.CalledProcessError(1, argv, output="", stderr="MSB1009: project missing")

        calls, error = self._publish_after_query(failed_query)
        self.assertEqual(calls, [])
        self.assertIn("MSB1009: project missing", str(error))

    def test_missing_macos_platform_tools_fails(self):
        manifest = json.loads(self.manifest_path.read_text(encoding="utf-8"))
        manifest["downloads"] = [dl for dl in manifest["downloads"] if dl["id"] != "platformToolsMacos"]
        self.manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        with self.assertRaises(fetch_build_inputs.FetchError):
            self._prepare()

    def test_props_forward_the_fetched_gbl_efi_files(self):
        record, _ = self._prepare()
        for prop, dl_id in (("BundledGblPrcEfi", "gblPrc"), ("BundledGblRowEfi", "gblRow")):
            path = Path(record["inputs"][prop])
            self.assertEqual(path.read_bytes(), f"{dl_id}\n".encode())
            props = Path(record["propsPath"]).read_text(encoding="utf-8")
            self.assertIn(f"<{prop}>{build_installer._xml_escape(str(path))}</{prop}>", props)

    def test_missing_macos_libusb_entry_fails(self):
        manifest = json.loads(self.manifest_path.read_text(encoding="utf-8"))
        for dl in manifest["downloads"]:
            dl.pop("extractMacos", None)
        self.manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        with self.assertRaises(SystemExit):
            self._prepare()


if __name__ == "__main__":
    unittest.main()
