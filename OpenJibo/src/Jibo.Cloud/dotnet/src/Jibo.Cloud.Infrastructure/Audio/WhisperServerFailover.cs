namespace Jibo.Cloud.Infrastructure.Audio;

/// <summary>
/// Backup Whisper (fork). When the main Whisper server is another machine (e.g. a GPU PC that is
/// sometimes off), turns fall back to the API's own local whisper-server instead of failing.
/// No flapping: after a failure the main server is left alone for a cool-down (default 5 minutes);
/// then one turn tries it again, and only a success switches back.
/// OPENJIBO_STT_WHISPER_FALLBACK_URL (default http://127.0.0.1:8090 when the main URL is remote;
/// "off" disables), OPENJIBO_STT_WHISPER_PRIMARY_TIMEOUT_SECONDS (default 8),
/// OPENJIBO_STT_WHISPER_FAILOVER_MINUTES (default 5).
/// </summary>
public static class WhisperServerFailover
{
    private static readonly object Gate = new();
    private static DateTimeOffset _primaryDownUntil = DateTimeOffset.MinValue;
    private static bool _onBackup;

    public static string? FallbackUrl(string? primaryUrl)
    {
        var raw = Environment.GetEnvironmentVariable("OPENJIBO_STT_WHISPER_FALLBACK_URL")?.Trim();
        if (string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(raw)) return SameServer(raw, primaryUrl) ? null : raw.TrimEnd('/');
        // Default: a remote main server gets the local one as its backup.
        return IsLoopback(primaryUrl) ? null : "http://127.0.0.1:8090";
    }

    public static TimeSpan PrimaryTimeout =>
        TimeSpan.FromSeconds(ReadNumber("OPENJIBO_STT_WHISPER_PRIMARY_TIMEOUT_SECONDS", 8, 2, 60));

    private static TimeSpan CoolDown =>
        TimeSpan.FromMinutes(ReadNumber("OPENJIBO_STT_WHISPER_FAILOVER_MINUTES", 5, 1, 120));

    /// <summary>True when this turn should try the main server (it is up, or its cool-down is over).</summary>
    public static bool ShouldTryPrimary(DateTimeOffset now)
    {
        lock (Gate) return now >= _primaryDownUntil;
    }

    /// <summary>Main server failed: use the backup until the cool-down ends. Returns true when this is a switch.</summary>
    public static bool MarkPrimaryDown(DateTimeOffset now)
    {
        lock (Gate)
        {
            _primaryDownUntil = now + CoolDown;
            var switched = !_onBackup;
            _onBackup = true;
            return switched;
        }
    }

    /// <summary>Main server answered. Returns true when this switches back from the backup.</summary>
    public static bool MarkPrimaryUp()
    {
        lock (Gate)
        {
            _primaryDownUntil = DateTimeOffset.MinValue;
            var switched = _onBackup;
            _onBackup = false;
            return switched;
        }
    }

    /// <summary>For tests.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _primaryDownUntil = DateTimeOffset.MinValue;
            _onBackup = false;
        }
    }

    public static bool IsLoopback(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    private static bool SameServer(string a, string? b) =>
        string.Equals(a.TrimEnd('/'), b?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static int ReadNumber(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? Math.Clamp(value, min, max) : fallback;
}
