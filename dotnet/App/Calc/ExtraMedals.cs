using System.Globalization;
using System.Text.Json;
using OsuLocalProfiles.Db;

namespace OsuLocalProfiles.Calc;

/// <summary>
/// The Beatmap Pack, Spotlight, Challenge Pack and Hush-Hush medals (extra-medals.json, built by
/// scripts/build-extra-medals.mjs), derived from the visible scores.
/// </summary>
internal static partial class ExtraMedals
{
    internal sealed class Definition
    {
        public int Id { get; init; }
        public string Slug { get; init; } = "";
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public string Icon { get; init; } = "";
        public string Grouping { get; init; } = "";
        /// <summary>osu!'s own: within a group, every ordering is a row of its own.</summary>
        public int Ordering { get; init; }
        public int? Mode { get; init; }
        public Pack[] Packs { get; init; } = [];
    }

    internal sealed class Pack
    {
        public string Code { get; init; } = "";
        public int Mode { get; init; }
        public long[] Sets { get; init; } = [];
        public Dictionary<string, long> Difficulties { get; init; } = [];
    }

    private sealed class Catalogue
    {
        public Definition[] Medals { get; init; } = [];
    }

    private const long Day = 86_400_000;
    private const string Expert = "Hush-Hush (Expert)";
    private const string ChallengePacks = "Beatmap Challenge Packs";

    internal static readonly Definition[] Table = Load();
    private static readonly Dictionary<int, Definition> ById = Table.ToDictionary(d => d.Id);
    private static readonly Definition[] Secrets = [.. Table.Where(d => d.Packs.Length == 0)];

    /// <summary>Medals decided by something no score holds: leaderboards, lobbies, Daily Challenge, osu!'s menus.</summary>
    private static readonly HashSet<int> WithoutLocalRule = [42, 341, 348, 353, 355, 356];

    private static Definition[] Load()
    {
        using var stream = typeof(ExtraMedals).Assembly.GetManifestResourceStream("extra-medals.json")
            ?? throw new InvalidOperationException("extra-medals.json is not embedded");
        return JsonSerializer.Deserialize<Catalogue>(stream, JsonText.Options)!.Medals;
    }

