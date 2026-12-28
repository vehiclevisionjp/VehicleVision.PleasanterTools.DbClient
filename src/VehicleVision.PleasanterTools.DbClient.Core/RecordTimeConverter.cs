using System.Globalization;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed class RecordTimeConverter(TimeZoneInfo database, TimeZoneInfo? stored, string? userTimeZoneId)
{
    private readonly TimeZoneInfo source = stored ?? database;
    private readonly TimeZoneInfo destination = string.IsNullOrWhiteSpace(userTimeZoneId)
        ? database
        : TimeZoneInfo.FindSystemTimeZoneById(userTimeZoneId.Trim());

    public DateTimeOffset Convert(DateTime wallTime)
    {
        var unspecified = DateTime.SpecifyKind(wallTime, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, source);
        return TimeZoneInfo.ConvertTime(new DateTimeOffset(utc), destination);
    }

    public static TimeZoneInfo ResolveDatabaseZone(string zone)
    {
        if (zone == "SYSTEM")
        {
            throw new InvalidOperationException("MySQL のシステムタイムゾーンを特定できません。databaseTimeZone を指定してください。");
        }

        if (zone.Length == 6 && zone[0] is '+' or '-'
            && TimeSpan.TryParseExact(zone.AsSpan(1), @"hh\:mm", CultureInfo.InvariantCulture, out var offset))
        {
            return TimeZoneInfo.CreateCustomTimeZone(zone, zone[0] == '-' ? -offset : offset, zone, zone);
        }

        return TimeZoneInfo.FindSystemTimeZoneById(zone);
    }
}
