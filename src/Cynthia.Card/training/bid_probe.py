"""Bid argmax audit on the same dealt opening observations, before and after the public mask."""
import json
from pathlib import Path
import sys
import torch
from export_ais import load_actor
from overnight_metrics import describe


@torch.inference_mode()
def audit(checkpoint, openings):
    actor, _ = load_actor(checkpoint)
    masks, raw = [], []
    for line in openings.read_text("utf-8-sig").splitlines():
        d = json.loads(line)
        x = torch.tensor(d["Entities"], dtype=torch.float32).view(1,-1,64)
        y = torch.tensor(d["Actions"], dtype=torch.float32).view(1,-1,8)
        bids = d["bids"]
        if set(b for j,b in enumerate(bids) if y[0,j,1]) != set(range(13)):
            raise ValueError("Invalid range")
        masks.append(bids[actor(x,y)[0].argmax().item()])
        y[:,:,1] = 1
        raw.append(bids[actor(x,y)[0].argmax().item()])
    return dict(raw=describe(raw), masked=describe(masks))


if __name__=="__main__":
    torch.set_num_threads(2)
    print(json.dumps({Path(p).name:audit(Path(p),Path(sys.argv[1])) for p in sys.argv[2:]}))