    /// <summary>
    /// The play each medal was first earned on, by slug. One pass over every mode's scores: a medal
    /// with no mode of its own is held in all four, so the answer is the same whichever is open.
    /// </summary>
    public static Dictionary<string, Row> Earned(Database db, long profileId, Eligibility eligibility)
    {
        var earned = new Dictionary<string, Row>();
        var rows = db.Rows($"""
            SELECT s.beatmap_md5, s.client, s.played_at, s.mode, s.passed, s.mods_json, s.mods_ranked, s.accuracy, s.grade,
                   s.max_combo, s.count300, s.count100, s.count50, s.count_miss AS miss, s.stars,
                   s.beatmap_max_combo, COALESCE(s.beatmap_id, b.beatmap_id) AS map_id,
                   b.beatmapset_id, b.version, b.creator, b.osu_path, b.length_ms, b.ranked_at, b.playmode, b.mania_keys,
                   b.stars AS base_stars,
                   COALESCE(s.map_status, b.status) AS status,
                   {Eligibility.ScoreColumn(Eligibility.Vanilla with { Scoring = "classic" })} AS classic_score,
                   {Eligibility.PpColumn(Eligibility.Vanilla)} AS official_pp,
                   {Metadata.NameColumns}
              FROM scores s LEFT JOIN beatmaps b ON b.md5 = s.beatmap_md5
             WHERE s.profile_id = ? AND {Eligibility.VisibleSql()}
             ORDER BY s.played_at ASC, s.id ASC
            """, profileId);
        if (rows.Count == 0) return earned;
        var incomplete = db.Rows($"""
            SELECT s.mode, COALESCE(s.beatmap_id, b.beatmap_id) AS map_id, s.played_at
              FROM incomplete_plays s LEFT JOIN beatmaps b ON b.md5 = s.beatmap_md5
             WHERE s.profile_id = ? AND {Eligibility.IncompleteSql(eligibility)}
             ORDER BY s.played_at ASC, s.id ASC
            """, profileId);

        var sets = new Dictionary<(int Mode, long Set), Row>();
        var maps = new Dictionary<(int Mode, long Map), Row>();
        var sRanks = new Dictionary<long, long>();
        var lowGrades = new Dictionary<(int Mode, long Map), long>();
        var attempts = new Dictionary<(int Mode, long Map), int>();
        var passedMaps = new HashSet<(int Mode, long Map)>();
        var plays = new int[4];
        var lastActivity = new long[4];
        var invisible = new Dictionary<long, HashSet<long>>();
        var accuracies = new Dictionary<(int Mode, long Set, double Accuracy), long>();
        var keyCounts = new Dictionary<long, Dictionary<double, long>>();
        var lastHybrid = new long[4];
        var artists = new Run();
        var mappers = new Run();
        var playedAshes = false;
        var modsOf = new Dictionary<string, PlayMods?>();
        var history = new SecretHistory(db, profileId);
        var waiting = Secrets.Where(d => !WithoutLocalRule.Contains(d.Id)).ToList();
        var nextAttempt = 0;
        Play? previous = null;

        foreach (var row in rows)
        {
            if (row.Num("mode") is not (0 or 1 or 2 or 3)) continue;
            var json = row.Str("mods_json") ?? "";
            if (!modsOf.TryGetValue(json, out var mods)) modsOf[json] = mods = PlayMods.Of(json);
            var play = new Play(row, mods);
            var m = play.Mode;

            while (nextAttempt < incomplete.Count && (incomplete[nextAttempt].Num("played_at") ?? 0) <= play.At)
            {
                var attempt = incomplete[nextAttempt++];
                history.Incomplete(attempt);
                previous = null;
                artists.Break();
                mappers.Break();
                if (attempt.Num("mode") is not (0 or 1 or 2 or 3)) continue;
                var am = (int)attempt.Num("mode")!.Value;
                plays[am]++;
                lastActivity[am] = (long)(attempt.Num("played_at") ?? 0);
                if (attempt.Num("map_id") is > 0 and var id) attempts[(am, (long)id)] = attempts.GetValueOrDefault((am, (long)id)) + 1;
            }

            var away = lastActivity[m] > 0 ? play.At - lastActivity[m] : 0;
            lastActivity[m] = play.At;
            plays[m]++;
            if (plays.All(n => n > 5000)) Earn(45, row);

            foreach (var id in history.Observe(play)) Earn(id, row);
            var key = (m, play.Map);
            var alreadyPassed = passedMaps.Contains(key);
            if (play.Map > 0)
            {
                attempts[key] = attempts.GetValueOrDefault(key) + 1;
                if (play.Passed) passedMaps.Add(key);
            }
            if (play.Ranked && play.Grade == "D" && play.Score > 100000 && play.Map > 0) lowGrades[key] = play.At;
            if (play.TitleText.Contains("ashes", StringComparison.OrdinalIgnoreCase)) playedAshes = true;

            if (!play.Passed || mods is null)
            {
                lastHybrid[m] = 0;
                artists.Break();
                mappers.Break();
                previous = play;
                continue;
            }

            if (play.Set > 0 && play.PackMods(false)) sets.TryAdd((m, play.Set), row);
            if (play.Map > 0 && play.PackMods(true) && row.Num("official_pp") is not null && row.Num("mods_ranked") != 0) maps.TryAdd(key, row);

            if (!play.Ranked)
            {
                lastHybrid[m] = 0;
                artists.Break();
                mappers.Break();
                previous = play;
                continue;
            }

            if (m == 0 && play.Map > 0 && play.GradeS)
            {
                sRanks[play.Map] = play.At;
                foreach (var old in sRanks.Where(p => play.At - p.Value > Day).Select(p => p.Key).ToArray()) sRanks.Remove(old);
                if (sRanks.Count >= 5) Earn(15, row);
            }
            if (play.Map > 0 && !alreadyPassed && attempts.GetValueOrDefault(key) >= 100) Earn(272, row);
            if (away >= 14 * Day && plays[m] > 2500) Earn(302, row);
            if (play.GradeA && lowGrades.TryGetValue(key, out var lowAt) && play.At - lowAt <= Day) Earn(16, row);
            if (play.Set > 0 && play.Map > 0)
            {
                if (m == 3 && play.Accuracy >= 95 && row.Num("mania_keys") is > 0 and var keys)
                {
                    if (!keyCounts.TryGetValue(play.Set, out var counts)) keyCounts[play.Set] = counts = [];
                    if (counts.Any(k => k.Key != keys && k.Value != play.Map)) Earn(331, row);
                    counts.TryAdd(keys, play.Map);
                }
                if (play.Song("Zekk", "Duplication") && !accuracies.TryAdd((m, play.Set, play.Accuracy), play.Map) &&
                    accuracies[(m, play.Set, play.Accuracy)] != play.Map) Earn(274, row);
                if (InvisibleMaps.Contains(play.Map) && play.Has("HD") && !play.Reduced)
                {
                    if (!invisible.TryGetValue(m, out var done)) invisible[m] = done = [];
                    done.Add(play.Map);
                    if (done.Count == InvisibleMaps.Count) Earn(271, row);
                }
            }
            if (artists.Add(play.ArtistText, play.Set) >= 10) Earn(306, row);
            if (mappers.Add(play.Creator, play.Set) >= 10) Earn(304, row);

            lastHybrid[m] = play.Set > 0 && row.Num("playmode") == m && row.Num("base_stars") >= 4 && play.GradeA && !play.Reduced ? play.Set : 0;
            if (lastHybrid[0] > 0 && lastHybrid.All(s => s == lastHybrid[0])) Earn(332, row);
            if (playedAshes && play.Song("Panda Eyes & Teminite", "Immortal Flame (feat. Anna Yvette)")) Earn(317, row);

            if (previous is { } before)
            {
                var sameMap = play.Map > 0 && play.Map == before.Map && m == before.Mode;
                var sameMods = play.SameMods(before);
                if (before.Passed && before.Perfect && !before.Has("HR") && before.Mode == m && play.Has("HR") && play.Perfect &&
                    play.Stars >= 4 && !play.Reduced && play.SameMods(before, except: "HR")) Earn(320, row);
                if (m == 2 && sameMap && sameMods && before.Passed && before.Perfect && !play.Reduced &&
                    play.Accuracy < before.Accuracy && play.Score > before.Score) Earn(329, row);
                if (sameMap && sameMods && play.Song("Carpool Tunnel", "Better Now") &&
                    (play.Accuracy > before.Accuracy || play.Perfect)) Earn(275, row);
                if (before.Song("Alestorm", "Keelhauled") && play.Song("Alestorm", "Keelhauled") && Same(before.Creator, "awp") &&
                    Same(play.Creator, "Camo") && before.Score > 10000) Earn(300, row);
                if (before.Passed && before.Fc == true && play.Fc == true && before.Death && play.Death &&
                    before.Stars >= 3 && play.Stars >= 3 && before.Map != play.Map) Earn(269, row);
                // The stored length is never shorter than the drain time, so a short map's file is not read.
                if (before.Passed && before.Row.Num("length_ms") is null or >= 600000 && before.Length >= 600 && play.Length is > 0 and <= 60)
                    Earn(268, row);
            }

            for (var i = waiting.Count - 1; i >= 0; i--)
            {
                var d = waiting[i];
                if (earned.ContainsKey(d.Slug)) waiting.RemoveAt(i);
                else if ((d.Mode is null || d.Mode == m) && Secret(d.Id, d.Grouping == Expert, play))
                {
                    earned[d.Slug] = row;
                    waiting.RemoveAt(i);
                }
            }
            previous = play;
        }

        foreach (var d in Table)
        {
            Row? first = null;
            foreach (var pack in d.Packs)
            {
                if (Completed(pack, d.Grouping == ChallengePacks) is { } last && (first is null || last.Num("played_at") < first.Num("played_at"))) first = last;
            }
            if (first is not null) earned[d.Slug] = first;
        }
        return earned;

        void Earn(int id, Row row)
        {
            var d = ById[id];
            if (d.Mode is null || d.Mode == row.Num("mode")) earned.TryAdd(d.Slug, row);
        }

        // The play that finished a pack, or null while any of it is left. One mode, never a mix.
        Row? Completed(Pack pack, bool challenge)
        {
            Row? last = null;
            foreach (var set in pack.Sets)
            {
                Row? hit;
                if (challenge)
                {
                    if (!pack.Difficulties.TryGetValue(set.ToString(CultureInfo.InvariantCulture), out var map) ||
                        !maps.TryGetValue((pack.Mode, map), out hit)) return null;
                }
                else if (!sets.TryGetValue((pack.Mode, set), out hit)) return null;
                if (last is null || hit.Num("played_at") > last.Num("played_at")) last = hit;
            }
            return last;
        }
    }

