using DayBell.Windows.Sync;

namespace DayBell.Windows;

public sealed record MeetingTypeOption(Guid? Id, string Name)
{
    public static IReadOnlyList<MeetingTypeOption> Create(
        IReadOnlyList<PersonalHubMeetingTypeDto> types, bool required, Guid? preserveId = null)
    {
        var result = types.Where(x => x.DeletedAt is null)
            .Select(x => new MeetingTypeOption(x.Id, x.Name)).ToList();
        if (preserveId is { } id && result.All(x => x.Id != id))
            result.Add(new MeetingTypeOption(id, "Текущий тип (не загружен)"));
        if (!required) result.Insert(0, new MeetingTypeOption(null, "Без типа"));
        return result;
    }
}
