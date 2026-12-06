// FTC event stats: qualification OPR / defense / margin ratings, ranking points, schedule difficulty,
// predictions for the rest of the qualification schedule, projected final rankings, and the
// event's playoffs and awards.
//
// Usage:
//   dotnet run FtcStats.cs -- <season> <eventCode> [options]
//   dotnet run FtcStats.cs -- https://ftc-events.firstinspires.org/2026/USMISAS [options]
//
// Options:
//   --through N     Only treat qual matches 1..N as played (simulate a tournament in progress)
//   --shrink X      Ridge regularization toward the average team (0 = classic OPR). Default is
//                   0.5 while qual matches remain and 0 once quals are complete.
//   --sims N        Number of Monte Carlo simulations for rank projections (default 20000)
//   --markdown      Print markdown tables instead of aligned text
//   --no-title      Leave out the top-level heading (for embedding in a page that has its own)
//   --summary FILE  Also write a JSON summary of the event (team count, average/top OPR, high score)
//   --final         The event is over: leave out scheduled matches that never got results
//                   instead of predicting them
//   --save DIR      Save the raw API responses to DIR
//   --load DIR      Read raw API responses from DIR instead of calling the API
//
// Credentials: ftc-api-credentials.json ({"username": "...", "auth_key": "..."}) found in the
// current directory or any parent, or FTC_API_USERNAME / FTC_API_KEY environment variables.

#:property PublishAot=false

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
// The output uses non-ASCII characters (—, ·, σ); write UTF-8 even when redirected to a file or
// pipe, where a compiled build would otherwise use the Windows code page.
Console.OutputEncoding = Encoding.UTF8;

var opts = Options.Parse(args);
if (opts is null)
{
    Console.Error.WriteLine("Usage: dotnet run FtcStats.cs -- <season> <eventCode> | <ftc-events URL> [--through N] [--shrink X] [--sims N] [--markdown] [--no-title] [--final] [--summary FILE] [--save DIR] [--load DIR]");
    return 1;
}

var source = new DataSource(opts);
var schedule = (await source.Get("schedule", $"schedule/{opts.EventCode}?tournamentLevel=qual"))["schedule"]!.AsArray();
var results = (await source.Get("matches", $"matches/{opts.EventCode}?tournamentLevel=qual"))["matches"]!.AsArray();
JsonArray? scores = null;
try
{
    // Detailed score breakdowns carry the bonus ranking point flags.
    scores = (await source.Get("scores", $"scores/{opts.EventCode}/qual"))["matchScores"]?.AsArray();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Warning: couldn't load score details, so bonus ranking points are unavailable ({ex.Message})");
}
string? eventName = null;
try
{
    eventName = ((string?)(await source.Get("event", $"events?eventCode={opts.EventCode}"))["events"]?.AsArray().FirstOrDefault()?["name"])?.Trim();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Warning: couldn't load event details ({ex.Message})");
}
// Playoffs and awards (skipped when simulating a partial event with --through).
async Task<JsonArray?> Optional(string name, string path, string key)
{
    if (opts.Through is not null) return null;
    try { return (await source.Get(name, path))[key]?.AsArray(); }
    catch (Exception ex) { Console.Error.WriteLine($"Warning: couldn't load {name} ({ex.Message})"); return null; }
}
var playoffs = Playoffs.Build(
    await Optional("playoff-matches", $"matches/{opts.EventCode}?tournamentLevel=playoff", "matches"),
    await Optional("alliances", $"alliances/{opts.EventCode}", "alliances"),
    await Optional("awards", $"awards/{opts.EventCode}", "awards"),
    opts.Final);
JsonArray? rankings = opts.Through is null
    ? (await source.Get("rankings", $"rankings/{opts.EventCode}"))["rankings"]?.AsArray()
    : null;

var full = Tournament.Build(schedule, results, scores, null);
var evt = opts.Through is null ? full : Tournament.Build(schedule, results, scores, opts.Through);
int unposted = 0;
if (opts.Final)
{
    unposted = evt.Remaining.Count();
    evt = evt with { Matches = evt.Played.ToList() };
    full = evt;
}
if (evt.Matches.Count == 0)
{
    Console.Error.WriteLine($"No qualification schedule found for {opts.Season} {opts.EventCode}.");
    return 1;
}

// Shrinkage helps predict the rest of the schedule; once quals are over, classic OPR is the
// standard number and matches what other stats sites report.
double shrink = opts.Shrink ?? (evt.Remaining.Any() ? 0.5 : 0);
var model = Model.Fit(evt, shrink);
var official = rankings?.ToDictionary(r => (int)r!["teamNumber"]!, r => new OfficialRank(
    (int)r!["rank"]!, (double)r["sortOrder1"]!, (int?)r["matchesPlayed"] ?? 0, (int?)r["matchesCounted"] ?? 0)) ?? new();

new Report(evt, full, model, official, eventName, unposted, playoffs, opts).Print();

if (opts.SummaryFile is not null)
{
    // A machine-readable summary for pages that compare events (e.g. the season index).
    var played = evt.Played.ToList();
    var top = model.Opr.MaxBy(kv => kv.Value);
    var high = played.SelectMany(m => m.Alliances.Select(a => (m.Number, Score: a.Score!.Value))).DefaultIfEmpty().MaxBy(x => x.Score);
    var summaryJson = new JsonObject
    {
        ["event"] = opts.EventCode,
        ["teams"] = evt.Teams.Count,
        ["qualsPlayed"] = played.Count,
        ["avgOpr"] = Math.Round(model.MeanOpr, 1),
        ["topOpr"] = Math.Round(top.Value, 1),
        ["topOprTeam"] = top.Key,
        ["highScore"] = played.Count == 0 ? null : high.Score,
        ["highScoreMatch"] = played.Count == 0 ? null : high.Number,
        ["winners"] = playoffs.Winner is int w ? new JsonArray(playoffs.Alliances.First(a => a.Number == w).Teams.Select(t => (JsonNode)t).ToArray()) : null,
    };
    await File.WriteAllTextAsync(opts.SummaryFile, summaryJson.ToJsonString());
}
return 0;

// ---------------------------------------------------------------------------

record OfficialRank(int Rank, double AvgRp, int MatchesPlayed, int MatchesCounted);

record Options(int Season, string EventCode, int? Through, double? Shrink, int Sims, bool Markdown, bool NoTitle, bool Final, string? SummaryFile, string? SaveDir, string? LoadDir)
{
    public static Options? Parse(string[] args)
    {
        var positional = new List<string>();
        int? through = null; double? shrink = null; int sims = 20000; bool md = false, noTitle = false, final = false; string? save = null, load = null, summary = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--through": through = int.Parse(args[++i]); break;
                case "--shrink": shrink = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--sims": sims = int.Parse(args[++i]); break;
                case "--markdown": md = true; break;
                case "--no-title": noTitle = true; break;
                case "--final": final = true; break;
                case "--summary": summary = args[++i]; break;
                case "--save": save = args[++i]; break;
                case "--load": load = args[++i]; break;
                default: positional.Add(args[i]); break;
            }
        }

        // Accept an FTC Events URL like https://ftc-events.firstinspires.org/2026/USMISAS/...
        if (positional.Count == 1 && Uri.TryCreate(positional[0], UriKind.Absolute, out var uri))
            positional = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(2).ToList();

        if (positional.Count != 2 || !int.TryParse(positional[0], out int season)) return null;
        return new Options(season, positional[1].ToUpperInvariant(), through, shrink, sims, md, noTitle, final, summary, save, load);
    }
}

class DataSource(Options opts)
{
    HttpClient? _http;

    public async Task<JsonNode> Get(string name, string path)
    {
        string fileName = $"{opts.Season}-{opts.EventCode}-{name}.json";
        string json;
        if (opts.LoadDir is not null)
        {
            json = await File.ReadAllTextAsync(Path.Combine(opts.LoadDir, fileName));
        }
        else
        {
            _http ??= CreateClient();
            var resp = await _http.GetAsync($"https://ftc-api.firstinspires.org/v2.0/{opts.Season}/{path}");
            json = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                throw new Exception($"FTC API {path} returned {(int)resp.StatusCode}: {json}");
        }
        if (opts.SaveDir is not null)
        {
            Directory.CreateDirectory(opts.SaveDir);
            await File.WriteAllTextAsync(Path.Combine(opts.SaveDir, fileName), json);
        }
        return JsonNode.Parse(json)!;
    }

