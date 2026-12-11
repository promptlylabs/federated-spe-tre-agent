"""node_keys.py in export mode (ORCHESTRATOR=external): it makes each node's key once and writes only the public halves,
for the external orchestrator's operator to register. It never talks to the orchestrator."""
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import node_keys  # noqa: E402


class ExportTests(unittest.TestCase):
    def test_export_writes_public_keys_only_and_keeps_each_key(self):
        with tempfile.TemporaryDirectory() as d:
            key = os.path.join(d, "599900008.pem")
            out = os.path.join(d, "node-keys.json")
            env = {"NODE_KEYS_MODE": "export", "NODE_KEYS_EXPORT": out}
            with mock.patch.dict(os.environ, env), mock.patch.object(node_keys, "admin_token", side_effect=AssertionError("no network")):
                self.assertEqual(0, node_keys.main([f"599900008={key}"]))
                first = json.load(open(out))
                self.assertEqual(0, node_keys.main([f"599900008={key}"]))  # run again: the same key
                self.assertEqual(first, json.load(open(out)))

            [record] = first
            self.assertEqual(("599900008", "599900008:1"), (record["owner"], record["kid"]))
            jwk = json.loads(record["jwk"])
            self.assertEqual({"kty", "crv", "x", "y"}, set(jwk))  # never the private part
            self.assertTrue(record["fingerprint"].startswith("SHA256:"))
            self.assertNotIn("PRIVATE", open(out).read())


if __name__ == "__main__":
    unittest.main()
