using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jibo.Cloud.Infrastructure.Audio;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Api.Hosting;

/// <summary>
/// Home settings page for Jibo: http://&lt;vm-ip&gt;:8080/jibo-settings
/// Tick which Greek newspapers Jibo reads and which TV channels Jibo TV offers. Protected with a password
/// (OPENJIBO_SETTINGS_PASSWORD in .env, user name "jibo"); the page is off when no password is set.
/// </summary>
internal static class JiboSettingsPage
{
    private const string Path = "/jibo-settings";
    private static readonly HttpClient RobotHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    internal static void MapJiboSettingsPage(this WebApplication app)
    {
        app.MapGet(Path, (HttpContext context) =>
        {
            if (!Authorize(context, out var denied)) return denied;
            return Results.Content(Render(JiboSettings.Load(), saved: context.Request.Query.ContainsKey("saved")),
                "text/html; charset=utf-8");
        });

        // Robot status panel: the TV helper reads Jibo's temperatures, battery, memory etc. over SSH.
        app.MapGet(Path + "/robot", async (HttpContext context) =>
        {
            if (!Authorize(context, out var denied)) return denied;
            JsonObject robot;
            var tv = Environment.GetEnvironmentVariable("OPENJIBO_TV_URL")?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(tv) || !Uri.TryCreate(tv, UriKind.Absolute, out _))
                robot = new JsonObject { ["online"] = false, ["error"] = "Set OPENJIBO_TV_URL (the TV helper reads the robot's status)." };
            else
            {
                try
                {
                    var json = await RobotHttp.GetStringAsync(tv + "/robot", context.RequestAborted);
                    robot = JsonNode.Parse(json) as JsonObject ?? new JsonObject { ["online"] = false };
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    robot = new JsonObject { ["online"] = false, ["error"] = "The TV helper did not answer." };
                }
            }

            robot["server"] = BuildServerStatus();
            return Results.Content(robot.ToJsonString(), "application/json");
        });

        // House tab: the Harmony hub's live activity list (read-only).
        app.MapGet(Path + "/harmony", async (HttpContext context) =>
        {
            if (!Authorize(context, out var denied)) return denied;
            return Results.Json(await JiboInteractionService.DescribeHarmonyAsync(context.RequestAborted));
        });

        // Taps on the activity squares on Jibo's face, forwarded by the TV helper. No password: each list on the
        // screen gets a random one-time token that is only good for those activities, for 10 minutes.
        app.MapPost("/harmony/tap", async (HttpContext context, ILoggerFactory loggers) =>
        {
            HarmonyTap? tap;
            try { tap = await context.Request.ReadFromJsonAsync<HarmonyTap>(context.RequestAborted); }
            catch (JsonException) { return Results.BadRequest(); }
            var ok = await JiboInteractionService.HandleHarmonyTapAsync(tap?.Token, tap?.Pick,
                loggers.CreateLogger("Harmony"), context.RequestAborted);
            return ok ? Results.Ok() : Results.StatusCode(StatusCodes.Status409Conflict);
        });

