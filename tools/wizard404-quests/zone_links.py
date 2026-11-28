r"""
Download which zones each zone connects to, from Wizard404's public JSON API (https://wizard404.com/api/v1), and write
the server's spiraldb-extra/Zones/zone-links.json (read by Game/World/ZoneLinks.cs).

Why: many doors name no destination in the game's files (KingsIsle's server knows where they lead). Wizard404's zone data
lists each zone's connected zones ("relationships.connected_to"), so a door with no destination is not guessed: a zone
with one connection has one answer, and with more the door's name chooses among those few.

Follows the site's API rules, like download.py:
  * documented /api/v1 endpoints only;
  * one request at a time, one a second (their limits: 50 per 10 s, 120 per minute; faster runs got 429 pauses);
  * on 429 or 503 it waits for Retry-After and tries again a few times, then stops;
  * on 401/403 it stops: it never works around an access refusal;
  * an optional developer key goes in the WIZARD404_API_KEY environment variable, never on the command line;
  * answers are cached in raw_zones\, so a stopped run picks up where it left off.

Usage (from this folder):
  python zone_links.py                       every zone Wizard404 lists (about 30 minutes)
  python zone_links.py --zones-file door-zones.txt   only the zones with doors that name no destination (about 11)
  python zone_links.py --server "C:\...\Server"   where to write zone-links.json (default: the Server beside this repo)
Output: <Server>\spiraldb-extra\Zones\zone-links.json, and raw_zones\<template id>.json
"""
import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

BASE = "https://wizard404.com"
# One request a second, like download.py: closer to the site's limit, it answers 429 and every pause costs half a minute.
PAUSE = 1.0
PER_PAGE = 100
HERE = os.path.dirname(os.path.abspath(__file__))
RAW = os.path.join(HERE, "raw_zones")
DEFAULT_SERVER = os.path.normpath(os.path.join(HERE, "..", "..", "..", "Server"))

_last = 0.0


def get(path, params=None, tries=5):
    """GET one API path and return the parsed JSON, or None on 404."""
    global _last
    url = BASE + path + ("?" + urllib.parse.urlencode(params) if params else "")
    headers = {"Accept": "application/json", "User-Agent": "zone-links-download/1.0 (python urllib)"}
    key = os.environ.get("WIZARD404_API_KEY")
    if key:
        headers["Authorization"] = "Bearer " + key
    for attempt in range(tries):
        wait = PAUSE - (time.monotonic() - _last)
        if wait > 0:
            time.sleep(wait)
        _last = time.monotonic()
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=60) as r:
                return json.loads(r.read().decode("utf-8"))
        except urllib.error.HTTPError as e:
            if e.code == 404:
                return None
            if e.code in (429, 503):
                retry = e.headers.get("Retry-After")
                delay = float(retry) if retry and retry.replace(".", "").isdigit() else 30.0 * (attempt + 1)
                print(f"  {e.code}: waiting {delay:.0f}s (Retry-After)", flush=True)
                time.sleep(delay)
                continue
            if e.code in (401, 403):
                sys.exit(f"Access refused ({e.code}) for {url}. Stopping: the site's rules say not to work around this. "
                         "A Wizard404 developer key (WIZARD404_API_KEY) may be needed.")
            raise
        except urllib.error.URLError as e:
            print(f"  network error {e.reason}; retrying in 15s", flush=True)
            time.sleep(15)
        except json.JSONDecodeError:
            sys.exit(f"{url} did not answer with JSON (a browser check page?). Stopping: set WIZARD404_API_KEY and retry.")
    sys.exit(f"Gave up on {url} after {tries} tries.")


def zone(tid):
    """One zone's detail (cached)."""
    path = os.path.join(RAW, f"{tid}.json")
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    data = get(f"/api/v1/zones/{tid}")
    if data is not None:
        with open(path, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False)
    return data


def parsed(data):
    return (((data or {}).get("data") or {}).get("zone") or {}).get("parsed_data") or {}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--server", default=DEFAULT_SERVER)
    ap.add_argument("--zones-file", default=None,
                    help="only these zones (one zone path a line), e.g. door-zones.txt: the zones with a door that names no destination")
    a = ap.parse_args()
    only = None
    if a.zones_file:
        with open(a.zones_file, encoding="utf-8-sig") as fh:
            only = {x.strip() for x in fh if x.strip() and not x.lstrip().startswith("#")}
    os.makedirs(RAW, exist_ok=True)

    # Every zone's template id and path.
    names = {}
    page = 1
    while True:
        payload = get("/api/v1/zones", {"page": page, "per_page": PER_PAGE})
        items = ((payload or {}).get("data") or {}).get("items") or []
        for z in items:
            names[z["templateId"]] = z["objectName"]
        print(f"list page {page}: {len(names)} zones", flush=True)
        if not ((payload or {}).get("data") or {}).get("pagination", {}).get("has_next"):
            break
        page += 1

    # Zones asked for that the list leaves out (the Chronocle Chamber is one): looked up by their exact game path.
    if only:
        listed = set(names.values())
        missing = sorted(only - listed)
        print(f"{len(missing)} asked-for zones are not in the list; looking them up by path", flush=True)
        for path in missing:
            hit = get("/api/v1/zones/lookup", {"object_name": path})
            tid = ((hit or {}).get("data") or {}).get("template_id")
            if tid:
                names[tid] = path

    links = {}
    ids = [t for t in names if only is None or names[t] in only]
    failed = []
    for n, tid in enumerate(ids, 1):
        data = zone(tid)
        if data is None:
            # Not "no connections": the zone is left out, so the server does not take it for a zone with none.
            failed.append(names[tid])
            continue
        p = parsed(data)
        connected = (p.get("relationships") or {}).get("connected_to") or []
        # A zone can be listed twice (an old entry and the current one): their connections are put together.
        links.setdefault(names[tid], []).extend(connected)
        if n % 50 == 0:
            print(f"  {n}/{len(ids)} zones", flush=True)

    # Connected zones the list leaves out (retired or developer zones): their own detail names them.
    unknown = sorted({t for ts in links.values() for t in ts if t not in names})
    print(f"{len(unknown)} connected zones are not in the list; reading their names", flush=True)
    for tid in unknown:
        p = parsed(zone(tid))
        if p.get("object_name"):
            names[tid] = p["object_name"]

    out = {name: sorted({names[t] for t in ts if t in names}) for name, ts in links.items()}
    target = os.path.join(a.server, "spiraldb-extra", "Zones", "zone-links.json")
    os.makedirs(os.path.dirname(target), exist_ok=True)
    with open(target, "w", encoding="utf-8") as f:
        json.dump({"_about": "Which zones each zone connects to in the live game (Wizard404 zone data, "
                             "relationships.connected_to), for doors that name no destination (Game/World/ZoneLinks.cs).",
                   "Links": out}, f, ensure_ascii=False, indent=1, sort_keys=True)
    if failed:
        print(f"{len(failed)} zones could not be read this time (run again to fetch them): {', '.join(failed[:10])}")
    print(f"Done: {len(out)} zones written to {target}")


if __name__ == "__main__":
    main()
