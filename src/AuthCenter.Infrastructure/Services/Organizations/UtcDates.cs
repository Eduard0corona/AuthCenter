namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>SQL Server does not keep that the dates are in UTC, and without it the API would leave out the "Z": browsers would take them for local.</summary>
internal static class UtcDates
{
    public static DateTime AsUtc(this DateTime date) => DateTime.SpecifyKind(date, DateTimeKind.Utc);

    public static DateTime? AsUtc(this DateTime? date) => date is { } value ? value.AsUtc() : null;
}
