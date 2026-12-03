import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import main


class FakeWindow:
    def __init__(self):
        self.bridge_ready = False

    def mark_bridge_ready(self):
        self.bridge_ready = True


class EchoConfigTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp_dir.cleanup)
        root = Path(self.temp_dir.name)
        self.data_dir = root / "user-data" / "Echo"
        self.legacy_dir = root / "legacy" / "Echo"
        self.patches = [
            patch.object(main, "ECHO_DIR", self.data_dir),
            patch.object(main, "LOG_FILE", self.data_dir / "log.txt"),
            patch.object(main, "CFG_FILE", self.data_dir / "config.json"),
            patch.object(main, "LEGACY_ECHO_DIR", self.legacy_dir),
            patch.object(main, "LEGACY_LOG_FILE", self.legacy_dir / "log.txt"),
            patch.object(main, "LEGACY_CFG_FILE", self.legacy_dir / "config.json"),
        ]
        for item in self.patches:
            item.start()
            self.addCleanup(item.stop)
        self.bridge = main.EchoBridge(FakeWindow())

    def test_saved_key_is_reloaded_from_user_data_directory(self):
        results = []
        self.bridge.configResult.connect(results.append)

        self.bridge.saveConfig("  test-key  ", "  nvidia/test-model  ")
        info = json.loads(self.bridge.getInitInfo())

        self.assertEqual(results, ["NIM ayarları kaydedildi."])
        self.assertEqual(info["apiKey"], "test-key")
        self.assertEqual(info["model"], "nvidia/test-model")
        self.assertTrue(self.data_dir.joinpath("config.json").is_file())
        self.assertTrue(self.bridge.window.bridge_ready)

    def test_existing_legacy_key_and_log_are_still_recognized(self):
        self.legacy_dir.mkdir(parents=True)
        (self.legacy_dir / "config.json").write_text(
            json.dumps({"apiKey": "legacy-key", "model": "legacy-model"}),
            encoding="utf-8",
        )
        (self.legacy_dir / "log.txt").write_text("previous install\n", encoding="utf-8")

        info = json.loads(self.bridge.getInitInfo())

        self.assertEqual(info["apiKey"], "legacy-key")
        self.assertEqual(info["model"], "legacy-model")
        self.assertFalse(info["isNewPc"])

    def test_environment_key_overrides_a_saved_key(self):
        self.data_dir.mkdir(parents=True)
        (self.data_dir / "config.json").write_text(
            json.dumps({"apiKey": "saved-key", "model": "saved-model"}),
            encoding="utf-8",
        )

        with patch.dict("os.environ", {"NVIDIA_API_KEY": " env-key "}):
            info = json.loads(self.bridge.getInitInfo())

        self.assertEqual(info["apiKey"], "env-key")
        self.assertEqual(info["model"], "saved-model")

    def test_failed_save_reports_failure_instead_of_success(self):
        self.data_dir.mkdir(parents=True)
        (self.data_dir / "config.json").mkdir()
        results = []
        self.bridge.configResult.connect(results.append)

        self.bridge.saveConfig("test-key", "")

        self.assertEqual(len(results), 1)
        self.assertTrue(results[0].startswith("Ayarlar kaydedilemedi:"))

    @patch("main.requests.post")
    def test_nim_request_uses_the_entered_key_as_bearer_token(self, post):
        response = post.return_value
        response.status_code = 200
        response.json.return_value = {
            "choices": [{"message": {"content": '{"reply":"ok","state":"idle"}'}}]
        }
        worker = main.NimWorker(
            "test-key", "nvidia/test-model", [{"role": "user", "text": "hello"}], False
        )

        worker._ask()

        self.assertEqual(post.call_args.kwargs["headers"]["Authorization"], "Bearer test-key")
        self.assertEqual(post.call_args.args[0], main.NIM_URL)


if __name__ == "__main__":
    unittest.main()
