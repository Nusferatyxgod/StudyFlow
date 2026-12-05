using System.Text.Json;
using StudyFlow.Shared;

static class PublicationChecks
{
    public static void Run(ImportDocument document)
    {
        static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        var id = Guid.NewGuid();
        var external = new PublicLesson(50, "Другая группа", "05.10.2026", "09:00", "10:30", "История", "Преподаватель", "305", "2026-10-05");
        var old = new ScheduleSnapshot(10, "Europe/Moscow", [external]);
        var plan = ImportPublicationModel.Build(id, 2, document, old);
        Check(plan.Added == 1 && plan.Snapshot.Lessons.Contains(external), "Импорт удалил чужую пару.");
        Check(plan.Snapshot.Lessons[1].Participants!.Length == 2 && plan.Snapshot.Groups!.Contains("Пустая"), "Поток или пустая группа потеряны.");
        var published = plan.Snapshot with { Revision = 11 };
        var repeat = ImportPublicationModel.Build(id, 2, document, published);
        Check(repeat.Unchanged == 1 && repeat.Added == 0 && repeat.Changed == 0 && repeat.Removed == 0, "Повтор импорта изменил занятия.");
        var edit = document with { Lessons = [document.Lessons[0] with { StartsAt = "11:00", EndsAt = "12:30", Participants = [new(101, "ИС-21", 1), new(102, "ИС-22", 2)], WeekTypeName = "Верхняя неделя" }] };
        var changed = ImportPublicationModel.Build(id, 3, edit, published);
        Check(changed.Changed == 1 && changed.Added == 0 && changed.Snapshot.Lessons.Contains(external), "Точечная правка затронула другую пару.");
        Check(changed.Snapshot.Lessons[1].Id == published.Lessons[1].Id && changed.Snapshot.Lessons[1].Participants![1].Subgroup == 2 && changed.Snapshot.Lessons[1].WeekType == "Верхняя неделя", "Идентификатор или учебные поля потеряны.");
        var cancelled = ImportPublicationModel.Build(id, 4, edit with { Lessons = [edit.Lessons[0] with { Source = JsonSerializer.SerializeToElement(new { replacement = new { status = "cancelled" } }) }] }, published);
        Check(cancelled.Snapshot.Lessons[1].ReplacementStatus == "cancelled", "Статус отмены источника потерян.");
        var removed = ImportPublicationModel.Build(id, 4, document with { Lessons = [] }, published);
        Check(removed.Removed == 1 && removed.Snapshot.Lessons.SequenceEqual([external]), "Удаление своих занятий удалило чужие.");
        Check(!JsonSerializer.Serialize(old, DgtuImport.Json).Contains("baseRevision") && !JsonSerializer.Serialize(external, DgtuImport.Json).Contains("participants"), "Совместимость контрольных сумм старых публикаций нарушена.");
        Check(!JsonSerializer.Serialize(old, DgtuImport.Json).Contains("cancelledLessons") && !JsonSerializer.Serialize(old, DgtuImport.Json).Contains("protectedOrigins"),
            "Новые поля истории изменили сериализацию старого снимка.");
        try { ImportPublicationModel.Build(id, 5, edit with { Lessons = [edit.Lessons[0] with { EndsAt = "08:00" }] }, published); throw new Exception("Некорректное время опубликовано."); }
        catch (InvalidDataException) { }
        var first = document.Lessons[0];
        var second = first with { Id = first.Id + 100, Date = "2026-10-06" };
        var pairDocument = document with { Lessons = [first, second] };
        var both = ImportPublicationModel.Build(id, 6, pairDocument, old).Snapshot with { Revision = 12 };
        var edits = pairDocument with { Lessons = [first with { StartsAt = "13:00", EndsAt = "14:30" }, second with { StartsAt = "15:00", EndsAt = "16:30" }] };
        var selected = ImportPublicationModel.Build(id, 7, edits, both, [first.Id]);
        Check(selected.Changed == 1 && selected.Unchanged == 0 && selected.Removed == 0 && selected.LessonIds!.SequenceEqual([first.Id]), "Неверный состав выбранных изменений.");
        var other = both.Lessons.Single(l => l.OriginKey == $"import:{id}:{second.Id}");
        var original = both.Lessons.Single(l => l.OriginKey == $"import:{id}:{first.Id}");
        var live = original with { StartsAt = "17:00", EndsAt = "18:30" };
        var recovered = PublishedHistory.Recover(both with { Lessons = [external, live] },
            [new(original, live), new(other, null)]);
        Check(recovered.ProtectedOrigins!.Contains(original.OriginKey!) && recovered.CancelledLessons!.Single() == other,
            "История до обновления потеряла прямую правку или отменённую пару.");
        Check(PublishedHistory.Recover(both, [new(other, null), new(null, other)]).CancelledLessons!.Length == 0,
            "История предложила повторно восстановить уже имеющуюся пару.");
        Check(PublishedHistory.Recover(both with { Lessons = [external, live], CancelledLessons = [other] }, []).CancelledLessons!.Single() == other,
            "Чтение старой истории потеряло уже сохранённую отмену.");
        var protectedSnapshot = both with { Lessons = [external, live, other], ProtectedOrigins = [live.OriginKey!] };
        var protectedPlan = ImportPublicationModel.Build(id, 7, edits, protectedSnapshot);
        Check(protectedPlan.PreservedLiveEdits == 1 && protectedPlan.Changed == 1 && protectedPlan.Snapshot.Lessons.Contains(live),
            "Старый импорт переписал прямой перенос или заблокировал другую пару.");
        var cancelledSnapshot = both with { Lessons = [external, other], CancelledLessons = [original], ProtectedOrigins = [original.OriginKey!] };
        var protectedCancellation = ImportPublicationModel.Build(id, 7, pairDocument, cancelledSnapshot);
        Check(protectedCancellation.Added == 0 && !protectedCancellation.Snapshot.Lessons.Any(l => l.OriginKey == original.OriginKey) &&
            protectedCancellation.Snapshot.CancelledLessons!.Single() == original,
            "Старый импорт восстановил отменённую рабочую пару или потерял историю отмены.");
        var reserved = original with { Id = 999 };
        var additional = first with { Id = first.Id + 200, Date = "2026-10-07" };
        var newRow = ImportPublicationModel.Build(id, 7, pairDocument with { Lessons = [first, second, additional] },
            cancelledSnapshot with { CancelledLessons = [reserved] }, [additional.Id]);
        Check(newRow.Snapshot.Lessons.Single(l => l.OriginKey == $"import:{id}:{additional.Id}").Id == 1000,
            "Новая пара повторно использовала номер отменённой пары.");
        Check(selected.Snapshot.Lessons.Contains(other) && selected.Snapshot.Lessons.Contains(external), "Выборочная публикация изменила невыбранную или чужую пару.");
        var deleting = edits with { Lessons = [edits.Lessons[1]], RemovedLessons = [edits.Lessons[0]] };
        var deletion = ImportPublicationModel.Build(id, 8, deleting, both, [first.Id]);
        Check(deletion.Removed == 1 && deletion.Changed == 0 && deletion.Snapshot.Lessons.Contains(other) && deletion.Snapshot.Lessons.Contains(external), "Выборочное удаление затронуло остальные пары.");
        var invalidOther = edits with { Lessons = [edits.Lessons[0], second with { EndsAt = "08:00" }] };
        Check(ImportPublicationModel.Build(id, 9, invalidOther, both, [first.Id]).Changed == 1, "Невыбранное занятие блокирует выбранную публикацию.");
        foreach (var selection in new[] { Array.Empty<int>(), new[] { first.Id, first.Id }, new[] { -1 }, new[] { int.MaxValue } })
        {
            try { ImportPublicationModel.Build(id, 10, edits, both, selection); throw new Exception("Некорректный выбор принят."); }
            catch (InvalidDataException) { }
        }
        var restored = ImportPublicationModel.Build(id, 11, edits, deletion.Snapshot with { Revision = 13 }, [first.Id]);
        Check(restored.Added == 1 && restored.Snapshot.Lessons.Contains(other), "Восстановление пары повредило другие занятия.");
        var savedDeletion = JsonSerializer.Deserialize<ImportDocument>(JsonSerializer.Serialize(deleting, DgtuImport.Json), DgtuImport.Json)!;
        Check(savedDeletion.RemovedLessons!.Single().SourceIndices.SequenceEqual(first.SourceIndices), "Происхождение удалённой пары потеряно.");
        Console.WriteLine("Публикация: сохранность чужих пар, потоков, подгрупп, повторов и точечных изменений проверена.");
    }
}
