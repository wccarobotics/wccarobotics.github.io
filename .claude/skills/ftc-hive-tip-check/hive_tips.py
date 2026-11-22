#!/usr/bin/env python3
"""Deterministic helpers for the ftc-hive-tip-check skill.

  tips EVENT OUT_DIR                  Save each qual's registered tip counts to OUT_DIR/tips.json
  sample VIDEO OUT_DIR                Tile frames from across a stream, to find a match to anchor on
  scan EVENT VIDEO OUT_DIR --anchor Q12=3:21:00@1:23
                                      Grab a frame during each match, tiled for reading. The anchor
                                      says Q12's teleop timer showed 1:23 at stream time 3:21:00
  ends OUT_DIR                        Work out end times from OUT_DIR/scan/timers.json
  refine VIDEO OUT_DIR                Grab teleop frames for matches last read outside teleop
  check OUT_DIR                       Tile the final frames, to confirm each shows its own match
  save EVENT OUT_DIR                  Keep ends confirmed in teleop, and the frame chosen for each
                                      match, in tools/ftc-stats/match-ends/EVENT.json
  follow EVENT OUT_DIR MATCH --box L,T,R,B
                                      Tile a saved match's frames over time, to count its tips
  frames VIDEO OUT_DIR M=TIME [...]   Grab a frame just after each match's end (M like Q28, TIME
                                      like 6:43:50 or seconds: when the timer reaches 0:00).
                                      Or --ends to use OUT_DIR/scan/ends.json for this video, or
                                      --saved EVENT to use what save kept, with its chosen frames.
                                      With --keep X,Y,W,H, also save a copy cropped to that in
                                      OUT_DIR/masked. --mask X,Y,W,H (repeatable) blacks out
                                      rectangles in the copy.
  compare OUT_DIR                     Compare OUT_DIR/readings/*.json with tips.json

Run from the repo root (tips needs ftc-api-credentials.json).
"""
import argparse
import base64
import http.client
import json
import statistics
import struct
import subprocess
import sys
import urllib.request
from datetime import datetime
from pathlib import Path

SEASON = 2026
API = f"https://ftc-api.firstinspires.org/v2.0/{SEASON}/"
# Seconds after the timer reaches 0:00. A tip can still happen until everything has come to rest, and
# the field crew starts resetting the hives not long after, so stay inside that window.
DEFAULT_OFFSETS = "5"
FRAME_TIMEOUT = 30  # A frame normally takes under a second, or under 5 with ffmpeg's own seeking.
LOOKUP_TIMEOUT = 60  # Finding the video's URL normally takes under 5 seconds.
INDEX_BYTES = 2_000_000  # Enough for an MP4's header and fragment index, even for an all-day stream.
DEFAULT_LEAD = 80  # Mid-match, so a prediction this far out either way still lands in the match.
DRIFT_WARNING = 30  # Flag an end this many seconds from the stream's usual drift from its prediction.
REFINE_LEAD = 30  # Certain to be in teleop, whose timer gives the end to the second.
SAVED_ENDS = Path("tools/ftc-stats/match-ends")


def api_get(path):
    creds = json.load(open("ftc-api-credentials.json"))
    token = base64.b64encode(f"{creds['username']}:{creds['auth_key']}".encode()).decode()
    req = urllib.request.Request(
        API + path, headers={"Authorization": "Basic " + token, "Accept": "application/json"}
    )
    return json.load(urllib.request.urlopen(req))


def cmd_tips(args):
    scores = api_get(f"scores/{args.event}/qual")["matchScores"]
    tips = {}
    for match in scores:
        row = {}
        for alliance in match["alliances"]:
            row[alliance["alliance"].lower()] = {
                "auto": alliance["autoHiveTips"],
                "teleop": alliance["teleopHiveTips"],
                "total": alliance["autoHiveTips"] + alliance["teleopHiveTips"],
            }
        tips[f"Q{match['matchNumber']}"] = row
    out = Path(args.out_dir)
    out.mkdir(parents=True, exist_ok=True)
    (out / "tips.json").write_text(
        json.dumps({"event": args.event, "matches": tips}, indent=1), encoding="utf-8"
    )
    print(f"{len(tips)} quals saved to {out / 'tips.json'}")


