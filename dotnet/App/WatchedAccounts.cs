using System.Collections.Concurrent;
using System.Text.Json;
using OsuLocalProfiles.Clients;
using OsuLocalProfiles.Db;

namespace OsuLocalProfiles;

/// <summary>An osu! account being watched, as the Profiles list shows it.</summary>
internal sealed record WatchedEntry(long UserId, string Username, string? Country, string? AvatarUrl, double? ReadAt);

/// <summary>
/// Watch profiles (roadmap 5.89): osu! accounts shown as osu! has them, read only. They are not rows
/// in <c>profiles</c>, so nothing that writes to a profile, tracks a play, or adds profiles together
/// can reach one, and the profile being recorded to stays the same while one is on screen.
///
/// osu! is asked only when one is opened with a copy over <see cref="MaxAgeMs"/> old, or on Refresh;
/// never in the background.
/// </summary>
internal sealed class WatchedAccounts(Database db, OsuWeb osu)
{
    public const double MaxAgeMs = 60 * 60 * 1000;

    /// <summary>The shape of a kept page. One kept by an app that drew another is read again.</summary>
    private const int Shape = 1;

    /// <summary>The reads under way, by account and ruleset, so two tabs opening one make one.</summary>
    private readonly ConcurrentDictionary<(long, int), Lazy<Task>> reading = new();

    public List<WatchedEntry> List() => db.All("""
        SELECT a.user_id, a.username, a.account, (SELECT MAX(read_at) FROM watched_pages p WHERE p.user_id = a.user_id) AS read_at
          FROM watched_accounts a ORDER BY a.added_at, a.user_id
        """, r =>
    {
        var account = JsonText.TryParse(r.Text("account"), out var json) ? json : default;
        string? Text(string key) => Js.IsString(Js.Get(account, key), out var value) ? value : null;
        var readAt = r.GetOrdinal("read_at");
        return new WatchedEntry(r.Long("user_id"), r.Text("username"), Text("countryCode"), Text("avatarUrl"), r.IsDBNull(readAt) ? null : r.GetDouble(readAt));
    });

    public WatchedEntry? Get(long userId) => List().Find(a => a.UserId == userId);

    public OsuWebUser? Account(long userId) =>
        db.Get("SELECT account FROM watched_accounts WHERE user_id = ?", r => r.GetString(0), userId) is { } json
            ? JsonSerializer.Deserialize<OsuWebUser>(json, JsonText.Options)
            : null;

    /// <summary>Look an account up on osu! and keep it. One already watched is left where it is in the list.</summary>
    public async Task<WatchedEntry> Add(string query)
    {
        var user = await osu.LookupUser(query);
        SaveAccount(user, add: true);
        return Get((long)user.Id)!;
    }

    public bool Remove(long userId) => db.Serialized(() => db.Run("DELETE FROM watched_accounts WHERE user_id = ?", userId)) > 0;

    /// <summary>The page as last read, with when; null until it has been.</summary>
    public (JsonElement Page, double ReadAt)? Page(long userId, int mode) =>
        db.Get("SELECT page, read_at FROM watched_pages WHERE user_id = ? AND mode = ? AND shape = ?",
            r => ((JsonElement, double)?)(JsonText.TryParse(r.GetString(0), out var page) ? page : default, r.GetDouble(1)), userId, mode, Shape)
        is { Item1.ValueKind: JsonValueKind.Object } kept ? kept : null;

    /// <summary>Read the account again if its copy is old enough, or whatever its age when asked. Whether osu! was asked.</summary>
    public async Task<bool> Refresh(long userId, int mode, bool force)
    {
        if (!force && Page(userId, mode) is { } kept && Js.Now() - kept.ReadAt < MaxAgeMs) return false;
        var key = (userId, mode);
        var read = reading.GetOrAdd(key, _ => new Lazy<Task>(() => Read(userId, mode)));
        try
        {
            await read.Value;
        }
        finally
        {
            reading.TryRemove(new KeyValuePair<(long, int), Lazy<Task>>(key, read));
        }
        return true;
    }

    private async Task Read(long userId, int mode)
    {
        var read = await osu.FetchAccount(userId, mode);
        var page = JsonText.Stringify(read.Page);
        db.Serialized(() =>
        {
            // Removed while it was being read: nothing to keep it for.
            if (!db.Exists("SELECT 1 AS hit FROM watched_accounts WHERE user_id = ?", userId)) return 0;
            SaveAccount(read.User, add: false);
            return db.Run("""
                INSERT INTO watched_pages (user_id, mode, shape, page, read_at) VALUES (?, ?, ?, ?, ?)
                ON CONFLICT(user_id, mode) DO UPDATE SET shape = excluded.shape, page = excluded.page, read_at = excluded.read_at
                """, userId, mode, Shape, page, Js.Now());
        });
    }

    private void SaveAccount(OsuWebUser user, bool add) => db.Serialized(() =>
    {
        // Medals are on each page; the account is who it is.
        var account = JsonText.Stringify(user with { Medals = [] });
        return add
            ? db.Run("""
                INSERT INTO watched_accounts (user_id, username, account, added_at) VALUES (?, ?, ?, ?)
                ON CONFLICT(user_id) DO UPDATE SET username = excluded.username, account = excluded.account
                """, (long)user.Id, user.Username, account, Js.Now())
            : db.Run("UPDATE watched_accounts SET username = ?, account = ? WHERE user_id = ?", user.Username, account, (long)user.Id);
    });
}
