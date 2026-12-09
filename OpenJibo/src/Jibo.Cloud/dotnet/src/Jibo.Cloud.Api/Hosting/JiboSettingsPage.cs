using System.Net;
using System.Security.Cryptography;
using System.Text;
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
            var tv = Environment.GetEnvironmentVariable("OPENJIBO_TV_URL")?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(tv))
                return Results.Json(new { online = false, error = "Set OPENJIBO_TV_URL (the TV helper reads the robot's status)." });
            try
            {
                var json = await RobotHttp.GetStringAsync(tv + "/robot", context.RequestAborted);
                return Results.Content(json, "application/json");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return Results.Json(new { online = false, error = "The TV helper did not answer." });
            }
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

            return JiboSettings.Save(data)
                ? Results.Redirect(Path + "?saved=1")
                : Results.Content("Could not save the settings file.", "text/plain", statusCode: 500);
        });
    }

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
                <div class="feed">
                  <label><input type="checkbox" name="tv" value="{H(channel.Url)}"{(channel.Enabled ? " checked" : "")}> {H(channel.Name)}</label>
                  <input type="text" class="alias" name="tvAlias{i}" value="{H(channel.Aliases)}" placeholder="other names Jibo may hear, e.g. sky">
                  <span class="url">{H(channel.Url)}</span>
                  <label class="rm"><input type="checkbox" name="tvRemove" value="{H(channel.Url)}"> remove</label>
                </div>
                """);
        }
        if (data.TvChannels.Count == 0) tvRows.Append("<p class=\"hint\">No channels yet. Add one below, or paste a whole playlist.</p>");

        return $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Jibo settings</title>
            <style>
              body { font-family: system-ui, sans-serif; max-width: 640px; margin: 24px auto; padding: 0 16px; color: #1d2433; background: #f6f7fb; }
              h1 { font-size: 1.6rem; margin-bottom: 4px; } h2 { font-size: 1.15rem; margin-top: 28px; }
              .card { background: #fff; border-radius: 12px; padding: 16px 18px; box-shadow: 0 1px 3px rgba(0,0,0,.08); }
              .feed { padding: 10px 0; border-bottom: 1px solid #eef0f4; } .feed:last-child { border-bottom: 0; }
              .feed label { font-size: 1.05rem; cursor: pointer; } input[type=checkbox] { transform: scale(1.3); margin-right: 8px; }
              .url { display: block; color: #8a91a3; font-size: .8rem; margin-left: 30px; word-break: break-all; }
              .rm { font-size: .85rem !important; color: #b4483c; margin-left: 30px; }
              input[type=text], input[type=url], input[type=number] { width: 100%; box-sizing: border-box; padding: 8px; margin: 4px 0 10px; border: 1px solid #d5d9e2; border-radius: 8px; font-size: 1rem; }
              button { background: #2f6fed; color: #fff; border: 0; border-radius: 10px; padding: 12px 22px; font-size: 1.05rem; margin-top: 18px; cursor: pointer; }
              .saved { background: #e5f6ea; color: #1d6b35; padding: 10px 14px; border-radius: 10px; margin: 12px 0; }
              .hint { color: #5d6476; font-size: .9rem; }
              .alias { margin: 6px 0 0 30px !important; width: calc(100% - 30px) !important; font-size: .9rem !important; padding: 5px 8px !important; }
              .dot { display: inline-block; width: 10px; height: 10px; border-radius: 50%; background: #c3c8d4; margin-left: 6px; vertical-align: middle; }
              .dot.on { background: #2ea44f; } .dot.off { background: #d1453b; }
              .rgrid { display: grid; grid-template-columns: repeat(auto-fit, minmax(170px, 1fr)); gap: 4px 20px; }
              .rgrid h3 { font-size: .8rem; text-transform: uppercase; letter-spacing: .06em; color: #5d6476; margin: 6px 0; }
              .rrow { display: flex; flex-wrap: wrap; justify-content: space-between; font-size: .88rem; padding: 3px 0; white-space: pre; }
              .rrow b { font-weight: 600; } .rrow b.warn { color: #c4621b; }
              .bar { flex-basis: 100%; height: 4px; background: #eef0f4; border-radius: 2px; margin-top: 3px; } .bar i { display: block; height: 100%; border-radius: 2px; }
              textarea { width: 100%; box-sizing: border-box; min-height: 110px; padding: 8px; border: 1px solid #d5d9e2; border-radius: 8px; font: .85rem monospace; }
            </style></head><body>
            <h1>Jibo settings</h1>
            <p class="hint">Changes apply from Jibo's next question. No restart needed.</p>
            {{(saved ? "<div class=\"saved\">Saved.</div>" : "")}}
            <h2>Robot status <span id="rs-dot" class="dot"></span></h2>
            <div class="card" id="rs"><p class="hint">Asking Jibo…</p></div>
            <p class="hint" id="rs-when"></p>
            <form method="post">
              <h2>Greek newspapers</h2>
              <p class="hint">Say "Hey Jibo, read me the Greek news". He reads the headlines in English and shows the Greek ones on his face.</p>
              <div class="card">{{rows}}</div>
              <h2>Add another feed</h2>
              <div class="card">
                <label>Name<input type="text" name="newName" placeholder="e.g. Kathimerini"></label>
                <label>RSS feed address<input type="url" name="newUrl" placeholder="https://..."></label>
              </div>
              <h2>Screen</h2>
              <div class="card"><label><input type="checkbox" name="showGreek" value="1"{{(data.ShowGreekOnScreen ? " checked" : "")}}> Show the Greek headlines on Jibo's face</label></div>
              <h2>How many headlines</h2>
              <div class="card"><input type="number" name="maxHeadlines" min="1" max="10" value="{{data.MaxHeadlines}}"></div>
              <h2>Jibo TV channels</h2>
              <p class="hint">Say "Hey Jibo, show me Alpha" to watch, "Hey Jibo, stop TV" (or tap his screen) to stop, and "what channels do you have" for the list. Ticked channels are the ones he knows.</p>
              <div class="card">{{tvRows}}</div>
              <h2>Add a TV channel</h2>
              <div class="card">
                <label>Name (what you'll say)<input type="text" name="tvName" placeholder="e.g. Alpha"></label>
                <label>Other names Jibo may hear (optional, comma separated)<input type="text" name="tvAliases" placeholder="e.g. alfa"></label>
                <label>Stream address (.m3u8)<input type="url" name="tvUrl" placeholder="https://..."></label>
                <label>Or paste a whole M3U playlist (adds every channel in it)<textarea name="tvPlaylist" placeholder="#EXTM3U&#10;#EXTINF:-1,Alpha&#10;https://..."></textarea></label>
              </div>
              <h2>TV switches off after (minutes)</h2>
              <div class="card"><input type="number" name="tvMaxMinutes" min="5" max="600" value="{{data.TvMaxMinutes}}"></div>
              <button type="submit">Save</button>
            </form>
            <script>
            (function () {
              var box = document.getElementById('rs'), dot = document.getElementById('rs-dot'), when = document.getElementById('rs-when');
              function esc(s) { return String(s).replace(/[&<>"]/g, function (c) { return '&#' + c.charCodeAt(0) + ';'; }); }
              function row(label, value, pct, warn) {
                var bar = pct == null ? '' : '<div class="bar"><i style="width:' + Math.max(0, Math.min(100, pct)) + '%;background:' + (warn ? '#d9822b' : '#2f6fed') + '"></i></div>';
                return '<div class="rrow"><span>' + esc(label) + '</span><b' + (warn ? ' class="warn"' : '') + '>' + esc(value) + '</b>' + bar + '</div>';
              }
              function nice(n) { return n.replace(/[-_]?therm(al)?$/i, '').replace(/[_-]/g, ' ') || 'sensor'; }
              function uptime(s) { var d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60); return (d ? d + ' d ' : '') + (d || h ? h + ' h ' : '') + m + ' min'; }
              function render(r) {
                dot.className = 'dot ' + (r.online ? 'on' : 'off');
                if (!r.online) { box.innerHTML = '<p class="hint">Jibo is not answering. ' + esc(r.error || '') + '</p>'; return; }
                var h = '<div class="rgrid"><div><h3>System</h3>';
                if (r.uptimeSec != null) h += row('Awake for', uptime(r.uptimeSec));
                if (r.load) h += row('CPU load (4 cores)', r.load[0].toFixed(2), r.load[0] / 4 * 100, r.load[0] > 3.5);
                if (r.memTotalMb) { var used = r.memTotalMb - (r.memFreeMb || 0); h += row('Memory', used + ' / ' + r.memTotalMb + ' MB', used / r.memTotalMb * 100, used / r.memTotalMb > 0.9); }
                (r.disks || []).forEach(function (d) { h += row('Disk ' + d.mount, d.usedPct + '% full', d.usedPct, d.usedPct > 90); });
                if (r.tvVolume) h += row('TV volume', r.tvVolume);
                h += row('TV', r.tvPlaying ? 'playing ' + r.tvPlaying : 'off');
                h += '</div><div><h3>Temperatures</h3>';
                if (!(r.temps || []).length) h += '<p class="hint">No sensors found.</p>';
                (r.temps || []).forEach(function (t) { h += row(nice(t.name), t.c.toFixed(1) + ' °C', t.c, t.c >= 70); });
                h += '</div><div><h3>Power</h3>';
                if (!(r.power || []).length) h += '<p class="hint">No battery information found.</p>';
                (r.power || []).forEach(function (p) {
                  var bits = [];
                  if (p.status) bits.push(p.status);
                  if (p.online != null && p.capacity == null) bits.push(p.online ? 'plugged in' : 'unplugged');
                  h += row(p.name, bits.join(', ') || '—', p.capacity, p.capacity != null && p.capacity < 20);
                  if (p.capacity != null) h += row('  charge', p.capacity + '%');
                  if (p.voltage != null) h += row('  voltage', p.voltage.toFixed(2) + ' V');
                  if (p.current != null) h += row('  current', p.current.toFixed(2) + ' A');
                  if (p.temp != null) h += row('  temperature', p.temp.toFixed(1) + ' °C', null, p.temp >= 45);
                  if (p.cycles != null) h += row('  charge cycles', p.cycles);
                  if (p.health && p.health !== 'Good') h += row('  health', p.health, null, true);
                });
                box.innerHTML = h + '</div></div>';
              }
              function load() {
                fetch(location.pathname.replace(/\/$/, '') + '/robot', { credentials: 'same-origin', cache: 'no-store' })
                  .then(function (r) { return r.json(); })
                  .then(function (r) { render(r); when.textContent = 'Updated ' + new Date().toLocaleTimeString() + ' · refreshes every 15 seconds'; })
                  .catch(function () { render({ online: false, error: 'Could not reach the server.' }); });
              }
              load(); setInterval(load, 15000);
            })();
            </script>
            </body></html>
            """;
    }
}
