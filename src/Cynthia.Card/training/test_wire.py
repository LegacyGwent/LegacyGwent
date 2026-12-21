"""Fault injection against the actual .NET bridge. No server or GPU is started."""
import mmap
import subprocess
import tempfile
import unittest
import uuid

from runner import HEADER, SLOT, collector_dll, arrays, connect, receive


class WireTests(unittest.TestCase):
    def test_rejects_mismatched_responses(self):
        for error in ["seq", "version", "table", "game", "step", "seat", "policy", "actor", "action", "nan"]:
            with self.subTest(error=error), tempfile.TemporaryDirectory() as directory:
                name = "wire-test-" + uuid.uuid4().hex
                with subprocess.Popen(["dotnet", collector_dll(), "probe", name, directory, "1", "4", "4",
                                       "128", "1", "913"], stderr=subprocess.PIPE) as child:
                    try:
                        with connect(name, child) as pipe, mmap.mmap(-1, 2*SLOT, tagname=name) as buf:
                            header = list(HEADER.unpack(receive(pipe)))
                            meta, _, _, reply = arrays(buf, header[2], *header[4:7])
                            reply[:, :6] = meta[:, :6]
                            reply[:, 6:] = 0
                            if error in ("seq", "version"):
                                header[3 if error == "seq" else 7] += 1
                            elif error == "nan":
                                reply.view("<f4")[0, 8] = float("nan")
                            elif error == "action":
                                reply[0, 6] = meta[0, 7]
                            else:
                                reply[0, ["table", "game", "step", "seat", "policy", "actor"].index(error)] += 1
                            pipe.write(HEADER.pack(*header))
                            _, stderr = child.communicate(timeout=10)
                            self.assertNotEqual(0, child.returncode)
                            self.assertIn(b"InvalidDataException", stderr)
                    finally:
                        if child.poll() is None:
                            child.terminate()


if __name__ == "__main__":
    unittest.main()
