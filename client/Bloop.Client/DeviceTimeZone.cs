namespace Bloop.Client;

public static class DeviceTimeZone
{
    // Servers store IANA zone ids. Windows reports its own zone names, which have to be
    // translated.
    public static string? GetIanaId(TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;

        if (zone.HasIanaId)
            return zone.Id;

        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var ianaId) ? ianaId : null;
    }

    // The UTC instant at which a calendar day begins in a zone. Where daylight saving
    // skips midnight the day begins at the first instant that exists, and where midnight
    // happens twice it begins at the earlier one.
    public static DateTime StartOfDayUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);

        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(15);

        if (zone.IsAmbiguousTime(local))
            return DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