    static HttpClient CreateClient()
    {
        string? user = Environment.GetEnvironmentVariable("FTC_API_USERNAME");
        string? key = Environment.GetEnvironmentVariable("FTC_API_KEY");
        if (user is null || key is null)
        {
            for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "ftc-api-credentials.json");
                if (!File.Exists(path)) continue;
                var creds = JsonNode.Parse(File.ReadAllText(path))!;
                user = (string?)creds["username"];
                key = (string?)creds["auth_key"];
                break;
            }
        }
        if (user is null || key is null)
            throw new Exception("FTC API credentials not found (ftc-api-credentials.json or FTC_API_USERNAME/FTC_API_KEY).");

        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{key}")));
        return http;
    }
}

// ---------------------------------------------------------------------------

// NoShow: the team didn't come to the field (schedule's noShow flag).
record Slot(int Team, bool Surrogate, bool Dq, bool NoShow = false)
{
    // Disqualified and no-show teams get no RP or tiebreak points for the match.
    public bool Zeroed => Dq || NoShow;
}

// NpScore: score without the foul points the opponents gave away (the ranking tiebreaker).
// Bonuses: bonus ranking point flags from the score details (null if not available).
// Tiebreak2: the game-specific second tiebreaker from the score details (see Rp.Tiebreak2Fields).
record Alliance(List<Slot> Slots, int? Score, int? Auto, int? NpScore, Dictionary<string, bool>? Bonuses, double? Tiebreak2 = null)
{
    public IEnumerable<int> Teams => Slots.Select(s => s.Team);
    // The robots that actually played; a no-show contributed nothing to the score.
    public IEnumerable<int> OnField => Slots.Where(s => !s.NoShow).Select(s => s.Team);
}

record Match(int Number, Alliance Red, Alliance Blue)
{
    public bool Played => Red.Score is not null && Blue.Score is not null;
    public IEnumerable<Alliance> Alliances => [Red, Blue];
    public Alliance Opponent(Alliance a) => a == Red ? Blue : Red;
    public Alliance? AllianceOf(int team) => Red.Teams.Contains(team) ? Red : Blue.Teams.Contains(team) ? Blue : null;
}

record Tournament(List<Match> Matches, List<int> Teams, Dictionary<int, string> Names, List<string> BonusNames)
{
    public IEnumerable<Match> Played => Matches.Where(m => m.Played);
    public IEnumerable<Match> Remaining => Matches.Where(m => !m.Played);

    public static Tournament Build(JsonArray schedule, JsonArray results, JsonArray? scores, int? through)
    {
        var resultsByNumber = results
            .Where(r => Results.IsPlayed(r!))
            .ToDictionary(r => (int)r!["matchNumber"]!);

        // Bonus RPs are the boolean "...RP" fields of each alliance's score details, which lets
        // this work for any season's game without hardcoding names.
        var bonusNames = new List<string>();
        var details = new Dictionary<(int, string), Dictionary<string, bool>>();
        var tiebreak2 = new Dictionary<(int, string), double>();
        foreach (var ms in scores ?? [])
        {
            foreach (var a in ms!["alliances"]!.AsArray())
            {
                var flags = a!.AsObject()
                    .Where(kv => kv.Key.EndsWith("RP") && kv.Value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                    .ToDictionary(kv => kv.Key, kv => (bool)kv.Value!);
                foreach (var name in flags.Keys)
                    if (!bonusNames.Contains(name)) bonusNames.Add(name);
                var key = ((int)ms["matchNumber"]!, (string)a["alliance"]!);
                details[key] = flags;
                if (Rp.Tiebreak2Fields.All(f => a[f] is not null))
                    tiebreak2[key] = Rp.Tiebreak2Fields.Sum(f => (double)a[f]!);
            }
        }
        var names = new Dictionary<int, string>();
        var matches = new List<Match>();

        foreach (var s in schedule)
        {
            int number = (int)s!["matchNumber"]!;
            var result = through is null || number <= through ? resultsByNumber.GetValueOrDefault(number) : null;
            var dqs = result?["teams"]!.AsArray()
                .Where(t => (bool?)t!["dq"] == true).Select(t => (int)t!["teamNumber"]!).ToHashSet() ?? [];

            Alliance MakeAlliance(string color)
            {
                var slots = s["teams"]!.AsArray()
                    .Where(t => ((string)t!["station"]!).StartsWith(color))
                    .OrderBy(t => (string)t!["station"]!)
                    .Select(t =>
                    {
                        int team = (int)t!["teamNumber"]!;
                        names[team] = ((string?)t["teamName"] ?? "").Trim();
                        return new Slot(team, (bool?)t["surrogate"] == true, dqs.Contains(team),
                            result is not null && (bool?)t["noShow"] == true);
                    })
                    .ToList();
                // score{Color}Foul is the foul points that alliance committed, which go to the other alliance.
                string other = color == "Red" ? "Blue" : "Red";
                return new Alliance(slots,
                    (int?)result?[$"score{color}Final"], (int?)result?[$"score{color}Auto"],
                    (int?)result?[$"score{color}Final"] - ((int?)result?[$"score{other}Foul"] ?? 0),
                    result is null ? null : details.GetValueOrDefault((number, color)),
                    result is null || !tiebreak2.TryGetValue((number, color), out double tb2) ? null : tb2);
            }

            matches.Add(new Match(number, MakeAlliance("Red"), MakeAlliance("Blue")));
        }

        matches.Sort((a, b) => a.Number.CompareTo(b.Number));
        var teams = names.Keys.Order().ToList();
        return new Tournament(matches, teams, names, bonusNames);
    }
}

// ---------------------------------------------------------------------------

// Least-squares component ratings. Each played alliance contributes one equation
// "sum of the alliance's team ratings = observed value". A ridge term pulls each team
// toward the average team, which keeps the system solvable (and less noisy) when only a
// few matches have been played.
class Model
{
    public required Dictionary<int, double> Opr, NpOpr, AutoOpr;
    // False when no played match has auto points (e.g. results read off a livestream's results screens).
    public required bool HasAuto;
    // Def: points per match the team holds opponents below what their OPRs predict.
    // Margin: OPR + Def, the team's contribution to its alliance's winning margin.
    public required Dictionary<int, double> Def, Margin;
    // p-value of an F-test for whether per-team defense ratings explain scores better than
    // offense alone; null when there aren't enough matches to test.
    public double? DefenseP;
    public bool DefenseSeparable;
    // Per bonus RP: each team's contribution to the chance its alliance earns that bonus.
    public required Dictionary<string, Dictionary<int, double>> Bonus;
    public required double MeanOpr, Shrink;
    public double MarginSigma;
    public required int Observations;