    /// <summary>A mode's medals from <see cref="Earned"/>, in osu!'s order.</summary>
    public static IEnumerable<Medal> For(double mode, Dictionary<string, Row> earned) =>
        Table.Where(d => d.Mode is null || d.Mode == mode).Select(d =>
        {
            earned.TryGetValue(d.Slug, out var row);
            return new Medal
            {
                Slug = d.Slug,
                Name = d.Name,
                Description = d.Description,
                Icon = d.Icon,
                Family = d.Packs.Length == 0 ? "secret" : "pack",
                Grouping = d.Grouping,
                Ordering = d.Ordering,
                Dated = true,
                AchievedAt = row?["played_at"],
                LocalRulesAvailable = !WithoutLocalRule.Contains(d.Id),
                EarnedOn = row is null ? null : Metadata.BeatmapNameOrNull(Metadata.Names(row)),
                EarnedOnOriginal = row is null ? null : Metadata.BeatmapNameOriginal(Metadata.Names(row)),
            };
        });

    /// <summary>Different beatmapsets in a row that share a mapper, or an artist.</summary>
    private sealed class Run
    {
        private readonly HashSet<long> sets = [];
        private string of = "";

        public void Break() => sets.Clear();

        public int Add(string name, long set)
        {
            if (name == "" || set <= 0)
            {
                Break();
                return 0;
            }
            if (!Same(name, of) || sets.Contains(set)) sets.Clear();
            of = name;
            sets.Add(set);
            return sets.Count;
        }
    }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every difficulty of Thank You Scientist - Mr. Invisible (beatmapset 1130581).</summary>
    private static readonly HashSet<long> InvisibleMaps = [2361608, 2387334, 2392194, 2394569, 2396095];

