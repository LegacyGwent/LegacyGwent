"""Read one private AIS archive via a local MongoDB connection or tunnel (PyMongo 4)."""
import argparse
import gzip
import io
import json
import os
from pathlib import Path
import re
from urllib.parse import urlsplit

from pymongo import MongoClient


def extract(version, match_id, output):
    if not re.fullmatch(r"v[1-9]\d*", version) or not re.fullmatch(r"[0-9a-f]{32}", match_id):
        raise ValueError("Invalid identity")
    # No default URI, no password in command arguments, no connection to the stable database.
    uri = os.environ["AIS_ARCHIVE_MONGO_URI"]
    endpoint = urlsplit(uri)
    if (endpoint.scheme != "mongodb" or endpoint.hostname not in {"127.0.0.1", "::1"}
            or not endpoint.port or endpoint.port == 28020 or "," in endpoint.netloc):
        raise ValueError("Use a loopback MongoDB URI with an explicit port")
    with MongoClient(uri, directConnection=True, serverSelectionTimeoutMS=4000) as client:
        row = client.gwentdiy.ais_matches.find_one(
            {"_id": f"{version}:{match_id}", "poolVersion": version, "matchId": match_id, "hasReplay": True},
            {"replayGzip": 1, "aiId": 1, "_id": 0}, max_time_ms=10000)
    if not row:
        raise LookupError("No recording")
    with gzip.GzipFile(fileobj=io.BytesIO(row["replayGzip"])) as archive:
        data = archive.read(36 * 1024 * 1024 + 1)
    if len(data) > 36 * 1024 * 1024:
        raise ValueError("Recording exceeds limit")
    replay = json.loads(data)
    opponent = replay["initial"]["opponent"]
    if (replay["version"] != 1 or opponent["poolVersion"] != version or opponent["aiId"] != row["aiId"]
            or not row["aiId"].startswith(version + "-")):
        raise ValueError("Recording identity mismatch")
    if not output.is_absolute() or any(p.casefold() == "wwwroot" for p in output.resolve().parts):
        raise ValueError("Use an absolute private path outside web roots")
    with open(output, "xb", opener=lambda path, flags: os.open(path, flags, 0o600)) as stream:
        stream.write(data)
    print(f"Exported {len(replay['entries'])} private entries. Truncated: {replay['truncated']}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pool_version")
    parser.add_argument("match_id")
    parser.add_argument("output", type=Path, help="New absolute file in an access-controlled directory")
    args = parser.parse_args()
    try:
        extract(args.pool_version, args.match_id, args.output)
    except Exception as error:
        # Driver messages and malformed URIs may include sensitive data.
        raise SystemExit(f"Private replay unavailable ({type(error).__name__}).") from None