    public static Model Fit(Tournament evt, double shrink)
    {
        var index = evt.Teams.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        int n = evt.Teams.Count;
        var rows = evt.Played.SelectMany(m => m.Alliances.Select(a => (m, a))).ToList();
        int perAlliance = evt.Matches.Max(m => m.Red.Slots.Count);

        double ridge = Math.Max(shrink, 1e-6);

        // Solves (A^T A + ridge * I) x = A^T b + ridge * prior, using only alliances where
        // `value` is known (score details can lag behind results).
        // `prior` defaults to the average value split evenly across the alliance.
        Dictionary<int, double> Solve(Func<Match, Alliance, double?> value, double? prior = null)
        {
            var data = rows.Select(r => (r.a, v: value(r.m, r.a))).Where(x => x.v is not null).ToList();
            prior ??= data.Count == 0 ? 0 : data.Average(x => x.v!.Value) / perAlliance;
            var ata = new double[n, n];
            var rhs = new double[n];
            foreach (var (a, v) in data)
            {
                foreach (int t1 in a.OnField)
                {
                    rhs[index[t1]] += v!.Value;
                    foreach (int t2 in a.OnField) ata[index[t1], index[t2]] += 1;
                }
            }
            for (int i = 0; i < n; i++)
            {
                ata[i, i] += ridge;
                rhs[i] += ridge * prior.Value;
            }
            var x = LinearAlgebra.SolveSpd(ata, rhs);
            return evt.Teams.ToDictionary(t => t, t => x[index[t]]);
        }

        var opr = Solve((m, a) => a.Score!.Value);
        // Defense: how far below their predicted score the opponents finished, credited to the
        // defending alliance. Comparing against the opponents' OPR (rather than their raw score,
        // as DPR does) keeps a tough schedule from looking like bad defense. Shrinks toward 0.
        var def = Solve((m, a) =>
        {
            var opp = m.Opponent(a);
            return opp.Teams.Sum(t => opr[t]) - opp.Score!.Value;
        }, prior: 0);
        var model = new Model
        {
            Opr = opr,
            NpOpr = Solve((m, a) => a.NpScore),
            AutoOpr = Solve((m, a) => a.Auto),
            HasAuto = rows.Any(r => r.a.Auto is not null),
            Def = def,
            Margin = evt.Teams.ToDictionary(t => t, t => opr[t] + def[t]),

            Bonus = evt.BonusNames.ToDictionary(b => b, b => Solve((m, a) => a.Bonuses is null ? null : a.Bonuses.GetValueOrDefault(b) ? 1 : 0)),
            MeanOpr = opr.Values.Average(),
            Shrink = shrink,
            Observations = rows.Count,
        };
        (model.DefenseP, model.DefenseSeparable) = DefenseSignificance(rows, index);

        // Spread of actual match margins around predicted margins, used for win probabilities.
        // Residuals on the training data understate the true error, so correct for the number
        // of fitted parameters, and fall back to a guess when there is too little data.
        double fallback = Math.Max(10, model.MeanOpr * perAlliance * 0.5);
        var played = evt.Played.ToList();
        if (played.Count >= 3)
        {
            double ss = played.Sum(m => Math.Pow((m.Red.Score!.Value - m.Blue.Score!.Value) - model.PredictMargin(m), 2));
            double dof = Math.Max(played.Count - n / 2.0, played.Count / 4.0);
            double sigma = Math.Sqrt(ss / dof);
            // Blend toward the fallback while data is thin.
            double w = Math.Min(1, played.Count / (double)n);
            model.MarginSigma = w * sigma + (1 - w) * Math.Max(sigma, fallback);
        }
        else
        {
            model.MarginSigma = fallback;
        }
        return model;
    }

    // F-test comparing "score = sum of offense ratings" with "score = sum of offense ratings
    // minus sum of opponents' defense ratings". The degrees of freedom are the ranks of the two
    // models: usually n and 2n - 1 (adding a constant to every offense and defense rating
    // changes nothing), but fewer when, say, every match includes every team.
    static (double? P, bool Separable) DefenseSignificance(List<(Match m, Alliance a)> rows, Dictionary<int, int> index)
    {
        int n = index.Count, count = rows.Count;
        int p0 = 0, p1 = 0;

        (double Ssr, int Rank) Fit(bool withDefense)
        {
            int k = withDefense ? 2 * n : n;
            double[] Features(Match m, Alliance a)
            {
                var x = new double[k];
                foreach (int t in a.Teams) x[index[t]] = 1;
                if (withDefense)
                    foreach (int t in m.Opponent(a).Teams) x[n + index[t]] = -1;
                return x;
            }
            var xtx = new double[k, k];
            var xty = new double[k];
            foreach (var (m, a) in rows)
            {
                var x = Features(m, a);
                for (int i = 0; i < k; i++)
                {
                    if (x[i] == 0) continue;
                    xty[i] += x[i] * a.Score!.Value;
                    for (int j = 0; j < k; j++) xtx[i, j] += x[i] * x[j];
                }
            }
            int rank = LinearAlgebra.Rank(xtx);
            for (int i = 0; i < k; i++) xtx[i, i] += 1e-6;
            var b = LinearAlgebra.SolveSpd(xtx, xty);
            double ssr = rows.Sum(r =>
            {
                var x = Features(r.m, r.a);
                double pred = 0;
                for (int i = 0; i < k; i++) pred += x[i] * b[i];
                return Math.Pow(r.a.Score!.Value - pred, 2);
            });
            return (ssr, rank);
        }

        var (s0, r0) = Fit(false);
        var (s1, r1) = Fit(true);
        p0 = r0; p1 = r1;
        if (p1 <= p0) return (null, false);
        int d1 = p1 - p0, d2 = count - p1;
        if (d2 < 5 || s1 <= 0) return (null, true);
        double f = (s0 - s1) / d1 / (s1 / d2);
        return (Stats.FDistributionUpperTail(f, d1, d2), true);
    }

    public double Predict(Alliance a) => a.Teams.Sum(t => Opr[t]);
    public double PredictNp(Alliance a) => a.Teams.Sum(t => NpOpr[t]);
    public double BonusProbability(Alliance a, string bonus) => Math.Clamp(a.Teams.Sum(t => Bonus[bonus][t]), 0, 1);

    // Expected ranking points for an alliance in an unplayed match.
    public double ExpectedRp(Match m, Alliance a)
    {
        double pRed = RedWinProbability(m);
        double pWin = a == m.Red ? pRed : 1 - pRed;
        return Rp.Win * pWin + Bonus.Keys.Sum(b => BonusProbability(a, b));
    }
    public double PredictMargin(Match m) => Predict(m.Red) - Predict(m.Blue);
    public double RedWinProbability(Match m) => Stats.NormalCdf(PredictMargin(m) / MarginSigma);

    public double WinProbability(Match m, int team)
    {
        double p = RedWinProbability(m);
        return m.Red.Teams.Contains(team) ? p : 1 - p;
    }

    // Win probability for a hypothetical average team placed in `team`'s slot.
    public double AverageTeamWinProbability(Match m, int team)
    {
        var mine = m.AllianceOf(team)!;
        double myScore = MeanOpr + mine.Teams.Where(t => t != team).Sum(t => Opr[t]);
        double margin = myScore - Predict(m.Opponent(mine));
        return Stats.NormalCdf(margin / MarginSigma);
    }
}

// ---------------------------------------------------------------------------

record PlayoffAlliance(int Number, List<(string Role, int Team)> Members)
{
    public IEnumerable<int> Teams => Members.Select(m => m.Team);
}

record PlayoffMatch(string Label, string Round, List<int> Red, List<int> Blue, int? RedScore, int? BlueScore, string? Video)
{
    public bool Played => RedScore is not null && BlueScore is not null;
    public bool IsFinal => Label.StartsWith("Final", StringComparison.OrdinalIgnoreCase);
}

record Award(string Name, int? Team, string? Person);

// Playoff alliances and matches, plus awards. Everything is optional: scrimmages and league meets
// often have no playoffs, and awards are posted after the event.
record Playoffs(List<PlayoffAlliance> Alliances, List<PlayoffMatch> Matches, List<Award> Awards, int? Winner, int? Finalist)
{
    public PlayoffAlliance? AllianceOf(IEnumerable<int> teams) =>
        Alliances.FirstOrDefault(a => teams.Any(t => a.Teams.Contains(t)));