    /// <summary>
    /// The Hush-Hush medals one play decides, as <a href="https://inex.osekai.net/medals">Osekai</a>
    /// has them; the ones that need the plays before it are above and in <see cref="SecretHistory"/>.
    /// A fact that isn't known never satisfies a rule. Osekai's "PFC" is a full combo.
    /// </summary>
    private static bool Secret(int id, bool expert, Play p)
    {
        if (!p.Manual || (expert && p.Reduced)) return false;
        var fc = p.Fc == true;
        return id switch
        {
            6 => fc && p.Song("Chatmonchy", "Make Up! Make Up!"),
            // osu!stable's scores run higher, so it asks for more.
            17 => p.Song("Yoko Ishida", "paraparaMAX I") && !p.Has("NF") && p.Score > (p.Stable ? 3000000 : 100000),
            38 => p.Grade == "D" && p.Score > 100000 && p.Mods.Played.Length == 0,
            39 => p.Status == Calc.Status.Approved && p.GradeA,
            40 => fc && p.Accuracy < 85,
            41 => p.Score > 100000 && p.Score.ToString("0", CultureInfo.InvariantCulture).Distinct().Count() == 1,
            44 => fc && p.MayLast(521) && p.Length >= 521,
            54 => p.Combo >= 100 && p.Status is Calc.Status.Ranked or Calc.Status.Approved,
            132 => p.MayLast(420) && p.Length >= 420,
            133 => fc && p.MayLast(420) && p.Length >= 420,
            134 => p.Fast && !p.Has("NF") && p.MayLast(480 * p.Rate) && p.Length / p.Rate >= 480,
            135 => p.All("HD", "FL") && p.Facts?.Ar >= 8.5,
            136 => p.Mods.Played.Length == 2 && p.All("HD", "HT"),
            137 => p.Fast && (p.TitleText.Contains("nightcore", StringComparison.OrdinalIgnoreCase) ||
                p.ArtistText.Contains("nightcore", StringComparison.OrdinalIgnoreCase)),
            138 => fc && p.Has("NF"),
            139 => p.All("HD", "FL"),
            140 => fc && p.Death && p.Has("HR") && p.Stars >= 3,
            141 => p.Has("FL") && p.Combo < 200 && p.Status != Calc.Status.Qualified &&
                p.Facts is { } o && o.Circles + 2 * o.Sliders + 3 * o.Spinners >= 400,
            142 => fc && p.Has("EZ") && p.Stars >= 4,
            143 => fc && (p.Has("HR") ? p.Base(7.2, 7.2, 7.2) : p.Base(10, 10, 10)),
            144 => p.All("NC", "FL"),
            145 or 146 => (id == 145 || fc) && p.Has("HR") && p.Fast && p.Base(7.2, 7.2, 7.2) &&
                p.Facts is { Bpm: >= 160 and var bpm } && Math.Round(bpm * p.Rate, 2) >= 240,
            147 => fc && p.All("HD", "NF"),
            148 => p.OneMiss,
            149 => fc && p.All("EZ", "HD", "FL") && p.Stars >= 3,
            150 => fc && p.Song("ginkiha", "EOS"),
            151 => fc && p.All("HT", "PF") && p.Stars >= 3,
            152 => fc && p.Fast && p.Length > 0 && p.Length / p.Rate <= 30,
            153 => p.Song("LeaF", "Evanescent") && p.Has("HT"),
            154 => fc && p.Song("cYsmix", "House With Legs") && p.Has("HR") && p.Fast,
            155 => p.Song("LeaF", "Evanescent") && p.Accuracy >= 90,
            156 => p.Song("Traktion", "The Near Distant Future") && p.Accuracy >= 85,
            157 => p.All("EZ", "PF") && p.Stars >= 3,
            158 => fc && p.Has("HR") && p.Facts?.Cs * 1.3 >= 7.8,
            159 => p.Row.Num("count300") is >= 15 and var n && n == p.Row.Num("count100") && n == p.Row.Num("count50"),
            160 => p.Fast && p.Has("PF") && p.Stars >= 4,
            161 => p.Combo == 1337 && p.MaxCombo >= 1500 && p.BaseStars >= 3.5 && p.Base(8, 8, 0),
            168 => p.Row.Num("count50") == 50,
            170 => fc && p.Song("cYsmix", "Classic Pursuit") && p.Fast && p.Death && p.Stars >= 2.5,
            171 => p.Song("S3RL", "Pika Girl") && p.Accuracy >= 95 && p.Combo == 151,
            172 => fc && p.All("HD", "FL") && p.Stars >= 4,
            173 => p.Song("Helblinde", "The Solace of Oblivion") && p.Accuracy >= 70,
            174 => p.Song("cYsmix", "Moonlight Sonata") && p.Stars >= 3 &&
                (p.Has("HD") ? 1 : 0) + (p.Has("HR") ? 1 : 0) + (p.Has("FL") ? 1 : 0) + (p.Fast ? 1 : 0) >= (p.Stable ? 3 : 4),
            175 => p.Song("cYsmix", "Fright March") && p.Fast,
            176 => p.Combo > 0 && p.Facts is { Bpm: > 0 and var speed } && Math.Round(speed, 2) % p.Combo == 0,
            177 => p.Accuracy < 65 && p.Any("HD", "HR", "DT", "NC", "FL"),
            178 => p.Accuracy <= 65 && p.Has("FL"),
            192 => p.Song("James Portland", "Sky") && p.Version("Master") && p.Perfect,
            193 => p.Song("Cranky", "T&J") && p.Accuracy >= 80,
            194 => p.Song("LukHash", "GLITCH") && p.Fast,
            195 => fc && p.Song("Culprate", "Relucent feat. ZES"),
            196 => p.Song("Phonetic", "Journey") && p.All("HD", "FL") && p.Stars >= 4,
            197 => p.Song("Gourski x Himmes", "Silence") && p.Has("HD") && p.Stars >= 4,
            // Before 1 January 2012.
            199 => fc && p.All("FL", "HT", "HD") && p.Stars >= 4 && p.Row.Num("ranked_at") is > 0 and < 1325376000000 && p.Length / p.Rate >= 180,
            200 => p.Song("Cranky", "Hanaarashi") && p.Has("HD") && p.Stars >= 4,
            201 => p.Song("Culprate & Au5", "Impulse") && p.Accuracy >= 70,
            202 => p.Song("Function Phantom", "Variable") && p.Miss == 34,
            204 => p.Song("sakuraburst", "cherry blossoms explode across the dying horizon"),
            216 => p.Song("tieff", "Waterflow") && p.Fast && p.Accuracy >= 85,
            // [Hard] or higher: its Normal is 2.7 stars and its Hard 3.95.
            217 => fc && p.Song("onumi", "ARROGANCE") && p.All("HD", "FL") && (p.Version("Hard") || p.BaseStars >= 3.5),
            218 => fc && p.Artist("The Flashbulb") && p.Stars >= 4,
            219 => fc && p.Song("Cranky", "Chandelier - King") && p.Stars >= 4,
            220 => p.Song("antiPLUR", "One Life Left to Live") && p.Death && p.Stars >= 4,
            221 => p.Artist("Camellia") && p.TitleText.StartsWith("Exit This Earth's Atomosphere (", StringComparison.OrdinalIgnoreCase) &&
                p.TitleText.Contains("PLANETARY//200STEP", StringComparison.OrdinalIgnoreCase) && p.Accuracy >= 70,
            222 => fc && p.Stars >= 5 && p.Row.Num("count300") is > 0 and var hits && hits % 20 == 0,
            223 => p.Song("The Flashbulb", "DIDJ PVC") && p.Version("EX III") && p.All("EZ", "HT") && p.Accuracy >= 80,
            225 => p.Song("a_hisa", "Alexithymia | Lupinus | Tokei no Heya to Seishin Sekai") && p.Accuracy >= 90,
            273 => p.Song("Kola Kid", "timer") && DateTimeOffset.FromUnixTimeMilliseconds(p.At).Minute == 0,
            276 => fc && p.Stars >= 3 && p.Facts is { Circles: > 0 } map && map.Circles == map.Sliders,
            277 => fc && p.Stars >= 4 && p.All("EZ", "FL", "HT", "HD"),
            278 => p.Song("Lily", "Scarlet Rose") && Same(p.Creator, "val0108") && p.Has("EZ") && p.Accuracy >= 92,
            279 => p.Artist("ARForest") && (p.Title("Regret") || p.Title("Regret.")) && p.Miss == 1 && p.Accuracy >= 99,
            280 => p.Song("Yooh", "RPG") && p.Version("Divinity") && p.Accuracy >= 92,
            281 => p.Song("meganeko", "Feral (osu! edit)") && p.Version("Veracious") && p.Accuracy >= 98,
            285 => fc && p.Has("HT") && p.Stars >= 6 && p.Status is Calc.Status.Ranked or Calc.Status.Approved or Calc.Status.Loved,
            286 => p.Song("LeaF", "MEPHISTO") && p.Version("Extra") && p.Has("FL"),
            // Another artist is called "Xi", so the case counts.
            287 => p.ArtistText == "xi" && Math.Abs(p.Accuracy % 10 - 7.27) < 0.005,
            297 => p.Song("Fleshgod Apocalypse", "The Deceit") || p.Song("Fleshgod Apocalypse", "The Violation"),
            298 => fc && p.Song("Maduk ft. Veela", "Ghost Assassin (Hourglass Bonusmix)") && p.Version("Lumiere") && p.Has("HD") && p.Death,
            301 => p.Stars >= 100,
            305 => fc && p.Artist("II-L") && p.Stars >= 6,
            318 => p.Song("Camellia vs Akira Complex", "Reality Distortion") && Same(p.Creator, "rrtyui"),
            319 => p.ArtistText != "" && Same(p.Creator, p.ArtistText),
            321 => p.Song("KNOWER", "Time Traveler") && p.Accuracy >= 75,
            322 => p.Song("aran", "Graces of Heaven") && p.Accuracy >= 72,
            324 => p.Song("Kikuo", "Sight, Noise, Life and the Earth"),
            327 => p.Song("BilliumMoto", "1xMISS") && p.Miss == 1 && p.Row.Num("count100") == 0,
            333 => p.Song("Yooh", "Ice Angel") && p.Stars >= 5 && p.OneMiss,
            _ => false,
        };
    }

