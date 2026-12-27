using System.Text.Json;
using OsuLocalProfiles.Db;
using OsuLocalProfiles.Settings;

namespace OsuLocalProfiles.Calc;

internal static partial class ExtraMedals
{
    /// <summary>
    /// The Hush-Hush medals decided by more than one play, by who the player is, or by a mod osu!
    /// gives no pp for. Only visible scores and counted incomplete attempts are seen; an attempt the
    /// app never saw can't be inferred. Rules and beatmaps from Osekai (https://inex.osekai.net/medals).
    /// </summary>
    private sealed class SecretHistory
    {
        private static readonly HashSet<long> AhaSets = [744593, 959688, 935098, 1016769];
        private static readonly HashSet<long> IronMaps = [2719462, 3333745, 3890723];
        private static readonly HashSet<long> ChristmasSets =
            [1292185, 1037352, 547772, 1320298, 882106, 706762, 548096, 1078322];

        /// <summary>UNDEAD CORPORATION - Frozen, from Collab Advanced up: every difficulty but Easy and Normal.</summary>
        private static readonly HashSet<long> FrozenMaps = [2635971, 2635979, 2635981, 2635986, 2636049, 2654458];

        private readonly HashSet<long> aha = [];
        private readonly HashSet<long> iron = [];
        private readonly Dictionary<int, HashSet<long>> christmas = [];
        private readonly Dictionary<(int Mode, long Map), Queue<long>> retries = [];
        private readonly Dictionary<(int Mode, long Map), (long LastAt, Play? Top)> tops = [];
        private readonly List<(long At, long Map)> stargazer = [];
        private readonly Dictionary<int, long> paired = [];
        private readonly HashSet<long> mappedSets = [];
        private readonly HashSet<long> detailed;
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
            detailed = [.. db.Rows("SELECT beatmapset_id FROM beatmapset_details").Select(r => r.Long("beatmapset_id")).OfType<long>()];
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
            foreach (var id in new[] { 357, 358 })
                if (imported.TryGetValue(ById[id].Slug, out var at) && at is not null) paired[id] = Convert.ToInt64(at);
        }

        /// <summary>Who uploaded a beatmapset, when its details are kept: nobody otherwise.</summary>
        private (string? Creator, long UserId) Host(long set)
        {
            if (!detailed.Contains(set)) return (null, 0);
            if (hosts.TryGetValue(set, out var host)) return host;
            var raw = db.FirstRow("SELECT data FROM beatmapset_details WHERE beatmapset_id = ?", set)?.Str("data");
            if (raw is not null && JsonText.TryParse(raw, out var json))
            {
                host = (Js.IsString(Js.Get(json, "creator"), out var name) ? name : null,
                    Js.Get(json, "userId") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt64(out var number) ? number : 0);
            }
            return hosts[set] = host;
        }

        public void Incomplete(Row attempt)
        {
            internStep = pioneerStep = 0;
            var key = ((int)(attempt.Num("mode") ?? -1), (long)(attempt.Num("map_id") ?? 0));
            if (tops.TryGetValue(key, out var top)) tops[key] = ((long)(attempt.Num("played_at") ?? 0), top.Top);
        }