    public static Playoffs Build(JsonArray? matches, JsonArray? alliances, JsonArray? awards, bool eventOver)
    {
        var allianceList = new List<PlayoffAlliance>();
        foreach (var a in alliances ?? [])
        {
            var members = new List<(string, int)>();
            foreach (var (key, role) in new[] { ("captain", "Captain"), ("round1", "1st pick"), ("round2", "2nd pick"), ("round3", "3rd pick"), ("backup", "Backup") })
                if (a![key]?["teamNumber"] is JsonNode t) members.Add((role, (int)t));
            if (members.Count > 0) allianceList.Add(new PlayoffAlliance((int)a!["number"]!, members));
        }

        var matchList = new List<PlayoffMatch>();
        foreach (var m in matches ?? [])
        {
            List<int> Side(string color) => m!["teams"]!.AsArray()
                .Where(t => ((string)t!["station"]!).StartsWith(color)).OrderBy(t => (string)t!["station"]!)
                .Select(t => (int)t!["teamNumber"]!).ToList();
            string label = Regex.Replace(((string?)m!["description"] ?? $"Playoff {m["matchNumber"]}").Trim(), @"\s+", " ");
            bool posted = Results.IsPlayed(m);
            matchList.Add(new PlayoffMatch(label, Regex.Replace(label, @"\s*Match \d+$", ""), Side("Red"), Side("Blue"),
                posted ? (int?)m["scoreRedFinal"] : null, posted ? (int?)m["scoreBlueFinal"] : null,
                YouTubeUrl((string?)m["videoURL"])));
        }

        // Events sometimes post the award list before the recipients; skip the empty entries.
        var awardList = (awards ?? []).Select(a => new Award(((string)a!["name"]!).Trim(), (int?)a["teamNumber"], ((string?)a["person"])?.Trim()))
            .Where(a => a.Team is not null || !string.IsNullOrEmpty(a.Person)).ToList();

        var result = new Playoffs(allianceList, matchList, awardList, null, null);
        // Winner and finalist: from the alliance awards when posted, otherwise from the finals
        // once the event is over (most final wins).
        int? FromAward(string prefix) => awardList.Where(a => a.Name.StartsWith(prefix) && a.Team is not null)
            .Select(a => result.AllianceOf([a.Team!.Value])?.Number).FirstOrDefault(n => n is not null);
        int? winner = FromAward("Winning Alliance"), finalist = FromAward("Finalist Alliance");
        if (winner is null && eventOver)
        {
            var finalWins = matchList.Where(m => m.IsFinal && m.Played && m.RedScore != m.BlueScore)
                .Select(m => result.AllianceOf(m.RedScore > m.BlueScore ? m.Red : m.Blue)?.Number)
                .Where(n => n is not null).GroupBy(n => n!.Value).OrderByDescending(g => g.Count()).ToList();
            winner = finalWins.FirstOrDefault()?.Key;
            var lastFinal = matchList.LastOrDefault(m => m.IsFinal && m.Played);
            if (winner is not null && lastFinal is not null)
                finalist = new[] { result.AllianceOf(lastFinal.Red)?.Number, result.AllianceOf(lastFinal.Blue)?.Number }.FirstOrDefault(n => n != winner);
        }
        return result with { Winner = winner, Finalist = finalist };
    }

    // Match videos come as youtu.be links; the site uses youtube.com/watch?v= for uploads.
    // A start time (t=) is kept so links into a livestream jump to the match.
    static string? YouTubeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = Regex.Match(url, @"(?:youtu\.be/|v=|/live/)([\w-]{11})");
        if (!m.Success) return url.Trim();
        var t = Regex.Match(url, @"[?&]t=(\d+)");
        return $"https://www.youtube.com/watch?v={m.Groups[1].Value}" + (t.Success ? $"&t={t.Groups[1].Value}" : "");
    }
}

static class Results
{
    // A match has a real result if it was posted, or if it started and has a nonzero score:
    // matches can be scored without a postResultTime (official rankings count them), while
    // matches that were started and abandoned show up as 0-0 with no postResultTime.
    public static bool IsPlayed(JsonNode m) =>
        m["scoreRedFinal"] is not null && m["scoreBlueFinal"] is not null &&
        (m["postResultTime"] is not null ||
         m["actualStartTime"] is not null && ((int)m["scoreRedFinal"]! > 0 || (int)m["scoreBlueFinal"]! > 0));
}

static class Rp
{
    // RP per match: 3 for a win, 1 for a tie, plus 1 per bonus earned. Ranking is by average
    // RP, then average pre-foul score, then the average of Tiebreak2Fields (total hive tips in
    // 2026), then average auto points. Later official tiebreakers aren't reproduced. (Verified
    // against the official 2026 rankings.)
    public const int Win = 3, Tie = 1;
    public static readonly string[] Tiebreak2Fields = ["autoHiveTips", "teleopHiveTips"];

    public static int ForAlliance(Match m, Alliance a)
    {
        int score = a.Score!.Value, opp = m.Opponent(a).Score!.Value;
        return (score > opp ? Win : score == opp ? Tie : 0) + (a.Bonuses?.Count(b => b.Value) ?? 0);
    }

    // Playoff alliance count by number of teams (competition manual table 13-2).
    public static int AllianceCount(int teams) => teams <= 10 ? 2 : teams <= 20 ? 4 : teams <= 40 ? 6 : 8;
}

// Ranking-point standings. Surrogate appearances don't count, and a disqualified or no-show team
// gets 0 RP and 0 tiebreak points for the match.
class Standings
{
    public required Dictionary<int, double> RpTotal, NpTotal, Tb2Total, AutoTotal;
    public required Dictionary<int, int> Counted;
    public required List<int> Order;

    public double AvgRp(int t) => Counted[t] == 0 ? 0 : RpTotal[t] / Counted[t];
    public double AvgNp(int t) => Counted[t] == 0 ? 0 : NpTotal[t] / Counted[t];
    public int Rank(int t) => Order.IndexOf(t) + 1;

    // The values the ranking sorts on, in order; teams with equal keys are tied on every
    // tiebreaker computed here.
    public (double, double, double, double) SortKey(int t) => Counted[t] == 0 ? (0, 0, 0, 0) :
        (Math.Round(RpTotal[t] / Counted[t], 9), Math.Round(NpTotal[t] / Counted[t], 9),
         Math.Round(Tb2Total[t] / Counted[t], 9), Math.Round(AutoTotal[t] / Counted[t], 9));

    public static Standings Compute(Tournament evt)
    {
        var rp = evt.Teams.ToDictionary(t => t, _ => 0.0);
        var np = evt.Teams.ToDictionary(t => t, _ => 0.0);
        var tb2 = evt.Teams.ToDictionary(t => t, _ => 0.0);
        var auto = evt.Teams.ToDictionary(t => t, _ => 0.0);
        var counted = evt.Teams.ToDictionary(t => t, _ => 0);
        foreach (var m in evt.Played)
        {
            foreach (var a in m.Alliances)
            {
                int allianceRp = Rp.ForAlliance(m, a);
                foreach (var slot in a.Slots.Where(s => !s.Surrogate))
                {
                    rp[slot.Team] += slot.Zeroed ? 0 : allianceRp;
                    np[slot.Team] += slot.Zeroed ? 0 : a.NpScore!.Value;
                    tb2[slot.Team] += slot.Zeroed ? 0 : a.Tiebreak2 ?? 0;
                    auto[slot.Team] += slot.Zeroed ? 0 : a.Auto ?? 0;
                    counted[slot.Team]++;
                }
            }
        }
        return Create(evt.Teams, rp, np, tb2, auto, counted);
    }

    public static Standings Create(List<int> teams, Dictionary<int, double> rp, Dictionary<int, double> np,
        Dictionary<int, double> tb2, Dictionary<int, double> auto, Dictionary<int, int> counted)
    {
        var standings = new Standings { RpTotal = rp, NpTotal = np, Tb2Total = tb2, AutoTotal = auto, Counted = counted, Order = [] };
        standings.Order.AddRange(teams.OrderByDescending(standings.SortKey).ThenBy(t => t));
        return standings;
    }
}

// Monte Carlo projection of the final qualification rankings: plays out every remaining match
// many times, drawing scores from each alliance's OPR prediction plus normal noise and each
// bonus RP from its predicted probability.
class RankProjection
{
    public required Dictionary<int, double> MeanRank, MeanAvgRp;
    public required Dictionary<int, int[]> RankCounts; // RankCounts[t][r - 1] = sims where t finished rank r
    public required int Sims;

    public double ProbabilityTop(int t, int k) => RankCounts[t].Take(k).Sum() / (double)Sims;

    public int Percentile(int t, double p)
    {
        int target = (int)Math.Ceiling(p * Sims), cumulative = 0;
        for (int r = 0; r < RankCounts[t].Length; r++)
            if ((cumulative += RankCounts[t][r]) >= target) return r + 1;
        return RankCounts[t].Length;
    }