    /// <summary>A play's mods, read once however many plays share them.</summary>
    private sealed class PlayMods
    {
        private static readonly string[] Reducing = ["EZ", "NF", "HT", "DC", "SO"];
        private static readonly string[] NotPlayed = ["RX", "AP", "AT", "CN", "MC"];
        private static readonly string[] ChallengeMods = ["HD", "HR", "DT", "NC", "FL", "SD", "PF", "CL", "SV2"];

        public List<JsonElement> List { get; }
        public string[] Acronyms { get; }

        /// <summary>The ones the player chose: Classic and touch are how the play was made.</summary>
        public string[] Played { get; }
        public double Rate { get; }
        public bool Reduced { get; }
        public bool Manual { get; }
        public bool ForPacks { get; }
        public bool ForChallengePacks { get; }

        private PlayMods(List<JsonElement> list)
        {
            List = list;
            Acronyms = [.. list.Select(Mods.Acronym).OfType<string>().Distinct()];
            Played = [.. Acronyms.Where(a => a is not ("CL" or "TD")).Order(StringComparer.Ordinal)];
            Rate = PlayTime.PlayRate(list);
            Reduced = Acronyms.Any(Reducing.Contains);
            Manual = !Acronyms.Any(NotPlayed.Contains);
            var plain = !list.Any(Mods.IsCustomised) && Acronyms.Length == list.Count;
            ForChallengePacks = plain && Acronyms.All(ChallengeMods.Contains);
            ForPacks = plain && Acronyms.All(a => ChallengeMods.Contains(a) || Reducing.Contains(a));
        }

