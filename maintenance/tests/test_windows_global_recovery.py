"""Offline checks of WPF event wiring together with the localized dialogs shipped in the installer."""

import json
import re
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

APP = Path(__file__).resolve().parents[2] / "src" / "FreedomInstaller.App"
NAME = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"


class WindowsGlobalRecoveryTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.nodes = {e.get(NAME): e for e in ET.parse(APP / "MainWindow.xaml").iter() if e.get(NAME)}
        cls.page = (APP / "MainWindow.GlobalRecovery.cs").read_text(encoding="utf-8-sig")
        cls.execute = (APP / "MainWindow.GlobalRecovery.Execution.cs").read_text(encoding="utf-8-sig")
        cls.selection = (APP / "MainWindow.GlobalBackupSelection.cs").read_text(encoding="utf-8-sig")
        cls.catalogs = {}
        for language in ("zh-CN", "en"):
            catalog = {}
            for kind in ("Static", "Dynamic"):
                path = APP / "Resources" / f"{kind}.{language}.json"
                catalog.update(json.loads(path.read_text(encoding="utf-8-sig")))
            cls.catalogs[language] = catalog

    def test_browse_buttons_select_existing_file_or_legacy_directory_without_starting_io(self):
        for name in ("GlobalBrowseRestoreButton", "GlobalBrowseLegacyButton"):
            self.assertEqual("OnGlobalBrowseRestore", self.nodes[name].get("Click"))
        handler = self.page.split("private void OnGlobalBrowseRestore(", 1)[1].split("private string?", 1)[0]
        self.assertRegex(handler, r'ReferenceEquals\(sender, GlobalBrowseLegacyButton\).*?\s*\{\s*chosen = PickExistingDirectory')
        self.assertIn("new OpenFileDialog", handler)
        self.assertIn("CheckFileExists = true", handler)
        self.assertIn("chosen = dialog.ShowDialog(this) == true ? dialog.FileName : null", handler)
        self.assertLess(handler.index("if (chosen is null)"), handler.index("_globalRestoreSource = chosen"))
        self.assertNotRegex(handler, r"PrepareAsync|ExecuteAsync|EdlClient")
        for lang, c in self.catalogs.items():
            with self.subTest(lang=lang):
                self.assertEqual(["*.zip", "*.zip.partial"], c["Dynamic.Global.Dialog.BackupFilter"].split("|")[1::2])
                self.assertIn("旧版" if lang == "zh-CN" else "legacy", c["Dynamic.Global.Dialog.PickLegacy"])

    def test_partial_and_ineligible_sources_cannot_advance_to_device_restore(self):
        verify = self.execute.split("private async Task<bool> ReadGlobalRestoreSourceAsync(", 1)[1]
        partial = verify.index("TryInspectPartialAsync")
        self.assertLess(partial, verify.index("return false;"))
        self.assertLess(verify.index("return false;"), verify.index("GlobalEdlBackup.OpenAsync"))
        self.assertIn("GlobalPartialChunks.ItemsSource", verify)
        self.assertIn("_globalRestoreSet.CanRestoreAndroid", verify)
        self.assertGreaterEqual(self.execute.count("if (!await ReadGlobalRestoreSourceAsync("), 2)
        self.assertIn("ShowGlobalArchiveLimitations", verify)

    def test_execute_requires_explicit_wipe_consent_and_renders_actual_result(self):
        self.assertEqual("False", self.nodes["GlobalRestoreConfirmCheck"].get("IsChecked"))
        self.assertEqual("False", self.nodes["GlobalRestoreButton"].get("IsEnabled"))
        run = self.execute.split("private async void OnGlobalRestore(", 1)[1]
        for safeguard in ("GlobalRestoreConfirmCheck?.IsChecked != true", "MessageBoxResult.No",
                          "if (answer != MessageBoxResult.Yes)"):
            self.assertLess(run.index(safeguard), run.index("GlobalEdlRestore.ExecuteAsync"))
        for field in ("plan.TargetSlot.ToUpperInvariant()", "plan.TargetBootLun", "_globalRestoreSource"):
            self.assertLess(run.index(field), run.index("MessageBoxResult.No"))
        self.assertRegex(run, r'result.BootLunReadbackVerified\s*\? "Dynamic.Global.Restore.BootUnitVerified"'
                             r'\s*: "Dynamic.Global.Restore.BootUnitAccepted"')

    def test_backup_uses_measured_counters_and_names_the_available_gpt_copy(self):
        self.assertIn("GlobalCaptureSizeText", self.nodes)
        self.assertIn("GlobalOutputSpaceText", self.nodes)
        for field in ("EstimatedRawBytes", "ReadBytes", "PackageBytes", "AvailableBytes"):
            self.assertIn("capture." + field, self.page)
        self.assertIn("GetDestinationFreeBytes(chosen)", self.page)
        self.assertIn("set.GptSources", self.selection)
        for language, c in self.catalogs.items():
            with self.subTest(language=language):
                message = c["Dynamic.Global.Choice.CaptureSizes"].format("128 GiB", "64 GiB", "12 GiB", "30 GiB")
                for value in ("128 GiB", "64 GiB", "12 GiB", "30 GiB"):
                    self.assertIn(value, message)
                for key in ("PrimaryOnly", "BackupOnly", "AgreedEntries", "Unavailable"):
                    full = "Dynamic.Global.Gpt." + key
                    self.assertIn(full, self.selection)
                    self.assertIn("LUN 3", c[full].format(3))
                self.assertNotEqual(c["Dynamic.Global.Gpt.PrimaryOnly"], c["Dynamic.Global.Gpt.BackupOnly"])


if __name__ == "__main__":
    unittest.main()