        /// <summary>The medals this play finishes, by id.</summary>
        public List<int> Observe(Play p)
        {
            var result = new List<int>();
            var eligible = p.Readable && p.Manual && p.MapRanked;
            var hard = !p.Reduced;
            var key = (p.Mode, p.Map);

            if (eligible && !p.Has("NF") && p.Map > 0 && p.Creator != "")
            {
                if (p.Passed && guestMaps.TryGetValue(p.Creator, out var guest) && guest != p.Map) result.Add(303);
                if (Host(p.Set).Creator is { Length: > 0 } host && !Same(p.Creator, host)) guestMaps.TryAdd(p.Creator, p.Map);
            }

            if (eligible && p.Map > 0)
            {
                if (!retries.TryGetValue(key, out var q)) retries[key] = q = new();
                while (q.Count > 0 && p.At - q.Peek() > Day) q.Dequeue();
                if (p.Passed && q.Count >= 100) result.Add(43);
                if (!p.Passed && p.Score >= 10000) q.Enqueue(p.At);
            }
            if (eligible && p.Song("Thaehan", "Never Give Up"))
            {
                if (!p.Passed && p.Score >= 10000) persistenceCount++;
                if (p.Passed && persistenceCount >= 5) result.Add(270);
            }

            // Frums - theyaremanycolors: three plays in a row on one difficulty.
            int[]? combos = p.Map switch { 3022086 => [255, 104, 108], 4052455 => [243, 76, 133], _ => null };
            if (p.Mode == 0 && eligible && combos is not null)
            {
                if (internMap != p.Map) internStep = 0;
                internMap = p.Map;
                if (p.Combo == combos[internStep] && (internStep < 2 || (p.Passed && hard)))
                {
                    if (++internStep == 3) { result.Add(323); internStep = 0; }
                }
                else internStep = p.Combo == combos[0] ? 1 : 0;
            }
            else internStep = 0;

            if (eligible && p.Passed) Passed(p, hard, result);
            else pioneerStep = 0;

            if (p.Map > 0)
            {
                tops.TryGetValue(key, out var before);
                if (eligible && p.Passed && hard && p.Fc == true && p.Stars >= 4 && p.At - before.LastAt >= Day &&
                    before.Top is { Fc: true } top && p.At - top.At >= 365 * Day &&
                    top.Row.Str("mods_json") == p.Row.Str("mods_json")) result.Add(334);
                tops[key] = (p.At, p.Passed && (before.Top is null || p.Score > before.Top.Score) ? p : before.Top);
            }
            return result;
        }