        public static readonly PlayMods None = new([]);

        public static PlayMods? Of(string json) => Mods.Parse(json) is { } list ? new(list) : null;
    }

    private sealed class Play(Row row, PlayMods? mods)
    {
        private MapFacts? facts;
        private bool read;

        public Row Row => row;
        public PlayMods Mods { get; } = mods ?? PlayMods.None;
        public int Mode { get; } = (int)(row.Num("mode") ?? 0);
        public long At { get; } = (long)(row.Num("played_at") ?? 0);
        public long Map { get; } = (long)(row.Num("map_id") ?? 0);
        public long Set { get; } = (long)(row.Num("beatmapset_id") ?? 0);
        public bool Passed { get; } = row.Is1("passed");
        public string Grade { get; } = row.Str("grade") ?? "";
        public double? Status { get; } = row.Num("status");
        public double Stars { get; } = row.Num("stars") ?? double.NaN;
        public double Accuracy { get; } = (row.Num("accuracy") ?? double.NaN) * 100;
        public double Combo { get; } = row.Num("max_combo") ?? 0;
        public double MaxCombo { get; } = row.Num("beatmap_max_combo") ?? 0;
        public double Miss { get; } = row.Num("miss") ?? 0;
        public double Score { get; } = row.Num("classic_score") ?? 0;
        public string ArtistText { get; } = row.Str("artist") ?? "";
        public string TitleText { get; } = row.Str("title") ?? "";
        public string Creator { get; } = row.Str("creator") ?? "";