def to_seconds(text):
    seconds = 0.0
    for part in text.split(":"):
        seconds = seconds * 60 + float(part)
    return seconds


VIDEO_FORMAT = ("bv*[height<=1080][protocol=https][vcodec^=avc1]"
                "/bv*[height<=1080][protocol*=m3u8][vcodec^=avc1]"
                "/bv*[height<=1080][protocol^=http][protocol!*=m3u8]")


def stream_url(video):
    """Return the video's URL and its live status (such as was_live, or post_live while YouTube is
    still processing a finished stream)."""
    # A direct H.264 MP4 first, whose index lets Stream fetch one fragment per frame. Otherwise H.264
    # HLS, or any direct format, which ffmpeg can seek in. Never let yt-dlp pick VP9 HLS (such as
    # format 617), its favorite on some streams: ffmpeg can't seek in it and reads the whole video
    # from the start, logging "Cannot reuse HTTP connection".
    result = subprocess.run(
        [sys.executable, "-m", "yt_dlp", "--no-warnings", "--js-runtimes", "node",
         "--remote-components", "ejs:github", "--print", "live_status", "--print", "urls",
         "-f", VIDEO_FORMAT, video],
        capture_output=True, text=True, check=True, timeout=LOOKUP_TIMEOUT,
    )
    lines = result.stdout.strip().splitlines()
    return lines[1], lines[0]


def fetch(url, first=None, last=None):
    headers = {"User-Agent": "Mozilla/5.0"}
    if first is not None:
        headers["Range"] = f"bytes={first}-{last}"
    request = urllib.request.Request(url, headers=headers)
    with urllib.request.urlopen(request, timeout=FRAME_TIMEOUT) as response:
        return response.read()


def read_fragment_index(url):
    """Return an MP4's header and (start, duration, offset, size) per fragment, from its sidx box."""
    head = fetch(url, 0, INDEX_BYTES - 1)
    position = 0
    while True:
        size, kind = struct.unpack(">I4s", head[position:position + 8])
        if kind == b"sidx":
            break
        position += size
    version = head[position + 8]
    timescale = struct.unpack(">I", head[position + 16:position + 20])[0]
    if version == 0:
        first_offset = struct.unpack(">I", head[position + 24:position + 28])[0]
        cursor = position + 28
    else:
        first_offset = struct.unpack(">Q", head[position + 28:position + 36])[0]
        cursor = position + 36
    count = struct.unpack(">H", head[cursor + 2:cursor + 4])[0]
    cursor += 4
    offset = position + size + first_offset
    start = 0.0
    fragments = []
    for _ in range(count):
        referenced, duration, _sap = struct.unpack(">III", head[cursor:cursor + 12])
        cursor += 12
        length = referenced & 0x7fffffff
        fragments.append((start, duration / timescale, offset, length))
        start += duration / timescale
        offset += length
    return head[:position], fragments


class Stream:
    """A video to grab frames from. Like a player, it reads the index once, then fetches a fragment
    per frame. That takes under a second, where ffmpeg takes 3 to 5 re-reading the index each time."""

    def __init__(self, video):
        self.video = video
        self.refreshed = False
        self.load()

    def load(self):
        self.url, self.live_status = stream_url(self.video)
        self.header, self.fragments = None, []
        if self.live_status == "post_live":
            return  # Still being processed: no index, and ffmpeg only finds the end. See grab_segment.
        try:
            self.header, self.fragments = read_fragment_index(self.url)
        except (struct.error, IndexError, OSError, http.client.HTTPException):
            pass  # HLS or an unusual MP4: ffmpeg seeks instead.

    def fragment_for(self, seconds):
        for fragment in self.fragments:
            if fragment[0] <= seconds < fragment[0] + fragment[1]:
                return fragment
        return None


def ffmpeg_frame(source, seconds, path):
    # -strict unofficial: some streams are limited-range YUV, which the PNG/JPEG encoders otherwise
    # refuse ("Non full-range YUV is non-standard").
    return subprocess.run(
        ["ffmpeg", "-hide_banner", "-loglevel", "error", "-ss", f"{seconds:.2f}",
         "-i", source, "-frames:v", "1", "-strict", "unofficial", "-y", str(path)],
        capture_output=True, text=True, timeout=FRAME_TIMEOUT,
    )


