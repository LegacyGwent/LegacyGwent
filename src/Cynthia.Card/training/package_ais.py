"""Freeze Elo ranks and versioned identities from an approved standard archive."""
import argparse
import hashlib
import json
from pathlib import Path
import re


FACTIONS = {
    "Monsters": ("mo", "怪兽", "Monsters"),
    "Nilfgaard": ("ng", "帝国", "Nilfgaard"),
    "NorthernRealms": ("nr", "北方", "Northern Realms"),
    "ScoiaTael": ("st", "松鼠", "Scoia'tael"),
    "Skellige": ("sk", "群岛", "Skellige"),
}


def number(i):
    digits = "零一二三四五六七八九"
    tens, ones = divmod(i, 10)
    return (("" if tens == 1 else digits[tens]) + "十" if tens else "") + (digits[ones] if ones else "")


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def package(source, version, model):
    data = json.loads(source.read_text("utf-8"))
    cert = json.loads(source.with_name("qualification.json").read_text("utf-8"))
    if not re.fullmatch(r"v[1-9][0-9]*", version) or cert["pool"] != sha(source) or data["ruleset"] != "standard":
        raise ValueError("Require a version and a certified standard export")
    decks = []
    for faction, (code, zh, en) in FACTIONS.items():
        lists = sorted((d for d in data["decks"] if d["faction"] == faction), key=lambda d: -d["rating"]["elo"])
        if not 20 <= len(lists) <= 30:
            raise ValueError(f"Invalid faction size for {faction}")
        for rank, deck in enumerate(lists, 1):
            if rank != deck["rank"]:
                raise ValueError("Ranking differs from its frozen order")
            decks.append(dict(poolVersion=version, aiId=f"{version}-{code}-{rank:02d}",
                              displayName=f"{zh}{number(rank)}号{version}", englishName=f"{en} #{rank} {version}",
                              faction=faction, rank=rank, elo=deck["rating"]["elo"], leader=deck["leader"],
                              style=deck["style"], deck=deck["deck"]))
    if len(decks) != len(data["decks"]):
        raise ValueError("Unknown faction")
    return dict(poolVersion=version, ruleset="standard", checkpointSha256=cert["model"],
                modelSha256=sha(model), sourceSha256=cert["pool"], decks=decks)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("version")
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    payload = package(args.source, args.version, args.directory/"model.onnx")
    result = args.directory/"ai-deck-pool.json"
    if result.exists():
        current = json.loads(result.read_text("utf-8"))
        if current.get("poolVersion") == args.version and payload != current:
            raise ValueError("Published pool identities are immutable. Use a new version.")
    result.write_text(json.dumps(payload, ensure_ascii=False, indent=2)+"\n", encoding="utf-8", newline="\n")
