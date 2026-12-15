# Copilot Instructions — WCCA Robotics Website

## Build & Serve

```bash
bundle exec jekyll build          # build site to _site/
bundle exec jekyll serve          # local dev server at http://localhost:4000
```

No test suite, linter, or CI pipeline exists.

## Architecture

Jekyll site hosted on GitHub Pages. Three layouts: `default.html` (shell with header/footer/JS), `page.html` (wraps in `.page-content`), `home.html` (no wrapper — used only by `index.md`).

All CSS is in `assets/css/style.css` (single file, no preprocessor). All JS is in `assets/js/team-highlight.js` (team number click-to-highlight on tournament pages). Both are loaded site-wide from `default.html`.

### Content areas

- **Team pages**: `ftc.md`, `fll.md` — team descriptions, robot photos, competition history
- **Tournament results**: `tournaments/ftc/` and `tournaments/fll/` — match tables with timestamped YouTube links, rankings, awards. Each subfolder has an `index.md` listing page. Old URLs at `tournaments/*.md` are redirect stubs.
- **Innovation projects**: `innovation-cocoplus.md`, `innovation-backpack.md` — FLL innovation project writeups
- **Support pages**: `support.md`, `about.md`, `contact.md`, `ftc-scouting.md`, `marcus.md`
- **Tournament info**: `tournaments/ftc/2026-FTC-Championship-Info.md`, `tournaments/fll/2026-FLL-Florida-Qualifier-Info.md` — parent-facing event logistics (not results)

### Navigation

Header nav is hardcoded in `_includes/header.html`. FTC and FLL are both dropdowns. Active state is determined by `page.url` matching patterns (e.g., `/ftc`, `/tournaments/ftc`).

### Skills (`.claude/skills/`)

Skills are AI agent playbooks — detailed SKILL.md files with step-by-step workflows, heuristics, and output templates. They are NOT CI workflows. Six exist:

- `fll-tournament-analyzer` — creates FLL tournament result pages from YouTube livestream + FLL Gameday API
- `ftc-tournament-analyzer` — creates FTC tournament result pages from YouTube livestream + FTC Events website
- `ftc-scorecard-generator` — screenshots FTC Events pages into branded 1920×1080 PNGs using Playwright
- `ftc-scouting-processor` — reads photos of handwritten scouting forms and updates the scouting pages
- `ftc-season-events` — refreshes the season events page (`tournaments/ftc/biobuzz/`): finds and confirms event videos on YouTube and regenerates the per-event stats pages
- `ftc-hive-tip-check` — compares each hive's final position in a frame at the end of a match with the parity of its registered tips, to find BIOBUZZ matches where a tip was probably missed

They live in `.claude/skills/` because both Claude Code and GitHub Copilot discover
repository skills from that path — Copilot also accepts `.github/skills/`, but Claude Code
does not.

### Tools (`tools/`, excluded from the Jekyll build)