def segment_start(data):
    """Start time of a live DASH segment, from its tfdt box (YouTube live video uses a 90 kHz clock)."""
    i = data.find(b"tfdt")
    if i < 0:
        raise ValueError("no tfdt box")
    if data[i + 4] == 1:
        return struct.unpack(">Q", data[i + 8:i + 16])[0] / 90000
    return struct.unpack(">I", data[i + 8:i + 12])[0] / 90000


def grab_segment(stream, seconds, path):
    """Grab a frame from a post_live video. Until YouTube finishes processing a stream, its URL is a
    live DASH stream that only seeks by segment number (&sq=N), each a few seconds long."""
    sq, length = int(seconds // 5), 5.0
    try:
        for _ in range(8):
            data = fetch(f"{stream.url}&sq={sq}")
            start = segment_start(data)
            if start <= seconds < start + length + 0.05:
                break
            if sq > 0 and start > 0:
                length = start / sq  # Segments are evenly spaced, so jump straight to the right one.
            sq = max(0, sq + (round((seconds - start) / length) or (1 if seconds > start else -1)))
        else:
            return "FAILED: no segment holds that time"
        part = path.with_name(path.name + ".part.mp4")
        part.write_bytes(data)
        path.unlink(missing_ok=True)
        try:
            result = ffmpeg_frame(str(part), seconds - start, path)
        finally:
            part.unlink(missing_ok=True)
        return "ok" if result.returncode == 0 and path.exists() else "FAILED " + result.stderr[:200]
    except (OSError, ValueError, struct.error, http.client.HTTPException, subprocess.TimeoutExpired) as e:
        return f"FAILED {e}"


def grab_clip(stream, seconds, path):
    """Grab a frame by having yt-dlp download a few seconds around it. Slower, but it works when
    YouTube answers direct requests for part of a stream with 403 Forbidden."""
    first = max(0, int(seconds) - 2)
    clip = path.with_name(path.name + ".clip")
    try:
        subprocess.run(
            [sys.executable, "-m", "yt_dlp", "--no-warnings", "--js-runtimes", "node",
             "--remote-components", "ejs:github", "-f", VIDEO_FORMAT, "--force-overwrites",
             "--download-sections", f"*{first}-{first + 4}", "-o", f"{clip}.%(ext)s", stream.video],
            capture_output=True, text=True, timeout=LOOKUP_TIMEOUT * 3,
        )
        files = list(path.parent.glob(clip.name + ".*"))
        if not files:
            return "FAILED: yt-dlp clip"
        path.unlink(missing_ok=True)
        result = ffmpeg_frame(str(files[0]), seconds - first, path)
        return "ok" if result.returncode == 0 and path.exists() else "FAILED " + result.stderr[:200]
    except subprocess.TimeoutExpired:
        return "FAILED: yt-dlp clip timed out"
    finally:
        for file in path.parent.glob(clip.name + ".*"):
            file.unlink(missing_ok=True)


def save_masked(path, masked_path, masks, keep, hflip=False):
    filters = []
    for mask in masks:
        x, y, w, h = (int(value) for value in mask.split(","))
        filters.append(f"drawbox=x={x}:y={y}:w={w}:h={h}:color=black:t=fill")
    if keep:
        x, y, w, h = (int(value) for value in keep.split(","))
        filters.append(f"crop={w}:{h}:{x}:{y}")
    if hflip:  # Some streams are mirrored, which reverses which end of each hive is its flower end.
        filters.append("hflip")
    subprocess.run(
        ["ffmpeg", "-hide_banner", "-loglevel", "error", "-i", str(path), "-vf", ",".join(filters),
         "-frames:v", "1", "-y", str(masked_path)],
        check=True, capture_output=True, text=True, timeout=FRAME_TIMEOUT,
    )


def grab_frame(stream, seconds, path):
    status = grab_frame_once(stream, seconds, path)
    if status != "ok" and not stream.refreshed:
        # The lookup sometimes returns a URL every request to fails on, so get a new one, once per video.
        stream.refreshed = True
        stream.load()
        status = grab_frame_once(stream, seconds, path)
    if status != "ok" and stream.live_status != "post_live":
        # Some streams answer every direct request for part of the video with 403 (USORWIN's first
        # half hour), but yt-dlp can still download it.
        status = grab_clip(stream, seconds, path)
    return status


def grab_frame_once(stream, seconds, path):
    if stream.live_status == "post_live":
        return grab_segment(stream, seconds, path)
    fragment = stream.fragment_for(seconds)
    if fragment:
        start, _duration, offset, length = fragment
        part = path.with_name(path.name + ".part.mp4")
        try:
            part.write_bytes(stream.header + fetch(stream.url, offset, offset + length - 1))
            path.unlink(missing_ok=True)
            result = ffmpeg_frame(str(part), seconds - start, path)
            if result.returncode == 0 and path.exists():
                return "ok"
        except (OSError, subprocess.TimeoutExpired):
            pass  # Fall through to ffmpeg's own seeking.
        finally:
            part.unlink(missing_ok=True)
    for _attempt in range(2):  # Stalls are occasional, and a retry usually gets the frame.
        try:
            result = ffmpeg_frame(stream.url, seconds, path)
            status = "ok" if result.returncode == 0 and path.exists() else "FAILED " + result.stderr[:200]
        except subprocess.TimeoutExpired:
            status = f"FAILED: no frame after {FRAME_TIMEOUT} s"
        if status == "ok":
            break
    return status


def clock(seconds):
    seconds = round(seconds)
    return f"{seconds // 3600}:{seconds % 3600 // 60:02}:{seconds % 60:02}"


def video_duration(video):
    result = subprocess.run(
        [sys.executable, "-m", "yt_dlp", "--no-warnings", "--js-runtimes", "node",
         "--remote-components", "ejs:github", "--print", "duration", "--skip-download", video],
        capture_output=True, text=True, check=True, timeout=LOOKUP_TIMEOUT,
    )
    return float(result.stdout.strip().splitlines()[0])


def save_sheets(tiles, out_dir, prefix, columns=2):
    """Tile (label, frame path) pairs into labelled images a reader can look through quickly."""
    from PIL import Image, ImageDraw, ImageFont

    font = ImageFont.load_default(size=36)
    width, height = 1920 // columns, 1080 // columns
    per_sheet = columns * columns
    sheets = []
    for start in range(0, len(tiles), per_sheet):
        group = tiles[start:start + per_sheet]
        sheet = Image.new("RGB", (1920, 1080))
        for index, (label, path) in enumerate(group):
            tile = Image.open(path).convert("RGB")
            tile.thumbnail((width, height))
            draw = ImageDraw.Draw(tile)
            draw.rectangle(draw.textbbox((4, tile.height - 48), label, font=font), fill="black")
            draw.text((4, tile.height - 48), label, fill="yellow", font=font)
            sheet.paste(tile, (index % columns * width, index // columns * height))
        path = out_dir / f"{prefix}_{start // per_sheet + 1}.png"
        sheet.save(path)
        sheets.append(path)
    return sheets


def cmd_sample(args):
    stream = Stream(args.video)
    duration = video_duration(args.video)
    out = Path(args.out_dir) / "scan"
    (out / "frames").mkdir(parents=True, exist_ok=True)
    tiles = []
    for index in range(1, args.count + 1):
        seconds = duration * index / (args.count + 1)
        path = out / "frames" / f"sample_{round(seconds)}.jpg"
        status = grab_frame(stream,seconds, path)
        if status == "ok":
            tiles.append((clock(seconds), path))
        else:
            print(clock(seconds), status, flush=True)
    for sheet in save_sheets(tiles, out, "sample"):
        print(sheet)


def api_clock(text):
    # API times are the event's local time with no zone. Only differences between them matter here.
    return (datetime.fromisoformat(text) - datetime(2000, 1, 1)).total_seconds()


def cmd_scan(args):
    label, _, reading = args.anchor.partition("=")
    when, _, timer = reading.partition("@")
    left = to_seconds(timer)
    if not when or not timer or left > 120:
        sys.exit("--anchor needs a teleop reading, like Q12=3:21:00@1:23")
    matches = api_get(f"matches/{args.event}?tournamentLevel=qual")["matches"]
    starts = {f"Q{m['matchNumber']}": m["actualStartTime"] for m in matches}
    if not starts.get(label):
        sys.exit(f"{label} has no start time in the API")
    # Add this to a match's API start time to get the stream time of its end.
    shift = to_seconds(when) + left - api_clock(starts[label])

    out = Path(args.out_dir) / "scan"
    (out / "frames").mkdir(parents=True, exist_ok=True)
    targets_path = out / "targets.json"
    targets = json.loads(targets_path.read_text(encoding="utf-8")) if targets_path.exists() else {}
    only = set(args.only.split(",")) if args.only else None
    stream = Stream(args.video)
    duration = video_duration(args.video)
    tiles = []
    for match, start in starts.items():
        if only and match not in only:
            continue
        if not start:
            print(match, "no start time in the API")
            continue
        predicted = api_clock(start) + shift
        seconds = predicted - args.lead
        if not 0 <= seconds <= duration:
            print(match, f"predicted at {clock(predicted)}, outside this video")
            continue
        path = out / "frames" / f"{match}_{round(seconds)}.jpg"
        status = grab_frame(stream,seconds, path)
        if status != "ok":
            print(match, status, flush=True)
            continue
        targets[match] = {"video": args.video, "frame_time": seconds, "predicted_end": predicted}
        tiles.append((f"{match} {clock(seconds)}", path))
    targets_path.write_text(json.dumps(targets, indent=1), encoding="utf-8")
    for sheet in save_sheets(tiles, out, "retry" if only else "sheet"):
        print(sheet)


def cmd_refine(args):
    """The transition from auto isn't always 8 seconds, so re-read matches last read outside teleop."""
    out = Path(args.out_dir) / "scan"
    targets = json.loads((out / "targets.json").read_text(encoding="utf-8"))
    timers = json.loads((out / "timers.json").read_text(encoding="utf-8"))
    saved = json.loads((out / "ends.json").read_text(encoding="utf-8"))["matches"]
    stream = Stream(args.video)
    tiles = []
    for match, entry in saved.items():
        if entry["video"] != args.video or "end" not in entry or timers[match]["phase"] == "teleop":
            continue
        seconds = entry["end"] - REFINE_LEAD
        path = out / "frames" / f"{match}_{round(seconds)}.jpg"
        status = grab_frame(stream,seconds, path)
        if status != "ok":
            print(match, status, flush=True)
            continue
        targets[match]["frame_time"] = seconds
        tiles.append((f"{match} {clock(seconds)}", path))
    (out / "targets.json").write_text(json.dumps(targets, indent=1), encoding="utf-8")
    for sheet in save_sheets(tiles, out, "refine"):
        print(sheet)


def cmd_check(args):
    """Tile the final frames, to see that each still shows its own match at 0:00."""
    out = Path(args.out_dir)
    paths = sorted((out / "frames").glob("*.png"), key=lambda p: (len(p.stem), p.stem))
    for sheet in save_sheets([(p.stem, p) for p in paths], out, "check", columns=3):
        print(sheet)


def cmd_ends(args):
    out = Path(args.out_dir) / "scan"
    targets = json.loads((out / "targets.json").read_text(encoding="utf-8"))
    timers = json.loads((out / "timers.json").read_text(encoding="utf-8"))
    ends = {}
    problems = {}
    for match, target in targets.items():
        reading = timers.get(match)
        if reading is None:
            problems[match] = "not read"
        elif reading.get("shown") != match:
            problems[match] = f"frame shows {reading.get('shown')}"
        elif reading.get("phase") == "teleop":
            ends[match] = target["frame_time"] + to_seconds(reading["timer"])
        elif reading.get("phase") == "auto":
            ends[match] = target["frame_time"] + to_seconds(reading["timer"]) + 8
        elif reading.get("phase") == "transition":
            ends[match] = target["frame_time"] + to_seconds(reading["timer"]) + 120
        else:
            problems[match] = f"timer not running ({reading.get('phase')})"
    drifts = {m: ends[m] - targets[m]["predicted_end"] for m in ends}
    usual = statistics.median(drifts.values()) if drifts else 0
    result = {}
    for match, target in targets.items():
        result[match] = {"video": target["video"]}
        if match in ends:
            result[match]["end"] = ends[match]
            note = "CHECK" if abs(drifts[match] - usual) > DRIFT_WARNING else ""
            print(f"{match:5} {clock(ends[match]):>8} drift {drifts[match]:+5.0f} {note}")
        else:
            result[match]["problem"] = problems[match]
            print(f"{match:5} PROBLEM: {problems[match]}")
    (out / "ends.json").write_text(json.dumps({"matches": result}, indent=1), encoding="utf-8")
    print(f"{len(ends)} of {len(targets)} ends found, usual drift {usual:+.0f} s")


def cmd_save(args):
    out = Path(args.out_dir)
    timers = json.loads((out / "scan" / "timers.json").read_text(encoding="utf-8"))
    ends = json.loads((out / "scan" / "ends.json").read_text(encoding="utf-8"))["matches"]
    path = SAVED_ENDS / f"{args.event}.json"
    saved = json.loads(path.read_text(encoding="utf-8"))["matches"] if path.exists() else {}
    for match, entry in ends.items():
        if "end" not in entry or timers[match]["phase"] != "teleop":
            continue
        row = {"video": entry["video"], "end": round(entry["end"], 1), "clock": clock(entry["end"])}
        chosen = list((out / "frames").glob(f"{match}_plus*.png"))
        if len(chosen) == 1:  # After `check`, the one frame left is the one that shows this match.
            row["frame_offset"] = float(chosen[0].stem.partition("_plus")[2])
        saved[match] = row
    SAVED_ENDS.mkdir(parents=True, exist_ok=True)
    ordered = dict(sorted(saved.items(), key=lambda item: int(item[0][1:])))
    path.write_text(json.dumps({"event": args.event, "matches": ordered}, indent=1) + "\n", encoding="utf-8")
    print(f"{len(ordered)} matches in {path}")


def cmd_follow(args):
    """Tile a match's frames over time, to count tips and see how each one happened."""
    from PIL import Image

    entry = json.loads((SAVED_ENDS / f"{args.event}.json").read_text(encoding="utf-8"))["matches"][args.match]
    stream = Stream(entry["video"])
    out = Path(args.out_dir) / "follow"
    out.mkdir(parents=True, exist_ok=True)
    box = tuple(int(v) for v in args.box.split(","))
    overlay = tuple(int(v) for v in args.overlay.split(",")) if args.overlay else None
    tiles = []
    offset = args.first
    while offset <= args.last + 1e-6:
        path = out / f"{args.match}_{offset:+.1f}.jpg"
        status = grab_frame(stream, entry["end"] + offset, path)
        if status == "ok":
            frame = Image.open(path).convert("RGB")
            tile = Image.new("RGB", (640, 360))
            top = 0
            if overlay:
                strip = frame.crop(overlay)
                strip.thumbnail((640, 70))
                tile.paste(strip, ((640 - strip.width) // 2, 0))
                top = strip.height
            view = frame.crop(box)
            scale = min(640 / view.width, (360 - top) / view.height)
            view = view.resize((int(view.width * scale), int(view.height * scale)), Image.LANCZOS)
            tile.paste(view, ((640 - view.width) // 2, top))
            tile.save(path)
            tiles.append((f"{args.match} {offset:+g}", path))
        else:
            print(args.match, offset, status, flush=True)
        offset += args.step
    label = f"{args.match}_{args.first:g}_to_{args.last:g}"
    for sheet in save_sheets(tiles, out, label, columns=3):
        print(sheet)


def cmd_frames(args):
    offsets =[float(x) for x in args.offsets.split(",")]
    if args.saved:
        path = SAVED_ENDS / f"{args.saved}.json"
        saved = json.loads(path.read_text(encoding="utf-8"))["matches"]
        items = [(m, e["end"], [e["frame_offset"]] if "frame_offset" in e else offsets)
                 for m, e in saved.items() if e["video"] == args.video]
    elif args.ends:
        saved = json.loads((Path(args.out_dir) / "scan" / "ends.json").read_text(encoding="utf-8"))["matches"]
        items = [(m, e["end"], offsets) for m, e in saved.items() if e["video"] == args.video and "end" in e]
    else:
        items = [(label, to_seconds(when), offsets)
                 for label, _, when in (m.partition("=") for m in args.matches)]
    stream = Stream(args.video)
    out = Path(args.out_dir) / "frames"
    out.mkdir(parents=True, exist_ok=True)
    masked_dir = Path(args.out_dir) / "masked"
    if args.mask or args.keep or args.hflip:
        masked_dir.mkdir(exist_ok=True)
    for label, end, match_offsets in items:
        for offset in match_offsets:
            path = out / f"{label}_plus{offset:g}.png"
            status = grab_frame(stream,end + offset, path)
            print(path, status, flush=True)
            if status == "ok" and (args.mask or args.keep or args.hflip):
                save_masked(path, masked_dir / path.name, args.mask, args.keep, args.hflip)


def cmd_compare(args):
    out = Path(args.out_dir)
    tips = json.loads((out / "tips.json").read_text(encoding="utf-8"))["matches"]
    readings = sorted((out / "readings").glob("*.json"), key=lambda p: (len(p.stem), p.stem))
    counts = {"consistent": 0, "MISMATCH": 0, "unclear": 0}
    print("match alliance registered read      result")
    merged = {}
    for path in readings:  # A later file replaces an earlier reading, as when a match is read again.
        merged.update(json.loads(path.read_text(encoding="utf-8")))
    for match, reading in sorted(merged.items(), key=lambda item: int(item[0][1:])):
        if match not in tips:
            print(f"{match}: no such match in tips.json")
            continue
        for alliance in ("red", "blue"):
            state = reading.get(alliance, "unclear")
            total = tips[match][alliance]["total"]
            if state == "start":
                result = "consistent" if total % 2 == 0 else "MISMATCH"
            elif state == "flipped":
                result = "consistent" if total % 2 == 1 else "MISMATCH"
            else:
                result = "unclear"
            counts[result] += 1
            print(f"{match:5} {alliance:8} {total:<10} {state:9} {result}")
    print(counts)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawTextHelpFormatter)
    sub = parser.add_subparsers(required=True)
    tips = sub.add_parser("tips")
    tips.add_argument("event")
    tips.add_argument("out_dir")
    tips.set_defaults(func=cmd_tips)
    sample = sub.add_parser("sample")
    sample.add_argument("video")
    sample.add_argument("out_dir")
    sample.add_argument("--count", type=int, default=8)
    sample.set_defaults(func=cmd_sample)
    scan = sub.add_parser("scan")
    scan.add_argument("event")
    scan.add_argument("video")
    scan.add_argument("out_dir")
    scan.add_argument("--anchor", required=True, metavar="MATCH=TIME@TIMER")
    scan.add_argument("--lead", type=float, default=DEFAULT_LEAD)
    scan.add_argument("--only", help="comma-separated matches to grab again")
    scan.set_defaults(func=cmd_scan)
    ends = sub.add_parser("ends")
    ends.add_argument("out_dir")
    ends.set_defaults(func=cmd_ends)
    refine = sub.add_parser("refine")
    refine.add_argument("video")
    refine.add_argument("out_dir")
    refine.set_defaults(func=cmd_refine)
    check = sub.add_parser("check")
    check.add_argument("out_dir")
    check.set_defaults(func=cmd_check)
    save = sub.add_parser("save")
    save.add_argument("event")
    save.add_argument("out_dir")
    save.set_defaults(func=cmd_save)
    follow = sub.add_parser("follow")
    follow.add_argument("event")
    follow.add_argument("out_dir")
    follow.add_argument("match")
    follow.add_argument("--box", required=True, metavar="X,Y,W,H", help="left,top,right,bottom of the view")
    follow.add_argument("--overlay", metavar="X,Y,W,H", help="left,top,right,bottom of the overlay's strip")
    follow.add_argument("--first", type=float, default=-156)
    follow.add_argument("--last", type=float, default=6)
    follow.add_argument("--step", type=float, default=6)
    follow.set_defaults(func=cmd_follow)
    frames = sub.add_parser("frames")
    frames.add_argument("video")
    frames.add_argument("out_dir")
    frames.add_argument("matches", nargs="*", metavar="MATCH=TIME")
    frames.add_argument("--ends", action="store_true")
    frames.add_argument("--saved", metavar="EVENT")
    frames.add_argument("--offsets", default=DEFAULT_OFFSETS)
    frames.add_argument("--mask", action="append", default=[], metavar="X,Y,W,H")
    frames.add_argument("--keep", metavar="X,Y,W,H", help="crop the copy in OUT_DIR/masked to this")
    frames.add_argument("--hflip", action="store_true", help="mirror the copy back, for a mirrored stream")
    frames.set_defaults(func=cmd_frames)
    compare = sub.add_parser("compare")
    compare.add_argument("out_dir")
    compare.set_defaults(func=cmd_compare)
    args = parser.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
