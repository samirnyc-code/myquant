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


def atomic_write(path: str, text: str) -> None:
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(text)
    os.replace(tmp, path)


def append_log(row: dict) -> None:
    is_new = not os.path.exists(LOG_PATH)
    with open(LOG_PATH, "a", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(row.keys()))
        if is_new:
            w.writeheader()
        w.writerow(row)


def pull_once(base_url: str, ticker: str) -> dict:
    resp = requests.get(f"{base_url}/api/map", params={"ticker": ticker}, timeout=10)
    resp.raise_for_status()
    d = resp.json()
    levels = d.get("levels", {})
    out = {
        "ticker": d.get("ticker", ticker),
        "as_of": d.get("as_of"),
        "pulled_at": datetime.now(timezone.utc).isoformat(),
        "feed_kind": (d.get("feed") or {}).get("kind"),
        "spot": (d.get("spot") or {}).get("price"),
        "call_wall": levels.get("call_wall"),
        "put_wall": levels.get("put_wall"),
        "flip": levels.get("nearest_zero_gamma"),
        "regime": levels.get("regime"),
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
        append_log(out)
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