- `tools/ftc-stats/FtcStats.cs` — .NET 10 single-file app that computes qualification stats
  (RP standings with bonus-RP rates, OPR, npOPR, auto OPR, schedule-adjusted defense and
  margin ratings with a significance check, schedule difficulty,
  match predictions with expected RP, Monte Carlo projections of final rank / top-N odds, and the
  event's playoff alliances, playoff matches and awards when it has them)
  from the FTC Events API. Works mid-tournament. Run from `tools/ftc-stats`:
  `dotnet run FtcStats.cs -- https://ftc-events.firstinspires.org/2026/USMISAS`.
  Options: `--through N` (pretend only quals 1..N are played and score the predictions),
  `--shrink X` (ridge toward average team; default 0.5 while quals remain, 0 = classic OPR once
  complete), `--sims N`, `--markdown`, `--no-title`, `--summary FILE` (JSON with avg/top OPR and high score, read by the
  season index), `--final` (event is over: drop scheduled
  matches with no results instead of predicting them), `--save DIR` / `--load DIR` (cache raw API JSON).
- `tools/ftc-stats/build_season_pages.py` — regenerates `tournaments/ftc/biobuzz/`: an index of
  season events with posted results (most recent first, with video links) and a stats page per
  event from `FtcStats.cs`. Livestream links come from the API; add videos found on YouTube to
  `tools/ftc-stats/season-videos.json`. Rerun it to update the pages as the season goes on. It runs
  8 events at a time and caches the API data of events that ended over a week ago in
  `.scratch/ftc-api-cache/` (a run takes under a minute); `--refresh` refetches everything.
  Events that aren't on FTC Events (unofficial scrimmages) can be added to
  `tools/ftc-stats/unofficial-events.json` with results read off their livestream. An entry
  marked `"official": true` does the same for an event on FTC Events whose qualification results
  aren't in the API.
- `tools/ftc-stats/match-ends/` — stream times when each qual ended, per event, confirmed from the
  on-screen timer and saved by the `ftc-hive-tip-check` skill so they don't have to be found again.
- FTC API gotchas: in `matches`, `score{Color}Foul` is foul points that alliance *committed*
  (awarded to the opponent). Bonus RPs are the boolean `...RP` fields in `scores/{event}/qual`.
  A `noShow` team in `schedule` gets 0 RP and 0 tiebreak points and is left out of OPR.
  2026 ranking = avg RP (3 win / 1 tie / +1 per bonus), then avg pre-foul score.

### Reference data

`decode_manual_sections/` contains the FTC DECODE Competition Manual split into ~88 text files by section. Use these to answer game rules questions accurately.

## Conventions

### HTML/CSS classes in markdown pages

Pages mix markdown with raw HTML. Common patterns:

```html
<div class="video-container">
  <iframe src="https://www.youtube.com/embed/VIDEO_ID" allowfullscreen></iframe>
</div>

<div class="photo-grid">
  <a href="/assets/images/photo.jpg" target="_blank"><img src="/assets/images/photo.jpg" alt="Description"></a>
</div>

<div class="highlight-box">
  <h3>Title</h3>
  <p>Content</p>
</div>
```

- `video-container` — responsive 16:9 YouTube embed
- `video-container-vertical` — 9:16 vertical video (used in `video-grid` pairs)
- `photo-grid` — auto-fit grid of images with 4:3 aspect ratio
- `highlight-box` — callout box with blue left border
- `btn btn-blue` — blue action button
- `tournament-card` — card with blue left border for tournament listings
- `team-logo` — constrained logo display (max 400px)
- `{: .portrait}` / `{: .portrait-sm}` — kramdown attribute for centered portrait images

### Tournament page format

**FTC** (alliance-based, competitive):
- Sections in order: Qualification Matches → Qualification Rankings → Playoff Matches (with Alliances table + Bracket) → Awards Ceremony
- Match tables have columns: Match, Red Alliance 1, Red Alliance 2, Red Score, Blue Alliance 1, Blue Alliance 2, Blue Score, Video Link
- Winning score is **bold**
- Awards section uses `### Award Name — [timestamp](link)` headings with bullet lists

**FLL** (independent scoring, round-based):
- Sections in order: Round 1 → Round 2 → Round 3 → Robot Game Rankings → Awards Ceremony
- Match tables have columns: Team A, Points Scored, Team B, Points Scored, Video Link
- Surrogate matches use `*(surrogate)*` with `—` for score; solo matches use `— | —`
- Awards are nested bullet lists with timestamped links

### Team highlighting

`assets/js/team-highlight.js` automatically wraps 4-5 digit team numbers in `<span class="team-ref" data-team="NNNNN">` within table cells and list items (including inside links). Clicking highlights all occurrences. No special markup needed in markdown — just write `12345 Team Name` naturally.

### Video links

- Livestream videos: `https://www.youtube.com/live/VIDEO_ID?t=SECONDS`
- Uploaded videos: `https://www.youtube.com/watch?v=VIDEO_ID&t=SECONDS`

### FTC Events data

The FTC API at `ftc-api.firstinspires.org` provides structured JSON for matches, rankings, teams, and awards. Credentials are stored in `ftc-api-credentials.json` (git-ignored). If this file doesn't exist on the current machine, ask the user for their auth key and create it:

```json
{
  "username": "dsplaisted",
  "auth_key": "YOUR_AUTH_KEY_HERE"
}
```

To authenticate:

```python
import json, base64
with open('ftc-api-credentials.json') as f:
    creds = json.load(f)
token = base64.b64encode((creds['username'] + ':' + creds['auth_key']).encode()).decode()
headers = {'Authorization': 'Basic ' + token}
```

API base URL: `https://ftc-api.firstinspires.org/v2.0/{season}/`
- `matches/{event_code}` — match results
- `rankings/{event_code}` — rankings
- `teams?eventCode={event_code}` — team list
- `awards/{event_code}` — awards

Season code is the starting year (2024 = 2024-25 season).

Fallback: if credentials are missing, scrape `ftc-events.firstinspires.org` instead. URL patterns: `/{season}/{event_code}/qualifications`, `/rankings`, `/playoffs`, `/awards`.

When using API data on pages, include an attribution link: `<small>Match data provided by the [FIRST Tech Challenge Events API](https://ftc-events.firstinspires.org/services/API).</small>`

### FTC Scout API (OPR and stats — no auth needed)

FTC Scout provides OPR and other derived stats. No authentication required.

- Team stats at an event: `https://api.ftcscout.org/rest/v1/events/{season}/{event_code}/teams`
- Team quick stats: `https://api.ftcscout.org/rest/v1/teams/{number}/quick-stats?season={season}`
- Event matches: `https://api.ftcscout.org/rest/v1/events/{season}/{event_code}/matches`

### Python dependencies for skills

```bash
python -m pip install --user yt-dlp  # YouTube caption/audio download; run as `python -m yt_dlp` (the standalone yt-dlp.exe is blocked by App Control on the dev PC)
pip install faster-whisper            # speech recognition (when no captions)
pip install playwright Pillow numpy   # scorecard generator
python -m playwright install chromium
pip install pyicloud                  # iCloud Photos access (scouting form photos)
pip install pillow-heif               # HEIC image conversion
```
