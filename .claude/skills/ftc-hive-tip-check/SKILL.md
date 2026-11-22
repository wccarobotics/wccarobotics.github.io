---
name: ftc-hive-tip-check
description: Check registered BIOBUZZ hive tips against the video. Reads each hive's final position from a frame at the end of a match and compares its parity (start position = even tips, flipped = odd) with the tips in the FTC Events API, to find matches where a tip was probably missed. Use this skill when asked to look for missed or miscounted hive tips at FTC events.
---

# FTC Hive Tip Check

A hive only has two stable positions, and the rules fix which one it starts in (manual section 10.3.1:
"the CELL which 'points at' a FLOWER should be the one tilted down"). So one frame at the end of a
match shows whether its alliance's tip count should be even or odd:

| Final position | Tips should be |
|---|---|
| Same as the start position | Even |
| Flipped from the start position | Odd |

If the registered count disagrees, the scoring and the video can't both be right. Qualification 28
of the Royal Oak Qualifier (USMIROQ) is the reference case: blue's hive ended flipped with 6 tips
registered. Following the whole match showed 7 tips, the last at about 0:08 on the timer, which
never reached the counter.

**What this can't show:**

- An even number of missed tips leaves the parity correct, so a consistent result doesn't prove the
  count is right.
- Launching is the only allowed way to earn a tip (manual section 10.5.1, and rule G417 makes other
  contact a violation), so a mismatch isn't proof of a missed tip until someone checks the match video
  (step 6). The manual doesn't spell out how to score a tip that mixes launching and contact.

This skill only covers qualification matches, because they're what feeds the rankings.

## Files

| File | What it is |
|---|---|
| `hive_tips.py` | Saves registered tips, grabs frames, compares readings |
| `reading-a-frame.md` | Instructions for the subagent reading a match. Keep it free of real matches and their results, because readers must not learn the expected answer from it |

Both are in `.claude/skills/ftc-hive-tip-check/`. Put an event's working files in
`.scratch/hive-tips/EVENT/`. Run the script from the repo root. It needs
`ftc-api-credentials.json`, `ffmpeg`, and yt-dlp (see the ftc-season-events skill).

## Workflow

### 1. Save the registered tips

```bash
python .claude/skills/ftc-hive-tip-check/hive_tips.py tips USMIROQ .scratch/hive-tips/USMIROQ
```

### 2. Find when each match ends

You need the stream time when the on-screen timer reaches 0:00. This is what makes the final frame
the right one, because the reader doesn't check that. The API's `actualStartTime` finds each match in
the stream, and a running timer then gives its end to the second. For each stream of the event:

1. **Find an anchor.** Tile frames from across the stream, and pick one with a qual's timer running
   in teleop (timer at 2:00 or less, controller icon):

   ```bash
   python .claude/skills/ftc-hive-tip-check/hive_tips.py sample https://www.youtube.com/live/FGiUuys_-BE .scratch/hive-tips/USMIROQ
   ```

   The sheets are `scan/sample_*.png`, each frame labelled with its stream time. Use `--count` for
   more if none shows a qual's timer running. If the event has no qual in this stream, skip it.

2. **Scan every qual.** This grabs one frame per match, tiled in `scan/sheet_*.png`:

   ```bash
   python .claude/skills/ftc-hive-tip-check/hive_tips.py scan USMIROQ https://www.youtube.com/live/FGiUuys_-BE .scratch/hive-tips/USMIROQ --anchor Q33=7:13:29@0:52
   ```

   Matches predicted outside this video are listed and left for the event's other streams.

3. **Read the timers** into `scan/timers.json`, keeping entries from the event's other streams:

   ```json
   {"Q28": {"shown": "Q28", "phase": "teleop", "timer": "0:30"},
    "Q29": {"shown": "Q30", "phase": "other"}}
   ```

   `shown` is the match in the overlay's title. `phase` is `teleop`, `auto` (timer above 2:00, robot
   icon), `transition` (hand icon, counting down from 0:08) or `other` (not running, for example at
   0:00 or before the start). On a stream with two fields side by side, read your event's panel.

4. **Work out the ends and read them again in teleop:**

   ```bash
   python .claude/skills/ftc-hive-tip-check/hive_tips.py ends .scratch/hive-tips/USMIROQ
   python .claude/skills/ftc-hive-tip-check/hive_tips.py refine https://www.youtube.com/live/FGiUuys_-BE .scratch/hive-tips/USMIROQ
   ```

   `refine` grabs a frame 30 seconds before each end for matches not yet read in teleop. Read
   `scan/refine_*.png` into `timers.json` and run `ends` again. Don't skip this: an auto reading adds 8
   seconds for the transition but can't see a gap in the stream later in the match, and Royal Oak's Q12
   lost 20 seconds this way.