        app.MapPost(Path, async (HttpContext context) =>
        {
            if (!Authorize(context, out var denied)) return denied;
            var form = await context.Request.ReadFormAsync();
            var data = JiboSettings.Load();

            var enabled = form["feed"].ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var feed in data.NewsFeeds) feed.Enabled = enabled.Contains(feed.Url);

            var removed = form["remove"].ToHashSet(StringComparer.OrdinalIgnoreCase);
            var builtIn = JiboSettings.DefaultGreekFeeds().Select(f => f.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
            data.NewsFeeds.RemoveAll(f => removed.Contains(f.Url) && !builtIn.Contains(f.Url));

            var newName = form["newName"].ToString().Trim();
            var newUrl = form["newUrl"].ToString().Trim();
            if (newName.Length > 0 && Uri.TryCreate(newUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                !data.NewsFeeds.Any(f => string.Equals(f.Url, newUrl, StringComparison.OrdinalIgnoreCase)))
                data.NewsFeeds.Add(new NewsFeedSetting { Name = newName[..Math.Min(newName.Length, 60)], Url = newUrl, Enabled = true });

            if (int.TryParse(form["maxHeadlines"], out var max)) data.MaxHeadlines = Math.Clamp(max, 1, 10);
            data.ShowGreekOnScreen = form["showGreek"].Count > 0;

            // Jibo TV channels.
            for (var i = 0; i < data.TvChannels.Count; i++)
            {
                var channel = data.TvChannels[i];
                if (form.ContainsKey($"tvAlias{i}")) channel.Aliases = form[$"tvAlias{i}"].ToString().Trim();
            }
            var tvOn = form["tv"].ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var channel in data.TvChannels) channel.Enabled = tvOn.Contains(channel.Url);
            var tvRemoved = form["tvRemove"].ToHashSet(StringComparer.OrdinalIgnoreCase);
            data.TvChannels.RemoveAll(c => tvRemoved.Contains(c.Url));

            var added = new List<TvChannelSetting>();
            var tvName = form["tvName"].ToString().Trim();
            var tvUrl = form["tvUrl"].ToString().Trim();
            if (tvName.Length > 0 && Uri.TryCreate(tvUrl, UriKind.Absolute, out var tvUri) &&
                (tvUri.Scheme == Uri.UriSchemeHttp || tvUri.Scheme == Uri.UriSchemeHttps))
                added.Add(new TvChannelSetting { Name = tvName[..Math.Min(tvName.Length, 60)], Aliases = form["tvAliases"].ToString().Trim(), Url = tvUrl });
            added.AddRange(TvPlaylist.Parse(form["tvPlaylist"].ToString()));
            foreach (var channel in added)
                if (!data.TvChannels.Any(c => string.Equals(c.Url, channel.Url, StringComparison.OrdinalIgnoreCase)))
                    data.TvChannels.Add(channel);
            if (int.TryParse(form["tvMaxMinutes"], out var tvMinutes)) data.TvMaxMinutes = Math.Clamp(tvMinutes, 5, 600);

            // House tab: only when the activity list actually loaded on the page (else the names would be wiped).
            if (form["haLoaded"].ToString() == "1")
            {
                var harmonyAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; form.ContainsKey($"haOpt{i}"); i++)
                {
                    var option = form[$"haOpt{i}"].ToString().Trim();
                    var aliases = form[$"haAlias{i}"].ToString().Trim();
                    if (option.Length > 0 && aliases.Length > 0) harmonyAliases[option] = aliases[..Math.Min(aliases.Length, 200)];
                }

                data.HarmonyAliases = harmonyAliases;
            }

            return JiboSettings.Save(data)
                ? Results.Redirect(Path + "?saved=1")
                : Results.Content("Could not save the settings file.", "text/plain", statusCode: 500);
        });
    }

    // What the server itself is using: speech recognition (GPU PC or backup), TV, house, faces, photo model.
    // Only on/off and host names, never keys or tokens.
    private static JsonObject BuildServerStatus()
    {
        static string? Env(string name)
        {
            var value = Environment.GetEnvironmentVariable(name)?.Trim();
            return string.IsNullOrEmpty(value) || value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : value;
        }

        static string? HostOf(string? url) =>
            url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port) : null;

        var whisperUrl = Env("OPENJIBO_STT_WHISPER_SERVER_URL");
        var backup = WhisperServerFailover.FallbackUrl(whisperUrl);
        string whisperMode;
        if (whisperUrl is null) whisperMode = "built-in";
        else if (backup is null || WhisperServerFailover.ShouldTryPrimary(DateTimeOffset.UtcNow)) whisperMode = "main";
        else whisperMode = "backup";

        return new JsonObject
        {
            ["uptimeSec"] = (long)(DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds,
            ["whisperMode"] = whisperMode,
            ["whisperHost"] = HostOf(whisperUrl),
            ["whisperBackup"] = HostOf(backup),
            ["tv"] = Env("OPENJIBO_TV_URL") is not null,
            ["house"] = Env("OPENJIBO_HA_URL") is not null && Env("OPENJIBO_HA_TOKEN") is not null,
            ["faces"] = Env("OPENJIBO_FACES_URL") is not null,
            ["camera"] = Env("OPENJIBO_JIBO_CAMERA_URL") is not null,
            ["photoModel"] = Env("OPENJIBO_VISION_MODEL"),
            ["morningHello"] = Environment.GetEnvironmentVariable("OPENJIBO_MORNING_HELLO")?.Trim().ToLowerInvariant() is not ("false" or "off"),
            ["followUpListen"] = Jibo.Cloud.Application.Services.FollowUpListening.IsEnabled()
        };
    }

    private sealed record HarmonyTap(string? Token, string? Pick);

    private static bool Authorize(HttpContext context, out IResult denied)
    {
        denied = Results.NotFound();
        var password = Environment.GetEnvironmentVariable("OPENJIBO_SETTINGS_PASSWORD");
        if (string.IsNullOrEmpty(password))
        {
            denied = Results.Content("The Jibo settings page is off. Set OPENJIBO_SETTINGS_PASSWORD in .env to turn it on.",
                "text/plain", statusCode: 404);
            return false;
        }

        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
                var colon = decoded.IndexOf(':');
                if (colon >= 0 && FixedTimeEquals(decoded[(colon + 1)..], password)) return true;
            }
            catch (FormatException)
            {
                // Fall through to the challenge.
            }
        }

        context.Response.Headers.WWWAuthenticate = "Basic realm=\"Jibo settings\", charset=\"UTF-8\"";
        denied = Results.Unauthorized();
        return false;
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string H(string value) => WebUtility.HtmlEncode(value);

    internal static string Render(JiboSettingsData data, bool saved)
    {
        var builtIn = JiboSettings.DefaultGreekFeeds().Select(f => f.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new StringBuilder();
        foreach (var feed in data.NewsFeeds)
        {
            var removable = builtIn.Contains(feed.Url)
                ? string.Empty
                : $"<label class=\"rm\"><input type=\"checkbox\" name=\"remove\" value=\"{H(feed.Url)}\"> remove</label>";
            rows.Append($"""
                <div class="feed">
                  <label><input type="checkbox" name="feed" value="{H(feed.Url)}"{(feed.Enabled ? " checked" : "")}> {H(feed.Name)}</label>
                  <span class="url">{H(feed.Url)}</span>{removable}
                </div>
                """);
        }

        var tvRows = new StringBuilder();
        for (var i = 0; i < data.TvChannels.Count; i++)
        {
            var channel = data.TvChannels[i];
            tvRows.Append($"""
                <div class="ch">
                  <label><input type="checkbox" name="tv" value="{H(channel.Url)}"{(channel.Enabled ? " checked" : "")}> {H(channel.Name)}</label>
                  <input type="text" name="tvAlias{i}" value="{H(channel.Aliases)}" placeholder="other names Jibo may hear">
                  <span class="url">{H(channel.Url)}</span>
                  <label class="rm"><input type="checkbox" name="tvRemove" value="{H(channel.Url)}"> remove</label>
                </div>
                """);
        }
        if (data.TvChannels.Count == 0) tvRows.Append("<p class=\"hint\">No channels yet. Add one below, or paste a whole playlist.</p>");

        return $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Jibo control</title>
            <style>
              :root { --bg: #060b16; --panel: rgba(13, 24, 44, .82); --line: #17305a; --glow: #19d3ff; --text: #d8e6ff; --dim: #6f86ad; --warn: #ffb347; --bad: #ff5d6c; --ok: #3ef0a0; }
              * { box-sizing: border-box; }
              body { margin: 0; font-family: "Segoe UI", system-ui, sans-serif; color: var(--text); min-height: 100vh;
                background: radial-gradient(ellipse at 20% 0%, #0d2348 0%, transparent 55%), radial-gradient(ellipse at 90% 100%, #1a0f3d 0%, transparent 50%), var(--bg); }
              body::before { content: ""; position: fixed; inset: 0; pointer-events: none; opacity: .35;
                background-image: radial-gradient(1px 1px at 12% 30%, #fff, transparent), radial-gradient(1px 1px at 72% 18%, #9cf, transparent),
                  radial-gradient(1px 1px at 40% 80%, #fff, transparent), radial-gradient(1px 1px at 88% 62%, #cdf, transparent), radial-gradient(1px 1px at 25% 65%, #8bf, transparent); }
              header { position: sticky; top: 0; z-index: 5; display: flex; align-items: center; gap: 22px; padding: 14px 28px;
                background: rgba(6, 11, 22, .9); border-bottom: 1px solid var(--line); backdrop-filter: blur(6px); }
              .logo { font-weight: 800; letter-spacing: .32em; color: var(--glow); text-shadow: 0 0 12px rgba(25, 211, 255, .6); font-size: 1.15rem; }
              nav { display: flex; gap: 6px; flex: 1; }
              nav a { color: var(--dim); text-decoration: none; padding: 8px 18px; border-radius: 8px; border: 1px solid transparent; font-weight: 600; letter-spacing: .08em; font-size: .85rem; text-transform: uppercase; }
              nav a:hover { color: var(--text); }
              nav a.active { color: var(--glow); border-color: var(--line); background: rgba(25, 211, 255, .08); box-shadow: inset 0 0 12px rgba(25, 211, 255, .12); }
              .save { background: linear-gradient(180deg, #1aa3ff, #0b5fd6); color: #fff; border: 0; border-radius: 8px; padding: 9px 22px; font-weight: 700; letter-spacing: .08em; cursor: pointer; box-shadow: 0 0 14px rgba(26, 163, 255, .45); }
              main { max-width: 1400px; margin: 0 auto; padding: 22px 28px 60px; position: relative; }
              section { display: none; } section.active { display: block; }
              .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(300px, 1fr)); gap: 16px; align-items: start; }
              .wide { grid-column: 1 / -1; }
              .panel { background: var(--panel); border: 1px solid var(--line); border-radius: 12px; padding: 16px 18px; box-shadow: 0 0 24px rgba(10, 60, 140, .18), inset 0 1px 0 rgba(255, 255, 255, .03); }
              .panel h3 { margin: 0 0 12px; font-size: .78rem; letter-spacing: .2em; text-transform: uppercase; color: var(--glow); display: flex; justify-content: space-between; align-items: center; }
              .panel h3 small { color: var(--dim); letter-spacing: .05em; text-transform: none; font-weight: 400; }
              .hint { color: var(--dim); font-size: .85rem; margin: 0 0 12px; }
              .rrow { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: baseline; padding: 5px 0; font-size: .88rem; border-bottom: 1px solid rgba(23, 48, 90, .45); }
              .rrow:last-child { border-bottom: 0; } .rrow span { color: var(--dim); } .rrow b { font-family: Consolas, monospace; font-weight: 600; }
              .rrow b.warn { color: var(--warn); } .rrow b.bad { color: var(--bad); } .rrow b.ok { color: var(--ok); }
              .bar { flex-basis: 100%; height: 4px; background: #0c1a33; border-radius: 3px; margin-top: 5px; overflow: hidden; }
              .bar i { display: block; height: 100%; border-radius: 3px; background: linear-gradient(90deg, #0b7cff, var(--glow)); box-shadow: 0 0 8px var(--glow); }
              .bar i.warn { background: linear-gradient(90deg, #ff8a00, var(--warn)); box-shadow: 0 0 8px var(--warn); }
              .pill { display: inline-block; font-size: .7rem; padding: 2px 9px; border-radius: 20px; border: 1px solid var(--line); color: var(--dim); letter-spacing: .1em; }
              .pill.on { color: var(--ok); border-color: rgba(62, 240, 160, .4); box-shadow: 0 0 8px rgba(62, 240, 160, .25); }
              .pill.off { color: var(--bad); border-color: rgba(255, 93, 108, .4); }
              .big { font-size: 2rem; font-weight: 700; font-family: Consolas, monospace; color: #fff; text-shadow: 0 0 14px rgba(25, 211, 255, .5); }
              .chgrid { display: grid; grid-template-columns: repeat(auto-fill, minmax(250px, 1fr)); gap: 10px; max-height: 62vh; overflow: auto; padding-right: 4px; }
              .ch { border: 1px solid var(--line); border-radius: 10px; padding: 10px 12px; background: rgba(8, 16, 32, .7); }
              .ch label { cursor: pointer; font-weight: 600; } .ch .url { display: block; color: var(--dim); font-size: .7rem; word-break: break-all; margin-top: 4px; }
              .ch .rm, .feed .rm { color: var(--bad); font-size: .75rem; margin-top: 4px; display: inline-block; }
              .feed { padding: 9px 0; border-bottom: 1px solid rgba(23, 48, 90, .45); } .feed:last-child { border-bottom: 0; }
              .feed .url { display: block; color: var(--dim); font-size: .72rem; margin-left: 28px; word-break: break-all; }
              input[type=checkbox] { accent-color: var(--glow); transform: scale(1.2); margin-right: 8px; }
              input[type=text], input[type=url], input[type=number], textarea { width: 100%; background: #07101f; color: var(--text); border: 1px solid var(--line); border-radius: 8px; padding: 8px 10px; font-size: .9rem; margin: 5px 0 12px; }
              input:focus, textarea:focus { outline: none; border-color: var(--glow); box-shadow: 0 0 8px rgba(25, 211, 255, .35); }
              .ch input[type=text] { margin: 6px 0 0; padding: 5px 8px; font-size: .8rem; }
              textarea { min-height: 130px; font-family: Consolas, monospace; font-size: .8rem; }
              label.field { display: block; color: var(--dim); font-size: .8rem; letter-spacing: .05em; }
              .toast { position: fixed; right: 24px; bottom: 24px; background: rgba(62, 240, 160, .12); border: 1px solid var(--ok); color: var(--ok); padding: 10px 18px; border-radius: 10px; box-shadow: 0 0 16px rgba(62, 240, 160, .3); }
              .dot { width: 10px; height: 10px; border-radius: 50%; background: var(--dim); display: inline-block; }
              .dot.on { background: var(--ok); box-shadow: 0 0 10px var(--ok); } .dot.off { background: var(--bad); box-shadow: 0 0 10px var(--bad); }
              #rs-when { color: var(--dim); font-size: .75rem; margin-top: 12px; }
              @media (max-width: 700px) { header { flex-wrap: wrap; gap: 10px; padding: 10px 14px; } main { padding: 14px; } nav a { padding: 6px 10px; } }
            </style></head><body>
            <form method="post" id="f">
            <header>
              <span class="logo">JIBO</span><span id="rs-dot" class="dot" title="Is Jibo answering?"></span>
              <nav>
                <a href="#status" data-tab="status">Status</a>
                <a href="#tv" data-tab="tv">TV</a>
                <a href="#news" data-tab="news">News</a>
                <a href="#house" data-tab="house">House</a>
              </nav>
              <button type="submit" class="save">SAVE</button>
            </header>
            <main>
              <section id="tab-status">
                <div class="grid" id="rs"><div class="panel"><h3>Robot status</h3><p class="hint">Asking Jibo…</p></div></div>
                <div id="rs-when"></div>
              </section>

              <section id="tab-tv">
                <div class="grid">
                  <div class="panel wide">
                    <h3>Channels <small>ticked = Jibo knows it · "Hey Jibo, show me Alpha" · "stop TV" · "what channels do you have"</small></h3>
                    <div class="chgrid">{{tvRows}}</div>
                  </div>
                  <div class="panel">
                    <h3>Add a channel</h3>
                    <label class="field">Name (what you'll say)<input type="text" name="tvName" placeholder="e.g. Alpha"></label>
                    <label class="field">Other names Jibo may hear (comma separated)<input type="text" name="tvAliases" placeholder="e.g. alfa"></label>
                    <label class="field">Stream address (.m3u8)<input type="url" name="tvUrl" placeholder="https://..."></label>
                  </div>
                  <div class="panel">
                    <h3>Paste a playlist</h3>
                    <p class="hint">Adds every channel in an M3U playlist.</p>
                    <textarea name="tvPlaylist" placeholder="#EXTM3U&#10;#EXTINF:-1,Alpha&#10;https://..."></textarea>
                  </div>
                  <div class="panel">
                    <h3>Switch-off timer</h3>
                    <label class="field">TV turns itself off after (minutes)<input type="number" name="tvMaxMinutes" min="5" max="600" value="{{data.TvMaxMinutes}}"></label>
                  </div>
                </div>
              </section>

              <section id="tab-news">
                <div class="grid">
                  <div class="panel wide">
                    <h3>Greek newspapers <small>"Hey Jibo, read me the Greek news"</small></h3>
                    {{rows}}
                  </div>
                  <div class="panel">
                    <h3>Add a feed</h3>
                    <label class="field">Name<input type="text" name="newName" placeholder="e.g. Kathimerini"></label>
                    <label class="field">RSS feed address<input type="url" name="newUrl" placeholder="https://..."></label>
                  </div>
                  <div class="panel">
                    <h3>On screen</h3>
                    <label><input type="checkbox" name="showGreek" value="1"{{(data.ShowGreekOnScreen ? " checked" : "")}}> Show the Greek headlines on Jibo's face</label>
                    <label class="field" style="margin-top:14px">How many headlines<input type="number" name="maxHeadlines" min="1" max="10" value="{{data.MaxHeadlines}}"></label>
                  </div>
                </div>
              </section>
              <section id="tab-house">
                <div class="grid">
                  <div class="panel wide" id="ha-box">
                    <h3>Harmony activities</h3><p class="hint">Asking Home Assistant…</p>
                  </div>
                  <div class="panel">
                    <h3>What to say</h3>
                    <div class="rrow"><span>Start one</span><b>"turn on Rogers TV"</b></div>
                    <div class="rrow"><span>Also</span><b>start · put on · switch to</b></div>
                    <div class="rrow"><span>All off</span><b>"turn off the TV"</b></div>
                    <div class="rrow"><span>Pick on his screen</span><b>"what can I watch?"</b></div>
                    <p class="hint" style="margin-top:12px">While Jibo TV plays on his face, "turn off the TV" stops Jibo TV.</p>
                  </div>
                </div>
              </section>
            </main>
            </form>
            {{(saved ? "<div class=\"toast\" id=\"toast\">✓ Saved. Applies from Jibo's next question.</div>" : "")}}
            <script>
            (function () {
              // ---- tabs ----
              var tabs = ['status', 'tv', 'news', 'house'];
              function show(name) {
                if (tabs.indexOf(name) < 0) name = 'status';
                tabs.forEach(function (t) {
                  document.getElementById('tab-' + t).className = t === name ? 'active' : '';
                  document.querySelector('nav a[data-tab="' + t + '"]').className = t === name ? 'active' : '';
                });
                try { sessionStorage.setItem('jiboTab', name); } catch (e) { }
              }
              window.addEventListener('hashchange', function () { show(location.hash.slice(1)); });
              var start = location.hash.slice(1);
              if (!start) { try { start = sessionStorage.getItem('jiboTab') || 'status'; } catch (e) { start = 'status'; } }
              show(start);
              // Come back to the same tab after saving.
              document.getElementById('f').addEventListener('submit', function () {
                var t = 'status'; tabs.forEach(function (x) { if (document.getElementById('tab-' + x).className) t = x; });
                this.action = location.pathname + '#' + t;
              });
              var toast = document.getElementById('toast');
              if (toast) setTimeout(function () { toast.style.display = 'none'; }, 4000);

              // ---- robot status ----
              var box = document.getElementById('rs'), dot = document.getElementById('rs-dot'), when = document.getElementById('rs-when');
              function esc(s) { return String(s).replace(/[&<>"]/g, function (c) { return '&#' + c.charCodeAt(0) + ';'; }); }
              function row(label, value, pct, level) {
                var cls = level ? ' class="' + level + '"' : '';
                var bar = pct == null ? '' : '<div class="bar"><i' + cls + ' style="width:' + Math.max(2, Math.min(100, pct)) + '%"></i></div>';
                return '<div class="rrow"><span>' + esc(label) + '</span><b' + cls + '>' + esc(value) + '</b>' + bar + '</div>';
              }
              function panel(title, body, extra) { return '<div class="panel' + (extra || '') + '"><h3>' + title + '</h3>' + body + '</div>'; }
              function pill(on, yes, no) { return '<span class="pill ' + (on ? 'on' : 'off') + '">' + (on ? (yes || 'ON') : (no || 'OFF')) + '</span>'; }
              function nice(n) { return n.replace(/[-_]?therm(al)?$/i, '').replace(/[_-]/g, ' ') || 'sensor'; }
              function uptime(s) { var d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60); return (d ? d + 'd ' : '') + (d || h ? h + 'h ' : '') + m + 'm'; }
              function serverPanel(v) {
                if (!v) return '';
                var w = v.whisperMode === 'main' ? '<b class="ok">' + esc(v.whisperHost || 'main') + '</b>'
                  : v.whisperMode === 'backup' ? '<b class="warn">backup (' + esc(v.whisperBackup || 'this VM') + ')</b>' : '<b>built in</b>';
                var h = '<div class="rrow"><span>Speech (Whisper)</span>' + w + '</div>';
                h += row('Server running for', uptime(v.uptimeSec || 0));
                h += '<div class="rrow"><span>Jibo TV</span>' + pill(v.tv) + '</div>';
                h += '<div class="rrow"><span>House report</span>' + pill(v.house) + '</div>';
                h += '<div class="rrow"><span>Face memory</span>' + pill(v.faces) + '</div>';
                h += '<div class="rrow"><span>Live camera</span>' + pill(v.camera) + '</div>';
                h += '<div class="rrow"><span>Morning hello</span>' + pill(v.morningHello) + '</div>';
                h += '<div class="rrow"><span>Follow-up listening</span>' + pill(v.followUpListen) + '</div>';
                if (v.photoModel) h += row('Photo model', v.photoModel);
                return panel('Server', h);
              }
              function render(r) {
                dot.className = 'dot ' + (r.online ? 'on' : 'off');
                var h = '';
                if (!r.online) {
                  h += panel('Robot <small>offline</small>', '<p class="hint">Jibo is not answering. ' + esc(r.error || '') + '</p>');
                  box.innerHTML = h + serverPanel(r.server); return;
                }
                // Overview
                var o = '<div class="big">' + (r.uptimeSec != null ? uptime(r.uptimeSec) : '—') + '</div><p class="hint">awake</p>';
                o += row('TV', r.tvPlaying ? 'playing ' + r.tvPlaying : 'off', null, r.tvPlaying ? 'ok' : '');
                if (r.tvVolume) o += row('TV volume', r.tvVolume, parseInt(r.tvVolume, 10));
                if (r.ip) o += row('Address', r.ip);
                h += panel('Robot <small>' + pill(true, 'LIVE') + '</small>', o);
                // System
                var s = '';
                var cores = r.cores || 4;
                if (r.load) s += row('CPU load (' + cores + ' cores, 1 · 5 · 15 min)', r.load[0].toFixed(2) + ' · ' + r.load[1].toFixed(2) + ' · ' + r.load[2].toFixed(2), r.load[0] / cores * 100, r.load[0] > cores * 0.9 ? 'warn' : '');
                if (r.cpuMhz && r.cpuMhz.length) s += row('CPU speed', r.cpuMhz.join(' / ') + ' MHz');
                if (r.memTotalMb) { var used = r.memTotalMb - (r.memFreeMb || 0); s += row('Memory', used + ' / ' + r.memTotalMb + ' MB', used / r.memTotalMb * 100, used / r.memTotalMb > 0.9 ? 'warn' : ''); }
                (r.disks || []).forEach(function (d) { s += row('Disk ' + d.mount, d.usedPct + '% full', d.usedPct, d.usedPct > 90 ? 'warn' : ''); });
                if (r.processes) s += row('Programs running', r.processes);
                if (r.kernel) s += row('Linux', r.kernel);
                h += panel('System', s);
                // Temperatures
                var t = '';
                (r.temps || []).forEach(function (x) {
                  var label = x.count ? nice(x.name) + ' (' + x.count + ' sensors)' : nice(x.name);
                  var value = x.count ? x.min.toFixed(1) + '–' + x.c.toFixed(1) + ' °C' : x.c.toFixed(1) + ' °C';
                  t += row(label, value, x.c, x.c >= 70 ? 'warn' : '');
                });
                (r.fans || []).forEach(function (f) { t += row('Fan ' + f.name, f.rpm + ' rpm'); });
                h += panel('Temperatures', t || '<p class="hint">No sensors found.</p>');
                // Power
                var p = '';
                (r.power || []).forEach(function (b) {
                  var bits = [];
                  if (b.status) bits.push(b.status);
                  if (b.online != null && b.capacity == null) bits.push(b.online ? 'plugged in' : 'unplugged');
                  p += row(b.name, bits.join(', ') || '—', b.capacity, b.capacity != null && b.capacity < 20 ? 'warn' : '');
                  if (b.capacity != null) p += row('  charge', b.capacity + '%');
                  if (b.voltage != null) p += row('  voltage', b.voltage.toFixed(2) + ' V');
                  if (b.current != null) p += row('  current', b.current.toFixed(2) + ' A');
                  if (b.temp != null) p += row('  temperature', b.temp.toFixed(1) + ' °C', null, b.temp >= 45 ? 'warn' : '');
                  if (b.cycles != null) p += row('  charge cycles', b.cycles);
                  if (b.health && b.health !== 'Good') p += row('  health', b.health, null, 'bad');
                });
                if (p) h += panel('Power', p);  // Jibo has no battery to report: no empty card
                // Network
                if (r.wifi) {
                  var q = Math.max(0, Math.min(100, r.wifi.link / 70 * 100));
                  h += panel('Wi-Fi', row('Signal quality', Math.round(q) + '%', q, q < 40 ? 'warn' : '') + row('Signal level', r.wifi.level + ' dBm') + row('Interface', r.wifi.iface));
                }
                h += serverPanel(r.server);
                box.innerHTML = h;
              }
              function load() {
                fetch(location.pathname.replace(/\/$/, '') + '/robot', { credentials: 'same-origin', cache: 'no-store' })
                  .then(function (r) { return r.json(); })
                  .then(function (r) { render(r); when.textContent = 'Updated ' + new Date().toLocaleTimeString() + ' · refreshes every 15 seconds'; })
                  .catch(function () { render({ online: false, error: 'Could not reach the server.' }); });
              }
              load(); setInterval(load, 15000);

              // ---- house (Harmony) ----
              fetch(location.pathname.replace(/\/$/, '') + '/harmony', { credentials: 'same-origin', cache: 'no-store' })
                .then(function (r) { return r.json(); })
                .then(function (h) {
                  var box = document.getElementById('ha-box');
                  if (!h.configured) {
                    box.innerHTML = '<h3>Harmony activities</h3><p class="hint">Not set up. Put the Harmony activity selector in .env, e.g. ' +
                      '<b>OPENJIBO_HA_HARMONY=select.family_room_activities</b> (Home Assistant address and token are the house report ones).</p>';
                    return;
                  }
                  var acts = h.activities || [];
                  var html = '<h3>' + esc(h.room || 'Harmony') + ' <small>' + esc(h.entity) + ' · now: ' + esc(h.current || '?') +
                    (h.fresh ? '' : ' · hub slow, showing the last list') + '</small></h3>';
                  if (!acts.length) html += '<p class="hint">The Harmony hub isn\'t listing its activities right now. Reload in a minute.</p>';
                  html += '<input type="hidden" name="haLoaded" value="' + (acts.length ? '1' : '0') + '"><div class="chgrid">';
                  acts.forEach(function (a, i) {
                    html += '<div class="ch"><label>' + esc(a.spoken) + (a.option === h.current ? ' <span class="pill on">ON</span>' : '') + '</label>' +
                      '<input type="hidden" name="haOpt' + i + '" value="' + esc(a.option) + '">' +
                      '<input type="text" name="haAlias' + i + '" value="' + esc(a.aliases || '') + '" placeholder="other names Jibo may hear">' +
                      '<span class="url">already understood: ' + esc(a.heard.join(', ')) + '</span></div>';
                  });
                  box.innerHTML = html + '</div>';
                })
                .catch(function () { document.getElementById('ha-box').innerHTML = '<h3>Harmony activities</h3><p class="hint">Could not reach the server.</p>'; });
            })();
            </script>
            </body></html>
            """;
    }
}
