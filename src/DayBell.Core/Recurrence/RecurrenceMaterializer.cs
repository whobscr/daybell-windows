using System.Security.Cryptography;
using System.Text;
using DayBell.Core.Meetings;

namespace DayBell.Core.Recurrence;

public static class RecurrenceMaterializer
{
    public static IReadOnlyList<Meeting> CreateOccurrences(
        WeeklyRecurrence series,
        DateOnly fromInclusive,
        DateOnly untilExclusive,
        IReadOnlyDictionary<DateOnly, Meeting>? existing = null)
    {
        series.Validate();
        var result = new List<Meeting>();
        foreach (var (date, at) in series.Occurrences(fromInclusive, untilExclusive))
        {
            if (existing?.ContainsKey(date) == true) continue;

            result.Add(new Meeting
            {
                Id = CreateOccurrenceId(series.Id, date),
                MeetingAt = at,
                Title = series.Title,
                Source = series.Source,
                Description = series.Description,
                LeadMinutes = series.LeadMinutes,
                RecurrenceSeriesId = series.Id,
                OccurrenceDate = date,
                MeetingTypeId = series.MeetingTypeId
            }.Validate());
        }
        return result;
    }

    public static Guid CreateOccurrenceId(Guid seriesId, DateOnly date)
    {
        var input = Encoding.UTF8.GetBytes($"{seriesId:D}:{date:yyyy-MM-dd}");
        var hash = MD5.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash, bigEndian: true);
    }
}
