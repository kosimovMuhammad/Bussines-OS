using Cronos;

namespace BusinessOS.Application.Services;

// Schedules are written in the company's local time ("every Monday 09:00" in Dushanbe), so the
// next occurrence is computed in that time zone and stored as UTC.
public static class WorkflowCron
{
    public static TimeZoneInfo Zone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    /// <exception cref="CronFormatException">The expression is not a valid 5-field cron.</exception>
    public static DateTime? Next(string cronExpression, DateTime fromUtc, TimeZoneInfo zone) =>
        CronExpression.Parse(cronExpression).GetNextOccurrence(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), zone);
}
