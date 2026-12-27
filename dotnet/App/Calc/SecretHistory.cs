using System.Text.Json;
using OsuLocalProfiles.Db;
using OsuLocalProfiles.Settings;

namespace OsuLocalProfiles.Calc;

internal static partial class ExtraMedals
{
    /// <summary>
    /// History-dependent rules from Osekai's medal research. Only visible scores and counted
    /// incomplete attempts are observed. Missing attempts cannot be inferred.
    /// </summary>
    private sealed class SecretHistory
    {
        private const long Day = 86_400_000;
        // https://inex.osekai.net/medals/AHAHAHAHA and the linked beatmaps on Osekai.
        private static readonly HashSet<long> AhaSets = [744593, 959688, 935098, 1016769];
        private static readonly HashSet<long> IronMaps = [2719462, 3333745, 3890723];
        private static readonly HashSet<long> ChristmasSets =
            [1292185, 1037352, 547772, 1320298, 882106, 706762, 548096, 1078322];
        private readonly Dictionary<long, Row> aha = [];
        private readonly Dictionary<long, Row> iron = [];
        private readonly Dictionary<(int Mode, int Season, long Set), Row> christmas = [];
        private readonly Dictionary<(int Mode, long Map), Queue<long>> retries = [];
        private readonly Dictionary<(int Mode, long Map), (long LastAt, Row? Top)> tops = [];
        private readonly List<(long At, long Map)> stargazer = [];
        private readonly Dictionary<int, object?> paired = [];
        private readonly HashSet<long> mappedSets = [];
        private readonly Dictionary<long, (string? Creator, long UserId)> hosts = [];
        private readonly Dictionary<string, long> guestMaps = new(StringComparer.OrdinalIgnoreCase);
        private readonly Database db;
        private readonly long userId;
        private readonly string username;
        private int internStep;
        private long internMap;
        private int pioneerStep;
        private int persistenceCount;

        public SecretHistory(Database db, long profileId)
        {
            this.db = db;
            var settings = SettingsStore.Get(db, profileId);
            userId = settings.LinkedUserId;
            username = settings.LinkedUsername;
            if (userId > 0)
            {
                foreach (var r in db.Rows("""
                    SELECT m.beatmapset_id FROM mapped_beatmapsets m
                    JOIN mapped_beatmapsets_fetched f ON f.profile_id = m.profile_id
                    WHERE m.profile_id = ? AND f.user_id = ? AND m.kind IN ('ranked', 'loved')
                    """, profileId, userId))
                    if (r.Long("beatmapset_id") is { } id) mappedSets.Add(id);
            }
            var imported = Medals.ImportedMedals(db, profileId);
            foreach (var d in Table.Where(d => d.Id is 357 or 358))
                if (imported.TryGetValue(d.Slug, out var at) && at is not null) paired[d.Id] = at;
        }

        private (string? Creator, long UserId) Host(long set)
        {
            if (set <= 0) return (null, 0);
            if (hosts.TryGetValue(set, out var host)) return host;
            var raw = db.FirstRow("SELECT data FROM beatmapset_details WHERE beatmapset_id = ?", set)?.Str("data");
            if (raw is not null && JsonText.TryParse(raw, out var json))
            {
                var name = Js.Get(json, "creator");
                var id = Js.Get(json, "userId");
                host = (name is { ValueKind: JsonValueKind.String } n ? n.GetString() : null,
                    id is { ValueKind: JsonValueKind.Number } i && i.TryGetInt64(out var number) ? number : 0);
            }
            hosts[set] = host;
            return host;
        }

        public void Incomplete(Row attempt)
        {
            internStep = pioneerStep = 0;
            var mode = (int)(attempt.Num("mode") ?? -1);
            var map = (long)(attempt.Num("map_id") ?? 0);
            if (map > 0 && tops.TryGetValue((mode, map), out var top))
                tops[(mode, map)] = ((long)(attempt.Num("played_at") ?? 0), top.Top);
        }