        private void Passed(Play p, bool hard, List<int> result)
        {
            // THE EARTH, Exit This Earth's Atomosphere, Space Angel: accuracies ending in 12, 04 and 61.
            var digits = double.IsFinite(p.Accuracy) ? (int)Math.Round(p.Accuracy * 100, MidpointRounding.AwayFromZero) % 100 : -1;
            if (hard && pioneerStep == 2 && p.Song("False Noise", "Space Angel") && digits == 61) result.Add(342);
            pioneerStep = !hard ? 0
                : pioneerStep == 1 && digits == 4 && p.Artist("Camellia") && p.TitleText.StartsWith("Exit This Earth's Atomosphere", StringComparison.OrdinalIgnoreCase) ? 2
                : digits == 12 && p.Song("II-L feat. amelie xoxo", "THE EARTH") ? 1
                : 0;

            if (p.Mode == 0)
            {
                if (hard && AhaSets.Contains(p.Set) && aha.Add(p.Set) && aha.Count == AhaSets.Count) result.Add(224);
                if (hard && IronMaps.Contains(p.Map) && iron.Add(p.Map) && iron.Count == IronMaps.Count) result.Add(307);
                if (ChristmasSets.Contains(p.Set) && Season(p.At) is > 0 and var season)
                {
                    if (!christmas.TryGetValue(season, out var done)) christmas[season] = done = [];
                    if (done.Add(p.Set) && done.Count == ChristmasSets.Count) result.Add(326);
                }
                if (hard && p.Accuracy >= 95 && p.Song("Shawn Wasabi + YDG feat. YUNG GEMMY", "Burnt Rice (Aiobahn & Jh-Anu Remix)")) result.Add(343);
                if (hard && p.Accuracy >= 95 && p.Has("ST") && p.Song("Halozy", "Kikoku Doukoku Jigokuraku")) result.Add(345);
                if (hard && p.Fc == true && p.Has("FR") && FrozenMaps.Contains(p.Map)) result.Add(347);
                if (hard && p.BaseStars >= 4 && AboveTen(p)) result.Add(352);
                foreach (var (id, other, song) in new[]
                {
                    (357, 358, p.Song("Sad Keyboard Guy & Gardens", "Waking Shadows feat. eili")),
                    (358, 357, p.Song("Imy feat. Natsume Itsuki", "Lies playing Truth")),
                })
                {
                    if (!hard || !song) continue;
                    var reflected = paired.TryGetValue(other, out var otherAt) && otherAt <= p.At;
                    if ((p.Has("HR") || p.Has("MR")) != reflected) continue;
                    result.Add(id);
                    if (!paired.TryGetValue(id, out var old) || old > p.At) paired[id] = p.At;
                }
            }
            if (p.Mode == 1 && hard && p.Fc == true && p.Map > 0 && p.Song("Tenchio", "3 day observer"))
            {
                bool NextDay(long from, long to) => to - from > Day && UtcDate(to) - UtcDate(from) == TimeSpan.FromDays(1);
                if (stargazer.Any(b => b.Map != p.Map && NextDay(b.At, p.At) &&
                        stargazer.Any(a => a.Map != p.Map && a.Map != b.Map && NextDay(a.At, b.At)))) result.Add(344);
                stargazer.RemoveAll(s => p.At - s.At > 3 * Day);
                stargazer.Add((p.At, p.Map));
            }
            if (p.Mode == 2 && p.Has("FF") && p.Song("Xyris", "Nefelibata")) result.Add(351);

            if (userId > 0 && p.Combo == (userId % 1000 == 0 ? 1000 : userId % 1000)) result.Add(328);
            if (hard && p.Status is Calc.Status.Ranked or Calc.Status.Approved or Calc.Status.Qualified or Calc.Status.Loved &&
                (mappedSets.Contains(p.Set) || (userId > 0 && Host(p.Set).UserId == userId) ||
                 (!string.IsNullOrEmpty(username) && Same(p.Creator, username)))) result.Add(299);
            if (p.Has("AC") && AccuracyTarget(p.Mods.List) is { } target && Math.Abs(p.Accuracy / 100 - target) < 0.0000001) result.Add(346);
            if (p.Mods.Acronyms.Length >= 15) result.Add(349);
        }

        /// <summary>The year whose December a play's festive season started in, or 0 outside one.</summary>
        private static int Season(long at)
        {
            var date = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime;
            return date is { Month: 12, Day: >= 19 } ? date.Year : date is { Month: 1, Day: <= 6 } ? date.Year - 1 : 0;
        }

        private static DateTime UtcDate(long at) => DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime.Date;

        /// <summary>Difficulty Adjust with something set above 10, and nothing below the map's own.</summary>
        private static bool AboveTen(Play p)
        {
            if (!p.Has("DA")) return false;
            var settings = Js.Get(p.Mods.List.First(m => Calc.Mods.Acronym(m) == "DA"), "settings");
            var above = false;
            foreach (var (key, own) in new (string, Func<MapFacts, double?>)[]
            {
                ("circle_size", f => f.Cs), ("approach_rate", f => f.Ar), ("overall_difficulty", f => f.Od), ("drain_rate", f => f.Hp),
            })
            {
                if (Js.Get(settings, key) is not { ValueKind: JsonValueKind.Number } set) continue;
                if (p.Facts is not { } facts || own(facts) is not { } original || Js.NumberOf(set) < original) return false;
                above |= Js.NumberOf(set) > 10;
            }
            return above;
        }

        /// <summary>The accuracy Accuracy Challenge asks for; lazer writes no setting for its default of 90%.</summary>
        private static double? AccuracyTarget(List<JsonElement> mods)
        {
            var set = Js.Get(Js.Get(mods.First(m => Calc.Mods.Acronym(m) == "AC"), "settings"), "minimum_accuracy");
            return set is null ? .9 : set is { ValueKind: JsonValueKind.Number } n && Js.NumberOf(n) is >= .6 and <= .999 and var target ? target : null;
        }
    }
}
