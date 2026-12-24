using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using OsuLocalProfiles.Clients;
using OsuLocalProfiles.Settings;

namespace OsuLocalProfiles.Http;

/// <summary>
/// <c>/api/watch</c>: the osu! accounts being watched (<see cref="WatchedAccounts"/>). Under
/// <c>/api/watch/&lt;id&gt;/</c> an account answers <c>state</c> and <c>profile</c> as the app answers
/// them for a profile, which is what <c>?watch=&lt;id&gt;</c> on the page reads in their place
/// (web/js/static-mode.js).
/// </summary>
internal static partial class Server
{
    [GeneratedRegex(@"^/api/watch/(\d{1,15})/(state|profile|refresh)\z")]
    private static partial Regex WatchRoute();

    private static async Task<bool> Watch(HttpContext context, ServerOptions opts, long recording)
    {
        var pathname = context.Request.Path.Value ?? "/";
        if (pathname != "/api/watch" && !pathname.StartsWith("/api/watch/", StringComparison.Ordinal)) return false;
        var watched = opts.Watched!;
        var method = context.Request.Method;

        // Another website's page must not have the app look accounts up, or forget one.
        if (method != "GET" && !FromOwnPage(context))
        {
            await Json(context, new { error = "only this app's own page can do that" }, 403);
            return true;
        }

        if (pathname == "/api/watch")
        {
            if (method == "GET")
            {
                await Json(context, new { accounts = watched.List() });
                return true;
            }
            if (await ReadJsonBody(context) is not { } body) return true;
            switch (Str(body, "action"))
            {
                case "add":
                    try
                    {
                        var account = await watched.Add(Str(body, "query"));
                        await Json(context, new { ok = true, account, accounts = watched.List() });
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        await Json(context, new { error = e.Message }, 400);
                    }
                    return true;
                case "remove":
                    var gone = Num(body, "userId") is var id && double.IsFinite(id) && watched.Remove((long)id);
                    await Json(context, new { ok = gone, accounts = watched.List() });
                    return true;
                default:
                    await Json(context, new { error = "unknown action" }, 400);
                    return true;
            }
        }

        var route = WatchRoute().Match(pathname);
        var userId = route.Success ? long.Parse(route.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        if (!route.Success || watched.Account(userId) is not { } user)
        {
            await Json(context, new { error = "that account isn't being watched" }, 404);
            return true;
        }
        var asked = ProfileApi.Mode(context.Request);
        var mode = asked is 1 or 2 or 3 ? (int)asked : 0;
        switch (route.Groups[2].Value)
        {
            case "refresh" when method == "POST":
                try
                {
                    await Json(context, new { ok = true, fetched = await watched.Refresh(userId, mode, context.Request.Query["force"] == "1") });
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    await Json(context, new { error = e.Message }, 502);
                }
                return true;
            case "profile":
                await Json(context, WatchedPage(watched, user, mode));
                return true;
            case "state":
                await Json(context, WatchedState(opts, recording, user));
                return true;
            default:
                await Json(context, new { error = "unknown action" }, 400);
                return true;
        }
    }

    /// <summary>A profile's id as the page sees it. Below zero, so it is never one of the app's own.</summary>
    private static long WatchedId(OsuWebUser user) => -(long)user.Id;

    private static Dictionary<string, object?> WatchedPage(WatchedAccounts watched, OsuWebUser user, int mode)
    {
        var kept = watched.Page((long)user.Id, mode);
        // Not read yet: the same page with nothing on it, until it has been.
        var page = kept?.Page ?? JsonText.From(OsuWeb.AccountPage(default, user, mode, Js.Now(), new(null, null, null, null, null, null, null, null, null)));
        var answer = Js.Entries(page).ToDictionary(e => e.Key, e => (object?)e.Value);
        answer["profileId"] = WatchedId(user);
        answer["readAt"] = kept?.ReadAt;
        return answer;
    }

    /// <summary><c>/api/state</c> with the account in the profile's place, and the app's own options as they are.</summary>
    private static Dictionary<string, object?> WatchedState(ServerOptions opts, long recording, OsuWebUser user)
    {
        var state = Js.Entries(JsonText.From(StateApi.Answer(opts, recording, opts.FromTray))).ToDictionary(e => e.Key, e => (object?)e.Value);
        var own = SettingsStore.Get(opts.Db, recording, opts.Config.SettingsFallbacks());
        var linked = JsonText.From(LinkedProfile(user));
        var joined = user.JoinDate is { } date ? Js.DateParse(date) : double.NaN;
        state["settings"] = new ProfileSettings
        {
            Country = user.CountryCode ?? "",
            AboutMe = user.PageRaw ?? "",
            ProfileHue = user.ProfileHue is >= 1 and <= 360 ? (int)user.ProfileHue : null,
            LinkedUserId = (long)user.Id,
            LinkedUsername = user.Username,
            LinkedProfile = linked,
            LinkedPreviousNames = user.PreviousUsernames,
            // How long lists are is the reader's choice, on any profile.
            ShowMoreRows = own.ShowMoreRows,
            ShowMoreAll = own.ShowMoreAll,
            // Not read from osu!, so left out rather than shown empty.
            HiddenSections = ["beatmaps"],
        };
        state["linkedProfile"] = linked;
        state["profile"] = new
        {
            id = WatchedId(user),
            name = user.Username,
            country = user.CountryCode ?? "",
            tagline = "",
            createdAt = double.IsFinite(joined) ? joined : (double?)null,
            trackingSince = (double?)null,
            hasAvatar = user.AvatarUrl is not null,
            hasCover = user.CoverUrl is not null,
            avatarUrl = user.AvatarUrl,
            coverUrl = user.CoverUrl,
            teamFlagUrl = user.Team?.FlagUrl,
        };
        state["profiles"] = Array.Empty<object>();
        state["watching"] = new { userId = user.Id, recording = Profiles.Get(opts.Db, recording)?.Name };
        state["defaultMode"] = 0;
        state["modesWithPlays"] = new[] { 0, 1, 2, 3 };
        state["welcome"] = false;
        state["starRatingNotice"] = false;
        return state;
    }
}
