#!/usr/bin/env python3
"""Seed a year of made-up listening for a demo user, to try Rewind locally.

Creates the Jellyfin user if it does not exist, then writes playback
events for the tracks that user can see straight into the plugin's
listening database. Run it again to replace the seeded events; real
listens are never touched.

    scripts/seed-rewind.py --api-key KEY --password PASSWORD

To decide what the Rewind shows, name tracks by title: --top ranks them
first in the given order, --skip leaves them unplayed, and --peak-track
puts all listens of one track into the busiest month.
"""

import argparse
import datetime as dt
import json
import random
import sqlite3
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

DEFAULT_DB = (
    Path.home()
    / "Library/Application Support/jellyfin/plugins/configurations/Harmonie/jellyfin-harmonie.db"
)
CLIENT_NAME = "rewind-seed"
TICKS_PER_SECOND = 10_000_000

# Relative listening per month, so the month chart has a shape.
MONTH_WEIGHTS = [0.7, 0.8, 1.0, 0.9, 1.1, 1.3, 0.8, 1.6, 1.1, 0.9, 1.0, 1.0]


def call(base_url, api_key, method, path, body=None):
    request = urllib.request.Request(
        base_url + path,
        method=method,
        data=None if body is None else json.dumps(body).encode(),
        headers={
            "Authorization": f'MediaBrowser Token="{api_key}"',
            "Content-Type": "application/json",
        },
    )
    with urllib.request.urlopen(request) as response:
        payload = response.read()
    return json.loads(payload) if payload else None


def timestamp(moment):
    return f"{moment:%Y-%m-%dT%H:%M:%S}.{moment.microsecond:06d}0+00:00"


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--url", default="http://127.0.0.1:8096")
    parser.add_argument("--api-key", required=True)
    parser.add_argument("--user", default="rewind-demo")
    parser.add_argument("--password", help="password for the user when it is created")
    parser.add_argument("--year", type=int, default=dt.date.today().year)
    parser.add_argument("--listens", type=int, default=6000)
    parser.add_argument("--since-month", type=int, default=1, help="first month with listens, to try a Rewind that starts part way through the year")
    parser.add_argument("--top", default="", help="comma-separated titles to rank first, most played first")
    parser.add_argument("--skip", default="", help="comma-separated titles to leave unplayed")
    parser.add_argument("--peak-track", help="title of the track played only in the busiest month")
    parser.add_argument("--db", type=Path, default=DEFAULT_DB)
    args = parser.parse_args()

    users = call(args.url, args.api_key, "GET", "/Users")
    user = next((u for u in users if u["Name"] == args.user), None)
    if user is None:
        if not args.password:
            parser.error(f"user {args.user!r} does not exist; pass --password to create it")
        user = call(args.url, args.api_key, "POST", "/Users/New", {"Name": args.user, "Password": args.password})
        print(f"Created user {args.user}")
    user_id = uuid.UUID(user["Id"]).hex

    query = urllib.parse.urlencode({"userId": user["Id"], "IncludeItemTypes": "Audio", "Recursive": "true"})
    tracks = [
        (uuid.UUID(item["Id"]).hex, item["RunTimeTicks"], item["Name"])
        for item in call(args.url, args.api_key, "GET", f"/Items?{query}")["Items"]
        if item.get("RunTimeTicks")
    ]
    if not tracks:
        raise SystemExit(f"{args.user} sees no audio tracks")

    def find(title):
        wanted = title.strip().casefold()
        matches = [t for t in tracks if t[2].casefold() == wanted] or [
            t for t in tracks if t[2].casefold().startswith(wanted)
        ]
        if len(matches) != 1:
            names = ", ".join(sorted(t[2] for t in matches)) or "none"
            parser.error(f"title {title!r} must match one track; found: {names}")
        return matches[0]

    def titles(value):
        return [find(title) for title in value.split(",") if title.strip()]

    top = titles(args.top)
    skipped_tracks = titles(args.skip)
    peak_track = find(args.peak_track) if args.peak_track else None

    rng = random.Random(args.year)
    rng.shuffle(tracks)
    tracks = top + [t for t in tracks if t not in top and t not in skipped_tracks]
    # A few favourites carry most of the plays, as in real listening.
    track_weights = [1 / (rank + 1) ** 0.9 for rank in range(len(tracks))]

    now = dt.datetime.now(dt.timezone.utc)
    start = dt.datetime(args.year, args.since_month, 1, tzinfo=dt.timezone.utc)
    end = min(now, dt.datetime(args.year + 1, 1, 1, tzinfo=dt.timezone.utc))
    days = [start + dt.timedelta(days=n) for n in range((end - start).days)]
    if not days:
        parser.error(f"--since-month {args.since_month} of {args.year} has not started yet")
    day_weights = [MONTH_WEIGHTS[day.month - 1] for day in days]
    peak_days = [day for day, weight in zip(days, day_weights) if weight == max(day_weights)]

    rows = []
    for _ in range(args.listens):
        track = rng.choices(tracks, track_weights)[0]
        item_id, duration, _ = track
        day = rng.choice(peak_days) if track == peak_track else rng.choices(days, day_weights)[0]
        stopped = day + dt.timedelta(seconds=rng.randrange(7 * 3600, 23 * 3600))
        skipped = rng.random() < 0.12
        listened = rng.randrange(5, 25) * TICKS_PER_SECOND if skipped else duration
        rows.append((
            user_id, item_id,
            timestamp(stopped - dt.timedelta(seconds=listened / TICKS_PER_SECOND)), timestamp(stopped),
            0, listened, listened, listened,
            0, 0, 0, int(skipped), duration, int(not skipped), int(not skipped),
            uuid.uuid4().hex, CLIENT_NAME, CLIENT_NAME,
        ))

    with sqlite3.connect(args.db) as db:
        db.execute("DELETE FROM playback_events WHERE user_id = ? AND client_name = ?", (user_id, CLIENT_NAME))
        db.executemany(
            """
            INSERT INTO playback_events (
                user_id, item_id, started_utc, stopped_utc,
                start_position_ticks, end_position_ticks, max_position_ticks, active_listen_ticks,
                seek_forward_count, seek_backward_count, pause_count, is_early_skip,
                duration_ticks, played_to_completion, counted_as_play,
                play_session_id, client_name, device_id)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            rows,
        )
    print(f"Seeded {len(rows)} listens over {len(tracks)} tracks for {args.user} in {args.year}")


if __name__ == "__main__":
    main()
