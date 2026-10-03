namespace StudyFlow.Shared;
public record LessonInput(int GroupId, int TeacherId, int SubjectId, int RoomId,
    DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, int[]? EquipmentIds = null);
public record DraftLesson(int Id, LessonInput Input);
public record PublicLesson(int Id, string Group, string Day, string StartsAt, string EndsAt,
    string Subject, string Teacher, string Room, string Date);
public record ScheduleSnapshot(long Revision, string TimeZone, PublicLesson[] Lessons);