5. **Fix any problems.** Grab a problem match again with `scan`, `--only Q5,Q6` and a neighbour's end as
   the anchor (`--anchor Q4=3:39:09@0:00`), and read `scan/retry_*.png`. If a match can't be found, leave
   it out and report it as not checked. Steps in the drift column are normal, since the stream can lose
   seconds at any time, and the timer reading already accounts for them. Look again only at a
   `CHECK` on an isolated match.

**Never date a match from a frame already showing 0:00.** The overlay can stay on the last match at
0:00 for minutes, while the field is reset and the next match's robots come on.

Events can span several streams (days or fields), one stream can show two fields side by side, and
the camera can move during an event, so don't carry assumptions about the view from match to match.

### 3. Grab the final frame

```bash
python .claude/skills/ftc-hive-tip-check/hive_tips.py frames https://www.youtube.com/live/FGiUuys_-BE .scratch/hive-tips/USMIROQ --ends --keep 0,255,1920,825
```

This saves one frame 5 seconds after each end (`frames/Q28_plus5.png`). Tips count until all robots and
balls have come to rest, so a hive can still tip after 0:00 (manual section 10.5), but the view often
doesn't last much longer. At events with two fields, the camera can cut to the next match's field
right after the end, and at any event people soon walk in front of the hives.

**Check the stream isn't mirrored.** Some cameras flip the image, and then the hives' colours point
the reader at the wrong flower ends, so every reading comes out reversed: Turing League Meet 1
(USWATUM1) mismatched on all 36 alliances. Look at the "BIOBUZZ" sign on the hive frame and any robot
number plates. If they read backwards, add `--hflip` to `frames`, which mirrors the copy back.

`--keep X,Y,W,H` also saves a copy cropped to that rectangle (`masked/Q28_plus5.png`), so readers can't
see the tip counters. Keep the field and leave out the overlay and, when a stream shows two fields,
the other panel. Don't shrink the frames: in testing, half-size frames stopped readers giving answers
at all. Take the positions from a real frame, because the overlay moves between streams and frame
sizes vary, and run `frames` separately for each layout (using `Q28=6:43:49` arguments in place of
`--ends`). Then look at one copy per layout to confirm the counters are gone and the hives aren't. If a
tip count is readable anywhere else, such as a large screen beside the field, black it out with
`--mask X,Y,W,H` (repeatable), in the original frame's coordinates. Scores alone can stay.

**Then check every frame**, since the reader won't:

```bash
python .claude/skills/ftc-hive-tip-check/hive_tips.py check .scratch/hive-tips/USMIROQ
```

In `check_*.png`, each frame should show its own match's title, its timer at 0:00, a steady camera and
the field the match was played on. The overlay doesn't prove the last: at events with two fields, the
camera can show the idle field while the match is played on the other, and an idle hive always reads
`start`, so a wrong-field frame only shows up as a mismatch when the tips are odd (Southfield's Q11 and
Q13). The field in the frame should have game pieces scattered over it and that match's robots on it.
An empty field, or robots being set up, means the camera is on the wrong field. Grab a frame partway
through the match (`--offsets -60`) to see where it was played, and if the stream never shows it,
list the match as not checked. For one that doesn't, delete it from `frames` and `masked`, and grab it again earlier
with `Q13=5:09:16 --offsets 3`, then `1`, `0.5` and `0.3`. Use `-1` only as a last resort. A frame from
before 0:00 can't show the last seconds, and hives do tip right at 0:00: Royal Oak's Q13 red tipped
between the `-1` frame and `+0.3`, which gave a false mismatch, and Brazil's Q2 red was still tipping
as its stream cut away at 0:00. A counter that goes up a moment before the cut, with no tip visible yet,
may be counting a tip already under way. List such matches as checked only up to the cut, and treat any
result for them as weaker.

**Then confirm every end.** Grab a frame 10 seconds before each end with `frames VIDEO DIR M=END
--offsets -10`, and tile the overlay's title and timer strips onto one sheet. Each should show its own
match at 0:10. This catches timer readings entered without really being read, which is the easiest
mistake in step 2 when every sheet looks alike, and costs one image per event. It also catches a gap in
the stream between the timer reading and the end: Longhorn Roundup's Q19 read 0:23 at one moment and
0:00 ten seconds later, so its calculated end was 35 seconds late. For such a match, step through the
frames to find the first one at 0:00, use it with offset 0, and add a `note` to its saved entry.

