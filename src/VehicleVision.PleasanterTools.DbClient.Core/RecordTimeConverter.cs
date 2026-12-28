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
}
