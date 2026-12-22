"""Opening, match-point and row-exposure metrics. Never used as rewards."""
from collections import Counter


def describe(bids):
    n = len(bids)
    if not n:
        return dict(n=0, hist={}, mean=None)
    return dict(n=n, hist=dict(sorted(Counter(bids).items())), mean=sum(bids)/n,
                boundary=sum(v in (0,12) for v in bids)/n, middle=sum(3<=v<=12 for v in bids)/n, human_band=sum(3<=v<=9 for v in bids)/n)


def policies(matches, training=False):
    main, other, fixed = [], [], []
    first = early = zero = risk = high = turns = unsafe = guarded = 0
    for m in matches:
        d = m["diagnostics"]
        if not d or len(d["bids"])!=2:
            raise ValueError("Missing diagnostics")
        for seat, value in enumerate(d["bids"]):
            if not 0 <= value <= 12:
                raise ValueError("Out-of-domain bid")
            if (seat == m["frozen"] if training else seat == 1):
                if training and m["fixedOpponentBid"]:
                    if m["fixedOpponentBid"] != value:
                        raise ValueError("Bid override error")
                    fixed.append(value)
                else:
                    other.append(value)
                continue
            main.append(value)
            if seat == m["first"]:
                first += 1
                if d["passed"][seat]:
                    early += d["cards"][seat] <= 1
                    zero += d["cards"][seat] == 0
            unsafe += d["unsafePass"][seat]
            guarded += d["guarded"][seat]
            risk += d["burn25"][seat]
            high += d["burn45"][seat]
            turns += d["turns"][seat]
    if training:
        if (len(main) != 1600 or len(other) != 50 or Counter(fixed) != Counter({i:50 for i in range(3,10)})
                or guarded or not first):
            raise ValueError("Invalid bid curriculum or match-point intervention in PPO")
    elif unsafe:
        raise ValueError("Unsafe pass in guarded evaluation")
    return dict(bid=describe(main), opponent=describe(other), fixed=describe(fixed), first=first, early=early,
                zero=zero, turns=turns, burn25=risk, burn45=high, unsafe=unsafe, guarded=guarded)


def aggregate(rows):
    result = {}
    for key in ("bid","opponent","fixed"):
        counts = Counter()
        for r in rows:
            counts.update({int(k):v for k,v in r[key]["hist"].items()})
        result[key] = describe(list(counts.elements()))
    for key in ("first","early","zero","turns","burn25","burn45","unsafe","guarded"):
        result[key] = sum(r[key] for r in rows)
    return result
