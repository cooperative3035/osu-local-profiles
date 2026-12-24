using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OsuLocalProfiles.Cloud;
using OsuLocalProfiles.Db;

namespace OsuLocalProfiles.Http;

/// <summary>Settings -> Share & back up: the profile on GitHub Pages, and backups to Google Drive.</summary>
internal static partial class Server
{
    /// <summary>GitHub's own limit on a file in a repository.</summary>
    private const long MaxPageBytes = 90L * 1024 * 1024;

    /// <summary>
    /// Where Google sends the browser back to: the address the page was opened at, so it comes back
    /// to the same page, when that is one Google accepts for a desktop app.
    /// </summary>
    internal static string LoopbackHost(HttpContext context)
    {
        var host = context.Request.Host;
        return host.Host is "localhost" or "127.0.0.1" or "[::1]" && host.Port is { } port
            ? $"{host.Host}:{port}"
            : $"127.0.0.1:{context.Connection.LocalPort}";
    }

    /// <summary>The pages sent to publish, each a profile that exists; the current one first, which has the site's own address.</summary>
    private static List<PageContent> PagesOf(Database db, byte[] upload)
    {
        var contents = new List<PageContent>();
        try
        {
            using var body = JsonDocument.Parse(upload);
            if (Js.Get(body.RootElement, "pages") is not { ValueKind: JsonValueKind.Array } pages) return contents;
            foreach (var page in pages.EnumerateArray())
            {
                if (Js.Get(page, "profileId") is not { ValueKind: JsonValueKind.Number } id || !id.TryGetInt64(out var profileId)) continue;
                if (GitHubPages.Str(page, "html") is not { Length: > 0 } html || contents.Any(c => c.ProfileId == profileId)) continue;
                if (Profiles.Get(db, profileId) is { } profile) contents.Add(new PageContent(profileId, profile.Name, html));
            }
        }
        catch (JsonException)
        {
            contents.Clear();
        }
        var active = Profiles.ActiveId(db);
        return [.. contents.OrderByDescending(c => c.ProfileId == active)];
    }

    /// <summary>
    /// The <c>/api/cloud</c> routes. Every change is refused to any page but the app's own, so a
    /// website open in the browser can't publish, back up or disconnect. False when the request
    /// was none of these.
    /// </summary>
    private static async Task<bool> CloudRoute(HttpContext context, ServerOptions opts, string pathname, string method)
    {
        if (!pathname.StartsWith("/api/cloud", StringComparison.Ordinal)) return false;
        if (opts.GitHub is not { } github || opts.Drive is not { } drive)
        {
            await Json(context, new { error = "not available in this copy" }, 404);
            return true;
        }

        // Google sends the browser back here after its sign-in: a navigation, with no Origin.
        if (pathname == "/api/cloud/google/callback" && method == "GET")
        {
            var query = context.Request.Query;
            var problem = await drive.FinishSignIn(query["code"].FirstOrDefault(), query["state"].FirstOrDefault(), query["error"].FirstOrDefault());
            context.Response.Redirect(problem is null ? "/?drive=connected" : $"/?drive=failed&reason={Uri.EscapeDataString(problem)}");
            return true;
        }

        if (pathname == "/api/cloud" && method == "GET")
        {
            context.Response.Headers.CacheControl = "no-store";
            await Json(context, new { github = github.State(), google = drive.State(), keep = GoogleDrive.Keep, repo = GitHubPages.RepoName });
            return true;
        }

        if (method != "POST") return false;
        var origin = context.Request.Headers.Origin is { Count: > 0 } o ? o.ToString() : null;
        if (!IsOwnPage(origin, context.Connection.LocalPort))
        {
            await Json(context, new { error = "only this app's own page can do that" }, 403);
            return true;
        }

        try
        {
            switch (pathname)
            {
                case "/api/cloud/github/connect":
                    await Json(context, await github.StartSignIn());
                    return true;
                case "/api/cloud/github/disconnect":
                    github.Disconnect();
                    await Json(context, new { ok = true });
                    return true;
                case "/api/cloud/github/auto":
                    if (await ReadJsonBody(context) is not { } body) return true;
                    github.SetAutoUpdate(Js.Truthy(Js.Get(body, "on")));
                    await Json(context, new { ok = true });
                    return true;
                case "/api/cloud/github/publish":
                    // { pages: [{ profileId, html }] }: every profile that should have a page, and no other keeps one.
                    if (await ReadUpload(context, MaxPageBytes, "the page is too large for GitHub") is not { } upload) return true;
                    if (PagesOf(opts.Db, upload) is not { Count: > 0 } contents)
                    {
                        await Json(context, new { error = "no profile was picked" }, 400);
                        return true;
                    }
                    await Json(context, new { url = await github.Publish(contents, [.. contents.Select(c => c.ProfileId)]) });
                    return true;
                case "/api/cloud/google/connect":
                    await Json(context, new { url = drive.SignInUrl($"http://{LoopbackHost(context)}/api/cloud/google/callback") });
                    return true;
                case "/api/cloud/google/disconnect":
                    await drive.Disconnect();
                    await Json(context, new { ok = true });
                    return true;
                case "/api/cloud/google/backup":
                    await drive.BackUp();
                    await Json(context, new { google = drive.State() });
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            await Json(context, new { error = e.Message }, 502);
            return true;
        }
    }
}
