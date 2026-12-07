"""Exports Flip / Call Wall / Put Support levels from a local Edge GEX Lab instance
(github.com/simonro/Edge-GEX-Lab, http://127.0.0.1:8240) to a JSON file the NT8
indicator nt8/indicators/EdgeGexLabLevels.cs watches (mtime-based reload).

Edge GEX Lab itself must already be running (launch.bat) with real keys, not demo mode.

Usage:
    python scripts/gexlab_edge_export.py --ticker SPX                  # one pull
    python scripts/gexlab_edge_export.py --ticker SPX --loop --interval 30
"""

import argparse
import csv
import json
import os
import sys
import time
from datetime import datetime, timezone

import requests

DATA_DIR = os.path.join(os.path.dirname(__file__), "..", "data", "gexlab_edge")
LOG_PATH = os.path.join(DATA_DIR, "pull_log.csv")


def levels_path(ticker: str) -> str:
    return os.path.join(DATA_DIR, f"levels_{ticker.upper()}.json")


def control_path(ticker: str) -> str:
    return os.path.join(DATA_DIR, f"control_{ticker.upper()}.json")


def atomic_write(path: str, text: str) -> None:
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(text)
    os.replace(tmp, path)


def read_control(ticker: str) -> dict:
    """Written by the NT8 indicator's toolbar buttons. max_dte: 0/1/2/3/4/7 caps to
    expiries with dte <= that; -1 means "All" (every available expiry combined); no
    control file yet = -1 (All) — confirmed LIVE against the browser on the SPX ticker
    (2026-12-07): its persisted selection there has every expiry individually toggled on
    ("all 6 expiries", 2,373 contracts), matching our own unfiltered pull exactly (same
    contract count, call_wall/put_wall/flip within a few points after reversing the small
    ES futures-view basis). A fresh/never-touched ticker's own code default is actually
    "nearest expiry only" (web/src/screens/LiveMap.tsx's `nearestExpiry(...)`), but that
    does NOT reflect this ticker's actual persisted state, so match the real one instead.
    band_pct=null means auto-pick like the web app does."""
    path = control_path(ticker)
    if not os.path.exists(path):
        return {"max_dte": -1, "band_pct": None}
    try:
        with open(path, "r", encoding="utf-8") as f:
            c = json.load(f)
        return {"max_dte": c.get("max_dte", -1), "band_pct": c.get("band_pct")}
    except Exception:
        return {"max_dte": -1, "band_pct": None}


# Same algorithm as the web app's own LiveMap.tsx "autoRange": the widest of 10/5/2%
# that keeps the strike ladder under ~80 bars (web app's non-"present"-mode cap).
def auto_band_pct(strikes: list[dict], spot: float, cap: int = 80) -> int:
    for r in (10, 5, 2):
        n = sum(1 for s in strikes if abs(s["strike"] - spot) <= spot * r / 100)
        if n <= cap:
            return r
    return 2


def append_log(row: dict) -> None:
    is_new = not os.path.exists(LOG_PATH)
    with open(LOG_PATH, "a", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(row.keys()))
        if is_new:
            w.writeheader()
        w.writerow(row)


def pull_once(base_url: str, ticker: str) -> dict:
    control = read_control(ticker)
    params = {"ticker": ticker, "signed": "true"}

    max_dte = control["max_dte"]
    if max_dte is not None and max_dte >= 0:  # -1 = "All", skip the filter entirely
        exp_resp = requests.get(f"{base_url}/api/expirations", params={"ticker": ticker}, timeout=10)
        exp_resp.raise_for_status()
        available = exp_resp.json().get("expirations", [])
        chosen = [e["date"] for e in available if e.get("dte", 0) <= max_dte]
        if chosen:
            params["expiries"] = ",".join(chosen)

    resp = requests.get(f"{base_url}/api/map", params=params, timeout=10)
    resp.raise_for_status()
    d = resp.json()
    levels = d.get("levels", {})
    spot = (d.get("spot") or {}).get("price")
    all_strikes = d.get("strikes", [])

    band_pct = control["band_pct"]
    if band_pct is None and spot:
        band_pct = auto_band_pct(all_strikes, spot)
    shown = [s for s in all_strikes if spot and abs(s["strike"] - spot) <= spot * (band_pct or 10) / 100]

    # Flat [strike, call_gex, put_gex, strike, call_gex, put_gex, ...] triplets —
    # deliberately not a JSON array of objects so the NT8 side can parse it with a plain
    # comma-split instead of a real JSON parser (see EdgeGexLabLevels.cs's ParseStrikes).
    # Both signed components (not just net) so NT8 can draw a two-sided diverging bar per
    # strike (calls one way, puts the other) matching the browser's own GEX BY STRIKE
    # chart — a single net-sign bar doesn't look anything like it.
    strikes_flat = []
    for row in shown:
        strikes_flat.append(round(row["strike"], 2))
        strikes_flat.append(round(row["call_gex"], 0))
        strikes_flat.append(round(row["put_gex"], 0))
    out = {
        "ticker": d.get("ticker", ticker),
        "as_of": d.get("as_of"),
        "pulled_at": datetime.now(timezone.utc).isoformat(),
        "feed_kind": (d.get("feed") or {}).get("kind"),
        "spot": spot,
        "call_wall": levels.get("call_wall"),
        "put_wall": levels.get("put_wall"),
        "flip": levels.get("nearest_zero_gamma"),
        "regime": levels.get("regime"),
        "max_dte": control["max_dte"],
        "band_pct": band_pct,
        "strikes": strikes_flat,
    }
    return out


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--ticker", default="SPX")
    ap.add_argument("--base-url", default="http://127.0.0.1:8240")
    ap.add_argument("--loop", action="store_true")
    ap.add_argument("--interval", type=float, default=30.0)
    args = ap.parse_args()

    os.makedirs(DATA_DIR, exist_ok=True)

    def do_pull():
        try:
            out = pull_once(args.base_url, args.ticker)
        except Exception as exc:
            print(f"[gexlab_edge_export] pull failed: {exc}", file=sys.stderr)
            return
        atomic_write(levels_path(args.ticker), json.dumps(out, indent=2))
        append_log({k: v for k, v in out.items() if k != "strikes"})
        print(
            f"[gexlab_edge_export] {out['ticker']} spot={out['spot']} "
            f"call_wall={out['call_wall']} put_wall={out['put_wall']} flip={out['flip']}"
        )

    if args.loop:
        while True:
            do_pull()
            time.sleep(args.interval)
    else:
        do_pull()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
