namespace StudyFlow.Shared;
using System.Text.Json.Serialization;
public static class PublicScheduleLimits
{
    public const int MaxLessons = 500_000;
    public const long MaxSnapshotBytes = 512L * 1024 * 1024;
}
public record LessonInput(int GroupId, int TeacherId, int SubjectId, int RoomId,
    DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, int[]? EquipmentIds = null);
public record DraftLesson(int Id, LessonInput Input);
public record PublicLesson(int Id, string Group, string Day, string StartsAt, string EndsAt,
    string Subject, string Teacher, string Room, string Date,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PublicParticipant[]? Participants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WeekType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PairNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsReplacement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReplacementStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TeacherId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RoomId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? GroupId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PreviousLessonSlot? MovedFrom = null);
public record PreviousLessonSlot(string Date, string StartsAt, string EndsAt);
public record PublicParticipant(string Group, int Subgroup,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? GroupId = null);
public record ScheduleSnapshot(long Revision, string TimeZone, PublicLesson[] Lessons,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BaseRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Groups = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Notice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublicationKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PublicLesson[]? CancelledLessons = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ProtectedOrigins = null);
