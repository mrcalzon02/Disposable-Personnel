import importlib.util
from pathlib import Path
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / "tools" / "build_native_test_package.py"
spec = importlib.util.spec_from_file_location("native_package", SCRIPT)
package = importlib.util.module_from_spec(spec)
spec.loader.exec_module(package)


class NativePackageConfigTests(unittest.TestCase):
    def test_project_default(self):
        self.assertRegex(package.resolve_client_id(), r"^[A-Za-z0-9_-]{1,128}$")

    def test_explicit_offline_and_override(self):
        self.assertEqual("", package.resolve_client_id(offline_only=True))
        self.assertEqual("fixture-app", package.resolve_client_id("fixture-app"))
        with self.assertRaises(ValueError):
            package.resolve_client_id("fixture-app", offline_only=True)

    def test_missing_and_malformed_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "id.txt"
            with self.assertRaises(ValueError):
                package.resolve_client_id(default_file=path)
            for value in ("", "  ", "two words", "a" * 129, "foo\nbar"):
                path.write_text(value, encoding="utf-8")
                with self.assertRaises(ValueError):
                    package.resolve_client_id(default_file=path)
            path.write_text("fixture-id\n", encoding="utf-8")
            self.assertEqual("fixture-id", package.resolve_client_id(default_file=path))


if __name__ == "__main__":
    unittest.main()