**Then save the ends**, so they never have to be found again:

```bash
python .claude/skills/ftc-hive-tip-check/hive_tips.py save USMIROQ .scratch/hive-tips/USMIROQ
```

This keeps the ends confirmed in teleop, with the frame offset chosen for each match, in
`tools/ftc-stats/match-ends/USMIROQ.json`. Check that folder before scanning an event: if the event is
there, skip the scan and grab its frames with `frames VIDEO OUT_DIR --saved USMIROQ`.

Each frame normally takes under a second, because the script reads a direct MP4's index once and then
fetches only the fragment it needs. If a video has no such index, ffmpeg seeks instead, at 3 to 5
seconds a frame. One that takes 30 fails rather than hanging. Don't replace the script's format
selection without checking: yt-dlp's own choice on some streams is VP9 HLS, which ffmpeg can't seek in.
It reads from the start of the video, logging "Cannot reuse HTTP connection" over and over.

Two fallbacks are built into the script, so don't work around these failures by hand:

- **403 Forbidden.** Some streams answer every direct request for part of the video with 403 (the
  first half hour of USORWIN). The script then has yt-dlp download a 4 second clip around the frame,
  which takes about 10 seconds a frame.
- **Still processing.** For a few days after a stream ends, YouTube can report it as `post_live`, with
  no index, and ffmpeg can only reach its last few seconds (USMIBCQ). The script then fetches the
  stream's numbered segments (`&sq=N`) directly. A stream that is still `is_live` only reaches back
  about 12 hours, so wait until it ends (USORSOM1 was left running for days after its event).

### 4. Read each match, blind

Give about 16 matches to each subagent, using the Opus model, and **don't tell it the registered tips
or that a tip is suspected**. An agent that knows the expected answer tends to see it. Don't point it
at this file either, since it describes a real case. Brief:

> Work from the repo root. Read `.claude/skills/ftc-hive-tip-check/reading-a-frame.md`, then apply it
> to each of these frames in `.scratch/hive-tips/USMIROQ/masked/`: Q1_plus5.png, Q2_plus5.png, ... Each
> file name starts with its match. Read each image once and don't process it. Write your readings to
> `.scratch/hive-tips/USMIROQ/readings/batch_1.json`. Don't open anything else under `.scratch` or
> `.claude/skills/ftc-hive-tip-check/SKILL.md`, and don't call the API.

In a test on 16 matches with known answers (32 hive readings), this combination read all 32 correctly
at about 6,000 tokens per match, against 70,000 to 80,000 for one reader per match. Most of a reader's
tokens are its startup overhead, which is why batching saves far more than smaller images do. Sonnet
and Haiku are not good enough: Sonnet left 12 hives `unclear` and missed the known missed tip, and Haiku
either gave up or read wrongly.

If a reader reports `unclear` for a hive, give that match to a new reader, asking for evidence and
allowing it to crop and enlarge the frame with Pillow, saving crops in a `crops` folder next to
`masked`. If the hive was hidden, grab another frame with `--offsets 3` or `--offsets 8` and check it
first.

### 5. Compare

```bash
python .claude/skills/ftc-hive-tip-check/hive_tips.py compare .scratch/hive-tips/USMIROQ
```

Each alliance comes out `consistent`, `MISMATCH` or `unclear`.

### 6. Check each mismatch before reporting it

Readings can be wrong and frames can be stale, so a mismatch is only a lead:

0. Compare the overlay's tip counter at 0:00 (in the uncropped frame in `frames`) with the API. If the
   overlay counted the tip but the final score doesn't, the referees removed the tip after the match,
   sometimes with a foul, so it's probably a ruling rather than a missed tip (North San Antonio's Q8 blue;
   Missouri's Q14 red, where a robot banged into the frame). Still work out the cause (step 4), then list
   it under "Probably scored correctly, not yet reviewed" in the review list. If it's the other way round,
   with the final score having more tips than the overlay showed at 0:00, the count was raised after
   the match. Step through the seconds after 0:00, since the counter may change then (Moose Meet 1's
   Q3 red went from 2 to 3 a few seconds after the end, with no tip on the field). `modifiedOn` in
   the API isn't a guide to when: it can be a bulk timestamp hours later. Check whether the hive's
   position fits the earlier count, and list it as a possible extra tip.
1. Check the unmasked frame in `frames` is really from the end of that match: the robots on the field
   should belong to the overlay's four teams, and step back through the stream to see the timer running out. A frame
   taken after the field reset always reads `start`.
