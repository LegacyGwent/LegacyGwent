import json
from pathlib import Path
import tempfile
import unittest

from package_ais import archive


class PackageAisTests(unittest.TestCase):
    def test_history_is_public_idempotent_and_immutable(self):
        row = dict(poolVersion="v1", aiId="v1-mo-01", displayName="怪兽一号v1",
                   englishName="Monsters #1 v1", faction="Monsters", rank=1, elo=1500,
                   leader="leader", style="style", deck=["card"], extra="internal")
        source = dict(poolVersion="v1", decks=[row], modelSha256="internal")
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            archive(directory, source)
            history = directory / "history" / "v1.json"
            original = history.read_bytes()
            public = {k: v for k, v in row.items() if k not in ("deck", "extra")}
            self.assertEqual(json.loads(original), dict(poolVersion="v1", decks=[public]))
            archive(directory, source)
            row["displayName"] = "another name"
            with self.assertRaisesRegex(ValueError, "immutable"):
                archive(directory, source)
            self.assertEqual(history.read_bytes(), original)
            self.assertEqual(list(history.parent.iterdir()), [history])

    def test_archive_rejects_unversioned_identity(self):
        with tempfile.TemporaryDirectory() as temp:
            for version in ("1", "v0", "v01", "../v1"):
                with self.subTest(version=version), self.assertRaises(ValueError):
                    archive(Path(temp), dict(poolVersion=version, decks=[]))
            self.assertFalse(list(Path(temp).iterdir()))