        public IEnumerable<int> Observe(Row row)
        {
            var result = new List<int>();
            var mode = (int)(row.Num("mode") ?? -1);
            var map = (long)(row.Num("map_id") ?? 0);
            var set = (long)(row.Num("beatmapset_id") ?? 0);
            var at = (long)(row.Num("played_at") ?? 0);
            var passed = row.Is1("passed");
            var mods = Mods.Parse(row.Str("mods_json"));
            bool Has(string a) => mods?.Any(m => Mods.Acronym(m) == a) == true;
            bool Song(string artist, string title) =>
                string.Equals(row.Str("artist"), artist, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(row.Str("title"), title, StringComparison.OrdinalIgnoreCase);
            var manual = mods is not null && !new[] { "RX", "AP", "AT", "CN", "MC" }.Any(Has);
            var hard = !new[] { "EZ", "NF", "HT", "DC", "SO" }.Any(Has);
            var status = row.Num("status");
            var eligible = manual && status is Status.Ranked or Status.Approved or Status.Qualified or Status.Loved;
            var combo = row.Num("max_combo") ?? 0;
            var acc = row.Num("accuracy") ?? double.NaN;
            var fc = row.Num("miss") == 0 && row.Num("beatmap_max_combo") is > 0 and var maxCombo && combo >= maxCombo;
            var pfc = fc && acc >= 0.999999;

            var mapper = row.Str("creator");
            if (eligible && !Has("NF") && map > 0 && !string.IsNullOrEmpty(mapper))
            {
                if (passed && guestMaps.TryGetValue(mapper, out var guest) && guest != map) result.Add(303);
                var host = Host(set);
                if (!string.IsNullOrEmpty(host.Creator) &&
                    !string.Equals(mapper, host.Creator, StringComparison.OrdinalIgnoreCase))
                    guestMaps.TryAdd(mapper, map);
            }

            if (eligible && map > 0)
            {
                var key = (mode, map);
                if (!retries.TryGetValue(key, out var q)) retries[key] = q = new();
                while (q.Count > 0 && at - q.Peek() > Day) q.Dequeue();
                if (passed && q.Count >= 100) result.Add(43);
                if (!passed && row.Num("classic_score") >= 10000) q.Enqueue(at);
            }
            if (eligible && Song("Thaehan", "Never Give Up"))
            {
                if (!passed && row.Num("classic_score") >= 10000) persistenceCount++;
                if (passed && persistenceCount >= 5) result.Add(270);
            }

            // Internment requires three consecutive plays of the same difficulty.
            int[]? combos = map switch { 3022086 => [255, 104, 108], 4052455 => [243, 76, 133], _ => null };
            if (mode == 0 && eligible && combos is not null)
            {
                if (internStep > 0 && internMap != map) internStep = 0;
                if (combo == combos[internStep] && (internStep < 2 || passed && hard))
                {
                    internMap = map;
                    if (++internStep == 3) { result.Add(323); internStep = 0; }
                }
                else { internStep = combo == combos[0] ? 1 : 0; internMap = map; }
            }
            else internStep = 0;

            int digit = double.IsFinite(acc) ? (int)Math.Round(acc * 10000, MidpointRounding.AwayFromZero) % 100 : -1;
            if (eligible && passed)
            {
                bool pioneerFirst = Song("II-L feat. amelie xoxo", "THE EARTH") && digit == 12;
                bool pioneerSecond = string.Equals(row.Str("artist"), "Camellia", StringComparison.OrdinalIgnoreCase) &&
                    (row.Str("title") ?? "").StartsWith("Exit This Earth's Atomosphere", StringComparison.OrdinalIgnoreCase) && digit == 4;
                bool pioneerThird = Song("False Noise", "Space Angel") && digit == 61;
                if (hard && pioneerStep == 2 && pioneerThird) result.Add(342);
                pioneerStep = hard ? pioneerStep == 1 && pioneerSecond ? 2 : pioneerFirst ? 1 : 0 : 0;

                if (hard && mode == 0 && AhaSets.Contains(set))
                {
                    aha.TryAdd(set, row);
                    if (aha.Count == AhaSets.Count) result.Add(224);
                }
                if (hard && mode == 0 && IronMaps.Contains(map))
                {
                    iron.TryAdd(map, row);
                    if (iron.Count == IronMaps.Count) result.Add(307);
                }
                if (mode == 0 && ChristmasSets.Contains(set) && at > 0)
                {
                    var date = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime;
                    int season = date.Month == 12 && date.Day >= 19 ? date.Year :
                        date.Month == 1 && date.Day <= 6 ? date.Year - 1 : 0;
                    if (season > 0)
                    {
                        christmas.TryAdd((mode, season, set), row);
                        if (ChristmasSets.All(s => christmas.ContainsKey((mode, season, s)))) result.Add(326);
                    }
                }
                if (userId > 0 && combo == (userId % 1000 == 0 ? 1000 : userId % 1000)) result.Add(328);
                if (hard && status is Status.Ranked or Status.Qualified or Status.Loved &&
                    (mappedSets.Contains(set) || userId > 0 && Host(set).UserId == userId || !string.IsNullOrEmpty(username) &&
                     string.Equals(username, row.Str("creator"), StringComparison.OrdinalIgnoreCase))) result.Add(299);
                if (hard && mode == 0 && acc >= .95 &&
                    (Song("Shawn Wasabi + YDG feat. YUNG GEMMY", "Burnt Rice (Aiobahn & Jh-Anu Remix)") || set == 519256))
                    result.Add(343);
                if (hard && mode == 0 && acc >= .95 && Has("ST") && Song("Halozy", "Kikoku Doukoku Jigokuraku")) result.Add(345);
                if (Has("AC") && AccuracyTarget(mods!) is { } target && Math.Abs(acc - target) < 0.0000001) result.Add(346);
                if (mods!.Select(Mods.Acronym).Where(a => !string.IsNullOrEmpty(a)).Distinct().Count() >= 15) result.Add(349);
                if (mode == 2 && Has("FF") && Song("Xyris", "Nefelibata")) result.Add(351);

                if (hard && mode == 1 && pfc && map > 0 && Song("Tenchio", "3 day observer"))
                {
                    bool done = stargazer.Any(b => b.Map != map && at - b.At > Day &&
                        DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime.Date -
                        DateTimeOffset.FromUnixTimeMilliseconds(b.At).UtcDateTime.Date == TimeSpan.FromDays(1) &&
                        stargazer.Any(a => a.Map != map && a.Map != b.Map && b.At - a.At > Day &&
                            DateTimeOffset.FromUnixTimeMilliseconds(b.At).UtcDateTime.Date -
                            DateTimeOffset.FromUnixTimeMilliseconds(a.At).UtcDateTime.Date == TimeSpan.FromDays(1)));
                    if (done) result.Add(344);
                    stargazer.RemoveAll(p => at - p.At > 3 * Day);
                    stargazer.Add((at, map));
                }

                foreach (var (id, other, song) in new[]
                {
                    (357, 358, Song("Sad Keyboard Guy & Gardens", "Waking Shadows feat. eili")),
                    (358, 357, Song("Imy feat. Natsume Itsuki", "Lies playing Truth")),
                })
                {
                    bool reflected = paired.TryGetValue(other, out var otherAt) && Convert.ToDouble(otherAt) <= at;
                    if (hard && mode == 0 && song && (Has("HR") || Has("MR")) == reflected)
                    {
                        result.Add(id);
                        if (!paired.TryGetValue(id, out var old) || Convert.ToDouble(old) > at) paired[id] = at;
                    }
                }
            }
            else pioneerStep = 0;

            if (map > 0)
            {
                var key = (mode, map);
                if (eligible && passed && hard && pfc && row.Num("stars") >= 4 &&
                    tops.TryGetValue(key, out var prior) && at - prior.LastAt >= Day &&
                    prior.Top is { } top && top.Num("accuracy") >= .999999 &&
                    at - top.Num("played_at") >= 365 * Day &&
                    top.Num("miss") == 0 && top.Num("max_combo") >= top.Num("beatmap_max_combo") &&
                    SameMods(top.Str("mods_json"), row.Str("mods_json"))) result.Add(334);
                tops.TryGetValue(key, out var previous);
                var best = previous.Top;
                if (passed && (best is null || row.Num("classic_score") > best.Num("classic_score"))) best = row;
                tops[key] = (at, best);
            }
            return result;
        }

        private static double? AccuracyTarget(List<JsonElement> mods)
        {
            var ac = mods.FirstOrDefault(m => Mods.Acronym(m) == "AC");
            if (ac.ValueKind != JsonValueKind.Object) return null;
            if (!ac.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object ||
                !settings.TryGetProperty("minimum_accuracy", out var value)) return .9;
            return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && n is >= .6 and <= .999 ? n : null;
        }

        private static bool SameMods(string? a, string? b) =>
            a is not null && b is not null && a == b;
    }
}