2. Have a second blind subagent read the frame.
3. If it still disagrees with the tips, look at the whole match. Download it with
   `--download-sections` and follow the hive, counting tips and when the overlay's tip counter changes.
4. Work out how the unregistered tip happened, because only launching earns a tip (section 10.5.1).
   `follow` builds the sheets for a whole match or a close-up (see step 7). Step through the moment at
   0.1 to 0.5 seconds. Compare the balls in the raised cell with the load that tipped it at other
   moments in the match (Royal Oak's Q28 tipped with about 5), and look for a robot against the frame
   or base. Robots can't reach the cells themselves (the expansion limit isn't high enough), so contact
   means the frame or base, which can jiggle the hive so it tips early. A robot sitting below a cell
   is not evidence of contact, so don't discount a tip for that: only a visible hit on the frame or base
   counts (USCALACAS1's Q5, wrongly put down to a robot "under the lowered cell"). Judge the load by pollen, not
   by ball count: the balls differ in size and weight, each cell starts with 3 nectar, and about 3 more
   pollen tips it. So 2 pollen on top of the nectar is close to tipping, and a bump, or just luck, can
   tip it (Royal Oak's Q7 tipped with 2 pollen when a robot hit the frame, and Brisbane's Q2 with 2
   pollen and nothing touching it, which counted). With 3 or more pollen it would very likely have
   tipped anyway, so a frame bump at that moment is still a missed tip unless a foul says otherwise
   (USCALASOS1's Q8 blue, about 7 pollen). Report the pollen count and whether anything touched the
   frame; whether a near-threshold tip should count is a judgement for the reviewer. Pollen can be very
   hard to see on some streams (USMOKSSTLSM1's Q15 had 2 pollen a check missed), so say how sure the count is. A tip after 0:00 still
   counts: tips are assessed until all robots and balls are at rest (section 10.5), so a loaded cell that
   tips a few seconds late is valid (USIAIRISM2's Q20, about 6 s after 0:00 with 3 pollen). People
   standing outside the field are unlikely to touch a hive, so don't put a tip down to a person unless
   someone steps inside the field and visibly touches it. In Royal Oak's Q7, blue's own robot
   banged into the frame and tipped the hive with only 2 pollen. The tip wasn't counted, but no foul was
   given either, so a missing foul doesn't mean the tip came from launching. Whether referees usually foul or
   discount these isn't known. Also check `majorFouls` and `minorFouls` in the API's scores, and any
   "Under Review" on the overlay, since the referees may have ruled on that moment. Report the evidence,
   and say so when the video can't settle it: the API doesn't say why a foul was given.
5. Check the setup, since readers take it from the rules rather than the video. At the start of the
   match, each hive's flower end should be down, and each hive's axis should point at a flower as in
   the manual's layout. A cluster of mismatches at one event or field suggests a setup problem, so
   look there first.

Report the match, alliance, registered tips, tips seen and the stream time of the missed tip. Report
how many alliances came out `unclear` too, since those weren't checked. Say what the miss changed, from
the API's final scores: whether the extra 20 points would change the winner, and whether it reaches 4
or 7 tips (regular-event thresholds in the manual's Table 10-3) for a ranking point. The event's audio
sometimes gives the reason for a foul or card, which the API doesn't.

### 7. Keep the review list

Add every match where it isn't clear the scoring was right to `tools/ftc-stats/hive-tip-review.md`, with
a link to the moment and the evidence. New unregistered tips go under "Not yet reviewed", and mismatches traced to a
tip that shouldn't count (a robot hitting the frame or base with a light load, or a person
inside the field touching the hive) go under "Probably scored
correctly, not yet reviewed". Move one to "Reviewed" or "Settled by watching" only once a person has
watched the match. When both alliances in one match were scored wrong, use one row with Alliance
"Both", each alliance's counts in its columns, the match's effect once, and an assessment for each. Include matches whose final seconds couldn't be seen. Leave out
mismatches you've explained, such as a frame taken before a last-second tip.

`follow` builds the sheets for checking a match, showing the overlay's strip above a crop of the hives.
Times are seconds relative to the match's saved end:

```bash
python .claude/skills/ftc-hive-tip-check/hive_tips.py follow USMIROQ .scratch/hive-tips/USMIROQ Q7 --box 640,280,1400,760 --overlay 640,75,1280,255
python .claude/skills/ftc-hive-tip-check/hive_tips.py follow USMIROQ .scratch/hive-tips/USMIROQ Q7 --box 800,380,1300,660 --first -72 --last -71 --step 0.1
```

The defaults cover the whole match every 6 seconds, enough to count tips against the counter.