        public bool Readable => mods is not null;
        public bool Stable => Calc.Mods.ScoredAsStable(row.Str("client"));
        public bool Manual => Mods.Manual;
        public bool Reduced => Mods.Reduced;
        public double Rate => Mods.Rate;
        public bool GradeS => Grade is "S" or "SH" or "X" or "XH";
        public bool GradeA => Grade == "A" || GradeS;
        public bool Perfect => Accuracy >= 99.9999;

        /// <summary>A map osu! has a leaderboard for, played with mods it ranks.</summary>
        public bool Ranked { get; } = OnLeaderboard(row.Num("status")) && row.Num("mods_ranked") != 0;

        /// <summary>The same map, whatever the mods: a few medals ask for one osu! gives no pp for.</summary>
        public bool MapRanked => OnLeaderboard(Status);

        private static bool OnLeaderboard(double? status) =>
            status is Calc.Status.Ranked or Calc.Status.Approved or Calc.Status.Qualified or Calc.Status.Loved;

        /// <summary>Null when the map's own maximum combo isn't known.</summary>
        public bool? Fc => Miss > 0 ? false : MaxCombo > 0 ? Combo >= MaxCombo : null;

        /// <summary>A full combo but for one miss on its first or last object.</summary>
        public bool OneMiss => Miss == 1 && MaxCombo > 0 && Combo >= MaxCombo - 1;