    public static RankProjection Run(Tournament evt, Model model, Standings current, int sims)
    {
        var rng = new Random(12345);
        var remaining = evt.Remaining.Select(m => m.Alliances.Select(a => (
            Teams: a.Slots.Where(s => !s.Surrogate).Select(s => s.Team).ToArray(),
            Pred: model.Predict(a),
            NpPred: model.PredictNp(a),
            Bonus: evt.BonusNames.Select(b => model.BonusProbability(a, b)).ToArray())).ToArray()).ToList();
        double sigma = model.MarginSigma / Math.Sqrt(2); // per-alliance score noise

        var rankSum = evt.Teams.ToDictionary(t => t, _ => 0.0);
        var rpSum = evt.Teams.ToDictionary(t => t, _ => 0.0);
        var counts = evt.Teams.ToDictionary(t => t, _ => new int[evt.Teams.Count]);
        var rp = new Dictionary<int, double>(current.RpTotal);
        var np = new Dictionary<int, double>(current.NpTotal);
        var counted = new Dictionary<int, int>(current.Counted);

        for (int s = 0; s < sims; s++)
        {
            foreach (int t in evt.Teams)
            {
                rp[t] = current.RpTotal[t];
                np[t] = current.NpTotal[t];
                counted[t] = current.Counted[t];
            }
            foreach (var alliances in remaining)
            {
                double[] z = [Gaussian(rng), Gaussian(rng)];
                double[] score = [alliances[0].Pred + sigma * z[0], alliances[1].Pred + sigma * z[1]];
                for (int i = 0; i < 2; i++)
                {
                    var a = alliances[i];
                    double allianceRp = score[i] > score[1 - i] ? Rp.Win : 0;
                    foreach (double p in a.Bonus)
                        if (rng.NextDouble() < p) allianceRp++;
                    foreach (int t in a.Teams)
                    {
                        rp[t] += allianceRp;
                        np[t] += a.NpPred + sigma * z[i];
                        counted[t]++;
                    }
                }
            }
            var final = Standings.Create(evt.Teams, rp, np, current.Tb2Total, current.AutoTotal, counted);
            for (int r = 0; r < final.Order.Count; r++)
            {
                int t = final.Order[r];
                rankSum[t] += r + 1;
                counts[t][r]++;
                rpSum[t] += final.AvgRp(t);
            }
        }

        return new RankProjection
        {
            MeanRank = rankSum.ToDictionary(kv => kv.Key, kv => kv.Value / sims),
            MeanAvgRp = rpSum.ToDictionary(kv => kv.Key, kv => kv.Value / sims),
            RankCounts = counts,
            Sims = sims,
        };
    }

    static double Gaussian(Random rng) =>
        Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
}


static class LinearAlgebra
{
    // Numerical rank of a symmetric positive-semidefinite matrix (Gaussian elimination with
    // full pivoting and a relative tolerance).
    public static int Rank(double[,] source)
    {
        int n = source.GetLength(0);
        var a = (double[,])source.Clone();
        double max = 0;
        foreach (double v in a) max = Math.Max(max, Math.Abs(v));
        double tol = Math.Max(max, 1) * n * 1e-10;
        var used = new bool[n];
        int rank = 0;
        for (int step = 0; step < n; step++)
        {
            int pivot = -1;
            double best = tol;
            for (int i = 0; i < n; i++)
                if (!used[i] && Math.Abs(a[i, i]) > best) { best = Math.Abs(a[i, i]); pivot = i; }
            if (pivot < 0) break;
            used[pivot] = true;
            rank++;
            for (int i = 0; i < n; i++)
            {
                if (used[i] || a[i, pivot] == 0) continue;
                double factor = a[i, pivot] / a[pivot, pivot];
                for (int j = 0; j < n; j++) a[i, j] -= factor * a[pivot, j];
            }
        }
        return rank;
    }

    // Cholesky solve for a symmetric positive-definite system.
    public static double[] SolveSpd(double[,] a, double[] b)
    {
        int n = b.Length;
        var l = new double[n, n];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double sum = a[i, j];
                for (int k = 0; k < j; k++) sum -= l[i, k] * l[j, k];
                l[i, j] = i == j ? Math.Sqrt(Math.Max(sum, 1e-12)) : sum / l[j, j];
            }
        }
        var y = new double[n];
        for (int i = 0; i < n; i++)
        {
            double sum = b[i];
            for (int k = 0; k < i; k++) sum -= l[i, k] * y[k];
            y[i] = sum / l[i, i];
        }
        var x = new double[n];
        for (int i = n - 1; i >= 0; i--)
        {
            double sum = y[i];
            for (int k = i + 1; k < n; k++) sum -= l[k, i] * x[k];
            x[i] = sum / l[i, i];
        }
        return x;
    }
}

static class Stats
{
    public static double NormalCdf(double z) => 0.5 * (1 + Erf(z / Math.Sqrt(2)));

    // P(F > f) for an F distribution with (d1, d2) degrees of freedom.
    public static double FDistributionUpperTail(double f, double d1, double d2) =>
        f <= 0 ? 1 : RegularizedBeta(d2 / (d2 + d1 * f), d2 / 2, d1 / 2);

    // Regularized incomplete beta function I_x(a, b) (Numerical Recipes continued fraction).
    static double RegularizedBeta(double x, double a, double b)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        double front = Math.Exp(LogGamma(a + b) - LogGamma(a) - LogGamma(b) + a * Math.Log(x) + b * Math.Log(1 - x));
        return x < (a + 1) / (a + b + 2)
            ? front * BetaContinuedFraction(x, a, b) / a
            : 1 - front * BetaContinuedFraction(1 - x, b, a) / b;
    }

    static double BetaContinuedFraction(double x, double a, double b)
    {
        const double tiny = 1e-300;
        double c = 1, d = 1 - (a + b) * x / (a + 1);
        d = 1 / (Math.Abs(d) < tiny ? tiny : d);
        double h = d;
        for (int m = 1; m <= 300; m++)
        {
            int m2 = 2 * m;
            double aa = m * (b - m) * x / ((a + m2 - 1) * (a + m2));
            d = 1 + aa * d; d = 1 / (Math.Abs(d) < tiny ? tiny : d);
            c = 1 + aa / c; if (Math.Abs(c) < tiny) c = tiny;
            h *= d * c;
            aa = -(a + m) * (a + b + m) * x / ((a + m2) * (a + m2 + 1));
            d = 1 + aa * d; d = 1 / (Math.Abs(d) < tiny ? tiny : d);
            c = 1 + aa / c; if (Math.Abs(c) < tiny) c = tiny;
            double delta = d * c;
            h *= delta;
            if (Math.Abs(delta - 1) < 1e-12) break;
        }
        return h;
    }

    // Lanczos approximation.
    static double LogGamma(double x)
    {
        double[] g = [76.18009172947146, -86.50532032941677, 24.01409824083091, -1.231739572450155, 0.1208650973866179e-2, -0.5395239384953e-5];
        double y = x, tmp = x + 5.5;
        tmp -= (x + 0.5) * Math.Log(tmp);
        double ser = 1.000000000190015;
        foreach (double c in g) ser += c / ++y;
        return -tmp + Math.Log(2.5066282746310005 * ser / x);
    }

    // Abramowitz & Stegun 7.1.26 (max error 1.5e-7).
    static double Erf(double x)
    {
        double sign = Math.Sign(x);
        x = Math.Abs(x);
        double t = 1 / (1 + 0.3275911 * x);
        double y = 1 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return sign * y;
    }
}

// ---------------------------------------------------------------------------

record TeamLine(int Team)
{
    public int Wins, Losses, Ties, Played, Remaining;
    public double TotalScore, ExpectedWins, AvgTeamWinsAll, AvgTeamWinsPlayed, AvgTeamWinsRemaining, ProjectedWins;
    public double PartnerOpr, OpponentOpr;
    public int ScheduledMatches;
}

class Report(Tournament evt, Tournament full, Model model, Dictionary<int, OfficialRank> official, string? eventName, int unposted, Playoffs playoffs, Options opts)
{
    readonly Dictionary<int, TeamLine> _lines = Compute(evt, model);
    readonly Dictionary<int, Match> _actual = full.Matches.ToDictionary(m => m.Number);
    readonly Standings _standings = Standings.Compute(evt);
    readonly RankProjection? _projection = evt.Remaining.Any() ? RankProjection.Run(evt, model, Standings.Compute(evt), opts.Sims) : null;
    readonly int _captains = Rp.AllianceCount(evt.Teams.Count);

