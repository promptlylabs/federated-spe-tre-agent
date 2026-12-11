import base64
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from fed.hospitals import read_hospitals  # noqa: E402


def write(path, text):
    Path(path).write_text(text)
    return path


def make_secrets(hospitals_file, secrets_dir):
    return subprocess.run([sys.executable, str(HERE / "make_secrets.py"), "--hospitals", hospitals_file,
                           "--secrets-dir", secrets_dir], capture_output=True, text=True, check=True)


def lines(path):
    return Path(path).read_text().splitlines()


class SecretsTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.secrets_dir = os.path.join(self.dir, "secrets")

    def test_hospital_names_must_be_lowercase_dns_labels(self):
        path = write(os.path.join(self.dir, "h.txt"), "Hospital_A t2d x\n")
        with self.assertRaisesRegex(ValueError, "line 1"):
            read_hospitals(path)

    def test_second_run_keeps_existing_secrets_and_adds_new_hospital(self):
        one = write(os.path.join(self.dir, "one.txt"), "hospital-a t2d_hospital_a seed/a\n")
        two = write(os.path.join(self.dir, "two.txt"), "hospital-a t2d_hospital_a seed/a\nhospital-b t2d_hospital_b seed/b\n")
        make_secrets(one, self.secrets_dir)
        first = lines(os.path.join(self.secrets_dir, "secrets.env"))

        second_run = make_secrets(two, self.secrets_dir)

        second = lines(os.path.join(self.secrets_dir, "secrets.env"))
        self.assertEqual(first, second[:len(first)])
        self.assertTrue(any(l.startswith("TRE_API_HOSPITAL_B_SECRET=") for l in second))
        self.assertNotIn("HOSPITAL_A", second_run.stdout)

    def test_secrets_file_is_private_and_values_are_strong(self):
        hospitals = write(os.path.join(self.dir, "h.txt"), "hospital-a t2d_hospital_a seed/a\n")
        make_secrets(hospitals, self.secrets_dir)
        path = os.path.join(self.secrets_dir, "secrets.env")

        self.assertEqual(0o600, os.stat(path).st_mode & 0o777)
        names = [line.split("=", 1)[0] for line in lines(path)]
        self.assertTrue({"DAAMS_API_KEY", "HARBOR_ROBOT_NAME", "HARBOR_ROBOT_SECRET", "AGGREGATOR_ENCRYPTION_KEY",
                         "AGENT_HOSPITAL_A_ENCRYPTION_KEY", "EGRESS_HOSPITAL_A_ENCRYPTION_KEY"} <= set(names))
        for line in lines(path):
            name, value = line.split("=", 1)
            if name in ("DAAMS_API_KEY", "HARBOR_ROBOT_NAME", "HARBOR_ROBOT_SECRET"):
                self.assertEqual("", value, name)  # given by DAAMS and SRE, entered by hand
                continue
            if name.endswith("_ENCRYPTION_KEY"):
                self.assertEqual(32, len(base64.b64decode(value, validate=True)), name)  # AES-256, as the apps require
                continue
            self.assertRegex(value, r"^[A-Za-z0-9]{32,}$", name)
            self.assertFalse(value.startswith("dev-"), name)


if __name__ == "__main__":
    unittest.main()