        /// <summary>The map's rating with no mods.</summary>
        public double BaseStars => row.Num("base_stars") ?? (Mods.Played.Length == 0 ? Stars : double.NaN);

        public bool Has(string mod) => Array.IndexOf(Mods.Acronyms, mod) >= 0;
        public bool Any(params ReadOnlySpan<string> names)
        {
            foreach (var name in names) if (Has(name)) return true;
            return false;
        }
        public bool All(params ReadOnlySpan<string> names)
        {
            foreach (var name in names) if (!Has(name)) return false;
            return true;
        }
        public bool Fast => Has("DT") || Has("NC");
        public bool Death => Has("SD") || Has("PF");
        public bool Artist(string value) => Same(ArtistText, value);
        public bool Title(string value) => Same(TitleText, value);
        public bool Song(string artist, string title) => Title(title) && Artist(artist);
        public bool Version(string value) => Same(row.Str("version"), value);
        public bool PackMods(bool challenge) => Readable && (challenge ? Mods.ForChallengePacks : Mods.ForPacks);
        public bool SameMods(Play other, string? except = null) =>
            Mods.Played.Where(a => a != except).SequenceEqual(other.Mods.Played.Where(a => a != except));

        /// <summary>The drain time in seconds, as osu!'s beatmap page has it: first object to last, without breaks.</summary>
        public double Length => Facts?.Length ?? double.NaN;

        /// <summary>Whether the drain time could be this long, before the map's file is read to find out.</summary>
        public bool MayLast(double seconds) => row.Num("length_ms") is not (> 0 and var known) || known >= seconds * 1000;

        /// <summary>The map's own AR, OD and HP, each at least this.</summary>
        public bool Base(double ar, double od, double hp) =>
            Facts is { Ar: { } a, Od: { } o, Hp: { } h } && a >= ar && o >= od && h >= hp;

        public MapFacts? Facts
        {
            get
            {
                if (read) return facts;
                read = true;
                return facts = MapFacts.For(row.Str("beatmap_md5"), row.Str("osu_path"));
            }
        }
    }
}