    static Dictionary<int, TeamLine> Compute(Tournament evt, Model model)
    {
        var lines = evt.Teams.ToDictionary(t => t, t => new TeamLine(t));
        foreach (var m in evt.Matches)
        {
            foreach (var a in m.Alliances)
            {
                var opp = m.Opponent(a);
                foreach (var slot in a.Slots)
                {
                    var line = lines[slot.Team];
                    line.ScheduledMatches++;
                    line.PartnerOpr += a.Teams.Where(t => t != slot.Team).Sum(t => model.Opr[t]);
                    line.OpponentOpr += opp.Teams.Sum(t => model.Opr[t]);
                    double avgWin = model.AverageTeamWinProbability(m, slot.Team);
                    line.AvgTeamWinsAll += avgWin;

                    if (slot.Surrogate) continue; // surrogate matches don't count toward a team's record
                    if (m.Played)
                    {
                        line.Played++;
                        line.TotalScore += a.Score!.Value;
                        line.AvgTeamWinsPlayed += avgWin;
                        line.ExpectedWins += model.WinProbability(m, slot.Team);
                        if (a.Score < opp.Score) line.Losses++;
                        else if (a.Score > opp.Score) line.Wins++;
                        else line.Ties++;
                    }
                    else
                    {
                        line.Remaining++;
                        line.AvgTeamWinsRemaining += avgWin;
                        line.ProjectedWins += model.WinProbability(m, slot.Team);
                    }
                }
            }
        }
        foreach (var l in lines.Values)
        {
            l.ProjectedWins += l.Wins + l.Ties * 0.5;
            if (l.ScheduledMatches > 0)
            {
                l.PartnerOpr /= l.ScheduledMatches;
                l.OpponentOpr /= l.ScheduledMatches;
            }
        }
        return lines;
    }

    string Name(int team)
    {
        string name = evt.Names.GetValueOrDefault(team, "");
        return name.Length > 24 ? name[..23] + "…" : name;
    }

    // In markdown, separate alliance partners with " / " so the site's team-highlight script
    // can tell the team numbers apart.
    string Teams(Alliance a) => string.Join(opts.Markdown ? " / " : " ", a.Teams);

    static string F(double v, int digits = 1) => v.ToString("F" + digits);
    static string Pct(double v) => v > 0 && v < 0.005 ? "<1%" : v < 1 && v > 0.995 ? ">99%" : (v * 100).ToString("F0") + "%";

    // "swarmRP" -> "Swarm%"
    static string BonusLabel(string name) => char.ToUpperInvariant(name[0]) + name[1..^2] + "%";

    // Fraction of a team's counted matches (with score details) where its alliance earned the bonus.
    string BonusRate(int team, string bonus)
    {
        var flags = evt.Played
            .Select(m => m.Alliances.FirstOrDefault(a => a.Slots.Any(s => s.Team == team && !s.Surrogate)))
            .Where(a => a?.Bonuses is not null)
            .Select(a => a!.Bonuses!.GetValueOrDefault(bonus))
            .ToList();
        return flags.Count == 0 ? "—" : Pct(flags.Count(f => f) / (double)flags.Count);
    }

    public void Print()
    {
        var played = evt.Played.ToList();
        var remaining = evt.Remaining.ToList();

        if (!opts.NoTitle)
            Heading(eventName is null ? $"FTC {opts.Season} {opts.EventCode} — qualification stats" : $"{eventName} ({opts.EventCode}) — qualification stats", 1);
        var info = new List<string>
        {
            $"Qualification matches played: {played.Count} of {evt.Matches.Count}" +
                (opts.Through is not null ? $" (simulated through match {opts.Through})" : ""),
            $"Teams: {evt.Teams.Count}   Playoff alliances: {_captains}   Average OPR: {F(model.MeanOpr)}   " +
                $"Match margin σ: {F(model.MarginSigma)}" +
                // The default shrink is an implementation detail on published pages.
                (opts.Markdown && opts.Shrink is null ? "" : $"   Shrink: {model.Shrink}" +
                    (opts.Shrink is null ? (remaining.Count > 0 ? " (default while matches remain)" : " (default once quals are complete)") : "")),
        };
        if (unposted > 0)
            info.Add($"{unposted} scheduled qualification match{(unposted == 1 ? " has" : "es have")} no posted results and {(unposted == 1 ? "is" : "are")} left out.");
        if (played.Count == 0)
            info.Add("No matches played yet — every team is rated as the average team.");
        int missingDetails = played.Sum(m => m.Alliances.Count(a => a.Bonuses is null));
        if (missingDetails > 0)
            info.Add($"Warning: score details missing for {missingDetails} played alliance(s); their bonus RPs aren't counted.");
        foreach (string line in info)
            Console.WriteLine(opts.Markdown ? "- " + line.Replace("   ", " · ") : line);

        PrintRankings();
        PrintTeamStats();
        PrintSchedule(remaining.Count > 0);
        if (remaining.Count > 0) PrintPredictions(remaining);
        if (opts.Through is not null) PrintPredictionCheck(remaining);
        PrintPlayoffs();
        PrintAwards();

        Heading("Glossary", 2);
        var glossary = new List<(string Term, string Meaning)>
        {
            ("RP", "Average ranking points per match (3 per win, 1 per tie, +1 per bonus earned)"),
            ("Tiebreak", "Average alliance score not counting foul points from opponents (breaks RP ties)"),
            ("Bonus%", "Share of the team's matches where its alliance earned that bonus RP"),
        };
        if (remaining.Count > 0)
        {
            glossary.AddRange([
                ("Proj RP / Proj rank", "Average final RP and rank across simulations of the remaining matches"),
                ("Range", "Middle 80% of simulated final ranks (10th to 90th percentile)"),
                ($"Top {_captains} / #1", $"Chance of finishing in the top {_captains} (the alliance captain spots), and of finishing first"),
            ]);
        }
        glossary.AddRange([
            ("OPR", "Offensive Power Rating: least-squares estimate of the points each team adds to its alliance's score"),
            ("npOPR", "OPR computed from scores without foul points from opponents"),
            ("Auto", "OPR computed from autonomous points only"),
            ("Def", "Points per match the team holds opponents below what their OPRs predict (higher is better)"),
            ("Margin", "OPR + Def: the team's contribution to its alliance's winning margin"),
            ("xW / Luck", "Expected wins in played matches given everyone's OPR; Luck = actual wins − xW"),
            ("Partner / Opp OPR", "Average partner OPR and average opposing-alliance OPR total, over the full qual schedule"),
            ("Avg-team win%", "Win rate a perfectly average team would expect in this team's matches (lower = harder schedule)"),
        ]);
        if (!model.HasAuto)
            glossary.RemoveAll(g => g.Term == "Auto");
        if (remaining.Count > 0)
            glossary.Add(("Proj W", "Current wins (ties = ½) plus win probability in remaining matches"));
        if (opts.Markdown)
        {
            Table(["Term", "Meaning"], glossary.Select(g => new[] { g.Term, g.Meaning }).ToList(), leftAligned: ["Term", "Meaning"]);
            Console.WriteLine();
            Console.WriteLine("<small>Match data provided by the [FIRST Tech Challenge Events API](https://ftc-events.firstinspires.org/services/API).</small>");
        }
        else
        {
            int width = glossary.Max(g => g.Term.Length) + 2;
            foreach (var (term, meaning) in glossary) Console.WriteLine(term.PadRight(width) + meaning);
            Console.WriteLine();
            Console.WriteLine("Match data provided by the FIRST Tech Challenge Events API (https://ftc-events.firstinspires.org/services/API).");
        }
    }

