using DayBell.Windows.Sync;

namespace DayBell.Windows;

public sealed record MeetingTypeOption(Guid? Id, string Name)
{
    public static IReadOnlyList<MeetingTypeOption> Create(
        IReadOnlyList<PersonalHubMeetingTypeDto> types, bool required)
    {
        var result = types.Where(x => x.DeletedAt is null)
            .Select(x => new MeetingTypeOption(x.Id, x.Name)).ToList();
        if (!required) result.Insert(0, new MeetingTypeOption(null, "Без типа"));
        return result;
    }
}
