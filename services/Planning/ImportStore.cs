using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record ConfirmImport(int Version, string Name, string[]? StreamKeys);
record MappingChange(int Version, string Key, int? CatalogId);
record LessonChange(int Version, string Date, string StartsAt, string EndsAt, string Kind, Participant[] Participants, int? TeacherId = null, int? RoomId = null);
record LessonRemoval(int Version);
record MergeChange(int Version, string[] StreamKeys);
sealed class ImportStore(NpgsqlDataSource source, CatalogClient catalog, OccupancyReader occupancy)
{
    private record Saved(Guid Id, string Name, string State, int Version, string Hash, DateTime CreatedAt, ImportDocument Document);
    private static readonly JsonSerializerOptions Json = DgtuImport.Json;
    public async Task<IResult> JsonPreview(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType) return Results.BadRequest(new { message = "Выберите папку с JSON и исходными ответами." });
        var form = await http.Request.ReadFormAsync(ct);
        if (form.Files.Count is < 1 or > 2000 || form.Files.Sum(x => x.Length) > DgtuImport.MaxArchiveBytes)
            return Results.BadRequest(new { message = "Набор должен содержать до 2000 файлов и занимать до 128 МиБ." });
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in form.Files)
        {
            JsonDatasetImport.ValidatePath(file.FileName);
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            if (!files.TryAdd(file.FileName, buffer.ToArray())) throw new InvalidDataException($"Повтор файла {file.FileName}.");
        }
        var document = JsonDatasetImport.Parse(files, ct);
        return await SavePreview(JsonDatasetImport.Pack(files), document, http, ct);
    }
    public async Task<IResult> ExcelInspect(HttpContext http, CancellationToken ct)
    {
        var (file, _, form) = await ReadExcel(http, ct);
        var sheet = ExcelScheduleSheet.Read(file, ct, ExcelOptions(form), inspect: true);
        return Results.Ok(new { sheet.Sheets, sheet.Name, sheet.HeaderRow, sheet.Columns,
            required = ExcelScheduleSheet.Required, optional = ExcelScheduleSheet.Optional });
    }

    public async Task<IResult> ExcelPreview(HttpContext http, CancellationToken ct)
    {
        var (file, name, form) = await ReadExcel(http, ct);
        var (document, archive) = ExcelScheduleImport.Parse(file, name, ct, ExcelOptions(form));
        return await SavePreview(archive, document, http, ct);
    }

    private static async Task<(byte[] File, string Name, IFormCollection Form)> ReadExcel(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType) throw new InvalidDataException("Выберите книгу .xlsx.");
        var form = await http.Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        if (form.Files.Count != 1 || file is null || file.Length is 0 or > ExcelScheduleSheet.MaxBytes ||
            !string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Выберите одну книгу .xlsx размером до 16 МиБ.");
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        return (buffer.ToArray(), Path.GetFileName(file.FileName.Replace('\\', '/')), form);
    }

    private static ExcelScheduleSheet.Options? ExcelOptions(IFormCollection form)
    {
        if (!form.ContainsKey("sheet") && !form.ContainsKey("headerRow") && !form.ContainsKey("mapping")) return null;
        var sheet = form["sheet"].ToString();
        var mappingJson = form["mapping"].ToString();
        if (sheet.Length > 100 || mappingJson.Length > 4000 ||
            !int.TryParse(form["headerRow"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var headerRow))
            throw new InvalidDataException("Проверьте лист, номер строки заголовков и сопоставление.");
        var mapping = string.IsNullOrEmpty(mappingJson) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(mappingJson, Json)
            ?? throw new InvalidDataException("Сопоставление должно быть набором полей и столбцов.");
        return new(sheet, headerRow, mapping);
    }

    private async Task<IResult> SavePreview(byte[] bytes, ImportDocument document, HttpContext http, CancellationToken ct)
    {
        var data = await catalog.ReadAsync(http, ct);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var id = Guid.NewGuid();
        await using var insert = source.CreateCommand("""
            INSERT INTO imported_drafts(id,archive_sha256,archive,payload,name)
            VALUES ($1,$2,$3,$4,$5) ON CONFLICT (archive_sha256) DO NOTHING
            """);
        insert.Parameters.AddWithValue(id); insert.Parameters.AddWithValue(hash);
        insert.Parameters.AddWithValue(NpgsqlDbType.Bytea, bytes);
        insert.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(document, Json));
        insert.Parameters.AddWithValue(DgtuImport.IsExcel(document)
            ? $"Excel {document.Metadata.GetProperty("dateRange").GetProperty("from").GetString()}"
            : $"ДГТУ {document.Metadata.GetProperty("academicYear").GetString()}");
        await insert.ExecuteNonQueryAsync(ct);
        await using var read = source.CreateCommand("SELECT id FROM imported_drafts WHERE archive_sha256=$1");
        read.Parameters.AddWithValue(hash);
        id = (Guid)(await read.ExecuteScalarAsync(ct))!;
        return View((await Read(id, ct))!, data);
    }
    private static Saved Row(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
        reader.GetInt32(3), reader.GetString(4), reader.GetDateTime(5), JsonSerializer.Deserialize<ImportDocument>(reader.GetString(6), Json)!);
    private const string Columns = "id,name,state,version,archive_sha256,created_at,payload::text";
    private async Task<Saved?> Read(Guid id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand($"SELECT {Columns} FROM imported_drafts WHERE id=$1");
        cmd.Parameters.AddWithValue(id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Row(reader) : null;
    }
    private static IResult View(Saved saved, Dictionary<string, CatalogItem[]> data) => Results.Ok(new {
        saved.Id, saved.Name, saved.State, saved.Version, saved.Hash, saved.CreatedAt,
        saved.Document.Metadata, saved.Document.Groups, report = DgtuImport.Report(saved.Document, data),
        removedLessons = (saved.Document.RemovedLessons ?? []).Length, validationWarnings = saved.Document.ValidationWarnings ?? [],
        availability = saved.Document.Availability ?? [], workload = DraftScheduler.Workload(saved.Document)
    });
    public async Task<IResult> Get(Guid id, HttpContext http, CancellationToken ct)
    {
        var saved = await Read(id, ct);
        return saved is null ? Results.NotFound() : View(saved, await catalog.ReadAsync(http, ct));
    }
    public async Task<IResult> List(CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT id,name,state,version,created_at FROM imported_drafts ORDER BY created_at DESC");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<object>();
        while (await reader.ReadAsync(ct)) rows.Add(new {
            id = reader.GetGuid(0), name = reader.GetString(1), state = reader.GetString(2),
            version = reader.GetInt32(3), createdAt = reader.GetDateTime(4)
        });
        return Results.Ok(rows);
    }
    public async Task<IResult> Lessons(Guid id, string? group, string? from, string? to, int? page, bool? removed, CancellationToken ct)
    {
        if (page is < 1 || group?.Length > 150 ||
            !string.IsNullOrEmpty(from) && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !string.IsNullOrEmpty(to) && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return Results.BadRequest(new { message = "Некорректные фильтры." });
        var saved = await Read(id, ct);
        if (saved is null) return Results.NotFound();
        var rows = (removed == true ? saved.Document.RemovedLessons ?? [] : saved.Document.Lessons).Where(x => (string.IsNullOrEmpty(group) || x.Participants.Any(p => p.Name == group))
            && (string.IsNullOrEmpty(from) || string.CompareOrdinal(x.Date, from) >= 0)
            && (string.IsNullOrEmpty(to) || string.CompareOrdinal(x.Date, to) <= 0)).OrderBy(x => x.Date).ThenBy(x => x.StartsAt).ThenBy(x => x.Id).ToArray();
        return Results.Ok(new { saved.Version, total = rows.Length, page = page ?? 1, pageSize = 100, removed = removed == true, lessons = rows.Skip(((long)(page ?? 1) - 1) * 100 > int.MaxValue ? int.MaxValue : ((page ?? 1) - 1) * 100).Take(100) });
    }
    public async Task<IResult> Archive(Guid id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT archive FROM imported_drafts WHERE id=$1");
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteScalarAsync(ct) is byte[] bytes ? Results.File(bytes, "application/zip", $"StudyFlow-source-{id}.zip") : Results.NotFound();
    }
    public async Task<IResult> CatalogFiles(Guid id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT archive FROM imported_drafts WHERE id=$1");
        cmd.Parameters.AddWithValue(id);
        if (await cmd.ExecuteScalarAsync(ct) is not byte[] bytes) return Results.NotFound();
        using var buffer = new MemoryStream(bytes, false);
        using var zip = new System.IO.Compression.ZipArchive(buffer);
        var entries = zip.Entries.Where(e => new[] { "groups.json", "teachers.json", "subjects.json", "rooms.json", "equipment.json" }.Contains(e.FullName)).ToArray();
        if (entries.Length == 0) return Results.BadRequest(new { message = "В прежнем ZIP нет справочников JSON 0.1. Выберите отдельные JSON справочников." });
        if (entries.Sum(e => e.Length) > 16 * 1024 * 1024) return Results.BadRequest(new { message = "Справочники превышают 16 МиБ. Импортируйте файлы отдельно." });
        var files = new List<object>();
        foreach (var entry in entries)
        {
            using var input = entry.Open(); using var output = new MemoryStream();
            await input.CopyToAsync(output, ct);
            files.Add(new { name = entry.FullName, content = Convert.ToBase64String(output.ToArray()) });
        }
        return Results.Ok(files);
    }
    private async Task<IResult> Change(Guid id, int version, HttpContext http, CancellationToken ct,
        Func<Saved, Dictionary<string, CatalogItem[]>, Saved> change, int? checkLessonId = null, bool checkAllLessons = false)
    {
        var data = await catalog.ReadAsync(http, ct);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection,tx,ct);
        Saved saved;
        await using (var read = new NpgsqlCommand($"SELECT {Columns} FROM imported_drafts WHERE id=$1 FOR UPDATE", connection, tx))
        {
            read.Parameters.AddWithValue(id);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            saved = Row(reader);
        }
        if (saved.Version != version) return Results.Conflict(new { message = "Черновик изменён другим запросом. Обновите просмотр и повторите." });
        var updated = change(saved, data) with { Version = saved.Version + 1 };
        if(checkLessonId is not null || checkAllLessons)
        {
            var ids=checkLessonId is {} lid?[lid]:updated.Document.Lessons.Select(l=>l.Id).ToArray();
            var result=await occupancy.CheckImport(connection,tx,data,saved.Id,saved.Document,updated.Document,ids,ct,allowPreviousConflicts:!checkAllLessons);
            if(result.Error is {} error) throw new InvalidDataException(error);
            updated=updated with {Document=updated.Document with {ValidationWarnings=result.Warnings}};
        }
        await using var save = new NpgsqlCommand("UPDATE imported_drafts SET name=$1,state=$2,version=$3,payload=$4 WHERE id=$5", connection, tx);
        save.Parameters.AddWithValue(updated.Name); save.Parameters.AddWithValue(updated.State); save.Parameters.AddWithValue(updated.Version);
        save.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(updated.Document, Json)); save.Parameters.AddWithValue(id);
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return View(updated, data);
    }
    public Task<IResult> Confirm(Guid id, ConfirmImport input, HttpContext http, CancellationToken ct) => Change(id, input.Version, http, ct, (saved, _) => {
        if (saved.State != "preview") throw new InvalidDataException("Архив уже импортирован в отдельный черновик.");
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 150) throw new InvalidDataException("Название черновика: 1–150 символов.");
        return saved with { Name = input.Name.Trim(), State = "draft", Document = DgtuImport.Merge(saved.Document, input.StreamKeys ?? []) };
    });
    public Task<IResult> Mapping(Guid id, MappingChange input, HttpContext http, CancellationToken ct) => Change(id, input.Version, http, ct, (saved, data) => {
        if ((input.Key?.StartsWith("teachers:catalog:", StringComparison.Ordinal) == true || input.Key?.StartsWith("rooms:catalog:", StringComparison.Ordinal) == true)) throw new InvalidDataException("Назначение конкретной пары меняется в редакторе занятия.");
        var mappings = DgtuImport.Map(saved.Document, data);
        var mapping = mappings.SingleOrDefault(x => x.Key == input.Key) ?? throw new InvalidDataException("Неизвестная запись источника.");
        if (input.CatalogId is { } target && !data[mapping.Kind].Any(x => x.Id == target)) throw new InvalidDataException("Запись справочника не существует.");
        return saved with { Document = saved.Document with { Mappings = mappings.Select(x => x.Key == input.Key ? x with { CatalogId = input.CatalogId, Status = "manual" } : x).ToArray() } };
    });
    public Task<IResult> Merge(Guid id, MergeChange input, HttpContext http, CancellationToken ct) => Change(id, input.Version, http, ct, (saved, _) => {
        if (input.StreamKeys is null) throw new InvalidDataException("Выберите общие занятия для объединения.");
        return saved with { Document = DgtuImport.Merge(saved.Document, input.StreamKeys) };
    });
    public Task<IResult> Lesson(Guid id, int lessonId, LessonChange input, HttpContext http, CancellationToken ct) => Change(id, input.Version, http, ct, (saved, data) => {
        if (saved.State != "draft") throw new InvalidDataException("Сначала подтвердите импорт в черновик.");
        var previous = saved.Document.Lessons.SingleOrDefault(x => x.Id == lessonId) ?? throw new InvalidDataException("Занятие не найдено.");
        if (string.IsNullOrWhiteSpace(input.Kind) || input.Kind.Length > 100 || input.Participants is null || input.Participants.Length is < 1 or > 500 ||
            input.Participants.Any(p => p is null || p.Subgroup < 0 || !previous.Participants.Any(q => q.SourceGroupId == p.SourceGroupId && q.Name == p.Name)) ||
            input.Participants.Select(p => (p.SourceGroupId, p.Name)).Distinct().Count() != previous.Participants.Select(p => (p.SourceGroupId, p.Name)).Distinct().Count())
            throw new InvalidDataException("Сохраните состав групп; укажите корректные подгруппы и вид занятия.");
        var lesson = previous with { Date = input.Date, StartsAt = input.StartsAt, EndsAt = input.EndsAt, Kind = input.Kind.Trim(), Participants = input.Participants.Distinct().ToArray() };
        if (!DgtuImport.ValidTime(lesson)) throw new InvalidDataException("Укажите дату 2000–2100 и время HH:mm; начало раньше окончания.");
        lesson = ImportedLessonEditor.Assign(saved.Document, previous, lesson, input.TeacherId, input.RoomId, data);
        return saved with { Document = saved.Document with { Lessons = saved.Document.Lessons.Select(x => x.Id == lessonId ? lesson : x).ToArray() } };
    }, lessonId);
    public Task<IResult> RemoveLesson(Guid id, int lessonId, int version, HttpContext http, CancellationToken ct) => Change(id, version, http, ct, (saved, _) => {
        if (saved.State != "draft") throw new InvalidDataException("Сначала подтвердите импорт в черновик.");
        var lesson = saved.Document.Lessons.SingleOrDefault(x => x.Id == lessonId) ?? throw new InvalidDataException("Занятие не найдено.");
        return saved with { Document = saved.Document with {
            Lessons = saved.Document.Lessons.Where(x => x.Id != lessonId).ToArray(),
            RemovedLessons = (saved.Document.RemovedLessons ?? []).Append(lesson).ToArray()
        } };
    });
    public Task<IResult> RestoreLesson(Guid id, int lessonId, LessonRemoval input, HttpContext http, CancellationToken ct) => Change(id, input.Version, http, ct, (saved, data) => {
        if (saved.State != "draft") throw new InvalidDataException("Сначала подтвердите импорт в черновик.");
        var lesson = (saved.Document.RemovedLessons ?? []).SingleOrDefault(x => x.Id == lessonId) ?? throw new InvalidDataException("Удалённое занятие не найдено.");
        if(DgtuImport.ValidTime(lesson) && lesson.Source?.GetProperty("replacement").GetProperty("status").GetString()!="cancelled")
        {
            var restored=saved.Document with {Lessons=saved.Document.Lessons.Append(lesson).ToArray()};
            lesson=ImportedLessonEditor.Assign(restored,lesson,lesson,null,null,data);
            if(DraftScheduler.Unavailable(lesson,restored,DgtuImport.Map(restored,data).ToDictionary(x=>x.Key)))
                throw new InvalidDataException("Преподаватель или аудитория недоступны во время восстанавливаемого занятия.");
        }
        return saved with { Document = saved.Document with {
            Lessons = saved.Document.Lessons.Append(lesson).OrderBy(x => x.Id).ToArray(),
            RemovedLessons = (saved.Document.RemovedLessons ?? []).Where(x => x.Id != lessonId).ToArray()
        } };
    }, lessonId);
    public Task<IResult> Availability(Guid id, AvailabilityInput input, HttpContext http, CancellationToken ct) => Change(id, input.Version, http, ct, (saved, data) => {
        if (saved.State != "draft") throw new InvalidDataException("Сначала подтвердите импорт в черновик.");
        DraftScheduler.ValidateAvailability(input.Blocks, DgtuImport.Map(saved.Document, data));
        return saved with { Document = saved.Document with { Availability = input.Blocks } };
    });
    public async Task<IResult> Calculate(Guid id, CalculationInput input, HttpContext http, CancellationToken ct)
    {
        var saved = await Read(id, ct);
        if (saved is null) return Results.NotFound();
        if (saved.Version != input.Version || saved.State != "draft") return Results.Conflict(new { message = "Обновите импортированный черновик перед расчётом." });
        var result = DraftScheduler.Calculate(saved.Document, saved.Version, input.Slots, await catalog.ReadAsync(http, ct), ct);
        await using var cmd = source.CreateCommand("INSERT INTO draft_calculations(id,draft_id,payload) VALUES ($1,$2,$3)");
        cmd.Parameters.AddWithValue(result.Id); cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(result, Json));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Ok(result);
    }
    private async Task<CalculationResult?> Calculation(Guid draft, Guid id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT payload::text FROM draft_calculations WHERE id=$1 AND draft_id=$2");
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(draft);
        return await cmd.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<CalculationResult>(json, Json) : null;
    }
    public async Task<IResult> GetCalculation(Guid draft, Guid id, CancellationToken ct) => await Calculation(draft, id, ct) is { } result ? Results.Ok(result) : Results.NotFound();
    public async Task<IResult> ApplyCalculation(Guid draft, Guid id, HttpContext http, CancellationToken ct)
    {
        var result = await Calculation(draft, id, ct);
        if (result is null) return Results.NotFound();
        if (result.Unplaced.Length > 0) return Results.Conflict(new { message = "Есть неразмещённые занятия. Частичный результат нельзя применить с потерей строк." });
        return await Change(draft, result.SourceVersion, http, ct, (saved, data) => {
            // Справочники могли измениться после предварительного расчёта: считаем снова.
            var fresh = DraftScheduler.Calculate(saved.Document, saved.Version, result.Slots, data, ct);
            if (fresh.Unplaced.Length > 0 || !JsonSerializer.Serialize(fresh.Placed, Json).Equals(JsonSerializer.Serialize(result.Placed, Json), StringComparison.Ordinal))
                throw new InvalidDataException("Условия изменились после расчёта. Выполните расчёт снова.");
            return saved with { Document = saved.Document with { Lessons = result.Placed } };
        }, checkAllLessons:true);
    }
}