    void PrintRankings()
    {
        Heading(_projection is null ? "Rankings" : "Rankings and projections", 2);
        var header = new List<string> { "Rank", "Team", "Name", "W-L-T", "RP", "Tiebreak" };
        header.AddRange(evt.BonusNames.Select(BonusLabel));
        if (_projection is not null) header.AddRange(["Proj RP", "Proj rank", "Range", $"Top {_captains}", "#1"]);

        var rows = new List<string[]>();
        foreach (int t in _standings.Order)
        {
            var l = _lines[t];
            var row = new List<string>
            {
                _standings.Rank(t).ToString(), t.ToString(), Name(t), $"{l.Wins}-{l.Losses}-{l.Ties}",
                F(_standings.AvgRp(t), 2), F(_standings.AvgNp(t)),
            };
            row.AddRange(evt.BonusNames.Select(b => BonusRate(t, b)));
            if (_projection is not null)
            {
                row.AddRange([
                    F(_projection.MeanAvgRp[t], 2), F(_projection.MeanRank[t]),
                    $"{_projection.Percentile(t, 0.1)}–{_projection.Percentile(t, 0.9)}",
                    Pct(_projection.ProbabilityTop(t, _captains)), Pct(_projection.ProbabilityTop(t, 1)),
                ]);
            }
            rows.Add(row.ToArray());
        }
        Table(header.ToArray(), rows, leftAligned: ["Name", "Range"]);

        // Sanity check the RP rules against the official rankings when we have them.
        if (official.Count > 0)
        {
            // Teams tied on every tiebreaker computed here are listed by team number; the official
            // order between them comes from a later tiebreaker, so any order within the tie is fine.
            var tieGroups = _standings.Order.GroupBy(_standings.SortKey).Where(g => g.Count() > 1).ToList();
            bool WithinTie(int t, int officialRank) => tieGroups.FirstOrDefault(g => g.Contains(t)) is { } g
                && officialRank >= g.Min(_standings.Rank) && officialRank <= g.Max(_standings.Rank);
            var mismatched = _standings.Order
                .Where(t => !official.TryGetValue(t, out var o) || Math.Abs(o.AvgRp - _standings.AvgRp(t)) > 0.005
                    || o.Rank != _standings.Rank(t) && !WithinTie(t, o.Rank))
                .ToList();
            bool tiesDiffer = _standings.Order.Any(t => official.TryGetValue(t, out var o) && o.Rank != _standings.Rank(t));
            Console.WriteLine();
            if (official.Values.Any(o => o.MatchesCounted != o.MatchesPlayed)
                || official.Any(kv => _standings.Counted.TryGetValue(kv.Key, out int here) && kv.Value.MatchesPlayed > here + unposted))
                // League meets rank teams across every meet in the league: counted is the league's
                // match cap (10) until a team plays that many, then played passes it, and played
                // also includes the team's matches at the league's other meets.
                Console.WriteLine("These rankings cover this meet only; the official rankings are league rankings that combine matches from every league meet.");
            else if (mismatched.Count == 0)
                Console.WriteLine(tiesDiffer
                    ? "Computed rankings match the official rankings, except the order within ties on every tiebreaker computed here (the official order uses a later tiebreaker)."
                    : "Computed rankings match the official rankings.");
            else if (unposted > 0)
                Console.WriteLine($"The official rankings also count the {unposted} match{(unposted == 1 ? "" : "es")} without posted scores, so they differ from these.");
            else
                Console.WriteLine("Warning: computed rankings differ from the official rankings for " +
                    string.Join(", ", mismatched.Select(t => official.TryGetValue(t, out var o)
                        ? $"{t} (official #{o.Rank}, {o.AvgRp:F2} RP)" : $"{t} (not ranked)")));
        }
    }

    string TeamWithName(int team) => $"{team} {Name(team)}".TrimEnd();

    void PrintPlayoffs()
    {
        if (playoffs.Alliances.Count == 0 && playoffs.Matches.Count == 0) return;
        Heading("Playoffs", 2);

        if (playoffs.Winner is int w && playoffs.Alliances.FirstOrDefault(a => a.Number == w) is { } winner)
        {
            string teams = string.Join(", ", winner.Teams.Select(TeamWithName));
            Console.WriteLine(opts.Markdown ? $"**Winning alliance:** Alliance {w} — {teams}" : $"Winning alliance: Alliance {w} — {teams}");
        }

        if (playoffs.Alliances.Count > 0)
        {
            Heading("Alliances", 3);
            var roles = new[] { "Captain", "1st pick", "2nd pick", "3rd pick", "Backup" }
                .Where(r => playoffs.Alliances.Any(a => a.Members.Any(m => m.Role == r))).ToList();
            var rows = playoffs.Alliances.OrderBy(a => a.Number).Select(a =>
            {
                var row = new List<string> { a.Number.ToString() };
                row.AddRange(roles.Select(r => a.Members.Where(m => m.Role == r).Select(m => TeamWithName(m.Team)).FirstOrDefault() ?? "—"));
                var (won, lost) = AllianceRecord(a);
                row.Add(won + lost == 0 ? "—" : $"{won}-{lost}");
                row.Add(AllianceResult(a));
                return row.ToArray();
            }).ToList();
            Table(["Alliance", .. roles, "Record", "Result"], rows, leftAligned: [.. roles, "Result"]);
        }

        if (playoffs.Matches.Count > 0)
        {
            Heading("Playoff matches", 3);
            string Side(List<int> teams)
            {
                var alliance = playoffs.AllianceOf(teams);
                // Alliance number last, so the final team number is followed by text, which the
                // site's team-highlight script needs to recognize it.
                return string.Join(opts.Markdown ? " / " : " ", teams) + (alliance is null ? "" : $" (A{alliance.Number})");
            }
            string Score(int? score, int? other) => score is null ? "—" : opts.Markdown && score > other ? $"**{score}**" : score.ToString()!;
            bool videos = playoffs.Matches.Any(m => m.Video is not null);
            var rows = playoffs.Matches.Select(m =>
            {
                var row = new List<string> { m.Label, Side(m.Red), Score(m.RedScore, m.BlueScore), Score(m.BlueScore, m.RedScore), Side(m.Blue) };
                if (videos) row.Add(m.Video is null ? "—" : opts.Markdown ? $"[Video]({m.Video})" : m.Video);
                return row.ToArray();
            }).ToList();
            string[] header = videos ? ["Match", "Red", "Red score", "Blue score", "Blue", "Video"] : ["Match", "Red", "Red score", "Blue score", "Blue"];
            Table(header, rows, leftAligned: ["Match", "Red", "Blue", "Video"]);
        }
    }

    (int Won, int Lost) AllianceRecord(PlayoffAlliance a)
    {
        int won = 0, lost = 0;
        foreach (var m in playoffs.Matches.Where(m => m.Played))
        {
            bool red = m.Red.Any(a.Teams.Contains), blue = m.Blue.Any(a.Teams.Contains);
            if (!red && !blue || m.RedScore == m.BlueScore) continue;
            if ((m.RedScore > m.BlueScore) == red) won++; else lost++;
        }
        return (won, lost);
    }

    string AllianceResult(PlayoffAlliance a)
    {
        if (a.Number == playoffs.Winner) return "Winner";
        if (a.Number == playoffs.Finalist) return "Finalist";
        // Otherwise the round of the alliance's last match, if it lost that match and either the
        // playoffs are over or it was an elimination round (lower bracket or final).
        var last = playoffs.Matches.LastOrDefault(m => m.Played && (m.Red.Any(a.Teams.Contains) || m.Blue.Any(a.Teams.Contains)));
        if (last is null) return "";
        bool red = last.Red.Any(a.Teams.Contains);
        bool lostLast = red ? last.RedScore < last.BlueScore : last.BlueScore < last.RedScore;
        bool eliminating = playoffs.Winner is not null || opts.Final || !last.Label.StartsWith("Upper", StringComparison.OrdinalIgnoreCase);
        return lostLast && eliminating ? $"Out in {last.Round}" : "";
    }

    void PrintAwards()
    {
        if (playoffs.Awards.Count == 0) return;
        Heading("Awards", 2);
        var rows = playoffs.Awards.Select(a =>
        {
            string team = a.Team is int t ? TeamWithName(t) : "";
            string recipient = a.Person is null ? team : team == "" ? a.Person : $"{a.Person} ({team})";
            return new[] { a.Name, recipient == "" ? "—" : recipient };
        }).ToList();
        Table(["Award", "Recipient"], rows, leftAligned: ["Award", "Recipient"]);
    }

    void PrintTeamStats()
    {
        Heading("Team ratings", 2);
        var header = new List<string> { "#", "Team", "Name", "W-L-T", "OPR", "npOPR", "Auto", "Def", "Margin", "Avg Score", "xW", "Luck" };

        var rows = new List<string[]>();
        int i = 0;
        foreach (var l in _lines.Values.OrderByDescending(l => model.Opr[l.Team]))
        {
            var row = new List<string>
            {
                (++i).ToString(), l.Team.ToString(), Name(l.Team), $"{l.Wins}-{l.Losses}-{l.Ties}",
                F(model.Opr[l.Team]), F(model.NpOpr[l.Team]), F(model.AutoOpr[l.Team]),
                F(model.Def[l.Team]), F(model.Margin[l.Team]),
                l.Played > 0 ? F(l.TotalScore / l.Played) : "—",
                F(l.ExpectedWins), (l.Wins + l.Ties * 0.5 - l.ExpectedWins).ToString("+0.0;-0.0;0.0"),
            };
            rows.Add(row.ToArray());
        }
        if (!model.HasAuto)
        {
            int col = header.IndexOf("Auto");
            header.RemoveAt(col);
            rows = rows.Select(r => r.Where((_, c) => c != col).ToArray()).ToList();
        }
        Table(header.ToArray(), rows, leftAligned: ["Name"]);
        PrintDefenseNote();
    }

