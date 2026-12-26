using System.IO;
using System.Net.Http;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace Notch;

/// <summary>One timed event occurrence, start/end in the PC's time zone.</summary>
public sealed record CalEvent(string Title, DateTime Start, DateTime End);

/// <summary>
/// "Next · 1:30 PM Research" for the Now tab, from Google Calendar's "Secret address in iCal format".
/// The URL goes in the NOTCH_ICS_URL user env var; the notch never stores or logs it.
/// No Google auth: the secret URL is the credential.
/// </summary>
public static class CalendarFeed
{
    public const string EnvVar = "NOTCH_ICS_URL";
    /// <summary>The PC's own time zone. Self-tests pin it so the fixtures always read the same.</summary>
    public static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Read from the registry each time so setting the env var works without restarting the app.</summary>
    public static string? Url =>
        (Environment.GetEnvironmentVariable(EnvVar, EnvironmentVariableTarget.User)
         ?? Environment.GetEnvironmentVariable(EnvVar))?.Trim() is { Length: > 0 } u ? u : null;

    public static DateTime NowLocal() => TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.Utc, Zone);

    /// <summary>Downloads the feed. Throws CalendarException with a message safe to show (never the URL).</summary>
    public static async Task<string> FetchAsync(string url, CancellationToken ct = default)
    {
        // Google hands out webcal:// sometimes; it's plain https underneath.
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new CalendarException("NOTCH_ICS_URL isn't a web address");
        try
        {
            using var resp = await Http.GetAsync(uri, ct);
            if (!resp.IsSuccessStatusCode)
                throw new CalendarException((int)resp.StatusCode == 404
                    ? "calendar URL not found (404), re-copy the secret address"
                    : $"calendar fetch failed ({(int)resp.StatusCode})");
            string text = await resp.Content.ReadAsStringAsync(ct);
            if (!text.Contains("BEGIN:VCALENDAR")) throw new CalendarException("NOTCH_ICS_URL didn't return an iCal feed");
            return text;
        }
        catch (HttpRequestException) { throw new CalendarException("calendar unreachable (offline?)"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new CalendarException("calendar timed out"); }
    }

    /// <summary>
    /// Timed occurrences that END after <paramref name="from"/> and START before
    /// <paramref name="until"/>, sorted by start. All-day events are skipped (they'd always be "next").
    /// Recurrence (RRULE / EXDATE / RECURRENCE-ID overrides) is expanded by Ical.Net.
    /// </summary>
    public static List<CalEvent> Occurrences(string ics, DateTime from, DateTime until)
    {
        var cal = Calendar.Load(ics) ?? throw new CalendarException("couldn't read the calendar feed");
        // Start the expansion a day early so an event already in progress is still found.
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(from.AddDays(-1), DateTimeKind.Unspecified), Zone);
        var endUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(until, DateTimeKind.Unspecified), Zone);
        var list = new List<CalEvent>();
        foreach (var occ in cal.GetOccurrences(new CalDateTime(startUtc, "UTC")).TakeWhileBefore(new CalDateTime(endUtc, "UTC")))
        {
            if (occ.Source is not CalendarEvent ev) continue;
            var start = occ.Period.StartTime;
            if (!start.HasTime || ev.IsAllDay) continue;
            if (string.Equals(ev.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;
            var s = ToZone(start);
            var end = occ.Period.EffectiveEndTime is { } e ? ToZone(e) : s;
            if (end <= from && s < from) continue; // Already over.
            if (s >= until) continue;
            string title = string.IsNullOrWhiteSpace(ev.Summary) ? "(busy)" : ev.Summary.Trim();
            list.Add(new CalEvent(title, s, end));
        }
        return list.OrderBy(e => e.Start).ThenBy(e => e.Title).ToList();
    }

    private static DateTime ToZone(CalDateTime t) =>
        // Floating times (no TZID, no Z) are read as local; everything else via its own zone.
        t.IsFloating ? DateTime.SpecifyKind(t.Value, DateTimeKind.Unspecified)
                     : TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(t.AsUtc, DateTimeKind.Utc), TimeZoneInfo.Utc, Zone);

    /// <summary>The next event starting after now, through the end of tomorrow. Null if none.</summary>
    public static CalEvent? Next(IEnumerable<CalEvent> events, DateTime localNow) =>
        events.Where(e => e.Start > localNow && e.Start < localNow.Date.AddDays(2))
              .OrderBy(e => e.Start).FirstOrDefault();

    /// <summary>"1:30 PM Research", or "tmrw 9:00 AM Lab".</summary>
    public static string Label(CalEvent e, DateTime localNow)
    {
        string time = e.Start.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        string day = e.Start.Date == localNow.Date ? "" : e.Start.Date == localNow.Date.AddDays(1) ? "tmrw " : e.Start.ToString("ddd ") ;
        return $"{day}{time} {e.Title}";
    }
}

public sealed class CalendarException(string message) : Exception(message);
