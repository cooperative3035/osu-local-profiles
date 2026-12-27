using System.Globalization;
using System.Text.Json;
using OsuLocalProfiles.Db;

namespace OsuLocalProfiles.Calc;

/// <summary>Pack and secret medals derived from the visible score history.</summary>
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

    internal static readonly Definition[] Table = Load();
    // These need online leaderboard data, unavailable replay details, or an unknown solution.
    private static readonly HashSet<int> WithoutLocalRule =
    [
        42, 341, 348, 353, 355, 356,
    ];

    private static Definition[] Load()
    {
        using var stream = typeof(ExtraMedals).Assembly.GetManifestResourceStream("extra-medals.json")
            ?? throw new InvalidOperationException("extra-medals.json is not embedded");
        return JsonSerializer.Deserialize<Catalogue>(stream, JsonText.Options)!.Medals;
    }

    private sealed record MapFacts(double? Cs, double? Ar, double? Od, double? Hp, double? Bpm, double Length, int Circles, int Sliders);

    // Read only local files, and only for rules needing fields absent from the score cache.
    private static MapFacts? ReadFacts(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var text = Js.ReadFileUtf8(path);
            var difficulty = Clients.Beatmaps.OsuSection(text, "[Difficulty]") ?? "";
            double? Number(string section, string key)
            {
                foreach (var line in section.Split('\n'))
                {
                    var parts = line.Split(':', 2);
                    if (parts.Length == 2 && parts[0].Trim() == key &&
                        double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return n;
                }
                return null;
            }
            double? bpm = null;
            foreach (var line in (Clients.Beatmaps.OsuSection(text, "[TimingPoints]") ?? "").Split('\n'))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var beat) && beat > 0)
                {
                    bpm = 60000 / beat;
                    break;
                }
            }
            int circles = 0, sliders = 0;
            foreach (var line in (Clients.Beatmaps.OsuSection(text, "[HitObjects]") ?? "").Split('\n'))
            {
                var parts = line.Split(',');
                if (parts.Length < 4 || !int.TryParse(parts[3], out var type)) continue;
                if ((type & 1) != 0) circles++;
                if ((type & 2) != 0) sliders++;
            }
            double breaks = 0;
            foreach (var line in (Clients.Beatmaps.OsuSection(text, "[Events]") ?? "").Split('\n'))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length >= 3 && parts[0] is "2" or "Break" &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var start) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var end) && end > start)
                    breaks += end - start;
            }
            var od = Number(difficulty, "OverallDifficulty");
            return new(Number(difficulty, "CircleSize"), Number(difficulty, "ApproachRate") ?? od,
                od, Number(difficulty, "HPDrainRate"), bpm, (PlayTime.BeatmapLengthMs(text) - breaks) / 1000.0, circles, sliders);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed class Play(Row row, List<JsonElement> mods, Lazy<MapFacts?> facts)
    {
        public Row Row => row;
        public double Stars => row.Num("stars") ?? double.NaN;
        public double Accuracy => (row.Num("accuracy") ?? double.NaN) * 100;
        public double Combo => row.Num("max_combo") ?? 0;
        public double Miss => row.Num("miss") ?? 0;
        public double Length => Facts?.Length ?? double.NaN;
        public double Score => row.Num("classic_score") ?? 0;
        public double Mode => row.Num("mode") ?? -1;
        public MapFacts? Facts => facts.Value;
        public bool? Fc => Miss > 0 ? false : row.Num("beatmap_max_combo") is { } max && max > 0 ? Combo >= max : null;
        public bool Has(string mod) => mods.Any(m => Mods.Acronym(m) == mod);
        public bool Any(params string[] names) => names.Any(Has);
        public bool All(params string[] names) => names.All(Has);
        public bool Title(string value) => (row.Str("title") ?? "").Equals(value, StringComparison.OrdinalIgnoreCase);
        public bool Artist(string value) => (row.Str("artist") ?? "").Equals(value, StringComparison.OrdinalIgnoreCase);
        public bool Song(string artist, string title) => Artist(artist) && Title(title);
        public bool Version(string value) => (row.Str("version") ?? "").Equals(value, StringComparison.OrdinalIgnoreCase);
        public bool Fast => Any("DT", "NC");
        public bool Death => Any("SD", "PF");
        public bool PackMods(bool challenge)
        {
            string[] allowed = challenge ? ["HD", "HR", "DT", "NC", "FL", "SD", "PF", "CL", "SV2"]
                : ["HD", "HR", "DT", "NC", "FL", "SD", "PF", "EZ", "NF", "HT", "DC", "SO", "CL", "SV2"];
            return mods.All(m => Mods.Acronym(m) is { } a && allowed.Contains(a) && !Mods.IsCustomised(m));
        }
    }

    /// <summary>
    /// A single chronological pass supplies both pack completion dates and the secret rules.
    /// A Spotlight or multi-mode pack is completed in one mode, never by mixing modes.
    /// </summary>
    public static List<Medal> Compute(Database db, long profileId, double mode, Eligibility eligibility)
    {
        var definitions = Table.Where(d => d.Mode is null || d.Mode == mode).ToArray();
        var rows = db.Rows($"""
            SELECT s.played_at, s.mode, s.passed, s.mods_json, s.mods_ranked, s.accuracy, s.grade, s.max_combo,
                   s.count300, s.count100, s.count50, s.count_miss AS miss, s.stars,
                   s.beatmap_max_combo, COALESCE(s.beatmap_id, b.beatmap_id) AS map_id,
                   b.beatmapset_id, b.version, b.creator, b.osu_path, b.length_ms, b.ranked_at, b.mania_keys,
                   b.stars AS base_stars,
                   COALESCE(s.map_status, b.status) AS status,
                   {Eligibility.ScoreColumn(Eligibility.Vanilla with { Scoring = "classic" })} AS classic_score,
                   {Eligibility.PpColumn(Eligibility.Vanilla)} AS official_pp,
                   {Metadata.NameColumns}
              FROM scores s LEFT JOIN beatmaps b ON b.md5 = s.beatmap_md5
             WHERE s.profile_id = ? AND {Eligibility.VisibleSql()}
             ORDER BY s.played_at ASC, s.id ASC
            """, profileId);

        var earned = new Dictionary<string, Row>();
        var sets = new Dictionary<(int Mode, long Id, bool Challenge), Row>();
        var maps = new Dictionary<(int Mode, long Id), Row>();
        var facts = new Dictionary<string, MapFacts?>();
        var sRanks = new Dictionary<long, long>();
        var lowGrades = new Dictionary<(int Mode, long Map), long>();
        var attempts = new Dictionary<(int Mode, long Map), int>();
        var passedMaps = new HashSet<(int Mode, long Map)>();
        var lastActivity = new Dictionary<int, long>();
        var incomplete = rows.Count == 0 ? [] : db.Rows($"""
            SELECT s.mode, COALESCE(s.beatmap_id, b.beatmap_id) AS map_id, s.played_at
              FROM incomplete_plays s LEFT JOIN beatmaps b ON b.md5 = s.beatmap_md5
             WHERE s.profile_id = ? AND {Eligibility.IncompleteSql(eligibility)}
             ORDER BY s.played_at ASC, s.id ASC
            """, profileId);
        var nextAttempt = 0;
        var invisibleDiffs = new Dictionary<long, HashSet<long>>();
        var accuracies = new Dictionary<(int Mode, long Set, double Accuracy), long>();
        var keyCounts = new Dictionary<(long Set, int Keys), long>();
        var lastHybrid = new long[4];
        var artistRun = new HashSet<long>();
        string? runArtist = null;
        var mapperRun = new HashSet<long>();
        string? runMapper = null;
        var playedAshes = false;
        var modeCounts = new int[4];
        var history = new SecretHistory(db, profileId);
        Row? previous = null;
        foreach (var row in rows)
        {
            var m = (int)(row.Num("mode") ?? -1);
            if (m is < 0 or > 3) continue;
            modeCounts[m]++;
            var at = (long)(row.Num("played_at") ?? 0);
            var mapId = (long)(row.Num("map_id") ?? 0);
            var status = row.Num("status");
            var eligible = status is Status.Ranked or Status.Approved or Status.Qualified or Status.Loved &&
                row.Num("mods_ranked") != 0;
            while (nextAttempt < incomplete.Count && incomplete[nextAttempt].Num("played_at") <= at)
            {
                var attempt = incomplete[nextAttempt++];
                history.Incomplete(attempt);
                previous = null;
                artistRun.Clear();
                runArtist = null;
                mapperRun.Clear();
                runMapper = null;
                var am = (int)(attempt.Num("mode") ?? -1);
                var ai = (long)(attempt.Num("map_id") ?? 0);
                if (am is < 0 or > 3) continue;
                lastActivity[am] = (long)(attempt.Num("played_at") ?? 0);
                if (ai > 0) attempts[(am, ai)] = attempts.GetValueOrDefault((am, ai)) + 1;
            }
            var previousActivity = lastActivity.GetValueOrDefault(m);
            lastActivity[m] = at;
            var key = (m, mapId);
            foreach (var id in history.Observe(row)) Earn(id, row);
            var alreadyPassed = passedMaps.Contains(key);
            if (mapId > 0)
            {
                attempts[key] = attempts.GetValueOrDefault(key) + 1;
                if (row.Is1("passed")) passedMaps.Add(key);
            }
            if (eligible && row.Str("grade") == "D" && row.Num("classic_score") > 100000 && mapId > 0)
                lowGrades[key] = at;
            if (eligible && m == 0 && row.Is1("passed") && row.Str("grade") is "S" or "SH" or "SS" or "SSH" && mapId > 0)
            {
                sRanks[mapId] = at;
                foreach (var id in sRanks.Where(p => at - p.Value > 86400000).Select(p => p.Key).ToArray()) sRanks.Remove(id);
                if (sRanks.Count >= 5) Earn(15, row);
            }
            if (!row.Is1("passed"))
            {
                previous = row;
                artistRun.Clear(); runArtist = null;
                mapperRun.Clear(); runMapper = null;
                continue;
            }
            var mods = Mods.Parse(row.Str("mods_json"));
            if (mods is null)
            {
                previous = row;
                artistRun.Clear(); runArtist = null;
                mapperRun.Clear(); runMapper = null;
                continue;
            }
            MapFacts? Facts()
            {
                var path = row.Str("osu_path");
                if (string.IsNullOrEmpty(path)) return null;
                if (!facts.TryGetValue(path, out var value)) facts[path] = value = ReadFacts(path);
                return value;
            }
            var play = new Play(row, mods, new Lazy<MapFacts?>(Facts));
            if (row.Num("beatmapset_id") is { } setId && setId > 0)
            {
                if (play.PackMods(false)) sets.TryAdd((m, (long)setId, false), row);
                if (play.PackMods(true) && row.Num("official_pp") is not null && m == 0)
                    sets.TryAdd((m, (long)setId, true), row);
            }
            if (mapId > 0 && play.PackMods(true) && row.Num("official_pp") is not null &&
                row.Num("mods_ranked") != 0) maps.TryAdd((m, mapId), row);

            if (eligible)
            {
                if (mapId > 0 && !alreadyPassed && attempts.GetValueOrDefault(key) >= 100) Earn(272, row);
                if (previousActivity > 0 && at - previousActivity >= 14 * 86400000L) Earn(302, row);
                if (mapId > 0 && lowGrades.TryGetValue(key, out var lowAt) && at - lowAt <= 86400000 &&
                    row.Str("grade") is "A" or "S" or "SH" or "SS" or "SSH") Earn(16, row);
                var set = (long)(row.Num("beatmapset_id") ?? 0);
                if (set > 0 && mapId > 0 && row.Num("accuracy") is { } accuracy)
                {
                    if (m == 3 && accuracy >= 0.95 && row.Num("mania_keys") is > 0 and var keys &&
                        keys == Math.Truncate(keys))
                    {
                        var kc = (long)keys;
                        if (keyCounts.Any(k => k.Key.Set == set && k.Key.Keys != kc && k.Value != mapId)) Earn(331, row);
                        keyCounts.TryAdd((set, (int)kc), mapId);
                    }
                    var accuracyKey = (m, set, accuracy);
                    if (accuracies.TryGetValue(accuracyKey, out var other) && other != mapId &&
                        string.Equals(row.Str("artist"), "Zekk", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(row.Str("title"), "Duplication", StringComparison.OrdinalIgnoreCase)) Earn(274, row);
                    else accuracies.TryAdd(accuracyKey, mapId);
                    if (play.Song("Thank You Scientist", "Mr. Invisible") && play.Has("HD"))
                    {
                        if (!invisibleDiffs.TryGetValue(set, out var diffs)) invisibleDiffs[set] = diffs = [];
                        diffs.Add(mapId);
                        if (diffs.Count >= 5) Earn(271, row);
                    }
                }
                var artist = row.Str("artist");
                if (set > 0 && !string.IsNullOrEmpty(artist))
                {
                    if (!string.Equals(runArtist, artist, StringComparison.OrdinalIgnoreCase) || artistRun.Contains(set))
                    {
                        artistRun.Clear();
                        runArtist = artist;
                    }
                    artistRun.Add(set);
                    if (artistRun.Count >= 10) Earn(306, row);
                }
                else { artistRun.Clear(); runArtist = null; }
                var mapper = row.Str("creator");
                if (set > 0 && !string.IsNullOrEmpty(mapper))
                {
                    if (!string.Equals(runMapper, mapper, StringComparison.OrdinalIgnoreCase) || mapperRun.Contains(set))
                    {
                        mapperRun.Clear();
                        runMapper = mapper;
                    }
                    mapperRun.Add(set);
                    if (mapperRun.Count >= 10) Earn(304, row);
                }
                else { mapperRun.Clear(); runMapper = null; }
                lastHybrid[m] = set > 0 && row.Num("base_stars") >= 4 &&
                    row.Str("grade") is "A" or "S" or "SH" or "SS" or "SSH" ? set : 0;
                if (lastHybrid[0] > 0 && lastHybrid.All(s => s == lastHybrid[0])) Earn(332, row);
                if (playedAshes && play.Song("Panda Eyes & Teminite", "Immortal Flame (feat. Anna Yvette)")) Earn(317, row);
                if ((row.Str("title") ?? "").Contains("ashes", StringComparison.OrdinalIgnoreCase)) playedAshes = true;
                if (previous is not null && previous.Is1("passed") && previous.Num("mode") == m && previous.Num("accuracy") >= 0.999999 &&
                    !(Mods.Parse(previous.Str("mods_json")) ?? []).Any(x => Mods.Acronym(x) == "HR") &&
                    play.Has("HR") && play.Accuracy >= 99.9999 && play.Stars >= 4)
                {
                    var before = (Mods.Parse(previous.Str("mods_json")) ?? []).Select(Mods.Acronym)
                        .Where(a => a is not "CL" and not "TD").Order();
                    var after = mods.Select(Mods.Acronym).Where(a => a is not "HR" and not "CL" and not "TD").Order();
                    if (before.SequenceEqual(after)) Earn(320, row);
                }
                if (m == 3 && previous is not null && previous.Num("mode") == 3 && previous.Num("accuracy") >= 0.999999 &&
                    play.Accuracy < 100 && play.Score > previous.Num("classic_score")) Earn(329, row);
                if (previous is not null && play.Song("Alestorm", "Keelhauled") &&
                    string.Equals(previous.Str("title"), "Keelhauled", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(previous.Str("artist"), "Alestorm", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(previous.Str("creator"), "awp", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(row.Str("creator"), "Camo", StringComparison.OrdinalIgnoreCase)) Earn(300, row);
                foreach (var d in definitions)
                {
                    if (d.Packs.Length != 0 || earned.ContainsKey(d.Slug) || (d.Mode is { } only && only != m)) continue;
                    if (Secret(d.Id, d.Grouping == "Hush-Hush (Expert)", play, previous)) earned[d.Slug] = row;
                }
            }
            else
            {
                artistRun.Clear(); runArtist = null;
                mapperRun.Clear(); runMapper = null;
                lastHybrid[m] = 0;
            }
            previous = row;
        }
        if (modeCounts.All(n => n >= 5000) && rows.Count > 0)
        {
            // Find the play that completed the fourth mode's threshold.
            Array.Clear(modeCounts);
            foreach (var row in rows)
            {
                var m = (int)(row.Num("mode") ?? -1);
                if (m is >= 0 and <= 3) modeCounts[m]++;
                if (modeCounts.All(n => n >= 5000)) { Earn(45, row); break; }
            }
        }

        foreach (var d in definitions.Where(d => d.Packs.Length != 0))
        {
            Row? first = null;
            foreach (var pack in d.Packs)
            {
                var challenge = d.Grouping == "Beatmap Challenge Packs";
                Row? last = null;
                var complete = pack.Sets.Length > 0;
                foreach (var set in pack.Sets)
                {
                    Row? hit;
                    if (challenge)
                    {
                        if (!pack.Difficulties.TryGetValue(set.ToString(CultureInfo.InvariantCulture), out var map) ||
                            !maps.TryGetValue((pack.Mode, map), out hit)) { complete = false; break; }
                    }
                    else if (!sets.TryGetValue((pack.Mode, set, false), out hit)) { complete = false; break; }
                    if (last is null || hit.Num("played_at") > last.Num("played_at")) last = hit;
                }
                if (complete && last is not null && (first is null || last.Num("played_at") < first.Num("played_at"))) first = last;
            }
            if (first is not null) earned[d.Slug] = first;
        }

        return [.. definitions.Select(d =>
        {
            earned.TryGetValue(d.Slug, out var row);
            return new Medal
            {
                Slug = d.Slug, Name = d.Name, Description = d.Description, Icon = d.Icon,
                Family = d.Grouping.StartsWith("Hush", StringComparison.Ordinal) ? "secret" : "pack",
                Grouping = d.Grouping, Dated = true, AchievedAt = row?["played_at"],
                LocalRulesAvailable = !WithoutLocalRule.Contains(d.Id),
                EarnedOn = row is null ? null : Metadata.BeatmapNameOrNull(Metadata.Names(row)),
                EarnedOnOriginal = row is null ? null : Metadata.BeatmapNameOriginal(Metadata.Names(row)),
            };
        })];

        void Earn(int id, Row row)
        {
            var d = definitions.FirstOrDefault(d => d.Id == id);
            if (d is not null && (d.Mode is null || d.Mode == row.Num("mode"))) earned.TryAdd(d.Slug, row);
        }
    }

    /// <summary>
    /// Secret conditions are community findings. Missing facts never satisfy a condition.
    /// References include osu-echo's medal evaluator and the community's medal research.
    /// </summary>
    private static bool Secret(int id, bool expert, Play p, Row? previous)
    {
        if (p.Any("RX", "AP", "AT", "CN", "MC")) return false;
        if (expert && p.Any("EZ", "NF", "HT", "DC", "SO")) return false;
        var fc = p.Fc == true;
        var ss = p.Accuracy >= 99.9999;
        var noEasy = !p.Any("NF", "EZ");
        var f = new Lazy<MapFacts?>(() => p.Facts);
        bool Stats(double ar, double od, double hp) =>
            f.Value is { Ar: { } a, Od: { } o, Hp: { } h } && a >= ar && o >= od && h >= hp;
        bool Song(string artist, string title) => p.Song(artist, title);
        bool PreviousSameMap() => previous is not null &&
            p.Row.Num("map_id") is > 0 && p.Row.Num("map_id") == previous.Num("map_id");
        return id switch
        {
            6 => fc && Song("Chatmonchy", "Make Up! Make Up!"),
            17 => Song("Yoko Ishida", "paraparaMAX I") && p.Score > 3000000 && !p.Has("NF"),
            38 => p.Row.Str("grade") == "D" && p.Score > 100000 && !p.Any("HD", "HR", "DT", "NC", "FL", "EZ", "NF", "HT", "SD", "PF", "SO"),
            39 => p.Row.Num("status") == Status.Approved && p.Row.Str("grade") is "A" or "S" or "SH" or "SS" or "SSH",
            40 => fc && p.Accuracy < 85,
            41 => p.Score >= 100000 && p.Score == Math.Truncate(p.Score) &&
                p.Score.ToString("0", CultureInfo.InvariantCulture).Distinct().Count() == 1,
            44 => fc && p.Length >= 521,
            54 => p.Mode == 3 && p.Combo >= 100,
            132 => p.Length >= 420,
            133 => fc && p.Length >= 420,
            134 => p.Fast && !p.Has("NF") && p.Length / 1.5 >= 480,
            135 => p.All("HD", "FL") && f.Value?.Ar >= 8.5,
            136 => p.All("HD", "HT"),
            137 => (p.Has("NC") || p.Has("DT")) &&
                ((p.Row.Str("title") ?? "").Contains("nightcore", StringComparison.OrdinalIgnoreCase) ||
                 (p.Row.Str("artist") ?? "").Contains("nightcore", StringComparison.OrdinalIgnoreCase)),
            138 => fc && p.Has("NF"),
            139 => p.All("HD", "FL"),
            140 => fc && p.Death && p.Has("HR") && p.Stars >= 3,
            141 => p.Has("FL") && p.Combo < 200 && p.Row.Num("beatmap_max_combo") >= 200,
            142 => fc && p.Has("EZ") && p.Stars >= 4,
            143 => fc && p.Has("HR") && Stats(7.2, 7.2, 7.2),
            144 => p.Has("NC") && p.Has("FL"),
            145 or 146 => (id != 146 || fc) && p.Has("HR") && p.Fast && Stats(7.2, 7.2, 7.2) &&
                f.Value?.Bpm >= 160,
            147 => fc && p.All("HD", "NF"),
            148 => p.Miss == 1 && p.Row.Num("beatmap_max_combo") is > 0 and var max && p.Combo >= max - 1,
            149 => fc && p.All("EZ", "HD", "FL") && p.Stars >= 3,
            150 => fc && Song("ginkiha", "EOS"),
            151 => fc && ss && p.Stars >= 3 && p.Has("HT") && p.Death,
            152 => fc && p.Fast && p.Length > 0 && p.Length / 1.5 <= 30,
            153 => Song("LeaF", "Evanescent") && p.Has("HT"),
            154 => fc && Song("cYsmix", "House With Legs") && p.All("HD", "HR") && p.Fast,
            155 => Song("LeaF", "Evanescent") && p.Accuracy >= 90,
            156 => Song("Traktion", "The Near Distant Future") && p.Accuracy >= 85,
            157 => ss && fc && p.Stars >= 3 && p.Has("EZ") && p.Death,
            158 => fc && p.Has("HR") && f.Value?.Cs * 1.3 >= 7.8,
            159 => p.Row.Num("count300") is >= 15 and var n && n == p.Row.Num("count100") && n == p.Row.Num("count50"),
            160 => p.Stars >= 4 && p.Fast && p.Death,
            161 => p.Combo == 1337 && p.Stars >= 3.5 && Stats(8, 8, 0) && p.Row.Num("beatmap_max_combo") >= 1500,
            168 => p.Row.Num("count50") == 50,
            170 => fc && Song("cYsmix", "Classic Pursuit") && p.Fast && p.Stars >= 2.5,
            171 => Song("S3RL", "Pika Girl") && p.Accuracy >= 95 && p.Combo == 151,
            172 => fc && p.All("HD", "FL") && p.Stars >= 4,
            173 => Song("Helblinde", "The Solace of Oblivion") && p.Accuracy >= 70 && !p.Has("NF"),
            174 => Song("cYsmix", "Moonlight Sonata") && p.Stars >= 3 &&
                new[] { p.Has("HD"), p.Has("HR"), p.Fast, p.Has("FL") }.Count(b => b) >= 3,
            175 => Song("cYsmix", "Fright March") && p.Fast,
            176 => f.Value?.Bpm is { } bpm && (p.Combo == bpm || p.Combo == bpm / 2),
            177 => p.Accuracy < 65 && noEasy && p.Any("HD", "HR", "DT", "NC", "FL"),
            178 => p.Row.Str("grade") == "D" && p.Has("FL"),
            192 => Song("James Portland", "Sky") && p.Version("Master") && ss,
            193 => Song("Cranky", "T&J") && p.Accuracy >= 80 && noEasy,
            194 => Song("LukHash", "GLITCH") && p.Fast,
            195 => fc && Song("Culprate", "Relucent"),
            196 => p.All("HD", "FL") && p.Stars >= 4 && (p.Title("Phonetic") || p.Title("Journey")) && p.Artist("Left"),
            197 => p.Title("Silence") && p.Has("HD") && p.Stars >= 4,
            199 => fc && p.All("FL", "HT", "HD") && p.Stars >= 4 && p.Length / 0.75 >= 180 &&
                p.Row.Num("ranked_at") is > 0 and < 1325376000000,
            200 => Song("Cranky", "Hanaarashi") && p.Has("HD") && p.Stars >= 4,
            201 => (Song("Culprate", "Impulse") || Song("Au5", "Impulse")) && p.Accuracy >= 70,
            202 => Song("Function Phantom", "Variable") && p.Miss == 34,
            204 => p.Artist("sakuraburst") && p.Title("cherry blossoms explode across the dying horizon"),
            216 => Song("tieff", "Waterflow") && p.Fast && p.Accuracy >= 85,
            217 => fc && Song("onumi", "ARROGANCE") && p.All("HD", "FL") && p.Stars >= 3,
            218 => fc && p.Artist("The Flashbulb") && p.Stars >= 4,
            219 => fc && p.Title("Chandelier") && p.Stars >= 4,
            220 => Song("antiPLUR", "One Life Left to Live") && p.Death && p.Stars >= 4,
            221 => p.Artist("Camellia") && p.Title("Exit This Earth's Atomosphere") && p.Accuracy >= 70,
            222 => fc && p.Stars >= 5 && p.Row.Num("count300") is > 0 and var hits && hits % 20 == 0,
            223 => Song("The Flashbulb", "DIDJ PVC") && p.Version("EX III") && p.Accuracy >= 80 && p.All("EZ", "HT"),
            225 => p.Artist("a_hisa") && (p.Title("Alexithymia") || p.Title("Lupinus") || p.Title("Tokei no Heya to Seishin Sekai")) && p.Accuracy >= 90,
            268 => previous?.Num("length_ms") is >= 600000 && p.Length is > 0 and <= 60,
            269 => fc && p.Stars >= 3 && previous is not null && previous.Num("miss") == 0 &&
                previous.Num("max_combo") >= previous.Num("beatmap_max_combo") && previous.Num("stars") >= 3 && !PreviousSameMap(),
            273 => Song("Kola Kid", "timer") && DateTimeOffset.FromUnixTimeMilliseconds((long)(p.Row.Num("played_at") ?? 0)).UtcDateTime.Minute == 0,
            275 => Song("Carpool Tunnel", "Better Now") && PreviousSameMap() && p.Accuracy > (previous?.Num("accuracy") ?? 1) * 100,
            276 => fc && p.Stars >= 3 && f.Value is { Circles: > 0 } map && map.Circles == map.Sliders,
            277 => fc && p.Stars >= 4 && p.All("EZ", "FL", "HT", "HD"),
            278 => p.Artist("Lily") && p.Title("Scarlet Rose") && p.Has("EZ") && p.Accuracy >= 92,
            279 => Song("ARForest", "Regret") && p.Miss == 1 && p.Accuracy >= 99,
            280 => Song("Yooh", "RPG") && p.Version("Divinity") && p.Accuracy >= 92,
            281 => Song("meganeko", "Feral") && p.Version("Veracious") && p.Accuracy >= 98,
            285 => fc && p.Has("HT") && p.Stars >= 6,
            286 => Song("LeaF", "MEPHISTO") && p.Has("FL"),
            287 => p.Row.Str("artist") == "xi" && Math.Abs(p.Accuracy % 10 - 7.27) < 0.005,
            297 => p.Artist("Fleshgod Apocalypse") && (p.Title("The Deceit") || p.Title("The Violation")),
            298 => fc && p.Title("Ghost Assassin (Hourglass Bonusmix)") && p.Version("Lumiere") && p.Has("HD") && p.Death,
            301 => p.Stars >= 100,
            305 => fc && p.Artist("II-L") && p.Stars >= 6,
            319 => !string.IsNullOrEmpty(p.Row.Str("artist")) &&
                string.Equals(p.Row.Str("artist"), p.Row.Str("creator"), StringComparison.OrdinalIgnoreCase),
            318 => Song("Camellia vs Akira Complex", "Reality Distortion") && p.Row.Str("creator") == "rrtyui",
            321 => Song("KNOWER", "Time Traveler") && p.Accuracy >= 75,
            322 => Song("aran", "Graces of Heaven") && p.Accuracy >= 72,
            324 => Song("Kikuo", "Sight, Noise, Life and the Earth"),
            327 => Song("BilliumMoto", "1xMISS") && p.Miss == 1 && p.Row.Num("count100") == 0,
            333 => p.Title("Ice Angel") && p.Artist("Yooh") && p.Stars >= 5 && p.Miss == 1 &&
                p.Row.Num("beatmap_max_combo") is > 0 and var total && p.Combo >= total - 1,
            347 => p.Title("Perfect Metal"),
            352 => fc && Stats(10, 10, 10),
            _ => false,
        };
    }
}