    void PrintDefenseNote()
    {
        Console.WriteLine();
        if (!model.DefenseSeparable)
        {
            Console.WriteLine("Def: with this schedule, defense can't be told apart from offense (e.g. every match includes every team), so treat it as noise.");
            return;
        }
        if (model.DefenseP is not double p)
        {
            Console.WriteLine("Def: not enough matches to tell defense apart from random variation.");
            return;
        }
        string pText = p > 0.99 ? "p > 0.99" : p >= 0.01 ? $"p = {p:F2}" : $"p = {p:F3}";
        Console.WriteLine(p >= 0.05
            ? $"Def: differences between teams are consistent with random match-to-match variation ({pText}); treat them as noise."
            : $"Def: differences between teams are larger than random variation would explain ({pText}).");
    }

    void PrintSchedule(bool hasRemaining)
    {
        Heading("Schedule difficulty (hardest first)", 2);
        var header = new List<string> { "#", "Team", "Name", "Partner OPR", "Opp OPR", "Avg-team win%" };
        if (hasRemaining) header.AddRange(["Played", "Remaining", "Proj W"]);

        var rows = new List<string[]>();
        int i = 0;
        foreach (var l in _lines.Values.OrderBy(l => l.AvgTeamWinsAll / Math.Max(1, l.ScheduledMatches)))
        {
            var row = new List<string>
            {
                (++i).ToString(), l.Team.ToString(), Name(l.Team), F(l.PartnerOpr), F(l.OpponentOpr),
                Pct(l.AvgTeamWinsAll / Math.Max(1, l.ScheduledMatches)),
            };
            if (hasRemaining)
            {
                row.Add(l.Played > 0 ? Pct(l.AvgTeamWinsPlayed / l.Played) : "—");
                row.Add(l.Remaining > 0 ? $"{Pct(l.AvgTeamWinsRemaining / l.Remaining)} ({l.Remaining})" : "—");
                row.Add(F(l.ProjectedWins));
            }
            rows.Add(row.ToArray());
        }
        Table(header.ToArray(), rows, leftAligned: ["Name"]);
    }

    void PrintPredictions(List<Match> remaining)
    {
        Heading("Predictions for remaining matches", 2);
        var rows = remaining.Select(m =>
        {
            double p = model.RedWinProbability(m);
            return new[]
            {
                $"Q{m.Number}", Teams(m.Red), F(model.Predict(m.Red), 0), F(model.Predict(m.Blue), 0), Teams(m.Blue),
                p >= 0.5 ? $"Red {Pct(p)}" : $"Blue {Pct(1 - p)}",
                F(model.ExpectedRp(m, m.Red)), F(model.ExpectedRp(m, m.Blue)),
                ActualResult(m),
            };
        }).ToList();
        string[] header = ["Match", "Red", "Red pred", "Blue pred", "Blue", "Favorite", "Red xRP", "Blue xRP", "Actual"];
        bool showActual = rows.Any(r => r[^1] != "");
        if (!showActual)
        {
            header = header[..^1];
            rows = rows.Select(r => r[..^1]).ToList();
        }
        Table(header, rows, leftAligned: ["Red", "Blue", "Favorite", "Actual"]);
    }

    string ActualResult(Match m)
    {
        var a = _actual[m.Number];
        if (!a.Played) return "";
        int r = a.Red.Score!.Value, b = a.Blue.Score!.Value;
        return $"{r}-{b} " + (r > b ? "Red" : r < b ? "Blue" : "Tie");
    }

    // When simulating with --through, compare predictions with what actually happened.
    void PrintPredictionCheck(List<Match> remaining)
    {
        var checkable = remaining.Select(m => (pred: m, actual: _actual[m.Number])).Where(x => x.actual.Played).ToList();
        if (checkable.Count == 0) return;

        Heading($"Prediction check (matches {opts.Through + 1}+ vs actual results)", 2);
        int decided = 0, correct = 0;
        double brier = 0, scoreError = 0;
        foreach (var (pred, actual) in checkable)
        {
            int margin = actual.Red.Score!.Value - actual.Blue.Score!.Value;
            double p = model.RedWinProbability(pred);
            brier += Math.Pow(p - (margin > 0 ? 1 : margin < 0 ? 0 : 0.5), 2);
            scoreError += Math.Abs(model.Predict(pred.Red) - actual.Red.Score.Value) + Math.Abs(model.Predict(pred.Blue) - actual.Blue.Score.Value);
            if (margin == 0) continue;
            decided++;
            if ((p >= 0.5) == (margin > 0)) correct++;
        }
        Console.WriteLine($"Winner predicted correctly: {correct} of {decided} ({Pct(correct / (double)Math.Max(1, decided))})");
        Console.WriteLine($"Brier score: {brier / checkable.Count:F3} (0.25 = coin flip, lower is better)");
        Console.WriteLine($"Mean absolute alliance score error: {scoreError / (2 * checkable.Count):F1} points");

        // Projected vs actual final wins.
        var fullLines = Compute(full, model);
        double winError = _lines.Values.Average(l =>
            Math.Abs(l.ProjectedWins - (fullLines[l.Team].Wins + fullLines[l.Team].Ties * 0.5)));
        Console.WriteLine($"Mean absolute error of projected final wins: {winError:F2}");

        if (_projection is null) return;
        var final = Standings.Compute(full);
        double rankError = evt.Teams.Average(t => Math.Abs(_projection.MeanRank[t] - final.Rank(t)));
        int inRange = evt.Teams.Count(t => final.Rank(t) >= _projection.Percentile(t, 0.1) && final.Rank(t) <= _projection.Percentile(t, 0.9));
        var projectedTop = evt.Teams.OrderBy(t => _projection.MeanRank[t]).Take(_captains).ToHashSet();
        int topHits = final.Order.Take(_captains).Count(projectedTop.Contains);
        double rankBrier = evt.Teams.Average(t => Math.Pow(_projection.ProbabilityTop(t, _captains) - (final.Rank(t) <= _captains ? 1 : 0), 2));
        Console.WriteLine($"Mean absolute error of projected final rank: {rankError:F1}");
        Console.WriteLine($"Final rank inside projected range: {inRange} of {evt.Teams.Count} teams (range is meant to cover ~80%)");
        Console.WriteLine($"Projected top {_captains} that finished top {_captains}: {topHits} of {_captains}   Top-{_captains} Brier: {rankBrier:F3}");
    }

    void Heading(string text, int level)
    {
        Console.WriteLine();
        if (opts.Markdown) Console.WriteLine(new string('#', level) + " " + text);
        else
        {
            Console.WriteLine(text);
            Console.WriteLine(new string(level == 1 ? '=' : '-', text.Length));
        }
        Console.WriteLine();
    }

    void Table(string[] header, List<string[]> rows, string[] leftAligned)
    {
        if (opts.Markdown)
        {
            // Write teams as "12345 Team Name" in one cell, the format the site's team-highlight
            // script recognizes; escape pipes so names can't break the table.
            int team = Array.IndexOf(header, "Team");
            if (team >= 0 && team + 1 < header.Length && header[team + 1] == "Name")
            {
                header = header.Where((_, i) => i != team + 1).ToArray();
                rows = rows.Select(r => r.Where((_, i) => i != team + 1)
                    .Select((c, i) => i == team ? $"{c} {r[team + 1]}".TrimEnd() : c).ToArray()).ToList();
            }
            rows = rows.Select(r => r.Select(c => c.Replace("|", "\\|")).ToArray()).ToList();
        }
        var left = header.Select(h => leftAligned.Contains(h) || h == "Team").ToArray();
        if (opts.Markdown)
        {
            Console.WriteLine("| " + string.Join(" | ", header) + " |");
            Console.WriteLine("|" + string.Join("|", left.Select(l => l ? "---" : "---:")) + "|");
            foreach (var r in rows) Console.WriteLine("| " + string.Join(" | ", r) + " |");
            return;
        }
        var widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        string Line(string[] cells) => string.Join("  ", cells.Select((c, i) => left[i] ? c.PadRight(widths[i]) : c.PadLeft(widths[i]))).TrimEnd();
        Console.WriteLine(Line(header));
        Console.WriteLine(string.Join("  ", widths.Select(w => new string('-', w))));
        foreach (var r in rows) Console.WriteLine(Line(r));
    }
}
